using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using ClimateHub.Infrastructure.InternalEvents;
using ClimateHub.Migrator;
using ClimateHub.Modules.Climate.Contracts;
using ClimateHub.Modules.Climate.Domain.ClimatePlans;
using ClimateHub.Modules.Climate.Domain.Repositories;
using ClimateHub.Modules.EngineeringSystems.Application;
using ClimateHub.Modules.EngineeringSystems.Domain;
using ClimateHub.Modules.EngineeringSystems.Domain.Repositories;
using ClimateHub.Modules.IAM.Domain;
using ClimateHub.Modules.Needs.Domain;
using ClimateHub.Modules.Needs.Domain.Repositories;
using ClimateHub.SharedKernel.Primitives;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using Testcontainers.PostgreSql;

namespace ClimateHub.RuntimeRecoveryTests;

public class RuntimeRecoveryFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder().WithImage("postgres:17-alpine").Build();
    private readonly IContainer _mqtt = new ContainerBuilder()
        .WithImage("eclipse-mosquitto:2.0.20")
        .WithCommand("sh", "-c", "mosquitto -c /mosquitto/config/mosquitto.conf & wait")
        .WithPortBinding(1883, true)
        .WithResourceMapping(Encoding.UTF8.GetBytes("listener 1883\nallow_anonymous true\n"),
            "/mosquitto/config/mosquitto.conf")
        .WithWaitStrategy(Wait.ForUnixContainer().UntilPortIsAvailable(1883))
        .Build();

    public string ConnectionString => _postgres.GetConnectionString();
    public string MqttHost => _mqtt.Hostname;
    public int MqttPort => _mqtt.GetMappedPublicPort(1883);
    public async Task SetBrokerResponsiveAsync(bool responsive)
    {
        // Suspend the broker without releasing its dynamically assigned host port.
        var result = await _mqtt.ExecAsync(["sh", "-c", responsive ? "kill -CONT $(pidof mosquitto)" : "kill -STOP $(pidof mosquitto)"]);
        Assert.Equal(0, result.ExitCode);
    }

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_postgres.StartAsync(), _mqtt.StartAsync());
        await MigrationRunner.ApplyAllAsync(ConnectionString);
    }

    public async Task DisposeAsync() => await Task.WhenAll(
        _postgres.DisposeAsync().AsTask(), _mqtt.DisposeAsync().AsTask());
}

public class RuntimeRestartRecoveryTests(RuntimeRecoveryFixture fixture) : IClassFixture<RuntimeRecoveryFixture>
{
    private readonly Guid _userId = Guid.NewGuid();
    private ApiHost CreateHost1() => new(fixture, _userId, $"recovery-{_userId:N}-1");
    private ApiHost CreateHost2() => new(fixture, _userId, $"recovery-{_userId:N}-2");

    private sealed class ApiHost(RuntimeRecoveryFixture fixture, Guid userId, string clientId) : WebApplicationFactory<Program>
    {
        private const string SigningKey = "test-signing-key-that-is-at-least-32-characters-long";

        public HttpClient CreateClientWithAuth()
        {
            var client = CreateClient();
            client.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", GenerateToken());
            return client;
        }

        protected override IHost CreateHost(IHostBuilder builder)
        {
            // The deferred host passes host configuration as entry-point arguments. The API
            // reads Postgres configuration before Build(), so ConfigureAppConfiguration is too late.
            builder.ConfigureHostConfiguration(config => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Postgres:ConnectionString"] = fixture.ConnectionString,
                ["Mqtt:Host"] = fixture.MqttHost,
                ["Mqtt:Port"] = fixture.MqttPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["Mqtt:ClientId"] = clientId,
                ["Jwt:SigningKey"] = SigningKey,
                ["Jwt:Issuer"] = "ClimateHub",
                ["Jwt:Audience"] = "ClimateHub.Api",
                ["Serilog:MinimumLevel:Default"] = "Warning",
            }));
            return base.CreateHost(builder);
        }

        private string GenerateToken()
        {
            var permissions = new[]
            {
                "building_configure", "device_configure", "device_register", "environment_read", "need_read",
                "engineering_read", "engineering_configure", "command_read", "command_create"
            };
            var claims = permissions.Select(p => new Claim("permission", p))
                .Prepend(new Claim(ClaimTypes.NameIdentifier, userId.ToString()));
            var token = new JwtSecurityToken(
                issuer: "ClimateHub", audience: "ClimateHub.Api",
                claims: claims, expires: DateTime.UtcNow.AddHours(2),
                signingCredentials: new SigningCredentials(JwtSecurityKeys.Create(SigningKey), SecurityAlgorithms.HmacSha256));
            return new JwtSecurityTokenHandler().WriteToken(token);
        }
    }

    private static async Task<JsonElement> ReadSuccessAsync(HttpResponseMessage response)
    {
        using (response)
        {
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, $"{response.RequestMessage?.RequestUri}: {(int)response.StatusCode} {body}");
            return JsonSerializer.Deserialize<JsonElement>(body);
        }
    }

    private static async Task<Guid> CreateBuildingAsync(HttpClient client) =>
        (await ReadSuccessAsync(await client.PostAsJsonAsync("/api/v1/buildings",
            new { name = $"REC-{Guid.NewGuid():N}"[..15] }))).GetProperty("id").GetGuid();

    private static async Task<(Guid BuildingId, Guid RoomId)> CreateRoomAsync(HttpClient client)
    {
        var buildingId = await CreateBuildingAsync(client);
        var floorId = (await ReadSuccessAsync(await client.PostAsJsonAsync($"/api/v1/buildings/{buildingId}/floors",
            new { name = "Ground", level = 0 }))).GetProperty("id").GetGuid();
        var roomId = (await ReadSuccessAsync(await client.PostAsJsonAsync($"/api/v1/floors/{floorId}/rooms",
            new { name = "Recovery Room" }))).GetProperty("id").GetGuid();
        return (buildingId, roomId);
    }

    private static async Task<Guid> CreateEngineeringSystemAsync(HttpClient client, Guid buildingId) =>
        (await ReadSuccessAsync(await client.PostAsJsonAsync("/api/v1/engineering-systems", new
        {
            buildingId,
            name = "Recovery Ventilation",
            systemType = "SupplyVentilation",
            resources = new[] { new { code = "airflow_capacity", maximum = 5000.0, unit = "m3h" } }
        }))).GetProperty("id").GetGuid();

    [Fact]
    public async Task NeedSurvivesRestart()
    {
        Need need;
        await using (var host = CreateHost1())
        {
            using var client = host.CreateClientWithAuth();
            var (buildingId, roomId) = await CreateRoomAsync(client);
            // Seed an existing Need to isolate persistence from telemetry and violation detection.
            need = Need.Create(BuildingId.From(buildingId), RoomId.From(roomId), NeedType.Co2Reduction,
                NeedSeverity.High, 0, 1000, 600, 1600, 600, "co2");
            await using var scope = host.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<INeedRepository>().AddAsync(need);
        }

        await using var restarted = CreateHost2();
        using var restartedClient = restarted.CreateClientWithAuth();
        var recovered = await ReadSuccessAsync(await restartedClient.GetAsync($"/api/v1/needs/{need.Id}"));
        Assert.Equal(need.Id.Value, recovered.GetProperty("id").GetProperty("value").GetGuid());
        Assert.Equal(nameof(NeedType.Co2Reduction), recovered.GetProperty("type").GetString());
    }

    [Fact]
    public async Task ClimatePlanSurvivesRestart()
    {
        ClimatePlanDto plan;
        await using (var host = CreateHost1())
        {
            using var client = host.CreateClientWithAuth();
            var (_, roomId) = await CreateRoomAsync(client);
            await using var scope = host.Services.CreateAsyncScope();
            var climate = scope.ServiceProvider.GetRequiredService<IClimateModule>();
            // The HTTP plan endpoint previews plans; the execution entry point persists them.
            var result = await climate.PlanRoomAndExecuteAsync(RoomId.From(roomId), Guid.NewGuid().ToString());
            plan = Assert.IsType<ClimatePlanDto>(result.Plan);
        }

        await using var restarted = CreateHost2();
        using var restartedClient = restarted.CreateClientWithAuth();
        await using var readScope = restarted.Services.CreateAsyncScope();
        var recovered = await readScope.ServiceProvider.GetRequiredService<IClimatePlanRepository>()
            .GetByIdAsync(ClimatePlanId.From(Guid.Parse(plan.PlanId)));
        Assert.NotNull(recovered);
        Assert.Equal(plan.RoomId, recovered.RoomId.ToString());
        Assert.Equal(plan.GoalId, recovered.GoalId.ToString());
        var goal = await ReadSuccessAsync(await restartedClient.GetAsync($"/api/v1/climate/goals/{plan.RoomId}"));
        Assert.Equal(plan.GoalId, goal.GetProperty("goalId").GetString());
    }

    [Fact]
    public async Task EngineeringPlanSurvivesRestart()
    {
        Guid systemId;
        CommandPlan plan;
        await using (var host = CreateHost1())
        {
            using var client = host.CreateClientWithAuth();
            var buildingId = await CreateBuildingAsync(client);
            systemId = await CreateEngineeringSystemAsync(client, buildingId);
            plan = CreateEngineeringPlan(systemId, buildingId);
            await using var scope = host.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ICommandPlanRepository>().AddAsync(plan);
        }

        await using var restarted = CreateHost2();
        using var restartedClient = restarted.CreateClientWithAuth();
        var plans = await ReadSuccessAsync(await restartedClient.GetAsync($"/api/v1/engineering-systems/{systemId}/plans"));
        var recovered = Assert.Single(plans.EnumerateArray());
        Assert.Equal(plan.Id, recovered.GetProperty("id").GetGuid());
        Assert.Equal(plan.CapabilityCode, recovered.GetProperty("capabilityCode").GetString());
        Assert.Single(recovered.GetProperty("steps").EnumerateArray());
    }

    [Fact]
    public async Task CommandSurvivesRestart()
    {
        Guid commandId;
        Guid deviceId;
        const string capability = "control.fan-speed";
        await using (var host = CreateHost1())
        {
            using var client = host.CreateClientWithAuth();
            var (buildingId, roomId) = await CreateRoomAsync(client);
            var device = await ReadSuccessAsync(await client.PostAsJsonAsync("/api/v1/devices", new
            {
                hardwareId = $"REC-CMD-{Guid.NewGuid():N}"[..20],
                name = "Recovery Cmd",
                manufacturer = "Test",
                modelName = "RC-100",
                protocolVersion = "1.0"
            }));
            deviceId = device.GetProperty("id").GetGuid();
            using var assigned = await client.PostAsJsonAsync($"/api/v1/devices/{deviceId}/assignments", new { roomId });
            assigned.EnsureSuccessStatusCode();
            var command = await ReadSuccessAsync(await client.PostAsJsonAsync("/api/v1/commands", new
            {
                buildingId,
                roomId,
                deviceId,
                capabilityCode = capability,
                operation = "set",
                parametersJson = "{\"value\":30}"
            }));
            commandId = command.GetProperty("commandId").GetGuid();
        }

        await using var restarted = CreateHost2();
        using var restartedClient = restarted.CreateClientWithAuth();
        var recovered = await ReadSuccessAsync(await restartedClient.GetAsync($"/api/v1/commands/{commandId}"));
        Assert.Equal(commandId, recovered.GetProperty("commandId").GetGuid());
        Assert.Equal(deviceId, recovered.GetProperty("deviceId").GetGuid());
        Assert.Equal(capability, recovered.GetProperty("capabilityCode").GetString());
    }

    [Fact]
    public async Task ApiReportsLivenessAndReadinessAfterRestart()
    {
        await using (var host = CreateHost1())
        {
            using var client = host.CreateClient();
            await WaitForReadinessAsync(client, System.Net.HttpStatusCode.OK);
        }

        await using var restarted = CreateHost2();
        using var restartedClient = restarted.CreateClient();
        await WaitForReadinessAsync(restartedClient, System.Net.HttpStatusCode.OK);
    }

    [Fact]
    public async Task BrokerOutageMakesApiNotReadyButLeavesItLive()
    {
        await using var host = CreateHost1();
        using var client = host.CreateClient();
        await WaitForReadinessAsync(client, System.Net.HttpStatusCode.OK);
        await fixture.SetBrokerResponsiveAsync(false);
        try
        {
            await WaitForReadinessAsync(client, System.Net.HttpStatusCode.ServiceUnavailable);
            using var live = await client.GetAsync("/health/live");
            live.EnsureSuccessStatusCode();
        }
        finally
        {
            await fixture.SetBrokerResponsiveAsync(true);
        }
        await WaitForReadinessAsync(client, System.Net.HttpStatusCode.OK);
    }

    private static async Task WaitForReadinessAsync(HttpClient client, System.Net.HttpStatusCode expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        do
        {
            using var response = await client.GetAsync("/health/ready", timeout.Token);
            if (response.StatusCode == expected) return;
        } while (await timer.WaitForNextTickAsync(timeout.Token));
    }

    [Fact]
    public async Task OutboxWorkerProcessesAbandonedEntryAfterRestart()
    {
        var eventId = Guid.NewGuid();
        await using (var host = CreateHost1())
        {
            using var client = host.CreateClientWithAuth();
            var buildingId = await CreateBuildingAsync(client);
            await using var scope = host.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<InternalEventsDbContext>();
            var now = DateTimeOffset.UtcNow;
            // Seed an already-claimed entry so the first worker never sees it as pending.
            db.InternalEventOutbox.Add(new InternalEventOutbox
            {
                EventId = eventId,
                EventType = "need.recovery-test",
                AggregateType = "need",
                BuildingId = buildingId,
                Status = "Processing",
                ProcessingStartedAt = now,
                OccurredAt = now,
                AvailableAt = now,
                CreatedAt = now
            });
            await db.SaveChangesAsync();
        }

        var options = new DbContextOptionsBuilder<InternalEventsDbContext>().UseNpgsql(fixture.ConnectionString).Options;
        await using var producerDb = new InternalEventsDbContext(options);
        var abandoned = await producerDb.InternalEventOutbox.SingleAsync(x => x.EventId == eventId);
        Assert.Equal("Processing", abandoned.Status);
        abandoned.ProcessingStartedAt = DateTimeOffset.UtcNow.AddHours(-1);
        await producerDb.SaveChangesAsync();

        await using var restarted = CreateHost2();
        using var restartedClient = restarted.CreateClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!timeout.IsCancellationRequested)
        {
            var entry = await producerDb.InternalEventOutbox.AsNoTracking().SingleAsync(x => x.EventId == eventId);
            if (entry.Status == "Processed")
            {
                Assert.True(await producerDb.SseEventLog.AnyAsync(x => x.EventId == eventId));
                return;
            }
            await Task.Delay(100);
        }
        Assert.Fail($"Restarted worker did not process outbox event {eventId}.");
    }

    [Fact]
    public async Task ResourceLockRestoredAfterRestart()
    {
        Guid systemId;
        CommandPlan plan;
        await using (var host = CreateHost1())
        {
            using var client = host.CreateClientWithAuth();
            var buildingId = await CreateBuildingAsync(client);
            systemId = await CreateEngineeringSystemAsync(client, buildingId);
            plan = CreateEngineeringPlan(systemId, buildingId);
            await using var scope = host.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ICommandPlanRepository>().AddAsync(plan);
            Assert.True((await scope.ServiceProvider.GetRequiredService<ResourceManager>().ReserveAsync(plan)).Success);
        }

        await using var restarted = CreateHost2();
        using var restartedClient = restarted.CreateClientWithAuth();
        var resources = await ReadSuccessAsync(await restartedClient.GetAsync($"/api/v1/engineering-systems/{systemId}/resources"));
        var resource = Assert.Single(resources.EnumerateArray());
        Assert.Equal("airflow_capacity", resource.GetProperty("code").GetString());
        Assert.Equal(plan.RequestedValue, resource.GetProperty("reserved").GetDouble());
        Assert.Equal(5000 - plan.RequestedValue, resource.GetProperty("available").GetDouble());

        var plans = await ReadSuccessAsync(await restartedClient.GetAsync($"/api/v1/engineering-systems/{systemId}/plans"));
        var recovered = Assert.Single(plans.EnumerateArray());
        Assert.Equal(plan.Id, recovered.GetProperty("id").GetGuid());
        Assert.Equal(nameof(CommandPlanStatus.Reserved), recovered.GetProperty("status").GetString());
        var allocation = Assert.Single(recovered.GetProperty("resourceAllocations").EnumerateArray());
        Assert.Equal(plan.RequestedValue, allocation.GetProperty("amount").GetDouble());
    }

    private static CommandPlan CreateEngineeringPlan(Guid systemId, Guid buildingId) =>
        CommandPlan.Create(EngineeringSystemId.From(systemId), "ventilation", EngineeringCapabilityCodes.IncreaseAirFlow,
            300, "m3h", null, [new CommandPlanStep("control.fan-speed", "set", 30)], buildingId: BuildingId.From(buildingId));
}
