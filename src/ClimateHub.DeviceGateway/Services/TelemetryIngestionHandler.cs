using System.Text.Json;
using ClimateHub.DeviceGateway.Contracts;
using ClimateHub.Infrastructure.Events;
using ClimateHub.Infrastructure.InternalEvents;
using ClimateHub.Infrastructure.Observability;
using ClimateHub.Modules.Building.Contracts;
using ClimateHub.Modules.Devices.Contracts;
using ClimateHub.Modules.Environment.Infrastructure;
using ClimateHub.Modules.Environment.Infrastructure.Models;
using ClimateHub.Modules.Environment.Infrastructure.Repositories;
using ClimateHub.SharedKernel.Primitives;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace ClimateHub.DeviceGateway.Services;

public class TelemetryIngestionHandler
{
    private readonly EnvironmentDbContext _dbContext;
    private readonly IMessageInboxRepository _inboxRepository;
    private readonly IRoomEnvironmentStateRepository _stateRepository;
    private readonly ITelemetryOutboxRepository _outboxRepository;
    private readonly EnvironmentEventBus _eventBus;
    private readonly InternalEventOutboxRepository _internalOutbox;
    private readonly IBuildingModule _buildingModule;
    private readonly IDevicesModule _devicesModule;
    private readonly ILogger<TelemetryIngestionHandler> _logger;

    public TelemetryIngestionHandler(
        EnvironmentDbContext dbContext,
        IMessageInboxRepository inboxRepository,
        IRoomEnvironmentStateRepository stateRepository,
        ITelemetryOutboxRepository outboxRepository,
        IBuildingModule buildingModule,
        IDevicesModule devicesModule,
        EnvironmentEventBus eventBus,
        InternalEventOutboxRepository internalOutbox,
        ILogger<TelemetryIngestionHandler> logger)
    {
        _dbContext = dbContext;
        _inboxRepository = inboxRepository;
        _stateRepository = stateRepository;
        _outboxRepository = outboxRepository;
        _buildingModule = buildingModule;
        _devicesModule = devicesModule;
        _eventBus = eventBus;
        _internalOutbox = internalOutbox;
        _logger = logger;
    }

    public async Task HandleAsync(
        string topic,
        string payloadJson,
        CancellationToken cancellationToken = default)
    {
        using var activity = Diagnostics.ActivitySource.StartActivity(Diagnostics.Operations.EnvironmentTelemetryIngested);

        // 1. Parse topic
        if (!TelemetryTopicParser.TryParseTopic(topic, out var buildingIdStr, out var deviceIdStr))
        {
            _logger.LogWarning("Invalid topic format: {Topic}", topic);
            return;
        }

        // 2. Deserialize envelope
        EnvironmentTelemetryEnvelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<EnvironmentTelemetryEnvelope>(payloadJson, JsonDefaults.JsonOptions);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Failed to deserialize telemetry from topic {Topic}", topic);
            return;
        }

        if (envelope is null)
        {
            _logger.LogWarning("Null envelope from topic {Topic}", topic);
            return;
        }

        activity?.SetTag(Diagnostics.Tags.MessageId, envelope.MessageId);
        activity?.SetTag(Diagnostics.Tags.DeviceId, envelope.DeviceId);
        activity?.SetTag(Diagnostics.Tags.BuildingId, envelope.BuildingId);

        // 3. Validate envelope
        var envValidation = TelemetryValidator.Validate(envelope);
        if (!envValidation.Success)
        {
            _logger.LogWarning(
                "Telemetry rejected: {ErrorCode} {ErrorMessage} msg={MessageId}",
                envValidation.ErrorCode, envValidation.ErrorMessage, envelope.MessageId);
            return;
        }

        // 4. Bind the envelope to the identity authorized by the MQTT topic.
        if (!Guid.TryParse(buildingIdStr, out var buildingGuid) ||
            !Guid.TryParse(deviceIdStr, out var deviceGuid) ||
            buildingGuid == Guid.Empty || deviceGuid == Guid.Empty ||
            !Guid.TryParse(envelope.BuildingId, out var envelopeBuilding) || envelopeBuilding != buildingGuid ||
            !Guid.TryParse(envelope.DeviceId, out var envelopeDevice) || envelopeDevice != deviceGuid)
        {
            _logger.LogWarning("Telemetry identity does not match topic {Topic}", topic);
            return;
        }

        var buildingId = BuildingId.From(buildingGuid);
        var deviceId = DeviceId.From(deviceGuid);

        // 5. Deduplication
        var isDuplicate = await _inboxRepository.IsDuplicateAsync("mqtt", envelope.MessageId, cancellationToken);
        if (isDuplicate)
        {
            _logger.LogInformation("Duplicate message skipped: {MessageId}", envelope.MessageId);
            return;
        }

        // 6. Verify device exists
        var deviceInfo = await _devicesModule.GetDeviceAsync(deviceId, cancellationToken);
        if (deviceInfo is null)
        {
            _logger.LogWarning("Unknown device {DeviceId} from topic {Topic}", deviceId, topic);
            return;
        }

        // 7. Validate the registered room assignment against the topic building.
        var roomId = await _devicesModule.GetDeviceRoomAssignmentAsync(deviceId, cancellationToken);
        if (roomId is null)
        {
            _logger.LogWarning("Device {DeviceId} not assigned to any room", deviceId);
            return;
        }
        if (await _buildingModule.GetRoomBuildingIdAsync(roomId.Value, cancellationToken) != buildingId)
        {
            _logger.LogWarning("Room assignment of device {DeviceId} does not match building {BuildingId}", deviceId, buildingId);
            return;
        }

        // 9. Parse measurement values
        var measuredAt = DateTimeOffset.TryParse(envelope.MeasuredAt, out var parsedMeasuredAt)
            ? parsedMeasuredAt.ToUniversalTime()
            : DateTimeOffset.UtcNow;

        EnvironmentTelemetryPayload payload;
        try
        {
            payload = envelope.Payload is not null
                ? JsonSerializer.Deserialize<EnvironmentTelemetryPayload>(envelope.Payload.Value.GetRawText(), JsonDefaults.JsonOptions) ?? new EnvironmentTelemetryPayload()
                : new EnvironmentTelemetryPayload();
        }
        catch (JsonException)
        {
            _logger.LogWarning("Failed to parse payload for msg {MessageId}", envelope.MessageId);
            return;
        }

        // 10. Validate payload
        var payloadValidation = TelemetryValidator.ValidatePayload(payload);
        if (!payloadValidation.Success)
        {
            _logger.LogWarning(
                "Payload rejected: {ErrorCode} {ErrorMessage} msg={MessageId}",
                payloadValidation.ErrorCode, payloadValidation.ErrorMessage, envelope.MessageId);
            return;
        }

        // 11. Verify device capabilities match payload
        if (payload.TemperatureC is not null)
        {
            var hasCap = await _devicesModule.DeviceHasCapabilityAsync(deviceId, "measure.temperature", cancellationToken);
            if (!hasCap) { _logger.LogWarning("Device {DeviceId} lacks measure.temperature capability", deviceId); return; }
        }
        if (payload.RelativeHumidityPct is not null)
        {
            var hasCap = await _devicesModule.DeviceHasCapabilityAsync(deviceId, "measure.relative-humidity", cancellationToken);
            if (!hasCap) { _logger.LogWarning("Device {DeviceId} lacks measure.relative-humidity capability", deviceId); return; }
        }
        if (payload.Co2Ppm is not null)
        {
            var hasCap = await _devicesModule.DeviceHasCapabilityAsync(deviceId, "measure.co2", cancellationToken);
            if (!hasCap) { _logger.LogWarning("Device {DeviceId} lacks measure.co2 capability", deviceId); return; }
        }

        // 12. Determine quality
        var quality = Models.QualityClassifier.Classify(payload);

        var changedParameters = new List<string>();
        var now = DateTimeOffset.UtcNow;
        var stateChangedPayload = new
        {
            buildingId = buildingId.ToString(),
            roomId = roomId.Value.ToString(),
            changedParameters,
            measuredAt,
            receivedAt = now,
            sourceDeviceId = deviceId.ToString()
        };

        await using (var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken))
        {
            // Claim before any writes. The unique key also handles overlapping deliveries.
            if (!await _inboxRepository.TryMarkProcessedAsync("mqtt", envelope.MessageId, deviceId.ToString(),
                    envelope.BootId, envelope.SequenceNumber, cancellationToken))
            {
                _logger.LogInformation("Duplicate message skipped: {MessageId}", envelope.MessageId);
                return;
            }

            await TrackCurrentParameterAsync("temperature", payload.TemperatureC, "celsius");
            await TrackCurrentParameterAsync("humidity", payload.RelativeHumidityPct, "percent");
            await TrackCurrentParameterAsync("co2", payload.Co2Ppm, "ppm");

            await _outboxRepository.CreateAsync(new TelemetryOutboxEntity
            {
                RoomId = roomId.Value,
                DeviceId = deviceId,
                MeasuredAt = measuredAt,
                TemperatureC = payload.TemperatureC,
                RelativeHumidityPct = payload.RelativeHumidityPct,
                Co2Ppm = payload.Co2Ppm,
                Quality = quality,
                CreatedAt = now,
                Status = "Pending"
            }, cancellationToken);

            if (changedParameters.Count > 0)
            {
                await _internalOutbox.CreateInTransactionAsync(
                    transaction.GetDbTransaction(),
                    eventType: "environment.state.changed",
                    aggregateType: "room",
                    aggregateId: roomId.Value.ToString(),
                    buildingId: buildingId.Value,
                    roomId: roomId.Value.Value,
                    payload: stateChangedPayload,
                    headers: null,
                    correlationId: envelope.MessageId,
                    causationId: envelope.MessageId,
                    occurredAt: now,
                    ct: cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }

        if (changedParameters.Count > 0)
        {
            _eventBus.Publish(new EnvironmentUpdatedEvent
            {
                RoomId = roomId.Value,
                Timestamp = now,
                EventType = "environment.updated",
                PayloadJson = JsonSerializer.Serialize(new
                {
                    changedParameters,
                    measuredAt,
                    quality
                })
            });
            _eventBus.Publish(new EnvironmentUpdatedEvent
            {
                RoomId = roomId.Value,
                Timestamp = now,
                EventType = "environment.state.changed",
                PayloadJson = JsonSerializer.Serialize(stateChangedPayload)
            });
        }

        _logger.LogInformation(
            "Processed telemetry: msg={MessageId} device={DeviceId} room={RoomId} t={Temp} h={Hum} co2={Co2} params=[{Params}]",
            envelope.MessageId, deviceId, roomId, payload.TemperatureC, payload.RelativeHumidityPct, payload.Co2Ppm,
            string.Join(",", changedParameters));

        async Task TrackCurrentParameterAsync(string parameter, double? value, string unit)
        {
            if (value.HasValue && await _stateRepository.TryUpsertLatestParameterAsync(new RoomParameterEntity
            {
                RoomId = roomId.Value,
                Parameter = parameter,
                Value = value,
                Unit = unit,
                MeasuredAt = measuredAt,
                ReceivedAt = now,
                Quality = quality,
                SourceDeviceId = deviceId
            }, cancellationToken))
                changedParameters.Add(parameter);
        }
    }
}
