using ClimateHub.DeviceGateway;
using ClimateHub.DeviceGateway.Services;
using ClimateHub.Infrastructure.Configuration;
using ClimateHub.Modules.Building.Infrastructure;
using ClimateHub.Modules.Commands.Infrastructure;
using ClimateHub.Modules.Devices.Infrastructure;
using ClimateHub.Modules.Environment.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Serilog;

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateBootstrapLogger();

try
{
    var builder = WebApplication.CreateBuilder(args);

    var postgresConnectionString = builder.Configuration.GetRequiredSection("Postgres:ConnectionString").Value
        ?? throw new InvalidOperationException("Postgres:ConnectionString is required");

    builder.Services.AddClimateHubInfrastructure();
    builder.Services.AddInternalEventProducerInfrastructure(postgresConnectionString);
    builder.Services.AddBuildingModule(postgresConnectionString);
    builder.Services.AddDevicesModule(postgresConnectionString);
    builder.Services.AddEnvironmentModule(postgresConnectionString);
    builder.Services.AddCommandsModule(postgresConnectionString, runWorkers: false);
    builder.Services.AddScoped<TelemetryIngestionHandler>();
    builder.Services.AddScoped<CommandEventConsumer>();
    builder.Services.AddSingleton<GatewayRuntimeState>();
    builder.Services.AddHostedService<DeviceGatewayWorker>();

    builder.Services
        .AddHealthChecks()
        .AddCheck<GatewayLivenessHealthCheck>("gateway_liveness", tags: ["live"])
        .AddCheck<GatewayReadinessHealthCheck>("gateway_readiness", tags: ["ready"]);

    var app = builder.Build();

    app.MapGet("/health/live", async (HealthCheckService health) =>
    {
        var report = await health.CheckHealthAsync(h => h.Tags.Contains("live"));
        return report.Status == HealthStatus.Healthy
            ? Results.Ok(new { status = "healthy", service = "ClimateHub.DeviceGateway" })
            : Results.Json(new { status = "unhealthy", service = "ClimateHub.DeviceGateway" }, statusCode: 503);
    }).AllowAnonymous();

    app.MapGet("/health/ready", async (HealthCheckService health) =>
    {
        var report = await health.CheckHealthAsync(h => h.Tags.Contains("ready"));
        return report.Status == HealthStatus.Healthy
            ? Results.Ok(new { status = "healthy", service = "ClimateHub.DeviceGateway" })
            : Results.Json(new { status = "unhealthy", service = "ClimateHub.DeviceGateway" }, statusCode: 503);
    }).AllowAnonymous();

    Log.Information("ClimateHub Device Gateway starting");
    await app.RunAsync();
}
catch (Exception ex)
{
    Log.Fatal(ex, "ClimateHub Device Gateway terminated unexpectedly");
    throw;
}
finally
{
    Log.CloseAndFlush();
}
