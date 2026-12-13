using System.Data.Common;
using ClimateHub.Modules.Commands.Domain;
using ClimateHub.Modules.Commands.Infrastructure.Repositories;
using ClimateHub.Modules.Environment.Domain;
using Npgsql;

namespace ClimateHub.Api;

internal sealed class RoomCommandDispatchPolicy : ICommandDispatchPolicy
{
    public async Task<bool> AllowsAsync(Command command, DbTransaction transaction, CancellationToken ct)
    {
        // Need-driven commands are correlated to a persisted Need. Direct commands and safety stops are not.
        if (command.CreatedBy is not ("system:engineering-systems" or "system:engineering-systems:hvac")
            || command.CorrelationId is null)
            return true;

        if (!Guid.TryParse(command.CorrelationId, out var needId) || command.RoomId is not { } roomId)
            return false;

        // Keep the policy row locked until the dispatch claim commits, so a policy update and claim are ordered.
        await using var query = (NpgsqlCommand)transaction.Connection!.CreateCommand();
        query.Transaction = (NpgsqlTransaction)transaction;
        query.CommandText = """
            SELECT n."Mode", CASE n."SourceParameterCode"
                WHEN 'co2' THEN p."Co2Mode"
                WHEN 'temperature' THEN p."TemperatureMode"
                WHEN 'humidity' THEN p."HumidityMode"
                WHEN 'illuminance' THEN p."IlluminanceMode"
            END
            FROM needs.needs n JOIN environment.room_policies p ON p."Id" = n."RoomId"
            WHERE n."Id" = @needId AND n."RoomId" = @roomId AND n."BuildingId" = @buildingId
            FOR SHARE OF p
            """;
        query.Parameters.AddWithValue("needId", needId);
        query.Parameters.AddWithValue("roomId", roomId.Value);
        query.Parameters.AddWithValue("buildingId", command.BuildingId.Value);
        await using var reader = await query.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct) || await reader.IsDBNullAsync(1, ct)) return false;
        var currentMode = (PolicyControlMode)reader.GetInt32(1);
        return currentMode == PolicyControlMode.Automatic
            || (currentMode == PolicyControlMode.Manual && reader.GetString(0) == "Manual");
    }
}
