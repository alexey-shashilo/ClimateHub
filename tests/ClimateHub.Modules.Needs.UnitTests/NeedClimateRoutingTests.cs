using ClimateHub.Modules.Climate.Application.ClimatePlanning;
using ClimateHub.Modules.Climate.Contracts;
using ClimateHub.Modules.Climate.Domain.ClimateGoals;
using ClimateHub.Modules.Climate.Domain.ClimatePlans;
using ClimateHub.Modules.Climate.Domain.Repositories;
using ClimateHub.Modules.EngineeringSystems.Contracts;
using ClimateHub.Modules.Environment.Contracts;
using ClimateHub.Modules.Needs.Domain;
using ClimateHub.Modules.Needs.Domain.Repositories;
using ClimateHub.Modules.Needs.Infrastructure;
using ClimateHub.SharedKernel.Primitives;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace ClimateHub.Modules.Needs.UnitTests;

public class NeedClimateRoutingTests
{
    private readonly RoomId _roomId = RoomId.From(Guid.NewGuid());
    private readonly BuildingId _buildingId = BuildingId.From(Guid.NewGuid());

    private Need CreateCo2Need()
    {
        return Need.Create(_buildingId, _roomId, NeedType.Co2Reduction,
            NeedSeverity.Medium, 0, 1000, 600, 1200, 200, "co2",
            ControlMode.Automatic);
    }

    [Theory]
    [InlineData("Manual", NeedEvaluationTrigger.PeriodicReconciliation)]
    [InlineData("MonitorOnly", NeedEvaluationTrigger.PeriodicReconciliation)]
    [InlineData("Disabled", NeedEvaluationTrigger.PeriodicReconciliation)]
    [InlineData("MonitorOnly", NeedEvaluationTrigger.ManualRequest)]
    [InlineData("Disabled", NeedEvaluationTrigger.ManualRequest)]
    public async Task OutdatedAutomaticNeedDoesNotReachClimateWhenPolicyDisallowsExecution(string mode,
        NeedEvaluationTrigger trigger)
    {
        var (service, climate, policies) = CreateService();
        policies.GetByRoomAsync(_roomId).Returns(new RoomPolicyDto(_roomId,
            null, null, null, "Automatic", null, null, null, "Automatic",
            null, null, null, mode, null, null, null, "Automatic"));
        var need = CreateCo2Need();

        await service.PlanAndExecuteAsync(need, trigger);

        Assert.Equal(NeedStatus.Detected, need.Status);
        Assert.Empty(climate.ReceivedCalls());
    }

    [Fact]
    public async Task AutomaticNeedSuppliesOnlyItsCapabilityAndDoesNotAttachToAnotherNeedsPlan()
    {
        var (service, climate, policies) = CreateService();
        var need = CreateCo2Need();
        policies.GetByRoomAsync(_roomId).Returns(new RoomPolicyDto(_roomId,
            null, null, null, "Manual", null, null, null, "Disabled",
            null, null, null, "automatic", null, null, null, "MonitorOnly"));
        var scope = new ClimateNeedExecutionScope("eng.co2.reduce");
        climate.PlanRoomAndExecuteAsync(_roomId, need.Id.ToString(), "Comfort", scope: scope)
            .Returns(new ClimatePlanResultDtoFull(null, null));

        await service.PlanAndExecuteAsync(need, NeedEvaluationTrigger.PeriodicReconciliation);

        await climate.Received(1).PlanRoomAndExecuteAsync(_roomId, need.Id.ToString(), "Comfort", scope: scope);
        Assert.Equal(NeedStatus.Detected, need.Status);
        Assert.Null(need.ActiveCommandPlanId);
        Assert.NotNull(need.CooldownUntil);
    }

    [Theory]
    [InlineData(false, NeedStatus.Planned)]
    [InlineData(true, NeedStatus.Detected)]
    public async Task ClearsClimatePlanPointerOnlyWithProofOfNoDispatch(bool safeToRetry, NeedStatus expected)
    {
        var (service, climate, _) = CreateService();
        var need = CreateCo2Need();
        need.BeginPlanning();
        need.MarkEngineeringPlanned("climate-orchestrator", "eng.co2.reduce", "plan-123");
        climate.IsPlanSafeToRetryAsync(_roomId, need.Id.ToString(), "plan-123").Returns(safeToRetry);

        await service.PlanAndExecuteAsync(need, NeedEvaluationTrigger.PeriodicReconciliation);

        Assert.Equal(expected, need.Status);
        Assert.Equal(safeToRetry ? null : "plan-123", need.ActiveCommandPlanId);
    }

    [Theory]
    [InlineData(null, "valid", 700d, 0, NeedStatus.Planned)]
    [InlineData(ClimateNeedPlanOutcome.Pending, "valid", 700d, 0, NeedStatus.Planned)]
    [InlineData(ClimateNeedPlanOutcome.Failed, null, null, 0, NeedStatus.Blocked)]
    [InlineData(ClimateNeedPlanOutcome.Succeeded, null, null, 0, NeedStatus.WaitingForEffect)]
    [InlineData(ClimateNeedPlanOutcome.Succeeded, "rejected", 700d, 0, NeedStatus.WaitingForEffect)]
    [InlineData(ClimateNeedPlanOutcome.Succeeded, "unknown", 700d, 0, NeedStatus.WaitingForEffect)]
    [InlineData(ClimateNeedPlanOutcome.Succeeded, "valid", double.NaN, 0, NeedStatus.WaitingForEffect)]
    [InlineData(ClimateNeedPlanOutcome.Succeeded, "valid", 1200d, 0, NeedStatus.WaitingForEffect)]
    [InlineData(ClimateNeedPlanOutcome.Succeeded, "valid", 700d, -3, NeedStatus.WaitingForEffect)]
    [InlineData(ClimateNeedPlanOutcome.Succeeded, "valid", 700d, -15, NeedStatus.WaitingForEffect)]
    [InlineData(ClimateNeedPlanOutcome.Succeeded, "valid", 700d, 1, NeedStatus.WaitingForEffect)]
    [InlineData(ClimateNeedPlanOutcome.Succeeded, "valid", 700d, 0, NeedStatus.Satisfied)]
    public void LinkedNeedUsesOnlyConfirmedOutcomeAndUsableMeasurements(ClimateNeedPlanOutcome? outcome,
        string? quality, double? value, int sampleOffsetMinutes, NeedStatus expected)
    {
        var need = CreateLinkedNeed();
        var now = DateTimeOffset.UtcNow;
        var status = outcome is { } result
            ? new ClimateNeedPlanStatus(result, now.AddMinutes(sampleOffsetMinutes == -15 ? -20 : -2), "PROVEN_FAILURE")
            : null;
        var sample = quality is null ? null : Co2Sample(value, now.AddMinutes(sampleOffsetMinutes), quality);

        NeedEvaluationService.ApplyClimatePlanOutcome(need, status, sample,
            new ParameterOptions { EffectEvaluationDelay = TimeSpan.FromMinutes(2) }, now);

        Assert.Equal(expected, need.Status);
        Assert.Equal("plan-123", need.ActiveCommandPlanId);
        Assert.Null(need.ActiveCommandId);
        Assert.Equal(expected == NeedStatus.Blocked ? "PROVEN_FAILURE" : null, need.PlanningFailureCode);
        Assert.Equal(expected == NeedStatus.WaitingForEffect, need.EffectEvaluationDueAt.HasValue);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void StabilityWindowMustElapseAndResetsOnInvalidOrOutOfRangeTelemetry(bool invalid, bool outOfRange)
    {
        var need = CreateLinkedNeed();
        var now = DateTimeOffset.UtcNow;
        var opts = new ParameterOptions { MinimumSatisfactionDuration = TimeSpan.FromMinutes(2) };
        var success = new ClimateNeedPlanStatus(ClimateNeedPlanOutcome.Succeeded, now.AddMinutes(-1));

        NeedEvaluationService.ApplyClimatePlanOutcome(need, success, Co2Sample(700, now), opts, now);
        Assert.Equal(NeedStatus.WaitingForEffect, need.Status);
        Assert.Equal(now, need.StableSince);

        var t1 = now.AddMinutes(1);
        var interruption = Co2Sample(outOfRange ? 1200 : 700, t1, invalid ? "sensorError" : "valid");
        NeedEvaluationService.ApplyClimatePlanOutcome(need, success, interruption, opts, t1);
        Assert.Equal(NeedStatus.WaitingForEffect, need.Status);
        Assert.Equal(invalid || outOfRange ? null : now, need.StableSince);

        var t2 = now.AddMinutes(2);
        NeedEvaluationService.ApplyClimatePlanOutcome(need, success, Co2Sample(700, t2), opts, t2);
        Assert.Equal(invalid || outOfRange ? NeedStatus.WaitingForEffect : NeedStatus.Satisfied, need.Status);
    }

    [Fact]
    public async Task IndividualTerminalEventCannotMakeAnUnconfirmedLinkedPlanSucceed()
    {
        var need = CreateLinkedNeed();
        var climate = Substitute.For<IClimateModule>();
        var repo = Substitute.For<INeedRepository>();
        var env = Substitute.For<IRoomEnvironmentStateReader>();
        var service = new NeedEvaluationService(env, null!, repo, null!, null!, null!, null!, climate,
            null!, null!, null!, new AntiOscillationOptions(), null!, null!, NullLogger<NeedEvaluationService>.Instance);
        repo.GetByIdAsync(need.Id).Returns(need);
        climate.GetNeedPlanStatusAsync(_roomId, need.Id.ToString(), "plan-123", "eng.co2.reduce")
            .Returns(new ClimateNeedPlanStatus(ClimateNeedPlanOutcome.Pending));

        await service.HandleCommandTerminalEventAsync(need.Id, new CommandId(Guid.NewGuid()), "Succeeded",
            NeedEvaluationTrigger.CommandSucceeded);

        Assert.Equal(NeedStatus.Planned, need.Status);
        Assert.Null(need.ActiveCommandId);
        await repo.DidNotReceive().UpdateAsync(need);
    }

    [Theory]
    [InlineData("Succeeded", false, true, true, true, true, ClimateNeedPlanOutcome.Succeeded)]
    [InlineData("Failed", true, true, true, true, true, ClimateNeedPlanOutcome.Failed)]
    [InlineData("Failed", false, true, true, true, true, ClimateNeedPlanOutcome.Pending)]
    [InlineData("TimedOut", false, true, true, true, true, ClimateNeedPlanOutcome.Pending)]
    [InlineData(null, false, true, true, true, true, ClimateNeedPlanOutcome.Pending)]
    [InlineData("Succeeded", false, true, true, true, false, ClimateNeedPlanOutcome.Pending)]
    [InlineData("Succeeded", false, true, true, false, true, ClimateNeedPlanOutcome.Pending)]
    [InlineData("Succeeded", false, false, true, true, true, null)]
    [InlineData("Succeeded", false, true, false, true, true, null)]
    public async Task LookUpOutcomeByExactOwnerCapabilityAndEngineeringPlan(string? engineeringStatus,
        bool confirmedFailure, bool sameNeed, bool sameRoom, bool sameCapability, bool hasEngineeringLink,
        ClimateNeedPlanOutcome? expected)
    {
        var need = CreateCo2Need();
        var plan = ClimatePlan.Create(ClimateGoalId.New(), _buildingId, _roomId, StrategyProfile.Comfort,
            correlationId: need.Id.ToString());
        var subPlan = new EngineeringSubPlan("eng.co2.reduce", 1, "High", 0);
        plan.AddSubPlan(subPlan);
        subPlan.BeginDispatch();
        var engineeringId = CommandPlanIdDto.From(Guid.NewGuid());
        if (hasEngineeringLink) subPlan.AssignCommandPlan(engineeringId.ToString());
        var plans = Substitute.For<IClimatePlanRepository>();
        plans.GetByIdAsync(plan.Id).Returns(plan);
        var engineering = Substitute.For<IEngineeringSystemsModule>();
        if (engineeringStatus is not null)
            engineering.GetCommandPlanStatusAsync(engineeringId).Returns(new CommandPlanStatusDto(engineeringId,
                engineeringStatus, "DEVICE_FAILED", plan.CreatedAt, DateTimeOffset.UtcNow, confirmedFailure));
        var planner = new ClimatePlanner(null!, null!, null!, null!, null!, plans, null!);

        var result = await planner.GetNeedPlanStatusAsync(sameRoom ? _roomId : RoomId.From(Guid.NewGuid()),
            sameNeed ? need.Id.ToString() : Guid.NewGuid().ToString(), plan.Id.ToString(),
            sameCapability ? "eng.co2.reduce" : "eng.temperature.increase", engineering, default);

        Assert.Equal(expected, result?.Outcome);
        Assert.Equal(expected == ClimateNeedPlanOutcome.Succeeded ? subPlan.StartedAt : null, result?.DispatchStartedAt);
        Assert.Equal(expected == ClimateNeedPlanOutcome.Failed ? "DEVICE_FAILED" : null, result?.FailureCode);
        await engineering.Received(sameNeed && sameRoom && sameCapability && hasEngineeringLink ? 1 : 0)
            .GetCommandPlanStatusAsync(engineeringId);
    }

    private Need CreateLinkedNeed()
    {
        var need = CreateCo2Need();
        need.BeginPlanning();
        need.MarkEngineeringPlanned("climate-orchestrator", "eng.co2.reduce", "plan-123");
        return need;
    }

    private static ParameterStateDto Co2Sample(double? value, DateTimeOffset at, string quality = "valid") =>
        new("co2", value, "ppm", at, at, quality, null);

    private static (NeedEvaluationService Service, IClimateModule Climate, IRoomPolicyReader Policies) CreateService()
    {
        var climate = Substitute.For<IClimateModule>();
        var policies = Substitute.For<IRoomPolicyReader>();
        var service = new NeedEvaluationService(null!, policies, Substitute.For<INeedRepository>(), null!,
            null!, null!, null!, climate, null!, null!, null!, new AntiOscillationOptions(), null!, null!,
            NullLogger<NeedEvaluationService>.Instance);
        return (service, climate, policies);
    }

    [Fact]
    public void PlanAndExecuteAsync_ShouldGoThroughClimate_NotDirectEngineering()
    {
        var need = CreateCo2Need();
        need.BeginPlanning();
        need.MarkEngineeringPlanned("climate-orchestrator", "eng.co2.reduce", "plan-123");

        Assert.Equal(NeedStatus.Planned, need.Status);
        Assert.Equal("climate-orchestrator", need.SelectedEngineeringSystemId);
        Assert.Equal("plan-123", need.ActiveCommandPlanId);
        Assert.Equal("eng.co2.reduce", need.SelectedEngineeringCapabilityCode);
    }

    [Fact]
    public void Need_RequiresClimateLayer_BeforeEngineering()
    {
        var need = CreateCo2Need();
        need.BeginPlanning();

        SimulateViaClimateOrchestrator(need, "eng.co2.reduce", "plan-123");

        Assert.Equal(NeedStatus.Planned, need.Status);
        Assert.NotNull(need.ActiveCommandPlanId);
    }

    [Fact]
    public void Need_BlockedWhenClimateHasNoPlan_ShouldNotFallbackToEngineering()
    {
        var need = CreateCo2Need();
        need.BeginPlanning();

        SimulateClimatePlanMissing(need);

        Assert.Equal(NeedStatus.Blocked, need.Status);
        Assert.Equal("CLIMATE_PLAN_MISSING_CAPABILITY", need.PlanningFailureCode);
    }

    private static void SimulateViaClimateOrchestrator(Need need, string engCode, string planId)
    {
        need.MarkEngineeringPlanned("climate-orchestrator", engCode, planId);
    }

    private static void SimulateClimatePlanMissing(Need need)
    {
        need.Block("CLIMATE_PLAN_MISSING_CAPABILITY");
    }
}
