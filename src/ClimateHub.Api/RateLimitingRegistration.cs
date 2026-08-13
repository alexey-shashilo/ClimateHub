using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;

namespace ClimateHub.Api;

/// <summary>
/// ASP.NET Core rate limiting policies. Replaces the previous unbounded
/// <c>ConcurrentDictionary</c>-backed middleware with built-in, evicting,
/// named/partitioned policies (see <see cref="Microsoft.AspNetCore.RateLimiting"/>).
/// </summary>
public static class RateLimitingPolicies
{
    public const string AuthPolicy = "auth";
    public const string CommandPolicy = "command";
    public const string SsePolicy = "sse";

    public const string AuthPermitLimitSetting = "RateLimiting:Auth:PermitLimit";
    public const string AuthWindowSecondsSetting = "RateLimiting:Auth:WindowSeconds";
    public const string CommandPermitLimitSetting = "RateLimiting:Command:PermitLimit";
    public const string CommandWindowSecondsSetting = "RateLimiting:Command:WindowSeconds";
    public const string SsePermitLimitSetting = "RateLimiting:Sse:PermitLimit";
    public const string SseWindowSecondsSetting = "RateLimiting:Sse:WindowSeconds";

    /// <summary>
    /// Registers the built-in partitioned rate limiter policies.
    ///
    /// Partition keys are deliberately NOT derived from arbitrary Authorization headers:
    /// every policy is keyed by the resolved client IP only. A caller therefore cannot rotate
    /// bogus bearer tokens to bypass the limit.
    ///
    /// ASP.NET Core's GlobalPartitionedRateLimiter evicts idle partitions automatically, so a
    /// flood of distinct "partitions" cannot cause the unbounded memory growth that the previous
    /// <c>ConcurrentDictionary</c> suffered from.
    /// </summary>
    public static IServiceCollection AddClimateHubRateLimiting(this IServiceCollection services)
    {
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = async (context, ct) =>
            {
                var windowSeconds = ResolveWindowSeconds(context.HttpContext);
                context.HttpContext.Response.StatusCode = (int)System.Net.HttpStatusCode.TooManyRequests;
                context.HttpContext.Response.Headers["Retry-After"] = windowSeconds.ToString();
                context.HttpContext.Response.ContentType = "application/json";
                await context.HttpContext.Response.WriteAsJsonAsync(new
                {
                    error = "Too many requests",
                    message = "Rate limit exceeded. Please try again later.",
                    retryAfterSeconds = windowSeconds
                }, ct);
            };

            options.AddPolicy(AuthPolicy, context =>
                RateLimitPartition.GetFixedWindowLimiter(ResolveClientIp(context), _ =>
                    new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = GetInt(context, AuthPermitLimitSetting, 5),
                        Window = TimeSpan.FromSeconds(GetInt(context, AuthWindowSecondsSetting, 60)),
                        QueueLimit = 0,
                        AutoReplenishment = true
                    }));

            options.AddPolicy(CommandPolicy, context =>
                RateLimitPartition.GetFixedWindowLimiter(ResolveClientIp(context), _ =>
                    new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = GetInt(context, CommandPermitLimitSetting, 10),
                        Window = TimeSpan.FromSeconds(GetInt(context, CommandWindowSecondsSetting, 60)),
                        QueueLimit = 0,
                        AutoReplenishment = true
                    }));

            options.AddPolicy(SsePolicy, context =>
                RateLimitPartition.GetFixedWindowLimiter(ResolveClientIp(context), _ =>
                    new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = GetInt(context, SsePermitLimitSetting, 20),
                        Window = TimeSpan.FromSeconds(GetInt(context, SseWindowSecondsSetting, 60)),
                        QueueLimit = 0,
                        AutoReplenishment = true
                    }));
        });

        return services;
    }

    /// <summary>
    /// The client IP used for the partition key. Relies on <c>UseForwardedHeaders</c> with
    /// trusted proxies (Caddy) configured in Program.cs: <see cref="HttpConnectionInfo.RemoteIpAddress"/>
    /// then reflects the real client, not the proxy. Direct clients fall back to the connection IP.
    /// </summary>
    private static string? ResolveClientIp(HttpContext context)
        => context.Connection.RemoteIpAddress?.ToString();

    private static int ResolveWindowSeconds(HttpContext context)
    {
        var config = context.RequestServices.GetRequiredService<IConfiguration>();
        return config.GetValue<int?>(AuthWindowSecondsSetting)
            ?? config.GetValue<int?>(CommandWindowSecondsSetting)
            ?? 60;
    }

    private static int GetInt(HttpContext context, string key, int fallback)
        => context.RequestServices.GetRequiredService<IConfiguration>().GetValue<int?>(key) ?? fallback;
}
