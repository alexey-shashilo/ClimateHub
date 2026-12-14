using System.Text.Json;
using ClimateHub.Api;
using ClimateHub.Infrastructure.InternalEvents;
using ClimateHub.Modules.Commands.Contracts;
using ClimateHub.Modules.Devices.Contracts;
using ClimateHub.Modules.Devices.Infrastructure;
using ClimateHub.Modules.EngineeringSystems.Application;
using ClimateHub.Modules.EngineeringSystems.Contracts;
using ClimateHub.Modules.EngineeringSystems.Domain;
using ClimateHub.Modules.EngineeringSystems.Domain.Repositories;
using ClimateHub.Modules.EngineeringSystems.Infrastructure;
using ClimateHub.Modules.Needs.Infrastructure;
using ClimateHub.SharedKernel.Primitives;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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
            sp.GetRequiredService<ICommandPlanRepository>(), null!, sp.GetRequiredService<IServiceScopeFactory>()));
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
    [InlineData("cancellable-peer", false, 2, 1, false)]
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
        if (scenario == "cancellable-peer") Assert.Equal(commands.Attempts[1], Assert.Single(commands.CancelAttempts));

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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SequentialQueueError_DoesNotSendUnconfirmedSafeStopOrRelease(bool secondRequired)
    {
        var (provider, system, plan, commands) = await SetUpHvacAsync("peer-published", true,
            executionMode: ExecutionMode.Sequential, secondRequired: secondRequired);
        await using var ownedProvider = provider;
        var result = await ExecuteHvacAsync(provider, system, plan);

        Assert.False(result.Success);
        Assert.Equal(EngineeringErrors.AllocatedDispatchRequiresReconciliation, result.FailureCode);
        Assert.Equal(2, commands.Attempts.Count);
        Assert.Empty(commands.CancelAttempts);

        await using var scope = provider.CreateAsyncScope();
        var plans = scope.ServiceProvider.GetRequiredService<ICommandPlanRepository>();
        var stored = Assert.IsType<CommandPlan>(await plans.GetByIdAsync(plan.Id));
        Assert.Equal(CommandPlanStatus.Failed, stored.Status);
        Assert.Equal(CommandPlanStepStatus.Skipped, stored.Steps.Single(s => s.Sequence == 2).Status);
        var executor = scope.ServiceProvider.GetRequiredService<CommandPlanExecutor>();
        await executor.HandleCommandTerminalEventAsync(stored, commands.Attempts[0], "Succeeded");
        Assert.Null(stored.ResourcesReleasedAt);
        var counters = await scope.ServiceProvider.GetRequiredService<EngineeringSystemsDbContext>()
            .Resources.ToDictionaryAsync(r => r.Code, r => r.Reserved);
        Assert.Equal(23, counters["supply_airflow_capacity"]);
        Assert.Equal(20, counters["exhaust_airflow_capacity"]);
    }

    [Fact]
    public async Task StandardQueueError_RetainsReservationAfterACommandCouldHavePublished()
    {
        var (provider, system, plan, commands) = await SetUpHvacAsync("peer-published", true, addStandardCapacity: true);
        await using var ownedProvider = provider;
        await using (var scope = provider.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            var storedSystem = (await services.GetRequiredService<IEngineeringSystemRepository>().GetByIdAsync(system.Id))!;
            var storedPlan = (await services.GetRequiredService<ICommandPlanRepository>().GetByIdAsync(plan.Id))!;
            var result = await services.GetRequiredService<CommandPlanExecutor>()
                .ExecuteAsync(storedPlan, RoomId.From(Guid.NewGuid()), storedSystem);
            Assert.False(result.Success);
            Assert.Equal(EngineeringErrors.AllocatedDispatchRequiresReconciliation, result.FailureCode);
        }

        await using var verify = provider.CreateAsyncScope();
        var db = verify.ServiceProvider.GetRequiredService<EngineeringSystemsDbContext>();
        var stored = (await verify.ServiceProvider.GetRequiredService<ICommandPlanRepository>().GetByIdAsync(plan.Id))!;
        Assert.Equal(2, commands.Attempts.Count);
        Assert.Empty(commands.CancelAttempts);
        Assert.Equal(CommandPlanStepStatus.Skipped, stored.Steps.Single(s => s.Sequence == 2).Status);
        Assert.Null(stored.ResourcesReleasedAt);
        Assert.Equal(20, (await db.Resources.SingleAsync(r => r.Code == "airflow_capacity")).Reserved);
    }

    [Theory]
    [InlineData("interrupted")]
    [InlineData("interrupted-queued")]
    public async Task InterruptedParallelDispatch_RetainsReservationAndAcceptsLateOutcomeWithoutReplaying(string scenario)
    {
        var (provider, system, plan, commands) = await SetUpHvacAsync(scenario, false);
        await using var ownedProvider = provider;
        await Assert.ThrowsAsync<OperationCanceledException>(() => ExecuteHvacAsync(provider, system, plan));

        var firstCommand = Assert.Single(commands.Attempts);
        // Use an independent provider with no Commands registration: recovery must not read,
        // cancel or replay even when an attempted command might still be queued.
        await using var restarted = RecoveryServices().BuildServiceProvider();
        var worker = restarted.GetRequiredService<AllocatedDispatchRecoveryWorker>();
        await worker.ReconcileOnceAsync();
        await worker.ReconcileOnceAsync();

        await using var scope = provider.CreateAsyncScope();
        var plans = scope.ServiceProvider.GetRequiredService<ICommandPlanRepository>();
        var persisted = Assert.IsType<CommandPlan>(await plans.GetByCommandIdAsync(firstCommand));
        Assert.Equal(CommandPlanStatus.Failed, persisted.Status);
        Assert.Equal(EngineeringErrors.AllocatedDispatchRequiresReconciliation, persisted.FailureCode);
        Assert.Equal(CommandPlanStepStatus.Skipped, persisted.Steps.Single(s => s.CommandId is null).Status);
        Assert.Null(persisted.ResourcesReleasedAt);
        var executor = scope.ServiceProvider.GetRequiredService<CommandPlanExecutor>();
        await executor.HandleCommandTerminalEventAsync(persisted, firstCommand, "Failed");
        await executor.HandleCommandTerminalEventAsync(persisted, firstCommand, "Failed");
        Assert.Equal(EngineeringErrors.DeviceReportedCommandFailure, persisted.Steps.Single(s => s.CommandId == firstCommand).FailureCode);
        Assert.False(persisted.HasConfirmedDeviceFailure());
        Assert.Null(persisted.ResourcesReleasedAt);
        var resources = await scope.ServiceProvider.GetRequiredService<EngineeringSystemsDbContext>()
            .Resources.ToDictionaryAsync(r => r.Code, r => r.Reserved);
        Assert.Equal(23, resources["supply_airflow_capacity"]);
        Assert.Equal(20, resources["exhaust_airflow_capacity"]);
        Assert.Single(commands.Attempts);
        Assert.Empty(commands.CancelAttempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecoveryCannotReleaseActivelyWrittenAllocation_AndReleasesOnlyAfterPreSendInterruption(bool interrupted)
    {
        var pause = new PauseAfterAllocation(interrupted);
        var (provider, system, plan, commands) = await SetUpHvacAsync("success", false, pause);
        await using var ownedProvider = provider;
        await using var restarted = RecoveryServices().BuildServiceProvider();
        var worker = restarted.GetRequiredService<AllocatedDispatchRecoveryWorker>();
        var legacy = CommandPlan.Create(system.Id, "ventilation", EngineeringCapabilityCodes.IncreaseAirFlow,
            3, null, null, [new CommandPlanStep("fan", "set", 3)]);
        legacy.Reserve();
        legacy.AddResourceAllocation("supply_airflow_capacity", 3);
        legacy.AddResourceAllocation("exhaust_airflow_capacity", 5);
        legacy.Allocate();
        await using (var seed = restarted.CreateAsyncScope())
            await seed.ServiceProvider.GetRequiredService<ICommandPlanRepository>().AddAsync(legacy);

        var write = ExecuteHvacAsync(provider, system, plan);
        try
        {
            await pause.Allocated.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await worker.ReconcileOnceAsync();
            await VerifyStateAsync(CommandPlanStatus.Allocated, null, 23, 20);
            Assert.Empty(commands.Attempts);
        }
        finally
        {
            pause.Resume.TrySetResult();
        }

        if (interrupted)
        {
            await Assert.ThrowsAsync<OperationCanceledException>(() => write);
            await Task.WhenAll(worker.ReconcileOnceAsync(), worker.ReconcileOnceAsync());
            await worker.ReconcileOnceAsync();
            await VerifyStateAsync(CommandPlanStatus.Failed, EngineeringErrors.AllocatedDispatchInterruptedBeforeSend, 3, 5);
            Assert.Empty(commands.Attempts);
        }
        else
        {
            Assert.True((await write).Success);
            await worker.ReconcileOnceAsync();
            await VerifyStateAsync(CommandPlanStatus.Executing, null, 23, 20);
            Assert.Equal(2, commands.Attempts.Count);
        }
        Assert.Empty(commands.CancelAttempts);

        async Task VerifyStateAsync(CommandPlanStatus expected, string? code, int supply, int exhaust)
        {
            await using var fresh = restarted.CreateAsyncScope();
            var plans = fresh.ServiceProvider.GetRequiredService<ICommandPlanRepository>();
            var stored = Assert.IsType<CommandPlan>(await plans.GetByIdAsync(plan.Id));
            Assert.Equal(expected, stored.Status);
            Assert.Equal(code, stored.FailureCode);
            Assert.Equal(expected == CommandPlanStatus.Failed, stored.ResourcesReleasedAt.HasValue);
            if (expected == CommandPlanStatus.Failed)
                Assert.All(stored.Steps, step => Assert.Equal(CommandPlanStepStatus.Skipped, step.Status));
            var old = Assert.IsType<CommandPlan>(await plans.GetByIdAsync(legacy.Id));
            Assert.Equal(CommandPlanStatus.Allocated, old.Status);
            Assert.Null(old.ResourcesReleasedAt);
            var resources = await fresh.ServiceProvider.GetRequiredService<EngineeringSystemsDbContext>()
                .Resources.ToDictionaryAsync(r => r.Code, r => r.Reserved);
            Assert.Equal(supply, resources["supply_airflow_capacity"]);
            Assert.Equal(exhaust, resources["exhaust_airflow_capacity"]);
        }
    }

    private ServiceCollection RecoveryServices(SaveChangesInterceptor? interceptor = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<EngineeringSystemsDbContext>(o =>
        {
            o.UseNpgsql(_postgres.GetConnectionString());
            if (interceptor is not null) o.AddInterceptors(interceptor);
        });
        services.AddScoped<ICommandPlanRepository, CommandPlanRepository>();
        services.AddScoped<IEngineeringSystemRepository, EngineeringSystemRepository>();
        services.AddScoped<ResourceManager>();
        services.AddSingleton<AllocatedDispatchRecoveryWorker>();
        return services;
    }

    private async Task<(ServiceProvider Provider, EngineeringSystem System, CommandPlan Plan, ParallelQueueCommands Commands)>
        SetUpHvacAsync(string scenario, bool hasFollowingStep, SaveChangesInterceptor? interceptor = null,
            ExecutionMode executionMode = ExecutionMode.Parallel, bool secondRequired = true, bool addStandardCapacity = false)
    {
        var commands = new ParallelQueueCommands(scenario);
        var services = RecoveryServices(interceptor);
        services.AddSingleton<ICommandsModule>(commands);
        services.AddSingleton<ICapabilityCatalog, CapabilityCatalogService>();
        services.AddScoped(sp => new CommandPlanExecutor(commands, sp.GetRequiredService<ResourceManager>(),
            sp.GetRequiredService<ICommandPlanRepository>(), null!,
            sp.GetRequiredService<IServiceScopeFactory>()));
        var provider = services.BuildServiceProvider();
        var system = EngineeringSystem.Create(BuildingId.From(Guid.NewGuid()), "HVAC", SystemType.Ventilation);
        var supply = new EngineeringResource("supply_airflow_capacity", 100);
        var exhaust = new EngineeringResource("exhaust_airflow_capacity", 100);
        supply.Reserve(3);
        exhaust.Reserve(5);
        system.AddResource(supply);
        system.AddResource(exhaust);
        if (addStandardCapacity) system.AddResource(new EngineeringResource("airflow_capacity", 100));
        var steps = new List<CommandPlanStep>
        {
            new(scenario == "cancellable-peer" ? "control.damper-position" : "control.fan-speed",
                "set", 15, deviceId: Guid.NewGuid(), sequence: 0, executionMode: executionMode),
            new("control.fan-speed", "set", 20, deviceId: Guid.NewGuid(), sequence: 1, executionMode: executionMode, required: secondRequired)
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

    private sealed class PauseAfterAllocation(bool interrupted) : SaveChangesInterceptor
    {
        public TaskCompletionSource Allocated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData data, int result,
            CancellationToken ct = default)
        {
            if (data.Context!.ChangeTracker.Entries<CommandPlan>().Any(e =>
                    e.Entity is { Status: CommandPlanStatus.Allocated, UsesDispatchRecoveryProtocol: true })
                && Allocated.TrySetResult())
            {
                await Resume.Task.WaitAsync(ct);
                if (interrupted) throw new OperationCanceledException();
            }
            return result;
        }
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
            if (scenario == "interrupted-queued") _statuses[id] = "Queued";
            if (scenario is "interrupted" or "interrupted-queued") throw new OperationCanceledException();
            var fails = scenario != "success" && Attempts.Count == (scenario == "first-missing" ? 1 : 2);
            if (!fails || scenario is "second-queued" or "peer-published" or "cancel-raced" or "cancel-accepted" or "cancellable-peer")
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
