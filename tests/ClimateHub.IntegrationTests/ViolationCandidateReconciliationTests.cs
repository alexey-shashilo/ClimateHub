using ClimateHub.Modules.Needs.Domain;
using ClimateHub.Modules.Needs.Domain.Repositories;
using ClimateHub.Modules.Needs.Infrastructure;
using ClimateHub.SharedKernel.Primitives;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ClimateHub.IntegrationTests;

/// <summary>
/// Verifies that the periodic reconciliation source-of-truth query — rooms holding an
/// unconfirmed violation candidate — works against a real PostgreSQL. Proves that a room
/// with a persisted violation (ViolationSince) but no active Need is discovered so the
/// worker can confirm it after the window elapses (critical issue: rejection loop).
/// </summary>
[Trait("Category", "Integration")]
public class ViolationCandidateReconciliationTests : IAsyncLifetime
{
    private readonly IContainer _postgres;
    private string _connectionString = "";

    public ViolationCandidateReconciliationTests()
    {
        _postgres = new ContainerBuilder()
            .WithImage("postgres:17-alpine")
            .WithPortBinding(5432, true)
            .WithEnvironment("POSTGRES_DB", "climate_hub_candidates")
            .WithEnvironment("POSTGRES_USER", "climate_hub")
            .WithEnvironment("POSTGRES_PASSWORD", "climate_hub_candidates")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilPortIsAvailable(5432))
            .Build();
    }

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        _connectionString = $"Host={_postgres.Hostname};Port={_postgres.GetMappedPublicPort(5432)};Database=climate_hub_candidates;Username=climate_hub;Password=climate_hub_candidates;";
    }

    public async Task DisposeAsync()
    {
        await _postgres.DisposeAsync();
    }

    [Fact]
    public async Task RoomWithCandidateViolation_ButNoActiveNeed_IsDiscoverable()
    {
        await ClimateHub.Migrator.MigrationRunner.ApplyAllAsync(_connectionString);

        var roomA = RoomId.From(Guid.NewGuid());
        var roomB = RoomId.From(Guid.NewGuid());
        var building = BuildingId.From(Guid.NewGuid());

        using var scope = CreateScope();
        var stateRepo = scope.ServiceProvider.GetRequiredService<IRoomParameterEvaluationStateRepository>();

        // room A: violation candidate (ViolationSince set), no active Need.
        var candidate = RoomParameterEvaluationState.Create(building, roomA, "co2");
        candidate.RecordViolation(DateTimeOffset.UtcNow.AddMinutes(-1));
        await stateRepo.AddAsync(candidate);

        // room B: same — a second candidate.
        var candidateB = RoomParameterEvaluationState.Create(building, roomB, "co2");
        candidateB.RecordViolation(DateTimeOffset.UtcNow.AddMinutes(-1));
        await stateRepo.AddAsync(candidateB);

        // room B gets a distinct, active Need (so it must be excluded from the candidate set).
        using var needScope = CreateScope();
        var needRepo = needScope.ServiceProvider.GetRequiredService<INeedRepository>();
        var need = Need.Create(building, roomB, NeedType.Co2Reduction, NeedSeverity.High,
            0, 1000, 600, 1800, 800, "co2", ControlMode.Automatic);
        await needRepo.AddAsync(need);

        // room A should be discovered; room B should NOT (it already has an active Need).
        var rooms = await stateRepo.GetRoomIdsWithPendingViolationCandidatesAsync();
        Assert.Contains(roomA, rooms);
        Assert.DoesNotContain(roomB, rooms);
    }

    [Fact]
    public async Task RoomWhoseCandidateWasCleared_IsNotDiscoverable()
    {
        await ClimateHub.Migrator.MigrationRunner.ApplyAllAsync(_connectionString);

        var room = RoomId.From(Guid.NewGuid());
        var building = BuildingId.From(Guid.NewGuid());

        using var scope = CreateScope();
        var stateRepo = scope.ServiceProvider.GetRequiredService<IRoomParameterEvaluationStateRepository>();

        var state = RoomParameterEvaluationState.Create(building, room, "co2");
        state.RecordViolation(DateTimeOffset.UtcNow.AddMinutes(-1));
        await stateRepo.AddAsync(state);

        // Simulate recovery: violation cleared.
        state.ClearViolation(DateTimeOffset.UtcNow);
        await stateRepo.UpdateAsync(state);

        var rooms = await stateRepo.GetRoomIdsWithPendingViolationCandidatesAsync();
        Assert.DoesNotContain(room, rooms);
    }

    private IServiceScope CreateScope() => new ServiceCollection()
        .AddDbContext<NeedsDbContext>(o => o.UseNpgsql(_connectionString,
            n => n.MigrationsHistoryTable("__ef_migrations_history", "needs")))
        .AddScoped<IRoomParameterEvaluationStateRepository, RoomParameterEvaluationStateRepository>()
        .AddScoped<INeedRepository, NeedsRepository>()
        .BuildServiceProvider()
        .CreateScope();
}
