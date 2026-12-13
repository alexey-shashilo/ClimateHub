using System.Net.Http.Json;
using System.Text.Json;
using ClimateHub.Modules.Commands.Application;
using ClimateHub.Modules.Commands.Infrastructure;
using Microsoft.EntityFrameworkCore;
using ClimateHub.Modules.Devices.Domain.Aggregates;
using ClimateHub.Modules.Devices.Domain.Repositories;
using ClimateHub.Modules.Devices.Infrastructure;
using ClimateHub.SharedKernel.Primitives;
using Microsoft.Extensions.DependencyInjection;

namespace ClimateHub.EndToEndTests;

[Trait("Category", "E2E")]
[Collection("Docker")]
public class ProductionE2EScenarios : IClassFixture<E2eProductionFixture>
{
    private readonly E2eProductionFixture _fixture;
    private readonly HttpClient _http;
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public ProductionE2EScenarios(E2eProductionFixture fixture)
    {
        _fixture = fixture;
        _http = fixture.ApiClient;
    }

    [Fact]
    public async Task ClosedLoop_Co2_FullOrchestration()
    {
        var ctx = await SetupFullEngineeringRuntime();
        await using var actuator = ctx.Actuator;
        await _fixture.PublishTelemetryAsync(ctx.BuildingId, ctx.SensorDeviceId, new { co2Ppm = 1800.0 });

        Assert.NotNull(await Eventually(() => GetNeed(ctx.RoomId), n => n is not null, 30));
        Assert.NotNull(await Eventually(() => GetClimateGoal(ctx.RoomId), g => g?.Status is not null, 20));

        bool engPlans = await EventuallyTrue(async () => (await GetCommandPlans(ctx.EngSystemId)).Count > 0, 20);
        Assert.True(engPlans);

        bool engActive = await EventuallyTrue(async () => (await GetEngSystemStatus(ctx.EngSystemId))?.ActivePlanCount > 0, 15);
        Assert.True(engActive);

        bool resReserved = await EventuallyTrue(async () => (await GetEngResources(ctx.EngSystemId)).Any(r => r.Reserved > 0), 20);
        Assert.True(resReserved);

        bool cmdRecv = await EventuallyTrue(() => Task.FromResult(ctx.Actuator.ReceivedCommands.Count > 0), 20);
        Assert.True(cmdRecv);

        Assert.NotNull(await Eventually(() => GetCommand(ctx.RoomId), c => c?.Status == "Succeeded", 15));

        Assert.True(await EventuallyTrue(async () => (await GetCommandPlans(ctx.EngSystemId)).Any(p => p.Status == "Succeeded"), 20));

        bool envOk = await EventuallyTrue(() => GetEnvCo2Below(ctx.RoomId, 1000), 30);
        Assert.True(envOk);

        Assert.NotNull(await Eventually(() => GetNeed(ctx.RoomId), n => n?.Status == "Satisfied", 60));
        Assert.NotNull(await Eventually(() => GetClimateGoal(ctx.RoomId), g => g?.Status == "Satisfied", 20));

        bool released = await EventuallyTrue(async () => (await GetEngResources(ctx.EngSystemId)).All(r => r.Reserved == 0 && r.Used == 0), 20);
        Assert.True(released);
    }

    [Fact]
    public async Task PilotRoom_OnlyDispatchesWhileCo2ControlIsAutomatic()
    {
        var ctx = await SetupFullEngineeringRuntime(co2Mode: "MonitorOnly");
        await using var actuator = ctx.Actuator;
        var commandsUrl = $"/api/v1/rooms/{ctx.RoomId}/commands";

        await _fixture.PublishTelemetryAsync(ctx.BuildingId, ctx.SensorDeviceId, new { co2Ppm = 1800.0 });
        var firstNeed = Assert.IsType<NeedDto>(await Eventually(() => GetNeed(ctx.RoomId), n => n?.Status == "Detected", 30));
        Assert.Empty((await _http.GetFromJsonAsync<JsonElement>(commandsUrl)).EnumerateArray());
        Assert.Empty(actuator.ReceivedCommands);

        await SetCo2Mode(ctx.RoomId, "Automatic");
        await _fixture.PublishTelemetryAsync(ctx.BuildingId, ctx.SensorDeviceId, new { co2Ppm = 1900.0 });
        await actuator.CommandReceived.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.NotNull(await Eventually(() => GetNeed(ctx.RoomId),
            n => n?.Id == firstNeed.Id && n?.Status == "Satisfied", 60));
        Assert.True(await EventuallyTrue(async () => (await GetCommandPlans(ctx.EngSystemId)).Any(p => p.Status == "Succeeded"), 20));
        var dispatched = (await _http.GetFromJsonAsync<JsonElement>(commandsUrl)).EnumerateArray().Count();
        Assert.True(dispatched > 0);

        await SetCo2Mode(ctx.RoomId, "MonitorOnly");
        await _fixture.PublishTelemetryAsync(ctx.BuildingId, ctx.SensorDeviceId, new { co2Ppm = 2100.0 });
        Assert.True(await EventuallyTrue(async () => (await GetNeeds(ctx.RoomId))
            .Any(n => n.Id != firstNeed.Id && n.Type == firstNeed.Type && n.Status == "Detected"), 30));
        Assert.Equal(dispatched, (await _http.GetFromJsonAsync<JsonElement>(commandsUrl)).EnumerateArray().Count());
    }

    [Fact]
    public async Task SwitchingToMonitorOnly_CancelsQueuedCommandButAcceptsInFlightResult()
    {
        var ctx = await SetupFullEngineeringRuntime(ActuatorMode.CommandTimeout);
        await using var actuator = ctx.Actuator;

        // Stage two Need-correlated commands at the same boundary used by Engineering.
        // Hold the second outbox row until after the policy update to avoid timing-dependent assertions.
        using var scope = _fixture.Services.CreateScope();
        var need = ClimateHub.Modules.Needs.Domain.Need.Create(
            BuildingId.From(Guid.Parse(ctx.BuildingId)), RoomId.From(Guid.Parse(ctx.RoomId)),
            ClimateHub.Modules.Needs.Domain.NeedType.Co2Reduction, ClimateHub.Modules.Needs.Domain.NeedSeverity.High,
            0, 1000, 600, 1800, 800, "co2", ClimateHub.Modules.Needs.Domain.ControlMode.Automatic);
        need.BeginPlanning();
        await scope.ServiceProvider.GetRequiredService<ClimateHub.Modules.Needs.Domain.Repositories.INeedRepository>().AddAsync(need);
        var db = scope.ServiceProvider.GetRequiredService<CommandsDbContext>();
        var handler = scope.ServiceProvider.GetRequiredService<CreateCommandHandler>();
        Task<ClimateHub.Modules.Commands.Domain.Command> QueueAsync() => handler.HandleAsync(new CreateCommandRequest
        {
            BuildingId = ctx.BuildingId,
            RoomId = ctx.RoomId,
            DeviceId = ctx.FanDeviceId,
            CapabilityCode = "control.fan-speed",
            Operation = "set",
            ParametersJson = "{\"value\":30}",
            CreatedBy = "system:engineering-systems:hvac",
            CorrelationId = need.Id.ToString()
        });

        string firstId;
        ClimateHub.Modules.Commands.Domain.CommandId secondId;
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            firstId = (await QueueAsync()).Id.ToString();
            secondId = (await QueueAsync()).Id;
            await db.Outbox.Where(o => o.CommandId == secondId).ExecuteUpdateAsync(s =>
                s.SetProperty(o => o.AvailableAt, DateTimeOffset.UtcNow.AddMinutes(1)));
            await transaction.CommitAsync();
        }

        Task<JsonElement> GetCommandById(string id) => _http.GetFromJsonAsync<JsonElement>($"/api/v1/commands/{id}");
        await actuator.CommandReceived.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(firstId, Assert.Single(actuator.ReceivedCommands).CommandId);
        Assert.Equal("Queued", PropStr(await GetCommandById(secondId.ToString()), "status"));

        await SetCo2Mode(ctx.RoomId, "MonitorOnly");
        await db.Outbox.Where(o => o.CommandId == secondId).ExecuteUpdateAsync(s =>
            s.SetProperty(o => o.AvailableAt, DateTimeOffset.UtcNow));
        Assert.True(await EventuallyTrue(async () =>
            PropStr(await GetCommandById(secondId.ToString()), "status") == "Cancelled", 15));
        Assert.Equal("ROOM_CONTROL_MODE_CHANGED", PropStr(await GetCommandById(secondId.ToString()), "lastErrorCode"));

        await actuator.RespondToLastCommand();
        Assert.True(await EventuallyTrue(async () => PropStr(await GetCommandById(firstId), "status") == "Succeeded", 15));
        Assert.Equal(firstId, Assert.Single(actuator.ReceivedCommands).CommandId);
    }

    [Fact]
    public async Task ActuatorCommandFailed_NeedBlocked()
    {
        var ctx = await SetupFullEngineeringRuntime(ActuatorMode.CommandFailed);
        await using var actuator = ctx.Actuator;
        await _fixture.PublishTelemetryAsync(ctx.BuildingId, ctx.SensorDeviceId, new { co2Ppm = 2000.0 });
        await actuator.CommandReceived.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.NotNull(await Eventually(() => GetNeed(ctx.RoomId), n => n?.Status == "Blocked", 90));
        Assert.NotEmpty(actuator.ReceivedCommands);
        Assert.True(await EventuallyTrue(async () => (await GetCommandPlans(ctx.EngSystemId)).Any(p => p.Status == "Failed"), 20));
    }

    [Fact]
    public async Task RejectedCommand_NeedBlocked()
    {
        var ctx = await SetupFullEngineeringRuntime(ActuatorMode.Rejected);
        await using var actuator = ctx.Actuator;
        await _fixture.PublishTelemetryAsync(ctx.BuildingId, ctx.SensorDeviceId, new { co2Ppm = 2000.0 });
        await actuator.CommandReceived.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.NotNull(await Eventually(() => GetNeed(ctx.RoomId), n => n?.Status == "Blocked", 90));
        Assert.NotEmpty(actuator.ReceivedCommands);
        Assert.True(await EventuallyTrue(async () => (await GetCommandPlans(ctx.EngSystemId)).Any(p => p.Status == "Failed"), 20));
    }

    [Fact]
    public async Task NegativeScenario_InvalidTelemetry_Rejected()
    {
        var ctx = await SetupFullEngineeringRuntime();
        await using var actuator = ctx.Actuator;
        await _fixture.PublishTelemetryAsync(ctx.BuildingId, ctx.SensorDeviceId, new { temperatureC = 999.9 });

        await Task.Delay(3000);
        var env = await GetEnvironment(ctx.RoomId);
        bool hasTemp = env.TryGetValue("temperatureC", out var t) && t.HasValue;
        Assert.False(hasTemp, "Environment should NOT be updated with invalid temperature");
        var needs = await GetNeeds(ctx.RoomId);
        Assert.Empty(needs);
    }

    [Fact]
    public async Task ResourceLifecycle_FullReleaseAfterSatisfied()
    {
        var ctx = await SetupFullEngineeringRuntime();
        await using var actuator = ctx.Actuator;
        await _fixture.PublishTelemetryAsync(ctx.BuildingId, ctx.SensorDeviceId, new { co2Ppm = 1800.0 });

        Assert.NotNull(await Eventually(() => GetNeed(ctx.RoomId), n => n is not null, 30));
        bool resReserved = await EventuallyTrue(async () => (await GetEngResources(ctx.EngSystemId)).Any(r => r.Reserved > 0), 20);
        Assert.True(resReserved);

        bool cmdRecv = await EventuallyTrue(() => Task.FromResult(ctx.Actuator.ReceivedCommands.Count > 0), 20);
        Assert.True(cmdRecv);

        await _fixture.PublishTelemetryAsync(ctx.BuildingId, ctx.SensorDeviceId, new { co2Ppm = 450.0 });

        Assert.NotNull(await Eventually(() => GetNeed(ctx.RoomId), n => n?.Status == "Satisfied", 60));
        Assert.True(await EventuallyTrue(async () => (await GetCommandPlans(ctx.EngSystemId)).Any(p => p.Status == "Succeeded"), 30));
        var resources = await GetEngResources(ctx.EngSystemId);
        Assert.NotEmpty(resources);
        Assert.All(resources, r => Assert.True(Math.Abs(r.Reserved) < 1e-8 && Math.Abs(r.Used) < 1e-8,
            $"{r.Code}: reserved={r.Reserved}, used={r.Used}"));
    }

    // ─── Setup ───────────────────────────────────────────────

    private async Task SetCo2Mode(string roomId, string mode)
    {
        using var policy = await _http.PutAsJsonAsync($"/api/v1/rooms/{roomId}/policy", new
        {
            co2 = new { minimum = 0.0, maximum = 1000.0, preferred = 600.0, controlMode = mode },
            temperature = new { minimum = 18.0, maximum = 28.0, preferred = 23.0, controlMode = "MonitorOnly" },
            humidity = new { minimum = 30.0, maximum = 60.0, preferred = 45.0, controlMode = "MonitorOnly" }
        });
        policy.EnsureSuccessStatusCode();
    }

    private async Task<E2eContext> SetupFullEngineeringRuntime(ActuatorMode mode = ActuatorMode.Successful, string co2Mode = "Automatic")
    {
        var ctx = new E2eContext();

        // Verify API is accessible first
        var live = await _http.GetAsync("/health/live");
        Assert.True(live.IsSuccessStatusCode, "Health check should pass first");

        var building = await PostRead("/api/v1/buildings", new { name = $"E2E-B-{Guid.NewGuid():N}"[..15] });
        ctx.BuildingId = ReqStr(building, "id");
        var floor = await PostRead($"/api/v1/buildings/{ctx.BuildingId}/floors", new { name = "Ground", level = 0 });
        var room = await PostRead($"/api/v1/floors/{ReqStr(floor, "id")}/rooms", new { name = "E2E Run Room" });
        ctx.RoomId = ReqStr(room, "id");

        await SetCo2Mode(ctx.RoomId, co2Mode);

        var sensor = await PostRead("/api/v1/devices", new
        {
            hardwareId = $"SENSOR-{Guid.NewGuid():N}"[..20],
            name = "CO2 Sensor",
            manufacturer = "E2E",
            modelName = "CS-100",
            protocolVersion = "1.0"
        });
        ctx.SensorDeviceId = ReqStr(sensor, "id");
        using var sensorAssignment = await _http.PostAsJsonAsync($"/api/v1/devices/{ctx.SensorDeviceId}/assignments", new { roomId = ctx.RoomId });
        sensorAssignment.EnsureSuccessStatusCode();

        var fanDevice = await PostRead("/api/v1/devices", new
        {
            hardwareId = $"FAN-{Guid.NewGuid():N}"[..20],
            name = "Supply Fan",
            manufacturer = "E2E",
            modelName = "SF-200",
            protocolVersion = "1.0"
        });
        ctx.FanDeviceId = ReqStr(fanDevice, "id");
        using (var scope = _fixture.Services.CreateScope())
        {
            var devices = scope.ServiceProvider.GetRequiredService<IDeviceRepository>();
            var fan = (await devices.GetByIdAsync(DeviceId.From(Guid.Parse(ctx.FanDeviceId))))!;
            var db = scope.ServiceProvider.GetRequiredService<DevicesDbContext>();
            foreach (var code in new[] { "control.fan-speed", "control.damper-position", "control.heat-recovery-bypass" })
            {
                var capability = DeviceCapability.Create(fan.Id, code, "number", "percent", 0, 100);
                fan.AddCapability(capability);
                db.Add(capability);
            }
            await db.SaveChangesAsync();
        }
        using var fanAssignment = await _http.PostAsJsonAsync($"/api/v1/devices/{ctx.FanDeviceId}/assignments", new { roomId = ctx.RoomId });
        fanAssignment.EnsureSuccessStatusCode();

        var engSystem = await PostRead("/api/v1/engineering-systems", new
        {
            buildingId = ctx.BuildingId,
            name = "Supply Ventilation",
            systemType = "SupplyVentilation",
            priority = 50,
            capabilities = new[] { new { code = "eng.co2.reduce", dataType = "double", unit = "ppm", minimum = 0.0, maximum = 10000.0 }, new { code = "eng.airflow.increase", dataType = "double", unit = "m3h", minimum = 0.0, maximum = 10000.0 } },
            resources = new[] { new { code = "airflow_capacity", maximum = 5000.0, unit = "m3h", priority = 50 } }
        });
        ctx.EngSystemId = ReqStr(engSystem, "id");

        ctx.Actuator = new TestActuatorRuntime(_fixture.MqttHost, _fixture.MqttPort, ctx.BuildingId, ctx.FanDeviceId, mode,
            simulatedLatency: TimeSpan.FromSeconds(1));
        await ctx.Actuator.StartAsync();
        return ctx;
    }

    // ─── Helpers ─────────────────────────────────────────────

    private static async Task<T?> Eventually<T>(Func<Task<T?>> poll, Func<T?, bool> cond, int sec) where T : class
        => await TestPolling.EventuallyAsync(poll, cond, TimeSpan.FromSeconds(sec));

    private static async Task<bool> EventuallyTrue(Func<Task<bool>> poll, int sec)
        => await TestPolling.EventuallyTrueAsync(poll, TimeSpan.FromSeconds(sec));

    private async Task<NeedDto?> GetNeed(string roomId)
    {
        var json = await GetJson($"/api/v1/needs/rooms/{roomId}");
        if (json is null) return null;
        var j = json.Value;
        if (j.ValueKind != JsonValueKind.Array || j.GetArrayLength() == 0) return null;
        return AsNeed(j[0]);
    }

    private async Task<List<NeedDto>> GetNeeds(string roomId)
    {
        var json = await GetJson($"/api/v1/needs/rooms/{roomId}");
        if (json is null) return new();
        var j = json.Value;
        if (j.ValueKind != JsonValueKind.Array) return new();
        var list = new List<NeedDto>();
        foreach (var i in j.EnumerateArray()) list.Add(AsNeed(i));
        return list;
    }

    private async Task<ClimateGoalDto?> GetClimateGoal(string roomId)
    {
        var json = await GetJson($"/api/v1/climate/goals/{roomId}");
        if (json is null) return null;
        var j = json.Value;
        return new ClimateGoalDto { Status = PropStr(j, "Status") ?? PropStr(j, "status") };
    }

    private async Task<CommandDto?> GetCommand(string roomId)
    {
        var json = await GetJson($"/api/v1/rooms/{roomId}/commands");
        if (json is null) return null;
        var j = json.Value;
        if (j.ValueKind != JsonValueKind.Array || j.GetArrayLength() == 0) return null;
        return AsCommand(j[0]);
    }

    private async Task<Dictionary<string, double?>> GetEnvironment(string roomId)
    {
        var json = await GetJson($"/api/v1/rooms/{roomId}/environment");
        if (json is null) return new();
        var j = json.Value;
        var d = new Dictionary<string, double?>();

        // The environment endpoint returns parameters nested under "parameters",
        // each with a ".value". Map them to the flat keys the assertions use.
        if (j.TryGetProperty("parameters", out var ps) && ps.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in ps.EnumerateObject())
            {
                if (p.Value.ValueKind == JsonValueKind.Object && p.Value.TryGetProperty("value", out var v))
                    d[ToEnvKey(p.Name)] = v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
            }
        }

        return d;
    }

    private static string ToEnvKey(string paramName) => paramName switch
    {
        "temperature" => "temperatureC",
        "relativeHumidity" => "relativeHumidityPct",
        "co2" => "co2Ppm",
        "illuminance" => "illuminance",
        _ => paramName
    };

    private async Task<bool> GetEnvCo2Below(string roomId, double threshold)
    {
        var env = await GetEnvironment(roomId);
        return env.TryGetValue("co2Ppm", out var c) && c.HasValue && c.Value < threshold;
    }

    private async Task<EngSystemStatusDto?> GetEngSystemStatus(string? engSystemId)
    {
        if (engSystemId is null) return null;
        var json = await GetJson($"/api/v1/engineering-systems/{engSystemId}/status");
        if (json is null) return null;
        var j = json.Value;
        return new EngSystemStatusDto { ActivePlanCount = j.TryGetProperty("activePlanCount", out var a) ? a.GetInt32() : 0 };
    }

    private async Task<List<ResourceDto>> GetEngResources(string? engSystemId)
    {
        if (engSystemId is null) return new();
        var json = await GetJson($"/api/v1/engineering-systems/{engSystemId}/resources");
        if (json is null) return new();
        var j = json.Value;
        if (j.ValueKind != JsonValueKind.Array) return new();
        var list = new List<ResourceDto>();
        foreach (var i in j.EnumerateArray())
            list.Add(new ResourceDto { Code = PropStr(i, "code"), Reserved = Num(i, "reserved"), Used = Num(i, "used") });
        return list;
    }

    private async Task<List<CommandPlanDto>> GetCommandPlans(string? engSystemId)
    {
        if (engSystemId is null) return new();
        var json = await GetJson($"/api/v1/engineering-systems/{engSystemId}/plans");
        if (json is null) return new();
        var j = json.Value;
        if (j.ValueKind != JsonValueKind.Array) return new();
        var list = new List<CommandPlanDto>();
        foreach (var i in j.EnumerateArray())
            list.Add(new CommandPlanDto { Status = PropStr(i, "status") ?? PropStr(i, "Status") });
        return list;
    }

    private async Task<JsonElement?> GetJson(string url)
    {
        var resp = await _http.GetAsync(url);
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<JsonElement>(Json);
    }

    private async Task<JsonElement> PostRead(string url, object body)
    {
        var resp = await _http.PostAsJsonAsync(url, body);
        if (!resp.IsSuccessStatusCode)
        {
            var bodyText = await resp.Content.ReadAsStringAsync();
            System.Diagnostics.Debug.WriteLine($"PostRead {url}: {(int)resp.StatusCode} {resp.ReasonPhrase} — {bodyText}");
            resp.EnsureSuccessStatusCode();
        }
        return await resp.Content.ReadFromJsonAsync<JsonElement>(Json);
    }

    private static NeedDto AsNeed(JsonElement e) => new()
    {
        Id = e.GetProperty("id").GetProperty("value").GetGuid(),
        Status = PropStr(e, "status"),
        Type = PropStr(e, "type")
    };
    private static CommandDto AsCommand(JsonElement e) => new() { Id = PropStr(e, "id"), Status = PropStr(e, "status") ?? PropStr(e, "Status") };
    private static string ReqStr(JsonElement e, string p) => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    private static string? PropStr(JsonElement e, string p) => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static double Num(JsonElement e, string p) => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;

    private record E2eContext { public string BuildingId { get; set; } = ""; public string RoomId { get; set; } = ""; public string SensorDeviceId { get; set; } = ""; public string FanDeviceId { get; set; } = ""; public string? EngSystemId { get; set; } public TestActuatorRuntime Actuator { get; set; } = null!; }
    private record NeedDto(Guid Id = default, string? Status = null, string? Type = null);
    private record ClimateGoalDto(string? Status = null);
    private record CommandDto(string? Id = null, string? Status = null);
    private record CommandPlanDto(string? Status = null);
    private record EngSystemStatusDto(int ActivePlanCount = 0);
    private record ResourceDto(string? Code = null, double Reserved = 0, double Used = 0);
}
