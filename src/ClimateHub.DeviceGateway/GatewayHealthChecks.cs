using ClimateHub.Modules.Building.Infrastructure;
using ClimateHub.Modules.Commands.Infrastructure;
using ClimateHub.Modules.Devices.Infrastructure;
using ClimateHub.Modules.Environment.Infrastructure;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace ClimateHub.DeviceGateway;

/// <summary>
/// Liveness: 200 only while the process is up and the background event loop has
/// not ended. Does not probe any external dependency.
/// </summary>
public sealed class GatewayLivenessHealthCheck(GatewayRuntimeState state) : IHealthCheck
{
    private readonly GatewayRuntimeState _state = state ?? throw new ArgumentNullException(nameof(state));

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        // The gateway is considered live once the worker has started AND the event
        // loop is still running. External dependencies are deliberately not probed.
        return Task.FromResult(_state.IsAlive
            ? HealthCheckResult.Healthy("Device gateway is alive")
            : HealthCheckResult.Unhealthy("Device gateway event loop is not running"));
    }
}

/// <summary>
/// Readiness: 200 only when the gateway is able to perform its function — the event
/// loop is running, PostgreSQL is reachable and MQTT is connected.
/// </summary>
public sealed class GatewayReadinessHealthCheck(
    GatewayRuntimeState state,
    IServiceScopeFactory scopeFactory) : IHealthCheck
{
    private readonly GatewayRuntimeState _state = state ?? throw new ArgumentNullException(nameof(state));
    private readonly IServiceScopeFactory _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        if (_state.IsAlive == false || !_state.MqttConnected)
        {
            return HealthCheckResult.Unhealthy(
                $"Device gateway not ready (running={_state.Running}, mqtt={_state.MqttConnected})");
        }

        // PostgreSQL must be reachable for the gateway to ingest telemetry.
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var envCtx = scope.ServiceProvider.GetRequiredService<EnvironmentDbContext>();
            await envCtx.Database.CanConnectAsync(ct);
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("PostgreSQL is not reachable", ex);
        }

        return HealthCheckResult.Healthy("Device gateway is ready");
    }
}
