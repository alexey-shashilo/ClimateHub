using ClimateHub.Modules.Climate.Application.ConflictResolution;
using ClimateHub.Modules.Climate.Application.DependencyGraph;
using ClimateHub.Modules.Climate.Application.Execution;
using ClimateHub.Modules.Climate.Application.GoalPlanning;
using ClimateHub.Modules.Climate.Application.Prioritization;
using ClimateHub.Modules.Climate.Contracts;
using ClimateHub.Modules.Climate.Domain;
using ClimateHub.Modules.Climate.Domain.ClimateGoals;
using ClimateHub.Modules.Climate.Domain.ClimatePlans;
using ClimateHub.Modules.Climate.Domain.Repositories;
using ClimateHub.Modules.EngineeringSystems.Contracts;
using ClimateHub.SharedKernel.Primitives;

namespace ClimateHub.Modules.Climate.Application.ClimatePlanning;

public record ClimatePlanResult(ClimatePlan Plan, ConflictResolutionResult? ConflictResult);

public class ClimatePlanner
{
    private readonly GoalPlanner _goalPlanner;
    private readonly ConflictResolver _conflictResolver;
    private readonly PriorityEngine _priorityEngine;
    private readonly ClimateExecutionCoordinator _executionCoordinator;
    private readonly ClimateDependencyGraphValidator _graphValidator;
    private readonly IClimatePlanRepository _planRepo;
    private readonly IClimateGoalRepository _goalRepo;

    public ClimatePlanner(
        GoalPlanner goalPlanner,
        ConflictResolver conflictResolver,
        PriorityEngine priorityEngine,
        ClimateExecutionCoordinator executionCoordinator,
        ClimateDependencyGraphValidator graphValidator,
        IClimatePlanRepository planRepo, IClimateGoalRepository goalRepo)
    {
        _goalPlanner = goalPlanner;
        _conflictResolver = conflictResolver;
        _priorityEngine = priorityEngine;
        _executionCoordinator = executionCoordinator;
        _graphValidator = graphValidator;
        _planRepo = planRepo;
        _goalRepo = goalRepo;
    }

    public async Task<ClimatePlanResult> CreatePlanAsync(
        RoomId roomId, StrategyProfile profile,
        string? needId = null, CancellationToken ct = default)
    {
        var goal = await _goalPlanner.CreateOrUpdateGoalAsync(roomId, profile, ct);
        return CreatePlan(goal, profile, needId);
    }

    private ClimatePlanResult CreatePlan(ClimateGoal goal, StrategyProfile profile, string? needId,
        ClimateNeedExecutionScope? scope = null)
    {
        var plan = ClimatePlan.Create(goal.Id, goal.BuildingId,
            goal.RoomId, profile,
            planningReason: needId is null ? null : $"need:{needId}",
            correlationId: needId);

        // Determine what capabilities are needed based on goal satisfaction
        var requestedCapabilities = new List<string>();

        if (goal.CurrentCo2.HasValue && goal.CurrentCo2.Value > goal.TargetCo2Max)
            requestedCapabilities.Add("eng.co2.reduce");

        if (goal.CurrentTemperature.HasValue)
        {
            if (goal.CurrentTemperature.Value < goal.TargetTemperatureMin)
                requestedCapabilities.Add("eng.temperature.increase");
            else if (goal.CurrentTemperature.Value > goal.TargetTemperatureMax)
                requestedCapabilities.Add("eng.temperature.decrease");
        }

        if (goal.CurrentHumidity.HasValue)
        {
            if (goal.CurrentHumidity.Value < goal.TargetHumidityMin)
                requestedCapabilities.Add("eng.humidity.increase");
            else if (goal.CurrentHumidity.Value > goal.TargetHumidityMax)
                requestedCapabilities.Add("eng.humidity.decrease");
        }

        // Scope execution before resolving conflicts: unrelated violations cannot win or dispatch.
        if (needId is not null)
            requestedCapabilities.RemoveAll(capability => capability != scope?.CapabilityCode);

        var resolution = _conflictResolver.Resolve(requestedCapabilities, profile);

        foreach (var conflict in resolution.Conflicts)
            plan.AddConflict(conflict);

        // Create sub-plans for each resolved capability
        var sortedCapabilities = _priorityEngine.SortByPriority(
            resolution.ResolvedCapabilities, profile);

        for (int i = 0; i < sortedCapabilities.Count; i++)
        {
            var cap = sortedCapabilities[i];
            var prio = _priorityEngine.GetCapabilityCategory(cap) switch
            {
                "Safety" or "EquipmentProtection" => 0,
                "IndoorAirQuality" => 1,
                "Temperature" => 2,
                "Humidity" => 3,
                _ => 4
            };
            plan.AddSubPlan(new EngineeringSubPlan(cap, 1.0,
                prio <= 1 ? "High" : prio <= 3 ? "Medium" : "Low", executionOrder: i));
        }

        // Blocked capabilities get recorded too
        foreach (var blocked in resolution.BlockedCapabilities)
        {
            plan.AddSubPlan(new EngineeringSubPlan(blocked, 0, "Blocked", 99));
        }

        plan.SetPlanning();
        plan.SetPlanned();
        plan.SetReservingResources();
        plan.SetReady();
        if (requestedCapabilities.Count == 0)
        {
            plan.Block(ClimateErrors.NoDispatch, "No matching capability requires execution");
            return new ClimatePlanResult(plan, resolution);
        }

        // Enforce dependency graph validation before returning the plan
        var validationResult = _graphValidator.Validate(plan);
        if (!validationResult.IsValid)
        {
            var errorMessage = string.Join("; ", validationResult.Errors);
            plan.Block(ClimateErrors.PlanDependencyCycle, errorMessage);
            return new ClimatePlanResult(plan, resolution);
        }

        return new ClimatePlanResult(plan, resolution);
    }

    /// <summary>
    /// Single production orchestration entry point: create the ClimatePlan for a room,
    /// persist it, and drive it through engineering execution so that Commands are produced.
    /// The <paramref name="needId"/> is threaded through so the resulting CommandPlan and
    /// Commands are correlated back to the originating Need.
    /// </summary>
    public async Task<ClimatePlanResult> CreatePersistAndExecuteAsync(
        RoomId roomId, string needId, StrategyProfile profile,
        CancellationToken ct = default, ClimateNeedExecutionScope? scope = null)
    {
        // Reuse an active plan for the room, if one still exists, to guarantee idempotency.
        var existing = await _planRepo.GetActiveByRoomAsync(roomId, ct);
        if (existing is not null)
            return new ClimatePlanResult(existing, null);

        var goal = await _goalPlanner.CreateOrUpdateGoalAsync(roomId, profile, ct);
        existing = await _planRepo.GetActiveByRoomAsync(roomId, ct);
        if (existing is not null)
            return new ClimatePlanResult(existing, null);

        var result = CreatePlan(goal, profile, needId, scope);
        var plan = result.Plan;
        var subPlan = plan.SubPlans.SingleOrDefault(sp => sp.PriorityCategory != "Blocked");
        if (plan.Status == ClimatePlanStatus.Ready && (subPlan is null || goal.Status == GoalStatus.Disabled))
            plan.Block(ClimateErrors.NoDispatch, "No authorized sub-plan is available");

        if (plan.Status == ClimatePlanStatus.Blocked)
        {
            await _planRepo.AddAsync(plan, ct);
            return result;
        }

        if (goal.ActiveClimatePlanId is not null)
            throw new InvalidOperationException($"Goal {goal.Id} already has a plan attached");

        goal.Reactivate();
        goal.BeginPlanning();
        goal.AttachPlan(plan.Id);
        goal.MarkExecuting();
        plan.Start();
        subPlan!.BeginDispatch();
        // The tracked goal's version and the executing plan are saved together, before dispatch.
        await _planRepo.AddAsync(plan, ct);

        var dispatch = await _executionCoordinator.DispatchAsync(plan, subPlan, scope!, ct);
        if (dispatch?.CommandPlanId is { } commandPlanId)
        {
            // Even a failed dispatch may have sent commands. Keep the link for reconciliation.
            subPlan.AssignCommandPlan(commandPlanId.ToString());
        }
        else if (dispatch is null || !dispatch.Success)
        {
            subPlan.MarkEngineeringFailed(dispatch?.FailureCode ?? ClimateErrors.NoDispatch);
            plan.Fail(ClimateErrors.NoDispatch, dispatch?.FailureCode ?? "Current policy does not allow dispatch");
            goal.Fail();
        }
        // Success without a link, cancellation and exceptions leave a durable uncertain plan.
        await _planRepo.UpdateAsync(plan, ct);

        return result;
    }

    public async Task<bool> IsPlanSafeToRetryAsync(RoomId roomId, string needId, string planId, CancellationToken ct)
    {
        if (!Guid.TryParse(planId, out var id)) return false;
        var plan = await _planRepo.GetByIdAsync(ClimatePlanId.From(id), ct);
        return plan is not null && plan.RoomId == roomId && plan.CorrelationId == needId
            && plan.Status is ClimatePlanStatus.Failed or ClimatePlanStatus.Blocked
            && plan.FailureCode == ClimateErrors.NoDispatch
            && plan.SubPlans.All(sp => sp.EngineeringCommandPlanId is null);
    }

    public async Task<ClimateNeedPlanStatus?> GetNeedPlanStatusAsync(RoomId roomId, string needId,
        string planId, string capabilityCode, IEngineeringSystemsModule engineering, CancellationToken ct)
    {
        if (!Guid.TryParse(planId, out var id)) return null;
        var plan = await _planRepo.GetByIdAsync(ClimatePlanId.From(id), ct);
        if (plan is null || plan.RoomId != roomId || plan.CorrelationId != needId) return null;

        var matching = plan.SubPlans.Where(sp => sp.EngineeringCapabilityCode == capabilityCode
            && sp.PriorityCategory != "Blocked").ToList();
        if (matching.Count != 1 || !Guid.TryParse(matching[0].EngineeringCommandPlanId, out var engineeringPlanId))
            return new(ClimateNeedPlanOutcome.Pending);

        var subPlan = matching[0];
        var status = await engineering.GetCommandPlanStatusAsync(CommandPlanIdDto.From(engineeringPlanId), ct);
        if (status is null || status.CommandPlanId.Value != engineeringPlanId)
            return new(ClimateNeedPlanOutcome.Pending);

        if (status.Status == "Failed" && status.IsFailureConfirmed)
            return new(ClimateNeedPlanOutcome.Failed, FailureCode: status.FailureCode);

        if (status.Status == "Succeeded")
            return new(ClimateNeedPlanOutcome.Succeeded, subPlan.StartedAt ?? plan.StartedAt ?? status.CreatedAt);

        return new(ClimateNeedPlanOutcome.Pending);
    }
}
