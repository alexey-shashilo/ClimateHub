using ClimateHub.SharedKernel.Primitives;
using Microsoft.EntityFrameworkCore;

namespace ClimateHub.Modules.Environment.Infrastructure.Repositories;

public class RoomEnvironmentStateRepository(EnvironmentDbContext context) : IRoomEnvironmentStateRepository
{
    public async Task<IReadOnlyCollection<RoomParameterEntity>> GetParametersAsync(RoomId roomId, CancellationToken cancellationToken = default)
    {
        return await context.RoomParameters
            .Where(p => p.RoomId == roomId)
            .AsNoTracking()
            .ToListAsync(cancellationToken);
    }

    public async Task<bool> TryUpsertLatestParameterAsync(RoomParameterEntity entity, CancellationToken cancellationToken = default)
    {
        // PostgreSQL evaluates the timestamp guard after locking the conflicting row.
        var affected = await context.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO environment.room_parameters AS current_state
                ("RoomId", "Parameter", "Value", "Unit", "MeasuredAt", "ReceivedAt", "Quality", "SourceDeviceId")
            VALUES ({entity.RoomId.Value}, {entity.Parameter}, {entity.Value}, {entity.Unit},
                {entity.MeasuredAt}, {entity.ReceivedAt}, {entity.Quality}, {entity.SourceDeviceId?.Value})
            ON CONFLICT ("RoomId", "Parameter") DO UPDATE SET
                "Value" = EXCLUDED."Value", "Unit" = EXCLUDED."Unit", "MeasuredAt" = EXCLUDED."MeasuredAt",
                "ReceivedAt" = EXCLUDED."ReceivedAt", "Quality" = EXCLUDED."Quality", "SourceDeviceId" = EXCLUDED."SourceDeviceId"
            WHERE current_state."MeasuredAt" IS NULL OR EXCLUDED."MeasuredAt" > current_state."MeasuredAt"
            """, cancellationToken);
        return affected == 1;
    }
}
