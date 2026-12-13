using System.Text;
using ClimateHub.DeviceGateway;
using ClimateHub.DeviceGateway.Services;
using ClimateHub.Infrastructure.Configuration;
using ClimateHub.Modules.Building.Infrastructure;
using ClimateHub.Modules.Commands.Infrastructure;
using ClimateHub.Modules.Devices.Infrastructure;
using ClimateHub.Modules.Environment.Infrastructure;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;

namespace ClimateHub.DeploymentVerificationTests;

/// <summary>
/// Production-equivalent bootstrap test. Proves deployment is self-consistent:
/// a standalone migrator runs against a clean PostgreSQL (exit 0), all runtime schemas are
/// materialized, the second migrator run is idempotent, the API starts, and the Device Gateway
/// exposes working /health/live and /health/ready endpoints.
/// </summary>
[Collection("Docker")]
public class ProductionBootstrapTests : IAsyncLifetime
{
    private readonly IContainer _postgres;
    private readonly IContainer _mqtt;
    private string _connString = "";
    private string _mqttHost = "localhost";
    private int _mqttPort;

    public ProductionBootstrapTests()
    {
        _postgres = new ContainerBuilder()
            .WithImage("postgres:17-alpine").WithPortBinding(5432, true)
            .WithEnvironment("POSTGRES_DB", "climate_hub_bootstrap")
            .WithEnvironment("POSTGRES_USER", "climate_hub")
            .WithEnvironment("POSTGRES_PASSWORD", "climate_hub_bootstrap")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilPortIsAvailable(5432)).Build();

        _mqtt = new ContainerBuilder()
            .WithImage("eclipse-mosquitto:2.0.20").WithPortBinding(1883, true)
            .WithResourceMapping(Encoding.UTF8.GetBytes("listener 1883\nprotocol mqtt\nallow_anonymous true\npersistence false\nlog_dest stdout"), "/mosquitto/config/mosquitto.conf")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilPortIsAvailable(1883)).Build();
    }

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        await _mqtt.StartAsync();
        var hostPort = _postgres.GetMappedPublicPort(5432);
        _connString = $"Host={_postgres.Hostname};Port={hostPort};Database=climate_hub_bootstrap;Username=climate_hub;Password=climate_hub_bootstrap;";
        _mqttHost = _mqtt.Hostname ?? "localhost";
        _mqttPort = _mqtt.GetMappedPublicPort(1883);

        // Mirror the deployment: the API and Gateway app resolve Postgres via environment.
        System.Environment.SetEnvironmentVariable("Postgres__ConnectionString", _connString);
        System.Environment.SetEnvironmentVariable("Mqtt__Host", _mqttHost);
        System.Environment.SetEnvironmentVariable("Mqtt__Port", _mqttPort.ToString());
    }

    public async Task DisposeAsync()
    {
        await _mqtt.DisposeAsync();
        await _postgres.DisposeAsync();
        System.Environment.SetEnvironmentVariable("Postgres__ConnectionString", null);
        System.Environment.SetEnvironmentVariable("Mqtt__Host", null);
        System.Environment.SetEnvironmentVariable("Mqtt__Port", null);
    }

    [Fact]
    public async Task CleanDatabase_MigratorIdempotent_ApiAndGatewayBecomeHealthy()
    {
        // 1. Clean database — no runtime tables yet.
        var before = await GetTableNames();
        Assert.DoesNotContain("needs.needs", before);
        Assert.DoesNotContain("building.buildings", before);

        // 2. First migrator run (standalone ClimateHub.Migrator path). Exit 0 on success.
        await ClimateHub.Migrator.MigrationRunner.ApplyAllAsync(_connString);

        // 3. All required runtime schemas/tables exist.
        var after = await GetTableNames();
        foreach (var expected in RequiredTables)
            Assert.Contains(expected, after);

        // 4. Re-running is idempotent and also succeeds.
        await ClimateHub.Migrator.MigrationRunner.ApplyAllAsync(_connString);

        // 5. API starts after migrations.
        using var api = new BootstrapApiFactory(_connString, _mqttHost, _mqttPort);
        api.Start();
        var apiLive = await api.Client.GetAsync("/health/live");
        Assert.Equal(System.Net.HttpStatusCode.OK, apiLive.StatusCode);

        // 6. Gateway starts and /health/live is 200.
        await using var gateway = new BootstrapGatewayHarness(_connString, _mqttHost, _mqttPort);
        await gateway.StartAsync();
        var gatewayLive = await gateway.Client.GetAsync("/health/live");
        Assert.Equal(System.Net.HttpStatusCode.OK, gatewayLive.StatusCode);

        // 7. Gateway /health/ready becomes 200 once dependencies (Postgres + MQTT) are connected.
        // Verify the broker is reachable from this host first (diagnostic).
        var mqttOk = await CanConnectMqtt(_mqttHost, _mqttPort);
        Assert.True(mqttOk, $"MQTT broker not reachable at {_mqttHost}:{_mqttPort}");

        var ready = System.Net.HttpStatusCode.ServiceUnavailable;
        string? lastBody = null;
        for (var i = 0; i < 90 && ready != System.Net.HttpStatusCode.OK; i++)
        {
            var resp = await gateway.Client.GetAsync("/health/ready");
            ready = resp.StatusCode;
            if (ready != System.Net.HttpStatusCode.OK)
            {
                lastBody = await resp.Content.ReadAsStringAsync();
                await Task.Delay(1000);
            }
        }
        Assert.Equal(System.Net.HttpStatusCode.OK, ready);
    }

    private async Task<List<string>> GetTableNames()
    {
        await using var conn = new NpgsqlConnection(_connString);
        await conn.OpenAsync();
        var tables = new List<string>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT table_schema || '.' || table_name
            FROM information_schema.tables
            WHERE table_type = 'BASE TABLE'
              AND table_schema NOT IN ('pg_catalog', 'information_schema')
            ORDER BY table_schema, table_name
            """;
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) tables.Add(reader.GetString(0));
        return tables;
    }

    private static async Task<bool> CanConnectMqtt(string host, int port)
    {
        try
        {
            var factory = new MQTTnet.MqttClientFactory();
            var client = factory.CreateMqttClient();
            var result = await client.ConnectAsync(new MQTTnet.MqttClientOptionsBuilder()
                .WithTcpServer(host, port).WithClientId($"bootstrap-mqtt-check-{Guid.NewGuid():N}"[..20])
                .WithCleanSession().Build());
            var ok = result.ResultCode == MQTTnet.MqttClientConnectResultCode.Success;
            if (ok) await client.DisconnectAsync(new MQTTnet.MqttClientDisconnectOptions());
            client.Dispose();
            return ok;
        }
        catch
        {
            return false;
        }
    }

    private static readonly string[] RequiredTables =
    {
        "building.buildings", "device.devices", "environment.room_parameters",
        "needs.needs", "needs.room_parameter_evaluation_states",
        "engineering.engineering_systems", "climate.climate_plans",
        "command.commands", "platform.internal_event_outbox", "iam.users", "audit.audit_events"
    };
}

/// <summary>Starts the real API app (via WebApplicationFactory) after migrations.</summary>
internal sealed class BootstrapApiFactory : WebApplicationFactory<Program>, IAsyncDisposable
{
    private readonly string _connString;
    private readonly string _mqttHost;
    private readonly int _mqttPort;
    public HttpClient Client { get; private set; } = null!;

    public BootstrapApiFactory(string connString, string mqttHost, int mqttPort)
    {
        _connString = connString;
        _mqttHost = mqttHost;
        _mqttPort = mqttPort;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Test");
        builder.ConfigureAppConfiguration((_, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Postgres:ConnectionString"] = _connString,
                ["Mqtt:Host"] = _mqttHost,
                ["Mqtt:Port"] = _mqttPort.ToString(),
                ["Mqtt:ClientId"] = "bootstrap-api",
                ["Jwt:SigningKey"] = "test-signing-key-that-is-at-least-32-characters-long",
                ["Jwt:Issuer"] = "ClimateHub",
                ["Jwt:Audience"] = "ClimateHub.Api",
            });
        });
    }

    public void Start() => Client = CreateClient();
    public override async ValueTask DisposeAsync()
    {
        Client?.Dispose();
        await base.DisposeAsync();
    }
}

/// <summary>Starts a gateway host equivalent to the production Device Gateway (WebApplication).</summary>
internal sealed class BootstrapGatewayHarness(string connString, string mqttHost, int mqttPort) : IAsyncDisposable
{
    private WebApplication? _app;
    public HttpClient Client { get; private set; } = null!;

    public async Task StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Environment.EnvironmentName = "Test";
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Postgres:ConnectionString"] = connString,
            ["Mqtt:Host"] = mqttHost,
            ["Mqtt:Port"] = mqttPort.ToString(),
            ["Mqtt:ClientId"] = "bootstrap-gateway",
            ["Mqtt:ReconnectBaseDelayMs"] = "500",
            ["Mqtt:ReconnectMaxDelayMs"] = "2000",
            ["Urls"] = "http://127.0.0.1:0",
        });

        builder.Services.AddClimateHubInfrastructure();
        builder.Services.AddBuildingModule(connString);
        builder.Services.AddDevicesModule(connString);
        builder.Services.AddEnvironmentModule(connString);
        builder.Services.AddCommandsModule(connString, runWorkers: false);
        builder.Services.AddScoped<TelemetryIngestionHandler>();
        builder.Services.AddScoped<CommandEventConsumer>();
        builder.Services.AddSingleton<GatewayRuntimeState>();
        builder.Services.AddHostedService<DeviceGatewayWorker>();

        builder.Services.AddHealthChecks()
            .AddCheck<GatewayLivenessHealthCheck>("gateway_liveness", tags: ["live"])
            .AddCheck<GatewayReadinessHealthCheck>("gateway_readiness", tags: ["ready"]);

        _app = builder.Build();
        _app.MapGet("/health/live", async (HealthCheckService h) =>
        {
            var r = await h.CheckHealthAsync(c => c.Tags.Contains("live"));
            return r.Status == HealthStatus.Healthy ? Results.Ok(new { status = "healthy" }) : Results.Json(new { status = "unhealthy" }, statusCode: 503);
        });
        _app.MapGet("/health/ready", async (HealthCheckService h) =>
        {
            var r = await h.CheckHealthAsync(c => c.Tags.Contains("ready"));
            return r.Status == HealthStatus.Healthy ? Results.Ok(new { status = "healthy" }) : Results.Json(new { status = "unhealthy" }, statusCode: 503);
        });

        await _app.StartAsync();
        Client = new HttpClient { BaseAddress = new Uri(_app.Urls.First(u => u.StartsWith("http://"))) };
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null) await _app.StopAsync();
        Client?.Dispose();
    }
}
