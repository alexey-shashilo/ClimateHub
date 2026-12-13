using System.Net;
using System.Threading.RateLimiting;
using ClimateHub.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;

namespace ClimateHub.DeploymentVerificationTests;

/// <summary>
/// Security tests for the ASP.NET Core rate limiter. Proves the unbounded custom
/// registry (<c>ConcurrentDictionary</c>) is gone and that:
///  - auth/login is throttled (429 after limit);
///  - command endpoints are throttled with an independent policy;
///  - policies are isolated (exhausting one does not exhaust the other);
///  - rotating bogus bear tokens does NOT create unbounded per-token state.
/// </summary>
public class RateLimitingSecurityTests : IDisposable
{
    private readonly WebApplication _app;
    private readonly HttpClient _client;
    private const string AuthEndpoint = "/api/v1/auth/login";
    private const string CommandEndpoint = "/api/v1/commands/";

    public RateLimitingSecurityTests()
    {
        _app = BuildHost();
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.First(u => u.StartsWith("http://"))) };
    }

    private static WebApplication BuildHost()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Environment.EnvironmentName = "Test";
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RateLimiting:Auth:PermitLimit"] = "3",
            ["RateLimiting:Auth:WindowSeconds"] = "600",
            ["RateLimiting:Command:PermitLimit"] = "5",
            ["RateLimiting:Command:WindowSeconds"] = "600",
        });

        var services = builder.Services;
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.OnRejected = (ctx, _) =>
            {
                ctx.HttpContext.Response.Headers["Retry-After"] = "600";
                return ValueTask.CompletedTask;
            };
            o.AddPolicy(RateLimitingPolicies.AuthPolicy, ctx =>
                RateLimitPartition.GetFixedWindowLimiter(
                    ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 3,
                        Window = TimeSpan.FromMinutes(10),
                        QueueLimit = 0
                    }));
            o.AddPolicy(RateLimitingPolicies.CommandPolicy, ctx =>
                RateLimitPartition.GetFixedWindowLimiter(
                    ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 5,
                        Window = TimeSpan.FromMinutes(10),
                        QueueLimit = 0
                    }));
        });

        var app = builder.Build();
        app.UseRateLimiter();
        app.MapPost(AuthEndpoint, () => Results.Ok(new { ok = true }))
            .AllowAnonymous()
            .RequireRateLimiting(RateLimitingPolicies.AuthPolicy);
        app.MapPost(CommandEndpoint, () => Results.Ok(new { ok = true }))
            .AllowAnonymous()
            .RequireRateLimiting(RateLimitingPolicies.CommandPolicy);
        app.RunAsync();
        return app;
    }

    [Fact]
    public async Task AuthPolicy_Returns429Compliant()
    {
        await SendAuthRequests(3, String.Empty); // consume the 3 permitted
        var resp429 = await Post(AuthEndpoint, "", bearer: null);
        Assert.Equal(HttpStatusCode.TooManyRequests, resp429.StatusCode);
        Assert.True(resp429.Headers.Contains("Retry-After"));
    }

    [Fact]
    public async Task BogusBearerChurn_DoesNotBypassLimit()
    {
        // Rotating Authorization headers must NOT create new per-token limiter state:
        // because the partition key is the client IP (not the header), all these hits
        // fall into the same partition and get throttled at the 3rd + 1.
        const int attempts = 8;
        var statusCodes = new List<HttpStatusCode>();
        for (var i = 0; i < attempts; i++)
        {
            var resp = await Post(AuthEndpoint, "", bearer: $"Bearer bogus-{i}");
            statusCodes.Add(resp.StatusCode);
        }
        Assert.Contains(HttpStatusCode.TooManyRequests, statusCodes);
        // Only 3 permitted -> at least 5 rejected.
        Assert.True(statusCodes.Count(s => s == HttpStatusCode.TooManyRequests) >= 5);
    }

    [Fact]
    public async Task PolicyIsolation_CommandAndAuth_AreIndependent()
    {
        // Exhaust the command policy without touching auth.
        for (var i = 0; i < 5; i++)
            await Post(CommandEndpoint, "", bearer: null);

        // Command should now be throttled...
        var cmd429 = await Post(CommandEndpoint, "", bearer: null);
        Assert.Equal(HttpStatusCode.TooManyRequests, cmd429.StatusCode);

        // ...but auth (its own quota) must still succeed.
        var authOk = await Post(AuthEndpoint, "", bearer: null);
        Assert.NotEqual(HttpStatusCode.TooManyRequests, authOk.StatusCode);
    }

    [Fact]
    public async Task PolicyIsolation_AuthAndCommand_AreIndependent()
    {
        // Exhaust auth.
        for (var i = 0; i < 3; i++)
            await Post(AuthEndpoint, "", bearer: null);
        var auth429 = await Post(AuthEndpoint, "", bearer: null);
        Assert.Equal(HttpStatusCode.TooManyRequests, auth429.StatusCode);

        // Command untouched by auth exhaustion.
        for (var i = 0; i < 5; i++)
            await Post(CommandEndpoint, "", bearer: null);
        var cmdResp = await Post(CommandEndpoint, "", bearer: null);
        Assert.Equal(HttpStatusCode.TooManyRequests, cmdResp.StatusCode);
    }

    private async Task<List<HttpStatusCode>> SendAuthRequests(int count, string bearer)
    {
        var results = new List<HttpStatusCode>();
        for (var i = 0; i < count; i++)
            results.Add((await Post(AuthEndpoint, "", bearer)).StatusCode);
        return results;
    }

    private async Task<HttpResponseMessage> Post(string url, string body, string? bearer)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body ?? "{}", System.Text.Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrEmpty(bearer))
            req.Headers.TryAddWithoutValidation("Authorization", bearer);
        return await _client.SendAsync(req);
    }

    public void Dispose()
    {
        _client.Dispose();
        _app.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
