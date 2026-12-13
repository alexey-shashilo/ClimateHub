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
            sp.GetRequiredService<ICommandPlanRepository>(), null!, null!));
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
