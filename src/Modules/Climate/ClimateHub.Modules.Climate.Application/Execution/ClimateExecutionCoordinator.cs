using ClimateHub.Modules.Climate.Contracts;
using ClimateHub.Modules.Climate.Domain.ClimatePlans;
using ClimateHub.Modules.EngineeringSystems.Contracts;
using ClimateHub.Modules.Environment.Contracts;

namespace ClimateHub.Modules.Climate.Application.Execution;

public class ClimateExecutionCoordinator(IEngineeringSystemsModule engineeringSystems, IRoomPolicyReader policyReader)
{
    internal async Task<CapabilityPlanResultDto?> DispatchAsync(ClimatePlan plan, EngineeringSubPlan subPlan,
        ClimateNeedExecutionScope scope, CancellationToken ct)
    {
        var parameter = subPlan.EngineeringCapabilityCode switch
        {
            "eng.co2.reduce" => "co2",
            "eng.temperature.increase" or "eng.temperature.decrease" => "temperature",
            "eng.humidity.increase" or "eng.humidity.decrease" => "humidity",
            _ => null
        };

        if (parameter is null || subPlan.EngineeringCapabilityCode != scope.CapabilityCode
            || subPlan.PriorityCategory == "Blocked" || plan.CorrelationId is null)
            return null;

        var policy = await policyReader.GetByRoomAsync(plan.RoomId, ct);
        var mode = policy?.GetControlMode(parameter);
        if (!string.Equals(mode, "Automatic", StringComparison.OrdinalIgnoreCase)
            && !(scope.IsManualRequest && string.Equals(mode, "Manual", StringComparison.OrdinalIgnoreCase)))
            return null;

        return await engineeringSystems.PlanAsync(new EngineeringCapabilityRequestDto(
            EngineeringCapabilityRequestId.New(), plan.CorrelationId, plan.BuildingId, plan.RoomId,
            subPlan.EngineeringCapabilityCode, subPlan.PriorityCategory == "High" ? "High" : "Medium",
            1, subPlan.RequestedEffect, null, null, DateTimeOffset.UtcNow, null, null, null,
            $"climate:{plan.Id}:{subPlan.Id}"), ct);
    }
}
