using System.Text.Json;
using ClimateHub.Infrastructure.InternalEvents;
using ClimateHub.Modules.Needs.Infrastructure;
using ClimateHub.SharedKernel.Primitives;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClimateHub.Api;

/// <summary>
/// Registers internal event dispatch subscriptions for the in-process aggregate engines
/// (Need evaluation and Climate planning). Subscribers are resolved lazily per event scope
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
            using var scope = _scopeFactory.CreateScope();
            var handler = scope.ServiceProvider.GetRequiredService<CommandTerminalEventHandlers>();
            var terminal = ParseCommandTerminal(envelope);
            if (terminal is null) return;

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

            if (!root.TryGetProperty("commandId", out var cmdEl)
                || !Guid.TryParse(cmdEl.GetString(), out var cmdGuid))
                return null;

            var status = root.TryGetProperty("status", out var st)
                ? st.GetString() : null;
            if (string.IsNullOrWhiteSpace(status))
                return null;

            string? needId = null;
            if (root.TryGetProperty("needId", out var n) && n.ValueKind == JsonValueKind.String)
                needId = n.GetString();

            Guid? buildingId = null;
            if (root.TryGetProperty("buildingId", out var b) && Guid.TryParse(b.GetString(), out var bg))
                buildingId = bg;

            return new CommandTerminalEvent(
                cmdGuid, status, needId, buildingId, envelope.CorrelationId);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

public record CommandTerminalEvent(
    Guid CommandId,
    string Status,
    string? NeedId,
    Guid? BuildingId,
    string? CorrelationId);
