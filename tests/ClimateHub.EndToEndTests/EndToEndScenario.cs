using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using MQTTnet;
using MQTTnet.Protocol;
using Npgsql;

namespace ClimateHub.EndToEndTests;

[Trait("Category", "E2E")]
[Collection("Docker")]
public class EndToEndScenario : IClassFixture<EndToEndFixture>
{
    private readonly EndToEndFixture _fixture;
    private readonly HttpClient _http;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public EndToEndScenario(EndToEndFixture fixture)
    {
        _fixture = fixture;
        _http = fixture.CreateAuthenticatedClient();
    }

    [Theory]
    [InlineData(ActuatorMode.DuplicateAck, "Succeeded", false)]
    [InlineData(ActuatorMode.Rejected, "Failed", false)]
    [InlineData(ActuatorMode.Successful, "Succeeded", true)]
    public async Task QueuedCommand_ReachesDeviceAndPersistsTerminalResult(ActuatorMode mode, string expectedStatus, bool interruptCommit)
    {
        var (buildingId, _, roomId, deviceId) = await SetupBuildingInfrastructure();
        await using var actuator = new TestActuatorRuntime(_fixture.MqttHost, _fixture.MqttPort, buildingId, deviceId, mode);
        await actuator.StartAsync();

        await using var db = new NpgsqlConnection(_fixture.PostgresConnectionString);
        await db.OpenAsync();
        if (interruptCommit)
        {
            // Sequence increments survive rollback, letting the test observe the failed persistence attempt.
            await using var inject = new NpgsqlCommand("""
                CREATE SEQUENCE platform.test_terminal_attempt;
                CREATE FUNCTION platform.test_reject_terminal() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF NEW."EventType" = 'command.terminal' THEN
                        PERFORM nextval('platform.test_terminal_attempt');
                        RAISE EXCEPTION 'test terminal persistence failure';
                    END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER test_reject_terminal BEFORE INSERT ON platform.internal_event_outbox
                    FOR EACH ROW EXECUTE FUNCTION platform.test_reject_terminal();
                """, db);
            await inject.ExecuteNonQueryAsync();
        }

        using var created = await _http.PostAsJsonAsync("/api/v1/commands", new
        {
            buildingId,
            roomId,
            deviceId,
            capabilityCode = "control.fan-speed",
            operation = "set",
            parametersJson = "{\"value\":30}"
        });
        created.EnsureSuccessStatusCode();
        var commandId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("commandId").GetString();
        await actuator.CommandReceived.Task.WaitAsync(TimeSpan.FromSeconds(15));

        if (interruptCommit)
        {
            try
            {
                Assert.True(await TestPolling.EventuallyTrueAsync(async () =>
                {
                    await using var attempted = new NpgsqlCommand("SELECT is_called FROM platform.test_terminal_attempt", db);
                    return await attempted.ExecuteScalarAsync() is true;
                }, TimeSpan.FromSeconds(15)));
                var beforeRetry = await _http.GetFromJsonAsync<JsonElement>($"/api/v1/commands/{commandId}");
                Assert.NotEqual(expectedStatus, beforeRetry.GetProperty("status").GetString());
            }
            finally
            {
                await using var remove = new NpgsqlCommand("""
                    DROP TRIGGER test_reject_terminal ON platform.internal_event_outbox;
                    DROP FUNCTION platform.test_reject_terminal();
                    DROP SEQUENCE platform.test_terminal_attempt;
                    """, db);
                await remove.ExecuteNonQueryAsync();
            }
        }

        var terminal = await TestPolling.EventuallyTrueAsync(async () =>
        {
            var command = await _http.GetFromJsonAsync<JsonElement>($"/api/v1/commands/{commandId}");
            return command.GetProperty("status").GetString() == expectedStatus;
        }, TimeSpan.FromSeconds(15));
        Assert.True(terminal);
        Assert.Contains(actuator.ReceivedCommands, command => command.CommandId == commandId);
    }

    [Fact]
    public async Task HighCo2_WithoutCompatibleActuator_BlocksNeedWithoutDispatch()
    {
        var (buildingId, _, roomId, deviceId) = await SetupBuildingInfrastructure();

        await ConfigureCo2Policy(roomId, "Automatic");

        await PublishHighCo2Telemetry(deviceId, buildingId);

        var need = await WaitForNeedBlocked(roomId);
        Assert.NotNull(need);
        Assert.Equal("Co2Reduction", need.Value.GetProperty("type").GetString());
        var commands = await _http.GetFromJsonAsync<JsonElement>($"/api/v1/rooms/{roomId}/commands");
        Assert.Empty(commands.EnumerateArray());
    }

    private async Task<(string buildingId, string floorId, string roomId, string deviceId)> SetupBuildingInfrastructure()
    {
        var createBuilding = await _http.PostAsJsonAsync("/api/v1/buildings", new { name = "E2E CO2 Building" });
        createBuilding.EnsureSuccessStatusCode();
        var building = await createBuilding.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        var buildingId = building.GetProperty("id").GetString()!;

        var createFloor = await _http.PostAsJsonAsync($"/api/v1/buildings/{buildingId}/floors",
            new { name = "Main Floor", level = 0 });
        createFloor.EnsureSuccessStatusCode();
        var floor = await createFloor.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        var floorId = floor.GetProperty("id").GetString()!;

        var createRoom = await _http.PostAsJsonAsync($"/api/v1/floors/{floorId}/rooms",
            new { name = "Conference Room A" });
        createRoom.EnsureSuccessStatusCode();
        var room = await createRoom.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        var roomId = room.GetProperty("id").GetString()!;

        var registerDevice = await _http.PostAsJsonAsync("/api/v1/devices",
            new { hardwareId = $"E2E-CO2-{Guid.NewGuid():N}"[..20], name = "CO2 Sensor", manufacturer = "Test", modelName = "E2E-2000", protocolVersion = "1.0" });
        registerDevice.EnsureSuccessStatusCode();
        var device = await registerDevice.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        var deviceId = device.GetProperty("id").GetString()!;

        var assignDevice = await _http.PostAsJsonAsync($"/api/v1/devices/{deviceId}/assignments",
            new { roomId });
        assignDevice.EnsureSuccessStatusCode();

        return (buildingId, floorId, roomId, deviceId);
    }

    private async Task ConfigureCo2Policy(string roomId, string controlMode)
    {
        var setPolicy = await _http.PutAsJsonAsync($"/api/v1/rooms/{roomId}/policy", new
        {
            co2 = new
            {
                minimum = 0.0,
                maximum = 1000.0,
                preferred = 600.0,
                controlMode
            }
        });
        setPolicy.EnsureSuccessStatusCode();
    }

    private async Task PublishHighCo2Telemetry(string deviceId, string buildingId)
    {
        var telemetry = JsonSerializer.Serialize(new
        {
            messageId = Guid.NewGuid().ToString(),
            messageType = "environment.telemetry",
            protocolVersion = "1.0",
            buildingId,
            deviceId,
            bootId = Guid.NewGuid().ToString(),
            sequenceNumber = Random.Shared.Next(1, 100000),
            measuredAt = DateTimeOffset.UtcNow.ToString("O"),
            payload = new { co2Ppm = 1800 }
        });

        var message = new MqttApplicationMessageBuilder()
            .WithTopic($"climate-hub/v1/{buildingId}/{deviceId}/telemetry/environment")
            .WithPayload(Encoding.UTF8.GetBytes(telemetry))
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .Build();

        var result = await _fixture.AdminMqttClient.PublishAsync(message);
        Assert.True(result.IsSuccess);
    }

    private async Task<JsonElement?> WaitForNeedBlocked(string roomId)
    {
        for (int i = 0; i < 30; i++)
        {
            await Task.Delay(1000);
            var resp = await _http.GetAsync($"/api/v1/needs/rooms/{roomId}");
            if (!resp.IsSuccessStatusCode) continue;
            var needs = await resp.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
            if (needs.ValueKind != JsonValueKind.Array || needs.GetArrayLength() == 0) continue;
            var status = needs[0].GetProperty("status").GetString();
            if (status == "Blocked")
                return needs[0];
        }
        return null;
    }
}
