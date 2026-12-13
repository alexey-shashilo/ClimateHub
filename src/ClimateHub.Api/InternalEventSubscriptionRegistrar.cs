using System.Text.Json;
using ClimateHub.Infrastructure.InternalEvents;
using ClimateHub.Modules.EngineeringSystems.Contracts;
using ClimateHub.Modules.Needs.Infrastructure;
using ClimateHub.SharedKernel.Primitives;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClimateHub.Api;

/// <summary>
/// Registers internal event dispatch subscriptions for the in-process aggregate engines
/// (Need evaluation, Climate planning and EngineeringSystems). Subscribers are resolved lazily per event scope
/// so scoped repositories remain valid. Events are delivered through the persistent
/// internal-event outbox so producers (e.g. Device Gateway) and consumers (API) may run
/// in separate processes.
/// </summary>
public class InternalEventSubscriptionRegistrar : IHostedService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<InternalEventSubscriptionRegistrar> _logger;

    public InternalEventSubscriptionRegistrar(
        IServiceScopeFactory scopeFactory,
        ILogger<InternalEventSubscriptionRegistrar> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        using var root = _scopeFactory.CreateScope();
        var dispatcher = root.ServiceProvider.GetRequiredService<InternalEventDispatcher>();

        dispatcher.Subscribe("environment.state.changed", async (envelope, ct) =>
        {
            using var scope = _scopeFactory.CreateScope();
            var handler = scope.ServiceProvider.GetRequiredService<RoomEnvironmentStateChangedHandler>();
            var evt = ParseEnvironmentStateChanged(envelope);
            if (evt is not null)
            {
                await handler.HandleAsync(evt, ct);
            }
        });

        dispatcher.Subscribe("command.terminal", async (envelope, ct) =>
        {
            var terminal = ParseCommandTerminal(envelope);
            if (terminal is null)
            {
                _logger.LogWarning("Invalid command.terminal payload for internal event {EventId}", envelope.EventId);
                return;
            }

            using var scope = _scopeFactory.CreateScope();
            var engineering = scope.ServiceProvider.GetRequiredService<IEngineeringSystemsModule>();
            await engineering.NotifyCommandTerminalAsync(terminal.CommandId, terminal.Status, ct);

            var handler = scope.ServiceProvider.GetRequiredService<CommandTerminalEventHandlers>();
            await handler.HandleCommandTerminalEventAsync(
                ClimateHub.Modules.Commands.Domain.CommandId.From(terminal.CommandId),
                terminal.Status,
                terminal.NeedId,
                terminal.BuildingId,
                ct);
        });

        _logger.LogInformation("Internal event subscriptions registered");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static RoomEnvironmentStateChangedEvent? ParseEnvironmentStateChanged(InternalEventEnvelope envelope)
    {
        if (envelope.RoomId is null) return null;

        // The building identity is taken from the durable envelope (the gateway always stamps it
        // from the MQTT topic). Null when genuinely absent — Guid.Empty is never used as a
        // sentinel for a building-scoped event.
        BuildingId? buildingId = envelope.BuildingId.HasValue
            ? BuildingId.From(envelope.BuildingId.Value)
            : null;

        var changed = new List<string>();
        var measuredAt = envelope.OccurredAt;
        var receivedAt = envelope.OccurredAt;
        DeviceId? sourceDeviceId = null;

        if (!string.IsNullOrWhiteSpace(envelope.Payload))
        {
            try
            {
                using var doc = JsonDocument.Parse(envelope.Payload);
                if (doc.RootElement.TryGetProperty("changedParameters", out var cp) && cp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in cp.EnumerateArray())
                        changed.Add(item.GetString() ?? string.Empty);
                }
                else if (doc.RootElement.TryGetProperty("changed_parameters", out var cps) && cps.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in cps.EnumerateArray())
                        changed.Add(item.GetString() ?? string.Empty);
                }
                if (doc.RootElement.TryGetProperty("measuredAt", out var m) &&
                    DateTimeOffset.TryParse(m.GetString(), out var parsedM))
                    measuredAt = parsedM;
                if (doc.RootElement.TryGetProperty("measured_at", out var ms) &&
                    DateTimeOffset.TryParse(ms.GetString(), out var parsedMs))
                    measuredAt = parsedMs;
                if (doc.RootElement.TryGetProperty("receivedAt", out var r) &&
                    DateTimeOffset.TryParse(r.GetString(), out var parsedR))
                    receivedAt = parsedR;
                if (doc.RootElement.TryGetProperty("received_at", out var rs) &&
                    DateTimeOffset.TryParse(rs.GetString(), out var parsedRs))
                    receivedAt = parsedRs;
                if (doc.RootElement.TryGetProperty("sourceDeviceId", out var sd)
                    && sd.ValueKind == JsonValueKind.String
                    && Guid.TryParse(sd.GetString(), out var sdGuid))
                    sourceDeviceId = DeviceId.From(sdGuid);
            }
            catch (JsonException)
            {
                // ignore malformed payload
            }
        }

        return new RoomEnvironmentStateChangedEvent(
            envelope.EventId.ToString(),
            buildingId,
            RoomId.From(envelope.RoomId.Value),
            changed,
            measuredAt,
            receivedAt,
            sourceDeviceId,
            envelope.OccurredAt,
            envelope.CorrelationId,
            envelope.CausationId);
    }

    private static CommandTerminalEvent? ParseCommandTerminal(InternalEventEnvelope envelope)
    {
        if (string.IsNullOrWhiteSpace(envelope.Payload))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(envelope.Payload);
            var root = doc.RootElement;

            if (root.ValueKind != JsonValueKind.Object
                || !Guid.TryParse(ReadString(root, "command_id", "commandId"), out var cmdGuid)
                || cmdGuid == Guid.Empty)
                return null;

            var status = ReadString(root, "status");
            if (status is not ("Succeeded" or "Failed" or "Cancelled" or "TimedOut"
                or "Rejected" or "Expired" or "Superseded"))
                return null;

            var needId = ReadString(root, "need_id", "needId");
            var buildingId = envelope.BuildingId;
            if (buildingId is null && Guid.TryParse(ReadString(root, "building_id", "buildingId"), out var bg))
                buildingId = bg;

            return new CommandTerminalEvent(
                cmdGuid, status, needId, buildingId, envelope.CorrelationId);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ReadString(JsonElement root, string name, string? legacyName = null)
    {
        if (root.TryGetProperty(name, out var value))
            return value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        return legacyName is not null && root.TryGetProperty(legacyName, out value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }
}

public record CommandTerminalEvent(
    Guid CommandId,
    string Status,
    string? NeedId,
    Guid? BuildingId,
    string? CorrelationId);
