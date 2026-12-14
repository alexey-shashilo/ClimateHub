using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using ClimateHub.Api;
using ClimateHub.Api.Endpoints;
using ClimateHub.Infrastructure.InternalEvents;
using ClimateHub.Modules.Building.Domain.Aggregates;
using ClimateHub.Modules.Building.Domain.Repositories;
using ClimateHub.Modules.IAM.Domain;
using ClimateHub.SharedKernel.Primitives;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace ClimateHub.SseTests;

[Trait("Category", "Component")]
public class SseReplayTests : IAsyncLifetime
{
    private const string All = "/api/v1/events/all";
    private const string TokenAudience = "sse-test-api";
    private const string TokenIssuer = "sse-test-issuer";
    private static readonly SymmetricSecurityKey SigningKey = new(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
    private static readonly Guid UserId = Guid.NewGuid();
    private readonly IContainer _postgres = new ContainerBuilder()
        .WithImage("postgres:17-alpine")
        .WithPortBinding(5432, true)
        .WithEnvironment("POSTGRES_DB", "sse_test")
        .WithEnvironment("POSTGRES_USER", "sse_test")
        .WithEnvironment("POSTGRES_PASSWORD", "sse_test")
        .WithWaitStrategy(Wait.ForUnixContainer().UntilCommandIsCompleted("pg_isready", "-h", "127.0.0.1", "-U", "sse_test"))
        .Build();
    private readonly Room _room = Room.Create(FloorId.From(Guid.NewGuid()), BuildingId.From(Guid.NewGuid()), "Room");
    private readonly Guid _otherBuilding = Guid.NewGuid();
    private DbContextOptions<InternalEventsDbContext> _dbOptions = null!;
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        var connectionString = $"Host={_postgres.Hostname};Port={_postgres.GetMappedPublicPort(5432)};" +
            "Database=sse_test;Username=sse_test;Password=sse_test";
        _dbOptions = new DbContextOptionsBuilder<InternalEventsDbContext>().UseNpgsql(connectionString).Options;
        await using var producerDb = new InternalEventsDbContext(_dbOptions);
        await producerDb.Database.MigrateAsync();

        var builder = WebApplication.CreateBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        builder.Services.AddAuthentication("Test")
            .AddScheme<AuthenticationSchemeOptions, TestAuth>("Test", options =>
                options.ForwardDefaultSelector = context => context.Request.Headers.Authorization.Count > 0
                    ? JwtBearerDefaults.AuthenticationScheme : null)
            .AddJwtBearer(options =>
            {
                options.MapInboundClaims = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidAudience = TokenAudience,
                    ValidIssuer = TokenIssuer,
                    IssuerSigningKey = SigningKey,
                    ValidateIssuerSigningKey = true,
                    ClockSkew = TimeSpan.Zero
                };
            });
        builder.Services.AddAuthorization();
        builder.Services.AddClimateHubRateLimiting();
        builder.Services.AddDbContext<InternalEventsDbContext>(options => options.UseNpgsql(connectionString));
        builder.Services.AddScoped<SseEventLogRepository>();
        builder.Services.AddScoped<InternalEventOutboxRepository>();
        builder.Services.AddScoped<InternalEventInboxRepository>();
        builder.Services.Configure<InternalEventsOptions>(options => options.PollingIntervalMs = 50);
        builder.Services.AddSingleton<InternalEventDispatcher>();
        builder.Services.AddHostedService<InternalEventOutboxWorker>();
        builder.Services.AddSingleton<IBuildingAccessGrantRepository>(new TestGrants(_room.BuildingId.Value));
        builder.Services.AddSingleton<IRoomRepository>(new TestRooms(_room));

        _app = builder.Build();
        _app.UseRateLimiter();
        _app.MapSseEndpoints();
        await _app.StartAsync();
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.Single()) };
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_app is not null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _app.StopAsync(timeout.Token);
            await _app.DisposeAsync();
        }
        await _postgres.DisposeAsync();
    }

    [Fact]
    public async Task LiveStreamTailsOutboxFromSeparateConnectionAndPreservesGroupedEnvelope()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var head = await AppendAsync("environment.updated", _room.BuildingId.Value, _room.Id.Value, ct);

        using var response = await OpenAsync(All, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        Assert.Equal(head, await ReadCheckpointAsync(reader, ct));

        // No API service scope or in-memory bus is used by this producer.
        await using var producerDb = new InternalEventsDbContext(_dbOptions);
        var outbox = new InternalEventOutboxRepository(producerDb);
        await outbox.CreateAsync("environment.state.changed", "room", null, _otherBuilding, _room.Id.Value,
            new { value = 99 }, null, null, null, ct: ct);
        await outbox.CreateAsync("environment.state.changed", "room", null, _room.BuildingId.Value, _room.Id.Value,
            new { value = 23, note = "line 1\nline 2" }, null, "correlation", "causation", ct: ct);
        await outbox.CreateAsync("command.terminal", "command", null, _room.BuildingId.Value, _room.Id.Value,
            new { status = "Succeeded" }, null, null, null, ct: ct);

        var evt = await ReadEventAsync(reader, ct);
        Assert.Equal("environment", evt.Name);
        Assert.Equal("environment.state.changed", evt.Payload.GetProperty("type").GetString());
        Assert.Equal(_room.Id.Value, evt.Payload.GetProperty("roomId").GetGuid());
        Assert.Equal("correlation", evt.Payload.GetProperty("correlationId").GetString());
        Assert.Equal("causation", evt.Payload.GetProperty("causationId").GetString());
        Assert.Equal(23, evt.Payload.GetProperty("data").GetProperty("value").GetInt32());
        Assert.Equal("line 1\nline 2", evt.Payload.GetProperty("data").GetProperty("note").GetString());

        var command = await ReadEventAsync(reader, ct);
        Assert.Equal("command", command.Name);
        Assert.True(command.Id > evt.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InitialCheckpointResumesEventsAfterAConnectionWithNoDeliveredEvents(bool hasHistory)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var head = hasHistory ? await AppendAsync("environment.updated", _room.BuildingId.Value, _room.Id.Value, ct) : 0;
        long checkpoint;
        using (var first = await OpenAsync(All, ct))
        using (var reader = new StreamReader(await first.Content.ReadAsStreamAsync(ct)))
            checkpoint = await ReadCheckpointAsync(reader, ct);
        Assert.Equal(head, checkpoint);

        var next = await AppendAsync("environment.state.changed", _room.BuildingId.Value, _room.Id.Value, ct);
        using var resumed = await OpenAsync(All, ct, checkpoint.ToString(CultureInfo.InvariantCulture));
        using var resumedReader = new StreamReader(await resumed.Content.ReadAsStreamAsync(ct));
        Assert.Equal(next, (await ReadEventAsync(resumedReader, ct)).Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StreamCompletesAtValidatedAccessTokenExpiration(bool roomStream)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var expires = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 5);
        var jwt = new JwtSecurityToken(TokenIssuer, TokenAudience,
            [new(ClaimTypes.NameIdentifier, UserId.ToString()), new("permission", "sse_subscribe")],
            expires: expires.UtcDateTime, signingCredentials: new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256));
        var path = roomStream ? $"/api/v1/events/environment/{_room.Id.Value}" : All;
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(jwt));
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        Assert.Equal(0, await ReadCheckpointAsync(reader, ct));

        Assert.Null(await reader.ReadLineAsync(ct));
        Assert.InRange(DateTimeOffset.UtcNow, expires.AddMilliseconds(-100), expires.AddSeconds(3));
    }

    [Fact]
    public async Task ReplayIsExclusiveAndScopedToGrantedBuildingAndRoom()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var resume = await AppendAsync("environment.updated", _room.BuildingId.Value, _room.Id.Value, ct);
        var otherRoom = await AppendAsync("need.detected", _room.BuildingId.Value, Guid.NewGuid(), ct);
        await AppendAsync("environment.updated", _otherBuilding, _room.Id.Value, ct);
        await AppendAsync("environment.updated", null, _room.Id.Value, ct);
        var match = await AppendAsync("environment.state.changed", _room.BuildingId.Value, _room.Id.Value, ct);

        using var all = await OpenAsync(All, ct, resume.ToString(CultureInfo.InvariantCulture));
        using var allReader = new StreamReader(await all.Content.ReadAsStreamAsync(ct));
        var need = await ReadEventAsync(allReader, ct);
        Assert.Equal(otherRoom, need.Id);
        Assert.Equal("need", need.Name);
        Assert.Equal(match, (await ReadEventAsync(allReader, ct)).Id);

        using var room = await OpenAsync($"/api/v1/events/environment/{_room.Id.Value}", ct,
            resume.ToString(CultureInfo.InvariantCulture));
        using var roomReader = new StreamReader(await room.Content.ReadAsStreamAsync(ct));
        var evt = await ReadEventAsync(roomReader, ct);
        Assert.Equal(match, evt.Id);
        Assert.Equal("environment.updated", evt.Name);
    }

    [Fact]
    public async Task AuthorizationAndInvalidCursorAreRejectedBeforeOpeningStream()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        using var anonymous = await OpenAsync(All, ct, user: null);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var noPermission = await OpenAsync(All, ct, user: "without-permission");
        Assert.Equal(HttpStatusCode.Forbidden, noPermission.StatusCode);
        using var noGrant = await OpenAsync($"/api/v1/events/environment/{_room.Id.Value}", ct, user: "without-grant");
        Assert.Equal(HttpStatusCode.Forbidden, noGrant.StatusCode);
        using var invalid = await OpenAsync(All, ct, "99999999999999999999");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact]
    public async Task RoomStreamClosesWhenBuildingGrantIsRevoked()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        using var response = await OpenAsync($"/api/v1/events/environment/{_room.Id.Value}", ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        Assert.Equal(0, await ReadCheckpointAsync(reader, ct));

        await _app.Services.GetRequiredService<IBuildingAccessGrantRepository>()
            .RemoveAsync(UserId, _room.BuildingId.Value, ct);
        await AppendAsync("environment.updated", _room.BuildingId.Value, _room.Id.Value, ct);

        Assert.Null(await reader.ReadLineAsync(ct));
    }

    [Fact]
    public async Task ConcurrentDuplicateAppendsKeepOneCursorAndCleanupAllowsReplayAcrossGaps()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var eventId = Guid.NewGuid();
        async Task<long> AppendDuplicateAsync()
        {
            await using var db = new InternalEventsDbContext(_dbOptions);
            return await new SseEventLogRepository(db).AppendAsync(eventId, "environment.updated",
                _room.BuildingId.Value, _room.Id.Value, null, DateTimeOffset.UtcNow.AddDays(-2), ct);
        }

        var ids = await Task.WhenAll(AppendDuplicateAsync(), AppendDuplicateAsync());
        Assert.Equal(ids[0], ids[1]);
        var latest = await AppendAsync("environment.updated", _room.BuildingId.Value, _room.Id.Value, ct);
        await using var db = new InternalEventsDbContext(_dbOptions);
        var repo = new SseEventLogRepository(db);
        await repo.CleanupAsync(TimeSpan.FromDays(1), ct);
        Assert.Equal(latest, Assert.Single(await repo.GetScopedEventsAsync([_room.BuildingId.Value], null, 0, 100, ct)).Id);
        Assert.Equal(latest, Assert.Single(await repo.GetScopedEventsAsync([_room.BuildingId.Value], null, ids[0], 100, ct)).Id);
    }

    private async Task<long> AppendAsync(string type, Guid? buildingId, Guid? roomId, CancellationToken ct)
    {
        await using var db = new InternalEventsDbContext(_dbOptions);
        return await new SseEventLogRepository(db).AppendAsync(Guid.NewGuid(), type, buildingId, roomId,
            null, DateTimeOffset.UtcNow, ct);
    }

    private async Task<HttpResponseMessage> OpenAsync(string path, CancellationToken ct,
        string? lastId = null, string? user = "authorized")
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (user is not null)
            request.Headers.Add("X-Test-User", user);
        if (lastId is not null)
            request.Headers.Add("Last-Event-ID", lastId);
        return await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    private static async Task<long> ReadCheckpointAsync(StreamReader reader, CancellationToken ct)
    {
        Assert.Equal(": connected", await reader.ReadLineAsync(ct));
        var line = await reader.ReadLineAsync(ct);
        Assert.StartsWith("id: ", line);
        Assert.Equal("", await reader.ReadLineAsync(ct));
        return long.Parse(line![4..], CultureInfo.InvariantCulture);
    }

    private static async Task<(long Id, string Name, JsonElement Payload)> ReadEventAsync(StreamReader reader, CancellationToken ct)
    {
        string? line;
        do { line = await reader.ReadLineAsync(ct); } while (line is not null && (line.Length == 0 || line.StartsWith(':')));
        Assert.NotNull(line);
        Assert.StartsWith("id: ", line);
        var id = long.Parse(line[4..], CultureInfo.InvariantCulture);
        var name = await reader.ReadLineAsync(ct);
        var data = await reader.ReadLineAsync(ct);
        Assert.StartsWith("event: ", name);
        Assert.StartsWith("data: ", data);
        Assert.Equal("", await reader.ReadLineAsync(ct));
        using var json = JsonDocument.Parse(data![6..]);
        return (id, name![7..], json.RootElement.Clone());
    }

    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var user = Request.Headers["X-Test-User"].ToString();
            if (user.Length == 0)
                return Task.FromResult(AuthenticateResult.NoResult());
            var claims = new List<Claim> { new(ClaimTypes.NameIdentifier,
                user == "without-grant" ? Guid.NewGuid().ToString() : UserId.ToString()) };
            if (user != "without-permission")
                claims.Add(new Claim("permission", "sse_subscribe"));
            return Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name)));
        }
    }

    private sealed class TestGrants(Guid buildingId) : IBuildingAccessGrantRepository
    {
        private volatile bool _revoked;
        public Task<List<BuildingAccessGrant>> GetByUserIdAsync(Guid userId, CancellationToken ct = default)
            => Task.FromResult<List<BuildingAccessGrant>>(!_revoked && userId == UserId ? [new(userId, buildingId, userId)] : []);
        public Task<bool> HasAccessAsync(Guid userId, Guid requestedBuildingId, CancellationToken ct = default)
            => Task.FromResult(!_revoked && userId == UserId && requestedBuildingId == buildingId);
        public Task<List<BuildingAccessGrant>> GetByBuildingIdAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task AddAsync(BuildingAccessGrant grant, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RemoveAsync(Guid userId, Guid id, CancellationToken ct = default)
        {
            if (userId == UserId && id == buildingId)
                _revoked = true;
            return Task.CompletedTask;
        }
    }

    private sealed class TestRooms(Room room) : IRoomRepository
    {
        public Task<Room?> GetByIdAsync(RoomId id, CancellationToken ct = default) => Task.FromResult(id == room.Id ? room : null);
        public Task<bool> ExistsAsync(RoomId id, CancellationToken ct = default) => Task.FromResult(id == room.Id);
        public Task AddAsync(Room entity, CancellationToken ct = default) => throw new NotSupportedException();
        public void Update(Room entity) => throw new NotSupportedException();
        public void Remove(Room entity) => throw new NotSupportedException();
        public Task UpdateAndSaveAsync(Room entity, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RemoveAndSaveAsync(Room entity, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
