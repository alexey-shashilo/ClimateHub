using System.Threading;

namespace ClimateHub.DeviceGateway;

/// <summary>
/// Tracks lifecycle state of the Device Gateway that is surfaced through the
/// /health/live and /health/ready endpoints. Values are only ever mutated by the
/// <see cref="DeviceGatewayWorker"/> so they can be read lock-free.
/// </summary>
public sealed class GatewayRuntimeState
{
    private int _eventLoopFaulted;
    private int _running;

    /// <summary>True once the worker has started and reached its steady-state loop.</summary>
    public bool Running => Interlocked.CompareExchange(ref _running, 0, 0) == 1;

    /// <summary>True when MQTT is currently connected.</summary>
    public bool MqttConnected { get; private set; }

    /// <summary>Timestamp of the last successful MQTT connection, if any.</summary>
    public DateTimeOffset? LastMqttConnectedAt { get; private set; }

    public void MarkRunning() => Interlocked.Exchange(ref _running, 1);

    public void MarkMqttConnected()
    {
        MqttConnected = true;
        LastMqttConnectedAt = DateTimeOffset.UtcNow;
    }

    public void MarkMqttDisconnected() => MqttConnected = false;

    /// <summary>Marks that the background event loop ended (normally or faulted).</summary>
    public void MarkEventLoopEnded() => Interlocked.Exchange(ref _eventLoopFaulted, 1);

    /// <summary>Liveness: process is running and the event loop has not ended.</summary>
    public bool IsAlive => Interlocked.CompareExchange(ref _eventLoopFaulted, 0, 0) == 0 && Running;
}
