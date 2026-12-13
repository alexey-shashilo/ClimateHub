using Microsoft.EntityFrameworkCore;

namespace ClimateHub.Modules.Environment.Infrastructure.Repositories;

public class MessageInboxRepository(EnvironmentDbContext context) : IMessageInboxRepository
{
    public async Task<bool> IsDuplicateAsync(string source, string messageId, CancellationToken cancellationToken = default)
    {
        return await context.MessageInbox
            .AnyAsync(e => e.Source == source && e.MessageIdStr == messageId, cancellationToken);
    }

    public async Task MarkProcessingAsync(string source, string messageId, CancellationToken cancellationToken = default)
    {
        var existing = await context.MessageInbox
            .FirstOrDefaultAsync(e => e.Source == source && e.MessageIdStr == messageId, cancellationToken);

        if (existing is not null && existing.Status == "Received")
        {
            existing.Status = "Processing";
            existing.ProcessingStartedAt = DateTimeOffset.UtcNow;
            existing.AttemptCount++;
            await context.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task<bool> TryMarkProcessedAsync(string source, string messageId, string deviceId, string? bootId, long? sequenceNumber, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var inserted = await context.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO environment.message_inbox
                ("Source", message_id, device_id, boot_id, "SequenceNumber", "ReceivedAt", "Status", "ProcessedAt", "AttemptCount")
            VALUES ({source}, {messageId}, {deviceId}, {bootId}, {sequenceNumber}, {now}, 'Processed', {now}, 0)
            ON CONFLICT ("Source", message_id) DO NOTHING
            """, cancellationToken);
        return inserted == 1;
    }

    public async Task MarkFailedAsync(string source, string messageId, string errorCode, CancellationToken cancellationToken = default)
    {
        var existing = await context.MessageInbox
            .FirstOrDefaultAsync(e => e.Source == source && e.MessageIdStr == messageId, cancellationToken);

        if (existing is not null)
        {
            existing.Status = "Failed";
            existing.ErrorCode = errorCode;
            await context.SaveChangesAsync(cancellationToken);
        }
    }
}
