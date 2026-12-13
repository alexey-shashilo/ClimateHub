using System.Text;
using System.Diagnostics;
using ClimateHub.Modules.Commands.Domain.Repositories;
using MQTTnet;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ClimateHub.SharedKernel.Configuration;

namespace ClimateHub.Modules.Commands.Infrastructure;

public class CommandOutboxWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<CommandOutboxWorker> _logger;
    private readonly Microsoft.Extensions.Options.IOptions<MqttOptions> _mqttOptions;
    private IMqttClient? _mqttClient;
    private long _lastSuccessfulScan;

    public bool IsReady => ExecuteTask is { IsCompleted: false } && _mqttClient?.IsConnected == true
        && Volatile.Read(ref _lastSuccessfulScan) is var last && last != 0
        && Stopwatch.GetElapsedTime(last) < TimeSpan.FromSeconds(30);

    public CommandOutboxWorker(IServiceScopeFactory scopeFactory, ILogger<CommandOutboxWorker> logger,
        Microsoft.Extensions.Options.IOptions<MqttOptions> mqttOptions)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _mqttOptions = mqttOptions;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("CommandOutboxWorker started");

        var factory = new MqttClientFactory();
        _mqttClient = factory.CreateMqttClient();
        var builder = new MqttClientOptionsBuilder()
            .WithTcpServer(_mqttOptions.Value.Host, _mqttOptions.Value.Port)
            .WithClientId($"{_mqttOptions.Value.ClientId ?? "climate-hub"}-command-outbox")
            .WithProtocolVersion(MQTTnet.Formatter.MqttProtocolVersion.V500)
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(10))
            .WithCleanSession();
        if (!string.IsNullOrEmpty(_mqttOptions.Value.Username))
            builder.WithCredentials(_mqttOptions.Value.Username, _mqttOptions.Value.Password);
        if (_mqttOptions.Value.UseTls)
            builder.WithTlsOptions(tls => tls.UseTls());
        var opts = builder.Build();

        await ConnectWithRetryAsync(opts, stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var outboxRepo = scope.ServiceProvider.GetRequiredService<ICommandOutboxRepository>();

                if (!_mqttClient!.IsConnected)
                    await ConnectWithRetryAsync(opts, stoppingToken);

                await outboxRepo.RecoverStuckAsync(TimeSpan.FromMinutes(5), stoppingToken);
                var pending = await outboxRepo.GetPendingAsync(20, stoppingToken);

                foreach (var item in pending)
                {
                    if (stoppingToken.IsCancellationRequested) break;
                    try
                    {
                        var acquired = await outboxRepo.TryAcquireAsync(item.Id, stoppingToken);
                        if (!acquired) continue;

                        var msg = new MqttApplicationMessageBuilder()
                            .WithTopic(item.Topic)
                            .WithPayload(Encoding.UTF8.GetBytes(item.Payload))
                            .WithQualityOfServiceLevel(MQTTnet.Protocol.MqttQualityOfServiceLevel.AtLeastOnce)
                            .Build();

                        using var publishTimeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                        publishTimeout.CancelAfter(TimeSpan.FromSeconds(15));
                        var result = await _mqttClient.PublishAsync(msg, publishTimeout.Token);
                        if (result.IsSuccess)
                            await outboxRepo.MarkPublishedAsync(item.Id, stoppingToken);
                        else
                            await outboxRepo.MarkRetryableAsync(item.Id, "PUBLISH_FAILED", TimeSpan.FromSeconds(5), stoppingToken);
                    }
                    catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                    {
                        _logger.LogWarning(ex, "Command outbox publish failed for item {Id}", item.Id);
                        await outboxRepo.MarkRetryableAsync(item.Id, "PUBLISH_EXCEPTION", TimeSpan.FromSeconds(5), stoppingToken);
                    }
                }
                Volatile.Write(ref _lastSuccessfulScan, Stopwatch.GetTimestamp());
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                Volatile.Write(ref _lastSuccessfulScan, 0);
                _logger.LogError(ex, "CommandOutboxWorker error");
            }

            await Task.Delay(2000, stoppingToken);
        }
    }

    private async Task ConnectWithRetryAsync(MqttClientOptions opts, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { var r = await _mqttClient!.ConnectAsync(opts, ct); if (r.ResultCode == MqttClientConnectResultCode.Success) return; }
            catch { _logger.LogWarning("MQTT connect failed, retrying…"); }
            await Task.Delay(3000, ct);
        }
    }
}
