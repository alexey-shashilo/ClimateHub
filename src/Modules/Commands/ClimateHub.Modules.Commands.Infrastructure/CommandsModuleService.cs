using ClimateHub.Modules.Commands.Application;
using ClimateHub.Modules.Commands.Contracts;
using ClimateHub.Modules.Commands.Domain;
using ClimateHub.Modules.Commands.Domain.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ClimateHub.Modules.Commands.Infrastructure;

public class CommandsModuleService(
    CreateCommandHandler createHandler,
    CancelCommandHandler cancelHandler,
    ICommandRepository commandRepo,
    CommandsDbContext context,
    IServiceProvider services) : ICommandsModule
{
    public async Task<CreateCommandResultDto> CreateAsync(CreateCommandRequestDto request, CancellationToken ct = default)
    {
        var req = new CreateCommandRequest
        {
            BuildingId = request.BuildingId,
            RoomId = request.RoomId,
            DeviceId = request.DeviceId,
            CapabilityCode = request.CapabilityCode,
            Operation = request.Operation,
            ParametersJson = request.ParametersJson,
            CreatedBy = request.CreatedBy,
            CorrelationId = request.CorrelationId,
            RequestedCommandId = request.RequestedCommandId,
        };

        var result = await CreateCommandAsync(req, ct);
        return new CreateCommandResultDto(new CommandIdDto(result.Id.Value), result.Status.ToString());
    }

    public async Task<Command> CreateCommandAsync(CreateCommandRequest request, CancellationToken ct)
    {
        await using var tx = await context.Database.BeginTransactionAsync(ct);
        var result = await createHandler.HandleAsync(request, ct);
        await tx.CommitAsync(ct);
        return result;
    }

    public async Task<Command> CancelCommandAsync(CommandId commandId, CancellationToken ct)
    {
        await using var tx = await context.Database.BeginTransactionAsync(ct);
        var result = await cancelHandler.HandleAsync(commandId, ct);
        if (result.Status == CommandStatus.Cancelled)
            await CommandTerminalEvents.EnqueueAsync(services, tx, result, ct);
        await tx.CommitAsync(ct);
        return result;
    }

    public async Task<CommandStatusDto?> GetStatusAsync(CommandIdDto commandId, CancellationToken ct = default)
    {
        var cmd = await commandRepo.GetByIdAsync(new CommandId(commandId.Value), ct);
        if (cmd is null) return null;
        return new CommandStatusDto(
            new CommandIdDto(cmd.Id.Value),
            cmd.Status.ToString(),
            cmd.LastErrorCode,
            cmd.CreatedAt,
            cmd.CompletedAt);
    }

    public async Task<CancelCommandResultDto> CancelAsync(CommandIdDto commandId, CancellationToken ct = default)
    {
        try
        {
            await CancelCommandAsync(new CommandId(commandId.Value), ct);
            return new CancelCommandResultDto(true, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new CancelCommandResultDto(false, ex.GetType().Name);
        }
    }
}
