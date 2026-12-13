using ClimateHub.Modules.Needs.Domain;
using ClimateHub.SharedKernel.Primitives;

namespace ClimateHub.Modules.Needs.Domain.Repositories;

public interface IRoomParameterEvaluationStateRepository
{
    Task<RoomParameterEvaluationState?> GetByRoomAndParameterAsync(RoomId roomId, string parameterCode, CancellationToken ct = default);
    Task AddAsync(RoomParameterEvaluationState state, CancellationToken ct = default);
    Task UpdateAsync(RoomParameterEvaluationState state, CancellationToken ct = default);

    /// <summary>
    /// Returns the distinct rooms that currently have an unconfirmed violation candidate
    /// (a persisted <see cref="RoomParameterEvaluationState"/> with a violation timestamp but
    /// no confirmed, active Need). These rooms must be re-evaluated periodically so that a
    /// sustained violation can be confirmed once <c>MinimumViolationDuration</c> elapses —
    /// even when no Need has been created (yet) for that room.
    /// </summary>
    Task<IReadOnlyCollection<RoomId>> GetRoomIdsWithPendingViolationCandidatesAsync(CancellationToken ct = default);
}
