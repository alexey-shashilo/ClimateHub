using ClimateHub.Infrastructure.InternalEvents;
using ClimateHub.Modules.Commands.Domain;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace ClimateHub.Modules.Commands.Infrastructure;

public static class CommandTerminalEvents
{
    public static async Task EnqueueAsync(IServiceProvider services, IDbContextTransaction transaction,
        Command command, CancellationToken ct)
    {
        var outbox = services.GetRequiredService<InternalEventOutboxRepository>();
        await outbox.CreateInTransactionAsync(transaction.GetDbTransaction(), "command.terminal", "Command",
            command.Id.ToString(), command.BuildingId.Value, command.RoomId?.Value, new
            {
                commandId = command.Id.Value,
                buildingId = command.BuildingId.Value,
                roomId = command.RoomId?.Value,
                deviceId = command.DeviceId.Value,
                status = command.Status.ToString(),
                needId = command.CorrelationId,
                capabilityCode = command.CapabilityCode
            }, headers: null, correlationId: command.CorrelationId, causationId: command.Id.ToString(),
            occurredAt: command.CompletedAt ?? command.CancelledAt, ct: ct);
    }
}
