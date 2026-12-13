using System.Text.Json;
using ClimateHub.DeviceGateway.Services;
using ClimateHub.Infrastructure.Events;
using ClimateHub.Infrastructure.InternalEvents;
using ClimateHub.Modules.Building.Contracts;
using ClimateHub.Modules.Devices.Contracts;
using ClimateHub.Modules.Environment.Infrastructure;
using ClimateHub.Modules.Environment.Infrastructure.Repositories;
using ClimateHub.SharedKernel.Primitives;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Testcontainers.PostgreSql;

namespace ClimateHub.DeviceGatewayTests;

[Trait("Category", "Integration")]
public class TelemetryIngestionTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder().WithImage("postgres:17-alpine").Build();
    private readonly BuildingId _buildingId = BuildingId.From(Guid.NewGuid());
    private readonly DeviceId _deviceId = DeviceId.From(Guid.NewGuid());
    private readonly RoomId _roomId = RoomId.From(Guid.NewGuid());
    private readonly EnvironmentEventBus _eventBus = new();

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        await using var environment = CreateEnvironmentContext();
        await using var internalEvents = CreateInternalEventsContext();
        await environment.Database.MigrateAsync();
        await internalEvents.Database.MigrateAsync();
    }

    public Task DisposeAsync() => _postgres.DisposeAsync().AsTask();

    [Fact]
    public async Task OutboxEnqueueFailure_RollsBackTelemetry_RetryEnqueuesExactlyOnce()
    {
        await using var environment = CreateEnvironmentContext();
        await using var internalEvents = CreateInternalEventsContext();
        var notifications = new List<string>();
        _eventBus.OnUpdate += (_, evt) => notifications.Add(evt.EventType);
        var messageId = Guid.NewGuid().ToString();
        var json = CreateMessage(messageId, DateTimeOffset.UtcNow, temperatureC: 23);

        await internalEvents.Database.ExecuteSqlRawAsync("""
            ALTER TABLE platform.internal_event_outbox ADD CONSTRAINT reject_state_changed
            CHECK ("EventType" <> 'environment.state.changed')
            """);

        var failure = await Assert.ThrowsAsync<DbUpdateException>(() => IngestAsync(json));
        var postgresError = Assert.IsType<PostgresException>(failure.InnerException);
        Assert.Equal("reject_state_changed", postgresError.ConstraintName);
        Assert.Empty(await environment.MessageInbox.ToListAsync());
        Assert.Empty(await environment.RoomParameters.ToListAsync());
        Assert.Empty(await environment.TelemetryOutbox.ToListAsync());
        Assert.Empty(await internalEvents.InternalEventOutbox.ToListAsync());
        Assert.Empty(notifications);

        await internalEvents.Database.ExecuteSqlRawAsync("""
            ALTER TABLE platform.internal_event_outbox DROP CONSTRAINT reject_state_changed
            """);
        await IngestAsync(json);
        await IngestAsync(json);

        Assert.Equal(messageId, (await environment.MessageInbox.SingleAsync()).MessageIdStr);
        Assert.Equal(23d, (await environment.RoomParameters.SingleAsync()).Value);
        Assert.Equal(23d, (await environment.TelemetryOutbox.SingleAsync()).TemperatureC);
        var durableEvent = await internalEvents.InternalEventOutbox.SingleAsync();
        Assert.Equal("environment.state.changed", durableEvent.EventType);
        Assert.Equal("Pending", durableEvent.Status);
        Assert.Equal(messageId, durableEvent.CorrelationId);
        Assert.Equal(messageId, durableEvent.CausationId);
        Assert.Equal(_buildingId.Value, durableEvent.BuildingId);
        Assert.Equal(_roomId.Value, durableEvent.RoomId);
        Assert.Equal(new[] { "environment.updated", "environment.state.changed" }, notifications);
    }

    [Fact]
    public async Task OutOfOrderTelemetry_KeepsHistory_AndOnlyReportsParametersThatAdvance()
    {
        var newest = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var older = newest.AddMinutes(-1);
        var partialUpdateId = Guid.NewGuid().ToString();
        await IngestAsync(CreateMessage(Guid.NewGuid().ToString(), newest.ToOffset(TimeSpan.FromHours(2)), temperatureC: 24));
        await IngestAsync(CreateMessage(partialUpdateId, older, temperatureC: 18, humidityPct: 60));
        await IngestAsync(CreateMessage(Guid.NewGuid().ToString(), older.AddMinutes(-1), temperatureC: 17));
        await IngestAsync(CreateMessage(Guid.NewGuid().ToString(), newest, temperatureC: 16));

        await using var environment = CreateEnvironmentContext();
        await using var internalEvents = CreateInternalEventsContext();
        var state = await environment.RoomParameters.ToDictionaryAsync(x => x.Parameter);
        Assert.Equal(24d, state["temperature"].Value);
        Assert.Equal(newest, state["temperature"].MeasuredAt);
        Assert.Equal(60d, state["humidity"].Value);
        Assert.Equal(older, state["humidity"].MeasuredAt);
        Assert.Equal(4, await environment.MessageInbox.CountAsync());
        Assert.Equal(new[] { 24d, 18d, 17d, 16d }, await environment.TelemetryOutbox
            .OrderBy(x => x.Id).Select(x => x.TemperatureC!.Value).ToArrayAsync());

        var events = await internalEvents.InternalEventOutbox.OrderBy(x => x.Id).ToListAsync();
        Assert.Equal(2, events.Count);
        Assert.Equal(partialUpdateId, events[1].CorrelationId);
        using var payload = JsonDocument.Parse(events[1].Payload!);
        Assert.Equal("humidity", Assert.Single(payload.RootElement.GetProperty("changed_parameters").EnumerateArray()).GetString());
    }

    [Theory]
    [InlineData("device")]
    [InlineData("building")]
    [InlineData("assignment")]
    public async Task UnmatchedIdentity_DoesNotPersistOrPublishTelemetry(string mismatch)
    {
        var messageId = Guid.NewGuid().ToString();
        var message = CreateMessage(messageId, DateTimeOffset.UtcNow, temperatureC: 23);
        var otherBuilding = BuildingId.From(Guid.NewGuid());
        var topicBuilding = mismatch == "building" ? otherBuilding : _buildingId;
        var topicDevice = mismatch == "device" ? DeviceId.From(Guid.NewGuid()) : _deviceId;
        var assignmentBuilding = mismatch == "assignment" ? otherBuilding : _buildingId;
        await IngestAsync(message, $"climate-hub/v1/{topicBuilding}/{topicDevice}/telemetry/environment", assignmentBuilding);

        await using var environment = CreateEnvironmentContext();
        await using var internalEvents = CreateInternalEventsContext();
        Assert.False(await environment.MessageInbox.AnyAsync());
        Assert.False(await environment.RoomParameters.AnyAsync());
        Assert.False(await environment.TelemetryOutbox.AnyAsync());
        Assert.False(await internalEvents.InternalEventOutbox.AnyAsync());

        await IngestAsync(message);
        Assert.Equal(messageId, (await environment.MessageInbox.SingleAsync()).MessageIdStr);
    }

    private async Task IngestAsync(string message, string? topic = null, BuildingId? assignmentBuilding = null)
    {
        await using var environment = CreateEnvironmentContext();
        await using var internalEvents = CreateInternalEventsContext();
        var handler = new TelemetryIngestionHandler(environment, new MessageInboxRepository(environment),
            new RoomEnvironmentStateRepository(environment), new TelemetryOutboxRepository(environment),
            new BuildingModule(_roomId, assignmentBuilding ?? _buildingId), new DevicesModule(_roomId), _eventBus,
            new InternalEventOutboxRepository(internalEvents), NullLogger<TelemetryIngestionHandler>.Instance);
        await handler.HandleAsync(topic ?? $"climate-hub/v1/{_buildingId}/{_deviceId}/telemetry/environment", message);
    }

    private EnvironmentDbContext CreateEnvironmentContext() => new(new DbContextOptionsBuilder<EnvironmentDbContext>()
        .UseNpgsql(_postgres.GetConnectionString(), x => x.MigrationsHistoryTable("__ef_migrations_history", "environment")).Options);

    private InternalEventsDbContext CreateInternalEventsContext() => new(new DbContextOptionsBuilder<InternalEventsDbContext>()
        .UseNpgsql(_postgres.GetConnectionString(), x => x.MigrationsHistoryTable("__ef_migrations_history", "platform")).Options);

    private string CreateMessage(string messageId, DateTimeOffset measuredAt, double temperatureC, double? humidityPct = null) =>
        JsonSerializer.Serialize(new
        {
            messageId,
            protocolVersion = "1.0",
            buildingId = _buildingId.ToString(),
            deviceId = _deviceId.ToString(),
            measuredAt,
            payload = new { temperatureC, relativeHumidityPct = humidityPct }
        });

    private sealed class BuildingModule(RoomId room, BuildingId building) : IBuildingModule
    {
        public Task<BuildingId?> GetRoomBuildingIdAsync(RoomId roomId, CancellationToken cancellationToken)
            => Task.FromResult<BuildingId?>(roomId == room ? building : null);
        public Task<bool> BuildingExistsAsync(BuildingId buildingId, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> FloorExistsAsync(FloorId floorId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> RoomExistsAsync(RoomId roomId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<BuildingInfo?> GetBuildingAsync(BuildingId buildingId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class DevicesModule(RoomId roomId) : IDevicesModule
    {
        public Task<DeviceInfo?> GetDeviceAsync(DeviceId deviceId, CancellationToken cancellationToken) =>
            Task.FromResult<DeviceInfo?>(new DeviceInfo(deviceId, "sensor", "test"));
        public Task<RoomId?> GetDeviceRoomAssignmentAsync(DeviceId deviceId, CancellationToken cancellationToken) => Task.FromResult<RoomId?>(roomId);
        public Task<bool> DeviceHasCapabilityAsync(DeviceId deviceId, string capabilityCode, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> DeviceExistsAsync(DeviceId deviceId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyCollection<DeviceBriefDto>> GetRoomDevicesAsync(RoomId room, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
