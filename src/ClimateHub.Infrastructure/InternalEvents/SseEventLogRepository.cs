using Microsoft.EntityFrameworkCore;

namespace ClimateHub.Infrastructure.InternalEvents;

public class SseEventLogRepository
{
    private readonly InternalEventsDbContext _ctx;

    public SseEventLogRepository(InternalEventsDbContext ctx)
    {
        _ctx = ctx;
    }

    public async Task<long> AppendAsync(Guid eventId, string eventType, Guid? buildingId, Guid? roomId,
        string? payload, DateTimeOffset occurredAt, CancellationToken ct = default)
    {
        // A PostgreSQL sequence alone does not order commits. Serialize log inserts so a
        // reader advancing its cursor cannot skip a lower id that commits later.
        await using var transaction = await _ctx.Database.BeginTransactionAsync(ct);
        await _ctx.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(817614893948101577)", ct);
        await _ctx.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO platform.sse_event_log ("EventId", "EventType", "BuildingId", "RoomId", "Payload", "OccurredAt")
            VALUES ({eventId}, {eventType}, {buildingId}, {roomId}, CAST({payload} AS jsonb), {occurredAt})
            ON CONFLICT ("EventId") DO NOTHING
            """, ct);
        var id = await _ctx.SseEventLog.Where(x => x.EventId == eventId).Select(x => x.Id).SingleAsync(ct);
        await transaction.CommitAsync(ct);
        return id;
    }

    public async Task<List<SseStreamEvent>> GetScopedEventsAsync(Guid[] buildingIds, Guid? roomId,
        long lastEventId, int maxEvents, CancellationToken ct = default)
    {
        if (buildingIds.Length == 0)
            return [];

        var events = _ctx.SseEventLog.AsNoTracking().Where(x => x.Id > lastEventId
            && x.BuildingId.HasValue && buildingIds.Contains(x.BuildingId.Value));
        if (roomId.HasValue)
            events = events.Where(x => x.RoomId == roomId);

        return await (
            from evt in events
            join source in _ctx.InternalEventOutbox.AsNoTracking() on evt.EventId equals source.EventId into sources
            from source in sources.DefaultIfEmpty()
            orderby evt.Id
            select new SseStreamEvent(evt.Id, evt.BuildingId!.Value, evt.EventType, evt.RoomId, evt.Payload, evt.OccurredAt,
                source!.CorrelationId, source.CausationId))
            .Take(maxEvents)
            .ToListAsync(ct);
    }

    public async Task<List<SseEventLog>> GetEventsSinceIdAsync(long lastEventId, int maxEvents = 100, CancellationToken ct = default)
    {
        return await _ctx.SseEventLog
            .Where(x => x.Id > lastEventId)
            .OrderBy(x => x.Id)
            .Take(maxEvents)
            .ToListAsync(ct);
    }

    public async Task<List<SseEventLog>> GetEventsByRoomSinceIdAsync(Guid roomId, long lastEventId, int maxEvents = 100, CancellationToken ct = default)
    {
        return await _ctx.SseEventLog
            .Where(x => x.RoomId == roomId && x.Id > lastEventId)
            .OrderBy(x => x.Id)
            .Take(maxEvents)
            .ToListAsync(ct);
    }

    public async Task<long> GetMaxEventIdAsync(CancellationToken ct = default)
    {
        return await _ctx.SseEventLog.MaxAsync(x => (long?)x.Id, ct) ?? 0;
    }

    public async Task CleanupAsync(TimeSpan retention, CancellationToken ct = default)
    {
        var cutoff = DateTimeOffset.UtcNow.Subtract(retention);
        await _ctx.SseEventLog
            .Where(x => x.OccurredAt <= cutoff)
            .ExecuteDeleteAsync(ct);
    }
}

public sealed record SseStreamEvent(long Id, Guid BuildingId, string EventType, Guid? RoomId, string? Payload,
    DateTimeOffset OccurredAt, string? CorrelationId, string? CausationId);
