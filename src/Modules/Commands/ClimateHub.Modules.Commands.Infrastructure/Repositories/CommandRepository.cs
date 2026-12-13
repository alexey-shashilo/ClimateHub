using ClimateHub.Modules.Commands.Domain;
using ClimateHub.Modules.Commands.Domain.Repositories;
using ClimateHub.SharedKernel.Primitives;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using System.Data.Common;

namespace ClimateHub.Modules.Commands.Infrastructure.Repositories;

public class CommandRepository(CommandsDbContext context) : ICommandRepository
{
    public async Task<Command?> GetByIdAsync(CommandId id, CancellationToken ct = default)
        => await context.Commands.FirstOrDefaultAsync(c => c.Id == id, ct);

    public async Task<IReadOnlyCollection<CommandSummaryDto>> GetByDeviceAsync(DeviceId deviceId, int limit = 50, CancellationToken ct = default)
        => await context.Commands.Where(c => c.DeviceId == deviceId).OrderByDescending(c => c.CreatedAt).Take(limit)
            .Select(c => new CommandSummaryDto(c.Id, c.Status.ToString(), c.DeviceId, c.CapabilityCode, c.Operation, c.ParametersJson, c.CreatedAt, c.CompletedAt, c.LastErrorCode))
            .ToListAsync(ct);

    public async Task<IReadOnlyCollection<CommandSummaryDto>> GetByRoomAsync(RoomId roomId, int limit = 50, CancellationToken ct = default)
        => await context.Commands.Where(c => c.RoomId == roomId).OrderByDescending(c => c.CreatedAt).Take(limit)
            .Select(c => new CommandSummaryDto(c.Id, c.Status.ToString(), c.DeviceId, c.CapabilityCode, c.Operation, c.ParametersJson, c.CreatedAt, c.CompletedAt, c.LastErrorCode))
            .ToListAsync(ct);

    public async Task<IReadOnlyCollection<CommandSummaryDto>> GetRecentAsync(int limit = 50, CancellationToken ct = default)
        => await context.Commands.OrderByDescending(c => c.CreatedAt).Take(limit)
            .Select(c => new CommandSummaryDto(c.Id, c.Status.ToString(), c.DeviceId, c.CapabilityCode, c.Operation, c.ParametersJson, c.CreatedAt, c.CompletedAt, c.LastErrorCode))
            .ToListAsync(ct);

    public async Task<IReadOnlyCollection<Command>> GetStaleAsync(DateTimeOffset olderThan, CancellationToken ct = default)
        => await context.Commands
            .Where(c => (c.Status == CommandStatus.Published || c.Status == CommandStatus.Acknowledged || c.Status == CommandStatus.Executing || c.Status == CommandStatus.CancellationRequested)
                && (c.PublishedAt ?? c.CreatedAt) <= olderThan)
            .ToListAsync(ct);

    public async Task<IReadOnlyCollection<Command>> GetStuckQueuedAsync(DateTimeOffset olderThan, CancellationToken ct = default)
        => await context.Commands
            .Where(c => c.Status == CommandStatus.Queued && (c.QueuedAt ?? c.CreatedAt) <= olderThan)
            .ToListAsync(ct);

    public async Task AddAsync(Command command, CancellationToken ct = default)
    { await context.Commands.AddAsync(command, ct); await context.SaveChangesAsync(ct); }

    public async Task UpdateAsync(Command command, CancellationToken ct = default)
    { context.Commands.Update(command); await context.SaveChangesAsync(ct); }
}

public interface ICommandDispatchPolicy
{
    Task<bool> AllowsAsync(Command command, DbTransaction transaction, CancellationToken ct);
}

public class CommandOutboxRepository(CommandsDbContext context, IServiceProvider? services = null) : ICommandOutboxRepository
{
    public async Task AddAsync(CommandOutbox item, CancellationToken ct = default)
    { await context.Outbox.AddAsync(item, ct); await context.SaveChangesAsync(ct); }

    public async Task<IReadOnlyCollection<CommandOutbox>> GetPendingAsync(int batchSize, CancellationToken ct = default)
        => await context.Outbox.AsNoTracking().Where(o => (o.Status == "Pending" || o.Status == "Retrying") && o.AvailableAt <= DateTimeOffset.UtcNow)
            .OrderBy(o => o.CreatedAt).Take(batchSize).ToListAsync(ct);

    public async Task<bool> TryAcquireAsync(long id, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        await using var tx = await context.Database.BeginTransactionAsync(ct);
        var acquired = await context.Outbox
            .Where(o => o.Id == id && (o.Status == "Pending" || o.Status == "Retrying") && o.AvailableAt <= now)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, "Processing")
                .SetProperty(o => o.ProcessingStartedAt, now), ct);
        if (acquired == 0) return false;

        var item = await context.Outbox.AsNoTracking().SingleAsync(o => o.Id == id, ct);
        var command = context.Commands.Where(c => c.Id == item.CommandId && (c.ExpiresAt == null || c.ExpiresAt > now));
        bool canPublish;
        if (item.Topic.EndsWith("/cancel", StringComparison.Ordinal))
        {
            canPublish = await command.AnyAsync(c => c.Status == CommandStatus.CancellationRequested, ct);
        }
        else
        {
            var candidate = await command.AsNoTracking().SingleOrDefaultAsync(ct);
            var policy = services?.GetService<ICommandDispatchPolicy>();
            if (candidate is { Status: CommandStatus.Queued or CommandStatus.Published } && policy is not null
                && !await policy.AllowsAsync(candidate, tx.GetDbTransaction(), ct))
            {
                const string reason = "ROOM_CONTROL_MODE_CHANGED";
                if (candidate.Status == CommandStatus.Queued)
                {
                    var version = candidate.Version;
                    candidate.Cancel(reason);
                    var cancelled = await command.Where(c => c.Status == CommandStatus.Queued && c.Version == version)
                        .ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, candidate.Status)
                            .SetProperty(c => c.CompletedAt, candidate.CompletedAt)
                            .SetProperty(c => c.CancelledAt, candidate.CancelledAt)
                            .SetProperty(c => c.LastErrorCode, reason)
                            .SetProperty(c => c.Version, candidate.Version), ct);
                    if (cancelled > 0) await CommandTerminalEvents.EnqueueAsync(services!, tx, candidate, ct);
                }
                // A previous attempt may already be on the device. Suppress retries but keep accepting its result.
                await MarkFailedAsync(id, reason, ct);
                await tx.CommitAsync(ct);
                return false;
            }

            // Commit the dispatch transition before publishing: the device can respond before PUBACK.
            var transitioned = await command.Where(c => c.Status == CommandStatus.Queued)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, CommandStatus.Published)
                    .SetProperty(c => c.PublishedAt, now)
                    .SetProperty(c => c.CurrentAttemptNumber, c => c.CurrentAttemptNumber + 1)
                    .SetProperty(c => c.Version, c => c.Version + 1), ct);
            canPublish = transitioned > 0 || await command.AnyAsync(c => c.Status == CommandStatus.Published, ct);
        }

        if (!canPublish) await MarkFailedAsync(id, "COMMAND_NOT_DISPATCHABLE", ct);
        await tx.CommitAsync(ct);
        if (!canPublish) return false;
        return true;
    }

    public async Task MarkPublishedAsync(long id, CancellationToken ct = default)
    {
        await Processing(id).ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, "Published")
            .SetProperty(o => o.PublishedAt, DateTimeOffset.UtcNow), ct);
    }

    public async Task MarkFailedAsync(long id, string errorCode, CancellationToken ct = default)
    {
        await Processing(id).ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, "Failed")
            .SetProperty(o => o.LastFailureCode, errorCode).SetProperty(o => o.LastFailureAt, DateTimeOffset.UtcNow), ct);
    }

    public async Task MarkRetryableAsync(long id, string errorCode, TimeSpan delay, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        await Processing(id).ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, "Retrying")
            .SetProperty(o => o.AttemptCount, o => o.AttemptCount + 1).SetProperty(o => o.AvailableAt, now.Add(delay))
            .SetProperty(o => o.LastFailureCode, errorCode).SetProperty(o => o.LastFailureAt, now), ct);
    }

    public async Task RecoverStuckAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        var cutoff = DateTimeOffset.UtcNow.Subtract(timeout);
        await context.Outbox.Where(o => o.Status == "Processing" && o.ProcessingStartedAt <= cutoff)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, "Pending")
                .SetProperty(o => o.AttemptCount, o => o.AttemptCount + 1), ct);
    }

    private IQueryable<CommandOutbox> Processing(long id) => context.Outbox.Where(o => o.Id == id && o.Status == "Processing");
}

public class CommandInboxRepository(CommandsDbContext context) : ICommandInboxRepository
{
    public async Task<bool> IsDuplicateAsync(string source, string messageId, CancellationToken ct = default)
        => await context.Inbox.AnyAsync(i => i.Source == source && i.MessageId == messageId, ct);

    public async Task MarkProcessedAsync(string source, string messageId, CommandId commandId, string messageType, CancellationToken ct = default)
    {
        context.Inbox.Add(new CommandInboxMessage { Source = source, MessageId = messageId, CommandId = commandId, MessageType = messageType, ReceivedAt = DateTimeOffset.UtcNow, Status = "Processed", ProcessedAt = DateTimeOffset.UtcNow });
        await context.SaveChangesAsync(ct);
    }
}

public class DeviceCapabilityStateRepository(CommandsDbContext context) : IDeviceCapabilityStateRepository
{
    public async Task<DeviceCapabilityState?> GetAsync(DeviceId deviceId, string capabilityCode, CancellationToken ct = default)
        => await context.CapabilityStates.FirstOrDefaultAsync(s => s.DeviceId == deviceId && s.CapabilityCode == capabilityCode, ct);

    public async Task UpsertDesiredAsync(DeviceId deviceId, string capabilityCode, string desiredValue, CommandId commandId, CancellationToken ct = default)
    {
        var existing = await GetAsync(deviceId, capabilityCode, ct);
        if (existing is null)
        { context.CapabilityStates.Add(new DeviceCapabilityState { DeviceId = deviceId, CapabilityCode = capabilityCode, DesiredValue = desiredValue, DesiredAt = DateTimeOffset.UtcNow, DesiredByCommandId = commandId, Quality = "desired", Version = 1 }); }
        else
        { existing.DesiredValue = desiredValue; existing.DesiredAt = DateTimeOffset.UtcNow; existing.DesiredByCommandId = commandId; existing.Version++; }
        await context.SaveChangesAsync(ct);
    }

    public async Task UpsertReportedAsync(DeviceId deviceId, string capabilityCode, string reportedValue, CommandId commandId, CancellationToken ct = default)
    {
        var existing = await GetAsync(deviceId, capabilityCode, ct);
        if (existing is null)
        { context.CapabilityStates.Add(new DeviceCapabilityState { DeviceId = deviceId, CapabilityCode = capabilityCode, ReportedValue = reportedValue, ReportedAt = DateTimeOffset.UtcNow, ReportedByCommandId = commandId, Quality = "reported", Version = 1 }); }
        else
        { existing.ReportedValue = reportedValue; existing.ReportedAt = DateTimeOffset.UtcNow; existing.ReportedByCommandId = commandId; existing.Quality = "reported"; existing.Version++; }
        await context.SaveChangesAsync(ct);
    }
}
