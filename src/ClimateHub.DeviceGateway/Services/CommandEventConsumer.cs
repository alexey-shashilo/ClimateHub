using System.Text.Json;
using ClimateHub.Infrastructure.Events;
using ClimateHub.Modules.Commands.Domain;
using ClimateHub.Modules.Commands.Domain.Repositories;
using ClimateHub.Modules.Commands.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ClimateHub.DeviceGateway.Services;

public class CommandEventConsumer
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<CommandEventConsumer> _logger;

    public CommandEventConsumer(IServiceScopeFactory scopeFactory, ILogger<CommandEventConsumer> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public async Task HandleAsync(string topic, string payloadJson, CancellationToken ct = default)
    {
        // Parse topic: climate-hub/v1/{buildingId}/{deviceId}/command/{eventType}
        var parts = topic.Split('/');
        if (parts.Length != 6 || parts[0] != "climate-hub" || parts[1] != "v1" || parts[4] != "command" ||
            !Guid.TryParse(parts[2], out var buildingId) || !Guid.TryParse(parts[3], out var deviceId))
            return;

        var eventType = parts[5];
        if (eventType is not ("ack" or "progress" or "result" or "error"))
            return;

        using var scope = _scopeFactory.CreateScope();
        var inboxRepo = scope.ServiceProvider.GetRequiredService<ICommandInboxRepository>();
        var cmdRepo = scope.ServiceProvider.GetRequiredService<ICommandRepository>();
        var stateRepo = scope.ServiceProvider.GetRequiredService<IDeviceCapabilityStateRepository>();
        var eventBus = scope.ServiceProvider.GetService<EnvironmentEventBus>();

        CommandEventEnvelope? envelope;
        try { envelope = JsonSerializer.Deserialize<CommandEventEnvelope>(payloadJson, JsonOptions); }
        catch (JsonException) { _logger.LogWarning("Invalid command event JSON from topic {Topic}", topic); return; }

        if (envelope is null || string.IsNullOrWhiteSpace(envelope.MessageId) || envelope.MessageId.Length > 100) return;

        var db = scope.ServiceProvider.GetRequiredService<CommandsDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // Deduplication via Inbox
        if (await inboxRepo.IsDuplicateAsync("mqtt", envelope.MessageId, ct))
        {
            _logger.LogDebug("Duplicate command event skipped: {MessageId}", envelope.MessageId);
            return;
        }

        if (!Guid.TryParse(envelope.CommandId, out var cmdGuid))
        { _logger.LogWarning("Invalid commandId in event"); return; }
        var commandId = CommandId.From(cmdGuid);

        var command = await cmdRepo.GetByIdAsync(commandId, ct);
        if (command is null)
        { _logger.LogWarning("Command {CommandId} not found for event", commandId); return; }
        if (command.BuildingId.Value != buildingId || command.DeviceId.Value != deviceId) return;
        if (CommandTransitions.IsTerminal(command.Status)) return;

        try
        {
            switch (eventType)
            {
                case "ack":
                    if (command.Status == CommandStatus.Published) command.Acknowledge();
                    break;
                case "progress":
                    // Progress doesn't change status if already in executing
                    if (command.Status is CommandStatus.Published or CommandStatus.Acknowledged)
                        command.StartExecution();
                    _logger.LogInformation("Command {CommandId} progress", commandId);
                    break;
                case "result":
                    await HandleResultAsync(command, envelope, stateRepo, ct);
                    break;
                case "error":
                    var errCode = GetString(envelope.Payload, "errorCode", 100) ?? "UNKNOWN_ERROR";
                    var errMsg = GetString(envelope.Payload, "errorMessage", 500) ?? "";
                    command.CompleteWithFailure(errCode, errMsg);
                    break;
            }

            await db.SaveChangesAsync(ct);
            await inboxRepo.MarkProcessedAsync("mqtt", envelope.MessageId, commandId, eventType, ct);
            if (CommandTransitions.IsTerminal(command.Status))
                await CommandTerminalEvents.EnqueueAsync(scope.ServiceProvider, tx, command, ct);
            await tx.CommitAsync(ct);

            // Publish the SSE event
            if (command.RoomId is { } roomId)
                eventBus?.Publish(new EnvironmentUpdatedEvent
                {
                    RoomId = roomId,
                    Timestamp = DateTimeOffset.UtcNow,
                    EventType = $"command.{command.Status.ToString().ToLowerInvariant()}"
                });
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Invalid transition for command {CommandId} status {Status}", commandId, command.Status);
        }
    }

    private static async Task HandleResultAsync(Command command, CommandEventEnvelope envelope,
        IDeviceCapabilityStateRepository stateRepo, CancellationToken ct)
    {
        var status = GetString(envelope.Payload, "status", 30);
        if (status == "succeeded")
        {
            command.CompleteSuccessfully();
            // Update reported state
            if (envelope.Payload is { ValueKind: JsonValueKind.Object } payload &&
                payload.TryGetProperty("reportedState", out var reported))
            {
                var reportedJson = reported.GetRawText();
                await stateRepo.UpsertReportedAsync(command.DeviceId, command.CapabilityCode,
                    reportedJson, command.Id, ct);
            }
        }
        else if (status is "cancelled" && command.Status == CommandStatus.CancellationRequested)
        {
            command.Cancel();
        }
        else if (status is "failed" or "rejected")
        {
            var errCode = GetString(envelope.Payload, "errorCode", 100) ?? "EXECUTION_FAILED";
            var errMsg = GetString(envelope.Payload, "errorMessage", 500) ?? "";
            command.CompleteWithFailure(errCode, errMsg);
        }
    }

    private static string? GetString(JsonElement? payload, string key, int maxLength)
    {
        if (payload is not { ValueKind: JsonValueKind.Object } obj || !obj.TryGetProperty(key, out var value) ||
            value.ValueKind != JsonValueKind.String) return null;
        var text = value.GetString();
        return text?.Length > maxLength ? text[..maxLength] : text;
    }
}

public class CommandEventEnvelope
{
    public string MessageId { get; set; } = "";
    public string MessageType { get; set; } = "";
    public string ProtocolVersion { get; set; } = "";
    public string BuildingId { get; set; } = "";
    public string DeviceId { get; set; } = "";
    public string CommandId { get; set; } = "";
    public int AttemptNumber { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public JsonElement? Payload { get; set; }
}
