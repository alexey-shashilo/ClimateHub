using ClimateHub.Modules.Climate.Domain.ClimateGoals;
using ClimateHub.Modules.Climate.Domain.Repositories;
using ClimateHub.Modules.Environment.Contracts;
using ClimateHub.Modules.Needs.Contracts;
using ClimateHub.SharedKernel.Primitives;

namespace ClimateHub.Modules.Climate.Application.GoalPlanning;

public class GoalPlanner
{
    private readonly IRoomEnvironmentStateReader _envReader;
    private readonly IRoomPolicyReader _policyReader;
    private readonly IRoomBuildingResolver _roomBuildingResolver;
    private readonly IClimateGoalRepository _goalRepo;

    public GoalPlanner(IRoomEnvironmentStateReader envReader, IRoomPolicyReader policyReader,
        IRoomBuildingResolver roomBuildingResolver, IClimateGoalRepository goalRepo)
    {
        _envReader = envReader;
        _policyReader = policyReader;
        _roomBuildingResolver = roomBuildingResolver;
        _goalRepo = goalRepo;
    }

    public async Task<ClimateGoal> CreateOrUpdateGoalAsync(RoomId roomId,
        StrategyProfile profile = StrategyProfile.Comfort,
        CancellationToken ct = default)
    {
        var existing = await _goalRepo.GetByRoomAsync(roomId, ct);
        if (existing?.ActiveClimatePlanId is not null)
            return existing;

        var buildingId = await _roomBuildingResolver.ResolveBuildingIdAsync(roomId, ct);
        if (buildingId is null)
            throw new InvalidOperationException($"No building found for room {roomId}");

        var parameters = await _envReader.GetParametersAsync(roomId, ct);
        var policy = await _policyReader.GetByRoomAsync(roomId, ct);

        var (temp, tempMin, tempMax) = GetTemperatureTargets(profile, policy);
        var (hum, humMin, humMax) = GetHumidityTargets(profile, policy);
        var (co2, co2Max) = GetCo2Targets(profile, policy);
        var illuminance = GetIlluminanceTarget(profile, policy);

        var goal = existing ?? ClimateGoal.Create(
            buildingId.Value, roomId,
            temp, tempMin, tempMax,
            hum, humMin, humMax,
            co2, co2Max, illuminance,
            profile);

        if (existing is not null)
        {
            goal.UpdateTargets(tempMin, tempMax, humMin, humMax, co2Max, profile);
            goal.UpdatePreferredTargets(temp, hum, co2, illuminance);
        }

        double? Read(string parameter) => parameters.FirstOrDefault(p => p.Parameter == parameter
            && p.Value is double value && double.IsFinite(value)
            && p.Quality is not ("sensorError" or "rejected" or "unknown"))?.Value;

        goal.UpdateCurrentConditions(Read("temperature"), Read("humidity"), Read("co2"), null);

        if (existing is null)
            await _goalRepo.AddAsync(goal, ct);
        else
            await _goalRepo.UpdateAsync(goal, ct);
        return goal;
    }

    private static (double target, double min, double max) GetTemperatureTargets(
        StrategyProfile profile, RoomPolicyDto? policy) => profile switch
        {
            StrategyProfile.EnergySaving => (19, 18, 24),
            StrategyProfile.Night => (18, 17, 22),
            StrategyProfile.Away => (16, 15, 28),
            StrategyProfile.Sleep => (20, 19, 23),
            StrategyProfile.Vacation => (14, 12, 30),
            _ => (policy?.TemperaturePreferred ?? 23,
                  policy?.TemperatureMin ?? 20,
                  policy?.TemperatureMax ?? 26)
        };

    private static (double target, double min, double max) GetHumidityTargets(
        StrategyProfile profile, RoomPolicyDto? policy) => profile switch
        {
            StrategyProfile.EnergySaving => (45, 30, 60),
            _ => (policy?.HumidityPreferred ?? 45,
                  policy?.HumidityMin ?? 30,
                  policy?.HumidityMax ?? 60)
        };

    private static (double target, double max) GetCo2Targets(
        StrategyProfile profile, RoomPolicyDto? policy) => profile switch
        {
            StrategyProfile.MaximumAirQuality => (400, 800),
            StrategyProfile.Sleep => (500, 800),
            _ => (policy?.Co2Preferred ?? 600,
                  policy?.Co2Max ?? 1000)
        };

    private static double GetIlluminanceTarget(StrategyProfile profile, RoomPolicyDto? policy) => profile switch
    {
        StrategyProfile.Night => 0,
        StrategyProfile.Sleep => 0,
        _ => policy?.IlluminancePreferred ?? 500
    };
}
