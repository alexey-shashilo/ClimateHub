using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using ClimateHub.Api.Authorization;
using ClimateHub.Infrastructure.InternalEvents;
using ClimateHub.Modules.Building.Domain.Repositories;
using ClimateHub.Modules.IAM.Domain;
using ClimateHub.SharedKernel.Primitives;
using Microsoft.AspNetCore.Authentication;

namespace ClimateHub.Api.Endpoints;

public static class SseEndpoints
{
    private const int BatchSize = 100;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(30);

    public static void MapSseEndpoints(this WebApplication app)
    {
        app.MapGet("/api/v1/events/environment/{roomId}", async Task<IResult> (
            string roomId, HttpContext context, CancellationToken ct) =>
        {
            if (!TryGetUserId(context, out var userId))
                return Results.Unauthorized();
            if (!Guid.TryParse(roomId, out var id) || id == Guid.Empty)
                return Results.BadRequest(new { code = "INVALID_ROOM_ID" });

            Guid buildingId;
            await using (var scope = context.RequestServices.CreateAsyncScope())
            {
                var room = await scope.ServiceProvider.GetRequiredService<IRoomRepository>()
                    .GetByIdAsync(RoomId.From(id), ct);
                if (room is null)
                    return Results.NotFound();
                buildingId = room.BuildingId.Value;
                if (!await scope.ServiceProvider.GetRequiredService<IBuildingAccessGrantRepository>()
                    .HasAccessAsync(userId, buildingId, ct))
                    return Results.Forbid();
            }

            return await StreamAsync(context, userId, id, buildingId, ct);
        }).RequireAuthorization().RequireRateLimiting(RateLimitingPolicies.SsePolicy);

        app.MapGet("/api/v1/events/all", async Task<IResult> (HttpContext context, CancellationToken ct) =>
        {
            if (!TryGetUserId(context, out var userId))
                return Results.Unauthorized();

            return await StreamAsync(context, userId, null, null, ct);
        }).RequirePermission("sse_subscribe").RequireRateLimiting(RateLimitingPolicies.SsePolicy);
    }

    private static bool TryGetUserId(HttpContext context, out Guid userId)
        => Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out userId) && userId != Guid.Empty;

    private static async Task<IResult> StreamAsync(HttpContext context, Guid userId, Guid? roomId,
        Guid? buildingId, CancellationToken requestAborted)
    {
        var header = context.Request.Headers["Last-Event-ID"];
        long? resumeId = null;
        if (header.Count > 0)
        {
            if (header.Count != 1 || !long.TryParse(header[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                return Results.BadRequest(new { code = "INVALID_LAST_EVENT_ID" });
            resumeId = id;
        }

        // JwtBearer populates ExpiresUtc from the validated token's lifetime.
        var authentication = await context.AuthenticateAsync();
        var expiresAt = authentication.Properties?.ExpiresUtc;
        var remaining = expiresAt - DateTimeOffset.UtcNow;
        if (!authentication.Succeeded || remaining <= TimeSpan.Zero)
            return Results.Unauthorized();

        var applicationStopping = context.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, applicationStopping);
        if (remaining.HasValue)
            lifetime.CancelAfter(remaining.Value);
        var ct = lifetime.Token;
        var response = context.Response;
        try
        {
            long cursor;
            await using (var scope = context.RequestServices.CreateAsyncScope())
            {
                var head = await scope.ServiceProvider.GetRequiredService<SseEventLogRepository>().GetMaxEventIdAsync(ct);
                cursor = Math.Min(resumeId ?? head, head);
            }

            if (expiresAt <= DateTimeOffset.UtcNow)
                return Results.Unauthorized();

            response.ContentType = "text/event-stream";
            response.Headers.CacheControl = "no-cache, no-store";
            response.Headers["X-Accel-Buffering"] = "no";
            // Give new clients the exact live cursor without dispatching a domain event.
            await response.WriteAsync(resumeId.HasValue ? ": connected\n\n" :
                $": connected\nid: {cursor.ToString(CultureInfo.InvariantCulture)}\n\n", ct);
            var lastWrite = Stopwatch.GetTimestamp();

            while (!ct.IsCancellationRequested)
            {
                List<SseStreamEvent> events;
                // Refresh grants and dispose database contexts before writing to a potentially slow client.
                await using (var scope = context.RequestServices.CreateAsyncScope())
                {
                    var access = scope.ServiceProvider.GetRequiredService<IBuildingAccessGrantRepository>();
                    var grants = await access.GetByUserIdAsync(userId, ct);
                    if (buildingId.HasValue && !grants.Any(grant => grant.BuildingId == buildingId.Value))
                        break;

                    var buildingIds = buildingId.HasValue ? [buildingId.Value] : grants.Select(grant => grant.BuildingId).ToArray();
                    events = await scope.ServiceProvider.GetRequiredService<SseEventLogRepository>()
                        .GetScopedEventsAsync(buildingIds, roomId, cursor, BatchSize, ct);
                    // Grants may change during the event query. Do not send that batch on stale grants.
                    if (events.Count > 0)
                    {
                        var currentBuildings = (await access.GetByUserIdAsync(userId, ct))
                            .Select(grant => grant.BuildingId).ToHashSet();
                        if (buildingId.HasValue && !currentBuildings.Contains(buildingId.Value)) break;
                        cursor = events[^1].Id;
                        events.RemoveAll(evt => !currentBuildings.Contains(evt.BuildingId));
                    }
                }

                foreach (var evt in events)
                {
                    if (expiresAt <= DateTimeOffset.UtcNow)
                        return Results.Empty;
                    await response.WriteAsync(FormatEvent(evt, grouped: roomId is null), ct);
                }

                if (events.Count > 0)
                    lastWrite = Stopwatch.GetTimestamp();
                else if (Stopwatch.GetElapsedTime(lastWrite) >= HeartbeatInterval)
                {
                    await response.WriteAsync(": keepalive\n\n", ct);
                    lastWrite = Stopwatch.GetTimestamp();
                }

                if (events.Count < BatchSize)
                    await Task.Delay(PollInterval, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (IOException) when (ct.IsCancellationRequested) { }

        return !response.HasStarted && expiresAt <= DateTimeOffset.UtcNow ? Results.Unauthorized() : Results.Empty;
    }

    private static string FormatEvent(SseStreamEvent evt, bool grouped)
    {
        var eventName = grouped ? GetGroup(evt.EventType) : evt.EventType switch
        {
            "environment.updated" or "environment.state.changed" => "environment.updated",
            // Only names safe to interpolate into the SSE frame go on the event line.
            var type when type.Length > 0 && type.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') => type,
            _ => "event"
        };

        using var data = evt.Payload is null ? null : JsonDocument.Parse(evt.Payload);
        var payload = JsonSerializer.Serialize(new
        {
            type = evt.EventType,
            roomId = evt.RoomId,
            timestamp = evt.OccurredAt,
            correlationId = evt.CorrelationId,
            causationId = evt.CausationId,
            data = data?.RootElement
        });
        return $"id: {evt.Id.ToString(CultureInfo.InvariantCulture)}\nevent: {eventName}\ndata: {payload}\n\n";
    }

    private static string GetGroup(string type)
        => type.StartsWith("need.", StringComparison.Ordinal) ? "need"
            : type.StartsWith("command.", StringComparison.Ordinal) ? "command"
            : type.StartsWith("environment.", StringComparison.Ordinal) ? "environment"
            : "event";
}
