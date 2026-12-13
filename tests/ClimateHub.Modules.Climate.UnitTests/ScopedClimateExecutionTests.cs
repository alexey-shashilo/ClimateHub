using ClimateHub.Modules.Climate.Application;
using ClimateHub.Modules.Climate.Application.ClimatePlanning;
using ClimateHub.Modules.Climate.Application.ConflictResolution;
using ClimateHub.Modules.Climate.Application.DependencyGraph;
using ClimateHub.Modules.Climate.Application.EffectModel;
using ClimateHub.Modules.Climate.Application.Execution;
using ClimateHub.Modules.Climate.Application.GoalPlanning;
using ClimateHub.Modules.Climate.Application.Prioritization;
using ClimateHub.Modules.Climate.Application.Workers;
using ClimateHub.Modules.Climate.Contracts;
using ClimateHub.Modules.Climate.Domain;
using ClimateHub.Modules.Climate.Domain.ClimateGoals;
using ClimateHub.Modules.Climate.Domain.ClimatePlans;
using ClimateHub.Modules.Climate.Domain.Repositories;
using ClimateHub.Modules.EngineeringSystems.Contracts;
using ClimateHub.Modules.Environment.Contracts;
using ClimateHub.Modules.Needs.Contracts;
using ClimateHub.SharedKernel.Primitives;
using NSubstitute;

namespace ClimateHub.Modules.Climate.UnitTests;

public class ScopedClimateExecutionTests
{
    private readonly RoomId _room = RoomId.From(Guid.NewGuid());
    private readonly BuildingId _building = BuildingId.From(Guid.NewGuid());
    private readonly IRoomPolicyReader _policies = Substitute.For<IRoomPolicyReader>();
    private readonly IClimateGoalRepository _goals = Substitute.For<IClimateGoalRepository>();
    private readonly IClimatePlanRepository _plans = Substitute.For<IClimatePlanRepository>();
    private readonly IEngineeringSystemsModule _engineering = Substitute.For<IEngineeringSystemsModule>();
    private readonly ClimateModuleService _climate;
    private readonly GoalPlanner _goalPlanner;

    public ScopedClimateExecutionTests()
    {
        var env = Substitute.For<IRoomEnvironmentStateReader>();
        env.GetParametersAsync(_room).Returns(new[]
        {
            Reading("temperature", 16), Reading("humidity", 78), Reading("co2", 1600)
        });
        var buildings = Substitute.For<IRoomBuildingResolver>();
        buildings.ResolveBuildingIdAsync(_room).Returns(_building);
        _goalPlanner = new(env, _policies, buildings, _goals);
        var priority = new PriorityEngine();
        var conflicts = new ConflictResolver(new CrossSystemEffectModel(), priority);
        var planner = new ClimatePlanner(_goalPlanner, conflicts, priority,
            new ClimateExecutionCoordinator(_engineering, _policies), new ClimateDependencyGraphValidator(), _plans, _goals);
        _climate = new(planner, _goalPlanner, priority, conflicts, _engineering);
    }

    [Theory]
    [InlineData("Manual", "MonitorOnly")]
    [InlineData("Disabled", "Manual")]
    [InlineData("MonitorOnly", "Disabled")]
    [InlineData("Automatic", "Automatic")]
    public async Task AutomaticNeedDispatchesOnlyItsOwnCapability(string temperatureMode, string humidityMode)
    {
        _policies.GetByRoomAsync(_room).Returns(Policy(temperatureMode, humidityMode));
        _engineering.PlanAsync(Arg.Any<EngineeringCapabilityRequestDto>()).Returns(new CapabilityPlanResultDto(
            CommandPlanIdDto.From(Guid.NewGuid()), true, null, null));

        var result = await _climate.PlanRoomAndExecuteAsync(_room, "co2-need", scope: new("eng.co2.reduce"));

        Assert.Equal("eng.co2.reduce", Assert.Single(result.Plan!.SubPlans).CapabilityCode);
        Received.InOrder(() =>
        {
            _goals.AddAsync(Arg.Any<ClimateGoal>());
            _plans.AddAsync(Arg.Any<ClimatePlan>());
            _engineering.PlanAsync(Arg.Any<EngineeringCapabilityRequestDto>());
        });
        var dispatch = Assert.Single(_engineering.ReceivedCalls());
        var request = Assert.IsType<EngineeringCapabilityRequestDto>(dispatch.GetArguments()[0]);
        Assert.Equal("eng.co2.reduce", request.CapabilityCode);
        Assert.Equal("co2-need", request.NeedId);
    }

    [Theory]
    [InlineData("Manual", false, false)]
    [InlineData("Manual", true, true)]
    [InlineData("MonitorOnly", true, false)]
    [InlineData("MonitorOnly", false, false)]
    [InlineData("Disabled", true, false)]
    [InlineData("Disabled", false, false)]
    [InlineData("Unknown", false, false)]
    [InlineData(null, false, false)]
    public async Task DispatchChecksLatestPolicy(string? latestMode, bool isManualRequest, bool allowed)
    {
        _policies.GetByRoomAsync(_room).Returns(Policy("Automatic", "Automatic"),
            latestMode is null ? null : Policy("Automatic", "Automatic", latestMode));
        _engineering.PlanAsync(Arg.Any<EngineeringCapabilityRequestDto>()).Returns(new CapabilityPlanResultDto(
            CommandPlanIdDto.From(Guid.NewGuid()), true, null, null));

        var result = await _climate.PlanRoomAndExecuteAsync(_room, "co2-need", scope: new("eng.co2.reduce", isManualRequest));

        Assert.Equal(allowed ? 1 : 0, _engineering.ReceivedCalls().Count());
        Assert.Equal(allowed ? "Executing" : "Failed", result.Plan!.Status);
    }

    [Fact]
    public async Task UnscopedRequestNeverDispatches()
    {
        _policies.GetByRoomAsync(_room).Returns(Policy("Automatic", "Automatic"));
        var result = await _climate.PlanRoomAndExecuteAsync(_room, "co2-need");
        Assert.Equal("Blocked", result.Plan!.Status);
        Assert.Empty(_engineering.ReceivedCalls());
    }

    [Fact]
    public async Task RoomGoalReusesIdentity()
    {
        var original = await _goalPlanner.CreateOrUpdateGoalAsync(_room);
        _goals.GetByRoomAsync(_room).Returns(original);
        var refreshed = await _goalPlanner.CreateOrUpdateGoalAsync(_room, StrategyProfile.Night);

        Assert.Equal(original.Id, refreshed.Id);
        Assert.Equal(18, refreshed.TargetTemperature);
        await _goals.Received(1).AddAsync(Arg.Any<ClimateGoal>());
        await _goals.Received(1).UpdateAsync(original);
    }

    [Fact]
    public async Task ExistingPlanIsNotReturnedToDifferentNeedOrRedispatched()
    {
        var active = ExecutingPlan();
        _plans.GetActiveByRoomAsync(_room).Returns(active);

        Assert.Null((await _climate.PlanRoomAndExecuteAsync(_room, "other", scope: new("eng.co2.reduce"))).Plan);
        Assert.Equal(active.Id.ToString(), (await _climate.PlanRoomAndExecuteAsync(_room, "co2-need",
            scope: new("eng.co2.reduce"))).Plan!.PlanId);
        Assert.Empty(_engineering.ReceivedCalls());
    }

    [Fact]
    public async Task LegacyNoOpRetiresAndOnlyOwningNeedMayRetry()
    {
        var active = ExecutingPlan();
        _plans.GetByIdAsync(active.Id).Returns(active);

        Assert.True(await ClimateReconciliationWorker.ReconcileDispatchAsync(active, _engineering, TimeSpan.Zero));
        Assert.Equal(ClimatePlanStatus.Failed, active.Status);
        Assert.Equal(ClimateErrors.NoDispatch, active.FailureCode);
        Assert.True(await _climate.IsPlanSafeToRetryAsync(_room, "co2-need", active.Id.ToString()));
        Assert.False(await _climate.IsPlanSafeToRetryAsync(_room, "other", active.Id.ToString()));
        Assert.False(await _climate.IsPlanSafeToRetryAsync(_room, "co2-need", Guid.NewGuid().ToString()));
        Assert.Empty(_engineering.ReceivedCalls());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnconfirmedDispatchIsHeldWithoutReplay(bool dispatchMarked)
    {
        var active = ExecutingPlan();
        var subPlan = new EngineeringSubPlan("eng.co2.reduce", 1);
        active.AddSubPlan(subPlan);
        if (dispatchMarked) subPlan.BeginDispatch();
        _plans.GetByIdAsync(active.Id).Returns(active);

        Assert.True(await ClimateReconciliationWorker.ReconcileDispatchAsync(active, _engineering, TimeSpan.Zero));
        Assert.False(await ClimateReconciliationWorker.ReconcileDispatchAsync(active, _engineering, TimeSpan.Zero));
        Assert.Equal(ClimatePlanStatus.Executing, active.Status);
        Assert.Equal(ClimateErrors.DispatchUncertain, active.FailureCode);
        Assert.False(await _climate.IsPlanSafeToRetryAsync(_room, "co2-need", active.Id.ToString()));
        Assert.Empty(_engineering.ReceivedCalls());
    }

    [Fact]
    public async Task LinkedPlanCanRecoverWhenEngineeringConfirmsSuccess()
    {
        var active = ExecutingPlan();
        var subPlan = new EngineeringSubPlan("eng.co2.reduce", 1);
        active.AddSubPlan(subPlan);
        var commandPlan = CommandPlanIdDto.From(Guid.NewGuid());
        subPlan.AssignCommandPlan(commandPlan.ToString());
        _engineering.GetCommandPlanStatusAsync(commandPlan).Returns(
            new CommandPlanStatusDto(commandPlan, "Executing", null, DateTimeOffset.UtcNow, null),
            new CommandPlanStatusDto(commandPlan, "Succeeded", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));

        Assert.True(await ClimateReconciliationWorker.ReconcileDispatchAsync(active, _engineering, TimeSpan.Zero));
        Assert.Equal(ClimateErrors.DispatchUncertain, active.FailureCode);
        Assert.True(await ClimateReconciliationWorker.ReconcileDispatchAsync(active, _engineering, TimeSpan.Zero));
        Assert.True(active.HasConfirmedDispatch);
        Assert.Null(active.FailureCode);
        await _engineering.DidNotReceive().PlanAsync(Arg.Any<EngineeringCapabilityRequestDto>());
    }

    [Theory]
    [InlineData(true, ClimatePlanStatus.Failed)]
    [InlineData(false, ClimatePlanStatus.Executing)]
    public async Task OnlyConfirmedEngineeringFailureEndsClimatePlan(bool confirmed, ClimatePlanStatus expected)
    {
        var active = ExecutingPlan();
        var subPlan = new EngineeringSubPlan("eng.co2.reduce", 1);
        active.AddSubPlan(subPlan);
        var commandPlan = CommandPlanIdDto.From(Guid.NewGuid());
        subPlan.AssignCommandPlan(commandPlan.ToString());
        _engineering.GetCommandPlanStatusAsync(commandPlan).Returns(
            new CommandPlanStatusDto(commandPlan, "Failed", "test-failure", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, confirmed));

        Assert.True(await ClimateReconciliationWorker.ReconcileDispatchAsync(active, _engineering, TimeSpan.Zero));
        Assert.Equal(expected, active.Status);
        Assert.Equal(confirmed ? "test-failure" : ClimateErrors.DispatchUncertain, active.FailureCode);
    }

    private ClimatePlan ExecutingPlan()
    {
        var plan = ClimatePlan.Create(ClimateGoalId.New(), _building, _room, StrategyProfile.Comfort, correlationId: "co2-need");
        plan.SetPlanning(); plan.SetPlanned(); plan.SetReservingResources(); plan.SetReady(); plan.Start();
        return plan;
    }

    private RoomPolicyDto Policy(string temperatureMode, string humidityMode, string co2Mode = "Automatic") =>
        new(_room, 20, 26, 23, temperatureMode, 30, 60, 45, humidityMode, 0, 1000, 600, co2Mode,
            null, null, null, "MonitorOnly");

    private static ParameterStateDto Reading(string name, double value) => new(name, value, null,
        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "Valid", null);
}
