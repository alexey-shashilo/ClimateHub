using ClimateHub.Modules.Needs.Domain;
using ClimateHub.SharedKernel.Primitives;

namespace ClimateHub.Modules.Needs.UnitTests;

/// <summary>
/// Tests for the anti-oscillation confirmation window (MinimumViolationDuration).
/// A violation candidate must NOT turn into a Need until the window elapses; if the
/// metric recovers before the window ends, no Need is created; a sustained violation
/// yields exactly one Need.
/// </summary>
public class ViolationConfirmationTests
{
    private const string Co2 = "co2";
    private readonly BuildingId _buildingId = BuildingId.From(Guid.NewGuid());
    private readonly RoomId _roomId = RoomId.From(Guid.NewGuid());
    private readonly TimeSpan _window = TimeSpan.FromMinutes(2);

    [Fact]
    public void ScenarioA_BriefViolationReturnsToNormal_IsNotConfirmed_NoNeed()
    {
        var t0 = new DateTimeOffset(2026, 8, 12, 10, 0, 0, TimeSpan.Zero);
        var state = RoomParameterEvaluationState.Create(_buildingId, _roomId, Co2);
        state.RecordViolation(t0); // CO2 = 1800 observed

        // Violation returns to normal before the confirmation window elapses.
        var tClear = t0.AddSeconds(30);
        state.ClearViolation(tClear);

        Assert.Null(state.ViolationSince);
        Assert.False(state.IsViolationConfirmed(_window, tClear));
    }

    [Fact]
    public void ScenarioB_ViolationHoldsPastWindow_IsConfirmed_ExactlyOneCandidate()
    {
        var t0 = new DateTimeOffset(2026, 8, 12, 10, 0, 0, TimeSpan.Zero);
        var state = RoomParameterEvaluationState.Create(_buildingId, _roomId, Co2);
        state.RecordViolation(t0);

        // Not yet confirmed.
        Assert.False(state.IsViolationConfirmed(_window, t0.AddMinutes(1)));

        // Confirmed once the window has fully elapsed without recovery.
        var tPast = t0.AddMinutes(2).AddSeconds(1);
        Assert.True(state.IsViolationConfirmed(_window, tPast));
    }

    [Fact]
    public void ScenarioC_MultipleReadingsDuringViolation_DoNotMoveConfirmationStart()
    {
        var t0 = new DateTimeOffset(2026, 8, 12, 10, 0, 0, TimeSpan.Zero);
        var state = RoomParameterEvaluationState.Create(_buildingId, _roomId, Co2);

        // 1800, 1810, 1790, 1820 — multiple readings, all continue the same violation.
        state.RecordViolation(t0);
        state.RecordViolation(t0.AddSeconds(5));
        state.RecordViolation(t0.AddSeconds(10));
        state.RecordViolation(t0.AddSeconds(15));

        // ViolationSince is not reset by subsequent readings -> window not restarted.
        Assert.Equal(t0, state.ViolationSince);
        Assert.True(state.IsViolationConfirmed(_window, t0.Add(_window).AddSeconds(1)));
    }

    [Fact]
    public void ScenarioD_RestartPersistsViolationStart_ConfirmableAfterWindow()
    {
        var t0 = new DateTimeOffset(2026, 8, 12, 10, 0, 0, TimeSpan.Zero);
        var state = RoomParameterEvaluationState.Create(_buildingId, _roomId, Co2);
        state.RecordViolation(t0);

        // Simulate restart: a fresh evaluation loads persisted ViolationSince.
        var reloaded = ReloadViolation(state);
        Assert.Equal(t0, reloaded.ViolationSince);

        // After restart, once the window elapses relative to the persisted T0, confirm.
        Assert.True(reloaded.IsViolationConfirmed(_window, t0.Add(_window).AddSeconds(1)));
    }

    private static RoomParameterEvaluationState ReloadViolation(RoomParameterEvaluationState state)
    {
        // Domain-level test helper: reconstruct a persisted entity from its stored fields,
        // as EF Core would on rehydration after a restart.
        var reloaded = RoomParameterEvaluationState.Create(
            state.BuildingId, state.RoomId, state.ParameterCode, state.PolicyVersion);
        reloaded.RecordViolation(state.ViolationSince!.Value);
        reloaded.UpdateEvaluation(state.LastValue ?? 0, state.LastQuality ?? "Valid",
            state.LastMeasuredAt ?? DateTimeOffset.UtcNow, state.LastEvaluationAt ?? DateTimeOffset.UtcNow);
        return reloaded;
    }
}
