using ClimateHub.Modules.Climate.Application.ConflictResolution;
using ClimateHub.Modules.Climate.Application.DependencyGraph;
using ClimateHub.Modules.Climate.Application.Execution;
using ClimateHub.Modules.Climate.Application.GoalPlanning;
using ClimateHub.Modules.Climate.Application.Prioritization;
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
    private readonly IEngineeringSystemsModule _engineeringSystems;
    private readonly ClimateDependencyGraphValidator _graphValidator;
    private readonly IClimatePlanRepository _planRepo;

    public ClimatePlanner(
        GoalPlanner goalPlanner,
        ConflictResolver conflictResolver,
        PriorityEngine priorityEngine,
        ClimateExecutionCoordinator executionCoordinator,
        IEngineeringSystemsModule engineeringSystems,
        ClimateDependencyGraphValidator graphValidator,
        IClimatePlanRepository planRepo)
    {
        _goalPlanner = goalPlanner;
        _conflictResolver = conflictResolver;
        _priorityEngine = priorityEngine;
        _executionCoordinator = executionCoordinator;
        _engineeringSystems = engineeringSystems;
        _graphValidator = graphValidator;
        _planRepo = planRepo;
    }

    public async Task<ClimatePlanResult> CreatePlanAsync(
        RoomId roomId, StrategyProfile profile,
        string? needId = null, CancellationToken ct = default)
    {
        var goal = await _goalPlanner.CreateOrUpdateGoalAsync(roomId, profile, ct);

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

        // Resolve conflicts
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
                prio <= 1 ? "High" : prio <= 3 ? "Medium" : "Low", i));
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
        plan.Start();

        // Enforce dependency graph validation before returning the plan
        var validationResult = _graphValidator.Validate(plan);
        if (!validationResult.IsValid)
        {
            var errorMessage = string.Join("; ", validationResult.Errors);
            plan.Fail(ClimateErrors.PlanDependencyCycle, errorMessage);
            return new ClimatePlanResult(plan, resolution);
        }

        return new ClimatePlanResult(plan, resolution);
    }

    public async Task<ClimatePlanResult> ExecutePlanAsync(
        ClimatePlan plan, RoomId roomId,
        CancellationToken ct = default)
    {
        var results = await _executionCoordinator.ExecuteSubPlansAsync(
            plan, roomId, ct);

        if (results.All(r => r.Success))
            plan.WaitForEffect();
        else if (results.Any(r => r.Success))
            plan.PartiallyComplete();
        else
            plan.Fail("CLIMATE_PLAN_EXECUTION_FAILED", "All engineering sub-plans failed");

        return new ClimatePlanResult(plan, null);
    }

    /// <summary>
    /// Single production orchestration entry point: create the ClimatePlan for a room,
    /// persist it, and drive it through engineering execution so that Commands are produced.
    /// The <paramref name="needId"/> is threaded through so the resulting CommandPlan and
    /// Commands are correlated back to the originating Need.
    /// </summary>
    public async Task<ClimatePlanResult> CreatePersistAndExecuteAsync(
        RoomId roomId, string? needId, StrategyProfile profile,
        CancellationToken ct = default)
    {
        // Reuse an active plan for the room, if one still exists, to guarantee idempotency.
        var existing = await _planRepo.GetActiveByRoomAsync(roomId, ct);
        if (existing is not null && (existing.Status is ClimatePlanStatus.Planning
                or ClimatePlanStatus.Planned or ClimatePlanStatus.ReservingResources
                or ClimatePlanStatus.Ready or ClimatePlanStatus.Executing
                or ClimatePlanStatus.WaitingForEffect))
        {
            // If already executing/WaitingForEffect there is nothing to do; return as is.
            return new ClimatePlanResult(existing, null);
        }

        var result = await CreatePlanAsync(roomId, profile, needId, ct);
        var plan = result.Plan;

        if (plan.Status is ClimatePlanStatus.Blocked or ClimatePlanStatus.Failed)
        {
            await _planRepo.AddAsync(plan, ct);
            return result;
        }

        // Persist before executing so durable state survives any downstream failure/restart.
        await _planRepo.AddAsync(plan, ct);

        if (plan.SubPlans.Count > 0)
        {
            var executed = await ExecutePlanAsync(plan, roomId, ct);
            await _planRepo.UpdateAsync(plan, ct);
            return executed;
        }

        return result;
    }
}
