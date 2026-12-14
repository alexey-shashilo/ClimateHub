using System.Text;
using System.Threading.Channels;
using ClimateHub.DeviceGateway.Services;
using ClimateHub.SharedKernel.Configuration;
using MQTTnet;
using MQTTnet.Protocol;
using Microsoft.Extensions.Options;

namespace ClimateHub.DeviceGateway;

public class DeviceGatewayWorker : BackgroundService
{
    private readonly ILogger<DeviceGatewayWorker> _logger;
    private readonly IOptions<MqttOptions> _mqttOptions;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly GatewayRuntimeState _runtimeState;
    private readonly Channel<(string topic, string payload, string type)> _telemetryChannel;
    private IMqttClient? _mqttClient;
    private const int ChannelCapacity = 1000;

    public DeviceGatewayWorker(
        ILogger<DeviceGatewayWorker> logger,
        IOptions<MqttOptions> mqttOptions,
        IServiceScopeFactory scopeFactory,
        GatewayRuntimeState runtimeState)
    {
        _logger = logger;
        _mqttOptions = mqttOptions;
        _scopeFactory = scopeFactory;
        _runtimeState = runtimeState;
        _telemetryChannel = Channel.CreateBounded<(string, string, string)>(new BoundedChannelOptions(ChannelCapacity)
        { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Device Gateway starting");
        _runtimeState.MarkRunning();

        var factory = new MqttClientFactory();
        _mqttClient = factory.CreateMqttClient();

        var builder = new MqttClientOptionsBuilder()
            .WithTcpServer(_mqttOptions.Value.Host, _mqttOptions.Value.Port)
            .WithClientId(_mqttOptions.Value.ClientId ?? "climate-hub-device-gateway")
            .WithProtocolVersion(MQTTnet.Formatter.MqttProtocolVersion.V500)
            .WithCleanStart(false)
            .WithSessionExpiryInterval(86400);
        if (!string.IsNullOrEmpty(_mqttOptions.Value.Username))
            builder.WithCredentials(_mqttOptions.Value.Username, _mqttOptions.Value.Password);
        if (_mqttOptions.Value.UseTls)
            builder.WithTlsOptions(tls => tls.UseTls());
        var options = builder.Build();

        _mqttClient.ConnectedAsync += async e =>
        {
            _logger.LogInformation("Connected: {Result}", e.ConnectResult.ResultCode);
            _runtimeState.MarkMqttConnected();
            await SubscribeAsync(stoppingToken);
        };

        _mqttClient.DisconnectedAsync += e =>
        {
            _logger.LogWarning("Disconnected: {Reason}", e.Reason);
            _runtimeState.MarkMqttDisconnected();
            return Task.CompletedTask;
        };

        _mqttClient.ApplicationMessageReceivedAsync += async e =>
        {
            var topic = e.ApplicationMessage.Topic;
            var payload = Encoding.UTF8.GetString(e.ApplicationMessage.Payload.FirstSpan);

            if (topic.Contains("/telemetry/"))
                _telemetryChannel.Writer.TryWrite((topic, payload, "telemetry"));
            else if (topic.Contains("/command/"))
            {
                e.AutoAcknowledge = false;
                if (await PersistCommandEventAsync(topic, payload, stoppingToken))
                    await e.AcknowledgeAsync(stoppingToken);
            }
        };

        var telemetryTask = ConsumeTelemetryAsync(stoppingToken);
        var connectionTask = MaintainConnectionAsync(options, stoppingToken);

        // Wait for steady state: connected + consumers running. If a consumer faults,
        // surface it through the runtime state so /health/live reports 503.
        try { await Task.WhenAny(telemetryTask, connectionTask).Unwrap(); }
        finally
        {
            _runtimeState.MarkEventLoopEnded();
            _runtimeState.MarkMqttDisconnected();
        }
    }

    private async Task MaintainConnectionAsync(MqttClientOptions options, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        do
        {
            if (!_mqttClient!.IsConnected) await ConnectWithRetryAsync(options, ct);
        } while (await timer.WaitForNextTickAsync(ct));
    }

    private async Task ConsumeTelemetryAsync(CancellationToken ct)
    {
        await foreach (var (topic, payload, _) in _telemetryChannel.Reader.ReadAllAsync(ct))
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var handler = scope.ServiceProvider.GetRequiredService<TelemetryIngestionHandler>();
                await handler.HandleAsync(topic, payload, ct);
            }
            catch (Exception ex) { _logger.LogError(ex, "Telemetry error"); }
        }
    }

    private async Task<bool> PersistCommandEventAsync(string topic, string payload, CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(1);
        while (!ct.IsCancellationRequested && _mqttClient?.IsConnected == true)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var consumer = scope.ServiceProvider.GetRequiredService<CommandEventConsumer>();
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attempt.CancelAfter(TimeSpan.FromSeconds(15));
                await consumer.HandleAsync(topic, payload, attempt.Token);
                return true;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Command event for {Topic} was not persisted; retrying in {Delay}", topic, delay);
                await Task.Delay(delay, ct);
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 10));
            }
        }
        return false;
    }

    private async Task ConnectWithRetryAsync(MqttClientOptions options, CancellationToken ct)
    {
        var delay = _mqttOptions.Value.ReconnectBaseDelayMs;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await _mqttClient!.ConnectAsync(options, ct);
                if (result.ResultCode == MqttClientConnectResultCode.Success) return;
                _logger.LogWarning("MQTT connect returned {Result}", result.ResultCode);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            { _logger.LogWarning(ex, "MQTT connect failed, retrying in {Delay}ms", delay); }
            await Task.Delay(delay, ct);
            delay = Math.Min(delay * 2, _mqttOptions.Value.ReconnectMaxDelayMs);
        }
    }

    private async Task SubscribeAsync(CancellationToken ct)
    {
        if (_mqttClient is null) return;
        var sub = new MqttClientSubscribeOptionsBuilder()
            .WithTopicFilter(f => f.WithTopic("climate-hub/v1/+/+/telemetry/environment").WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce))
            .WithTopicFilter(f => f.WithTopic("climate-hub/v1/+/+/command/ack").WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce))
            .WithTopicFilter(f => f.WithTopic("climate-hub/v1/+/+/command/progress").WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce))
            .WithTopicFilter(f => f.WithTopic("climate-hub/v1/+/+/command/result").WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce))
            .WithTopicFilter(f => f.WithTopic("climate-hub/v1/+/+/command/error").WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce))
            .Build();
        var result = await _mqttClient.SubscribeAsync(sub, ct);
        _logger.LogInformation("Subscribed to telemetry and command topics");
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Device Gateway stopping");
        await base.StopAsync(cancellationToken);
        _telemetryChannel.Writer.TryComplete();
        if (_mqttClient?.IsConnected == true) await _mqttClient.DisconnectAsync(cancellationToken: cancellationToken);
        _mqttClient?.Dispose();
    }
}
