using System.Text.Json;
using ClimateHub.Api;
using ClimateHub.Infrastructure.InternalEvents;
using ClimateHub.Modules.Commands.Contracts;
using ClimateHub.Modules.EngineeringSystems.Application;
using ClimateHub.Modules.EngineeringSystems.Contracts;
using ClimateHub.Modules.EngineeringSystems.Domain;
using ClimateHub.Modules.EngineeringSystems.Domain.Repositories;
using ClimateHub.Modules.EngineeringSystems.Infrastructure;
using ClimateHub.Modules.Needs.Infrastructure;
using ClimateHub.SharedKernel.Primitives;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

namespace ClimateHub.IntegrationTests;

[Trait("Category", "Integration")]
public class EngineeringCommandTerminalTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder().WithImage("postgres:17-alpine").Build();

    public Task InitializeAsync() => _postgres.StartAsync();
    public async Task DisposeAsync() => await _postgres.DisposeAsync();

    [Fact]
    public async Task TerminalDispatch_CorrelatesExactCommandAndReleasesOnlyItsReservationOnce()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<EngineeringSystemsDbContext>(o => o.UseNpgsql(_postgres.GetConnectionString()));
        services.AddScoped<ICommandPlanRepository, CommandPlanRepository>();
        services.AddScoped<IEngineeringSystemRepository, EngineeringSystemRepository>();
        services.AddScoped<ResourceManager>();
        services.AddScoped(sp => new CommandPlanExecutor(
            sp.GetRequiredService<ICommandsModule>(), sp.GetRequiredService<ResourceManager>(),
            sp.GetRequiredService<ICommandPlanRepository>(), null!, null!, sp.GetRequiredService<IServiceScopeFactory>()));
        services.AddScoped<IEngineeringSystemsModule>(sp => new EngineeringSystemsModuleService(
            sp.GetRequiredService<IEngineeringSystemRepository>(), sp.GetRequiredService<ICommandPlanRepository>(),
            null!, sp.GetRequiredService<ResourceManager>(), null!, null!, null!, null!, null!, null!,
            sp.GetRequiredService<CommandPlanExecutor>()));
        services.AddSingleton<ICommandsModule, CorrelationCheckingCommands>();
        services.AddScoped<CommandTerminalEventHandlers>();
        services.AddSingleton<InternalEventDispatcher>();
        services.AddSingleton<InternalEventSubscriptionRegistrar>();
        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<InternalEventSubscriptionRegistrar>().StartAsync(default);

        var building = BuildingId.From(Guid.NewGuid());
        var room = RoomId.From(Guid.NewGuid());
        var deviceId = Guid.NewGuid();
        var system = EngineeringSystem.Create(building, "Ventilation", SystemType.Ventilation);
        var resource = new EngineeringResource("airflow_capacity", 100);
        resource.Reserve(7);
        resource.Allocate(7);
        system.AddResource(resource);

        var primary = NewPlan(20, 2);
        var other = NewPlan(10, 1);
        async Task<ExecutionResult> RunPlanAsync(IServiceProvider scope, CommandPlan plan)
        {
            await scope.GetRequiredService<ICommandPlanRepository>().AddAsync(plan);
            return await scope.GetRequiredService<CommandPlanExecutor>().ExecuteAsync(plan, room, system);
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<EngineeringSystemsDbContext>().Database.MigrateAsync();
            await scope.ServiceProvider.GetRequiredService<IEngineeringSystemRepository>().AddAsync(system);
            Assert.True((await RunPlanAsync(scope.ServiceProvider, other)).Success);
            Assert.True((await RunPlanAsync(scope.ServiceProvider, primary)).Success);
        }

        var firstCommand = primary.Steps.First().CommandId!.Value;
        var secondCommand = primary.Steps.Last().CommandId!.Value;
        var dispatcher = provider.GetRequiredService<InternalEventDispatcher>();
        InternalEventEnvelope Terminal(Guid commandId, string status, bool legacy = false)
        {
            var payload = JsonSerializer.Serialize(new { commandId, deviceId, status }, new JsonSerializerOptions
            {
                PropertyNamingPolicy = legacy ? JsonNamingPolicy.CamelCase : JsonNamingPolicy.SnakeCaseLower
            });
            return new InternalEventEnvelope(Guid.NewGuid(), "command.terminal", "Command", commandId.ToString(),
                building.Value, room.Value, DateTimeOffset.UtcNow, payload, null, null, null);
        }

        var first = Terminal(firstCommand, "Succeeded");
        await dispatcher.DispatchAsync(Terminal(Guid.NewGuid(), "Succeeded"));
        await dispatcher.DispatchAsync(first);
        await dispatcher.DispatchAsync(first);

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<EngineeringSystemsDbContext>();
            var plan = await scope.ServiceProvider.GetRequiredService<ICommandPlanRepository>().GetByIdAsync(primary.Id);
            Assert.Equal(CommandPlanStatus.Executing, plan!.Status);
            Assert.Equal(CommandPlanStepStatus.Succeeded, plan.Steps.Single(s => s.CommandId == firstCommand).Status);
            Assert.Equal(CommandPlanStepStatus.Executing, plan.Steps.Single(s => s.CommandId == secondCommand).Status);
            Assert.Equal(30, (await db.Resources.SingleAsync()).Reserved);
        }

        var timeout = Terminal(secondCommand, "TimedOut", legacy: true);
        await using var racingScope = provider.CreateAsyncScope();
        var stalePlan = await racingScope.ServiceProvider.GetRequiredService<ICommandPlanRepository>().GetByIdAsync(primary.Id);
        await dispatcher.DispatchAsync(timeout);
        // A consumer which read the plan before the winner committed must roll back both the
        // stale plan transition and its attempt to release the other plan's reservation.
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => racingScope.ServiceProvider
            .GetRequiredService<CommandPlanExecutor>().HandleCommandTerminalEventAsync(stalePlan!, secondCommand, "TimedOut"));
        await dispatcher.DispatchAsync(timeout);
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<EngineeringSystemsDbContext>();
            var plans = scope.ServiceProvider.GetRequiredService<ICommandPlanRepository>();
            var failed = await plans.GetByCommandIdAsync(secondCommand);
            Assert.Equal(CommandPlanStatus.Failed, failed!.Status);
            Assert.Equal(CommandPlanStepStatus.Failed, failed.Steps.Single(s => s.CommandId == secondCommand).Status);
            Assert.NotNull(failed.ResourcesReleasedAt);
            Assert.Equal(CommandPlanStepStatus.Executing, (await plans.GetByIdAsync(other.Id))!.Steps.Single().Status);
            var counters = await db.Resources.SingleAsync();
            Assert.Equal(10, counters.Reserved);
            Assert.Equal(7, counters.Used);
            Assert.Equal(83, counters.Available);
        }

        CommandPlan NewPlan(double amount, int stepCount) => CommandPlan.Create(system.Id, "ventilation",
            EngineeringCapabilityCodes.IncreaseAirFlow, amount, null, null,
            Enumerable.Range(0, stepCount).Select(sequence => new CommandPlanStep("fan", "set", amount,
                deviceId: deviceId, sequence: sequence)).ToList());
    }

    [Theory]
    [InlineData("first-missing", false, 1, 0, false)]
    [InlineData("second-missing", true, 2, 1, false)]
    [InlineData("second-queued", false, 2, 2, true)]
    [InlineData("peer-published", false, 2, 1, false)]
    [InlineData("cancel-raced", true, 2, 2, false)]
    [InlineData("cancel-accepted", false, 2, 2, false)]
    public async Task RequiredParallelQueueError_AbortsAndReleasesOnlyAfterConfirmedQueuedCancellation(
        string scenario, bool hasFollowingStep, int expectedAttempts, int expectedCancels, bool released)
    {
        var (provider, system, plan, commands) = await SetUpHvacAsync(scenario, hasFollowingStep);
        await using var ownedProvider = provider;
        var result = await ExecuteHvacAsync(provider, system, plan);

        Assert.False(result.Success);
        Assert.Equal(expectedAttempts, commands.Attempts.Count);
        Assert.Equal(expectedCancels, commands.CancelAttempts.Count);
        Assert.All(commands.CancelAttempts, id => Assert.Contains(id, commands.Attempts));

        await using var scope = provider.CreateAsyncScope();
        var plans = scope.ServiceProvider.GetRequiredService<ICommandPlanRepository>();
        var persisted = (await plans.GetByIdAsync(plan.Id))!;
        Assert.Equal(CommandPlanStatus.Failed, persisted.Status);
        Assert.Equal(released ? "STEP_FAILED_AT_SEQUENCE_1" : EngineeringErrors.HvacParallelDispatchRequiresReconciliation,
            persisted.FailureCode);
        Assert.Equal(persisted.FailureCode, result.FailureCode);
        Assert.False(persisted.HasConfirmedDeviceFailure());
        var steps = persisted.Steps.OrderBy(x => x.Sequence).ToArray();
        Assert.Equal(CommandPlanStepStatus.Failed, steps[expectedAttempts - 1].Status);
        Assert.All(steps.Skip(expectedAttempts), step =>
        {
            Assert.Equal(CommandPlanStepStatus.Skipped, step.Status);
            Assert.Null(step.CommandId);
        });
        if (scenario is "second-missing" or "second-queued")
            Assert.Equal(CommandPlanStepStatus.Cancelled, steps[0].Status);

        // A late successful setpoint does not establish that the as-yet-unbalanced fan stopped.
        if (scenario is "peer-published" or "cancel-raced")
        {
            var executor = scope.ServiceProvider.GetRequiredService<CommandPlanExecutor>();
            await executor.HandleCommandTerminalEventAsync(persisted, commands.Attempts[0], "Succeeded");
            await executor.HandleCommandTerminalEventAsync(persisted, commands.Attempts[0], "Succeeded");
            Assert.Equal(CommandPlanStepStatus.Succeeded, steps[0].Status);
        }

        Assert.Equal(released, persisted.ResourcesReleasedAt.HasValue);
        var counters = await scope.ServiceProvider.GetRequiredService<EngineeringSystemsDbContext>()
            .Resources.AsNoTracking().ToDictionaryAsync(r => r.Code, r => r.Reserved);
        Assert.Equal(released ? 3 : 23, counters["supply_airflow_capacity"]);
        Assert.Equal(released ? 5 : 20, counters["exhaust_airflow_capacity"]);
    }

    [Fact]
    public async Task InterruptedParallelDispatch_LeavesAllocatedPlanReservedWithoutReplaying()
    {
        var (provider, system, plan, commands) = await SetUpHvacAsync("interrupted", false);
        await using var ownedProvider = provider;
        await Assert.ThrowsAsync<OperationCanceledException>(() => ExecuteHvacAsync(provider, system, plan));

        await using var scope = provider.CreateAsyncScope();
        var plans = scope.ServiceProvider.GetRequiredService<ICommandPlanRepository>();
        var firstCommand = Assert.Single(commands.Attempts);
        var persisted = (await plans.GetByCommandIdAsync(firstCommand))!;
        Assert.Equal(CommandPlanStatus.Allocated, persisted.Status);
        Assert.Null(persisted.ResourcesReleasedAt);
        var resources = await scope.ServiceProvider.GetRequiredService<EngineeringSystemsDbContext>()
            .Resources.ToDictionaryAsync(r => r.Code, r => r.Reserved);
        Assert.Equal(23, resources["supply_airflow_capacity"]);
        Assert.Equal(20, resources["exhaust_airflow_capacity"]);
        var executor = scope.ServiceProvider.GetRequiredService<CommandPlanExecutor>();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            executor.HandleCommandTerminalEventAsync(persisted, firstCommand, "Succeeded"));
        Assert.Single(commands.Attempts);
        Assert.Empty(commands.CancelAttempts);
    }

    private async Task<(ServiceProvider Provider, EngineeringSystem System, CommandPlan Plan, ParallelQueueCommands Commands)>
        SetUpHvacAsync(string scenario, bool hasFollowingStep)
    {
        var commands = new ParallelQueueCommands(scenario);
        var services = new ServiceCollection();
        services.AddDbContext<EngineeringSystemsDbContext>(o => o.UseNpgsql(_postgres.GetConnectionString()));
        services.AddScoped<ICommandPlanRepository, CommandPlanRepository>();
        services.AddScoped<IEngineeringSystemRepository, EngineeringSystemRepository>();
        services.AddScoped<ResourceManager>();
        services.AddSingleton<ICommandsModule>(commands);
        services.AddScoped(sp => new CommandPlanExecutor(commands, sp.GetRequiredService<ResourceManager>(),
            sp.GetRequiredService<ICommandPlanRepository>(), null!, new HvacSafeStopPlanner(),
            sp.GetRequiredService<IServiceScopeFactory>()));
        var provider = services.BuildServiceProvider();
        var system = EngineeringSystem.Create(BuildingId.From(Guid.NewGuid()), "HVAC", SystemType.Ventilation);
        var supply = new EngineeringResource("supply_airflow_capacity", 100);
        var exhaust = new EngineeringResource("exhaust_airflow_capacity", 100);
        supply.Reserve(3);
        exhaust.Reserve(5);
        system.AddResource(supply);
        system.AddResource(exhaust);
        var steps = new List<CommandPlanStep>
        {
            new("control.fan-speed", "set", 15, deviceId: Guid.NewGuid(), sequence: 0, executionMode: ExecutionMode.Parallel),
            new("control.fan-speed", "set", 20, deviceId: Guid.NewGuid(), sequence: 1, executionMode: ExecutionMode.Parallel)
        };
        if (hasFollowingStep)
            steps.Add(new CommandPlanStep("control.damper-position", "set", 25, deviceId: Guid.NewGuid(), sequence: 2));
        var plan = CommandPlan.Create(system.Id, "ventilation", EngineeringCapabilityCodes.IncreaseAirFlow,
            20, null, null, steps);
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<EngineeringSystemsDbContext>().Database.MigrateAsync();
        await scope.ServiceProvider.GetRequiredService<IEngineeringSystemRepository>().AddAsync(system);
        await scope.ServiceProvider.GetRequiredService<ICommandPlanRepository>().AddAsync(plan);
        return (provider, system, plan, commands);
    }

    private static async Task<ExecutionResult> ExecuteHvacAsync(ServiceProvider provider, EngineeringSystem system, CommandPlan plan)
    {
        await using var scope = provider.CreateAsyncScope();
        var services = scope.ServiceProvider;
        system = (await services.GetRequiredService<IEngineeringSystemRepository>().GetByIdAsync(system.Id))!;
        plan = (await services.GetRequiredService<ICommandPlanRepository>().GetByIdAsync(plan.Id))!;
        var definition = new VentilationCommandPlanDefinition(20, 15, 20, 15, null!, null!, null!, null!, null!, [], 0);
        return await services.GetRequiredService<CommandPlanExecutor>()
            .ExecuteHvacPlanAsync(plan, RoomId.From(Guid.NewGuid()), system, definition);
    }

    private sealed class ParallelQueueCommands(string scenario) : ICommandsModule
    {
        private readonly Dictionary<Guid, string> _statuses = new();
        public List<Guid> Attempts { get; } = [];
        public List<Guid> CancelAttempts { get; } = [];

        public Task<CreateCommandResultDto> CreateAsync(CreateCommandRequestDto request, CancellationToken ct)
        {
            var id = Assert.IsType<Guid>(request.RequestedCommandId);
            Attempts.Add(id);
            if (scenario == "interrupted") throw new OperationCanceledException();
            var fails = Attempts.Count == (scenario == "first-missing" ? 1 : 2);
            if (!fails || scenario is "second-queued" or "peer-published" or "cancel-raced" or "cancel-accepted")
                _statuses[id] = Attempts.Count == 1 && scenario == "peer-published" ? "Published" : "Queued";
            if (fails) throw new InvalidOperationException("Injected queue failure");
            return Task.FromResult(new CreateCommandResultDto(new CommandIdDto(id), "Queued"));
        }

        public Task<CommandStatusDto?> GetStatusAsync(CommandIdDto id, CancellationToken ct) => Task.FromResult(
            _statuses.TryGetValue(id.Value, out var status) ? new CommandStatusDto(id, status, null, DateTimeOffset.UtcNow, null) : null);

        public Task<CancelCommandResultDto> CancelAsync(CommandIdDto id, CancellationToken ct)
        {
            CancelAttempts.Add(id.Value);
            Assert.Equal("Queued", _statuses[id.Value]);
            if (scenario == "cancel-raced" && id.Value == Attempts[0])
            {
                _statuses[id.Value] = "Published";
                return Task.FromResult(new CancelCommandResultDto(false, "ConcurrencyConflict"));
            }
            _statuses[id.Value] = scenario == "cancel-accepted" && id.Value == Attempts[0]
                ? "CancellationRequested" : "Cancelled";
            return Task.FromResult(new CancelCommandResultDto(true, null));
        }
    }

    private sealed class CorrelationCheckingCommands(IServiceScopeFactory scopes) : ICommandsModule
    {
        public async Task<CreateCommandResultDto> CreateAsync(CreateCommandRequestDto request, CancellationToken ct)
        {
            var commandId = Assert.IsType<Guid>(request.RequestedCommandId);
            await using var scope = scopes.CreateAsyncScope();
            var plan = await scope.ServiceProvider.GetRequiredService<ICommandPlanRepository>().GetByCommandIdAsync(commandId, ct);
            Assert.NotNull(plan);
            Assert.Equal(request.DeviceId, plan.Steps.Single(s => s.CommandId == commandId).DeviceId.ToString());
            return new CreateCommandResultDto(new CommandIdDto(commandId), "Queued");
        }

        public Task<CommandStatusDto?> GetStatusAsync(CommandIdDto commandId, CancellationToken ct) => throw new NotSupportedException();
        public Task<CancelCommandResultDto> CancelAsync(CommandIdDto commandId, CancellationToken ct) => throw new NotSupportedException();
    }
}
