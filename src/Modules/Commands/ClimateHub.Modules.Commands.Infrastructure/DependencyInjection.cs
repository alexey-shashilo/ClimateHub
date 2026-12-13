using ClimateHub.Infrastructure.Observability;
using ClimateHub.Modules.Commands.Application;
using ClimateHub.Modules.Commands.Contracts;
using ClimateHub.Modules.Commands.Domain;
using ClimateHub.Modules.Commands.Domain.Repositories;
using ClimateHub.Modules.Commands.Infrastructure.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ClimateHub.Modules.Commands.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddCommandsModule(this IServiceCollection services, string connectionString,
        bool runWorkers = true)
    {
        services.AddDbContext<CommandsDbContext>((sp, options) =>
            options.UseNpgsql(connectionString, npgsql =>
                npgsql.MigrationsHistoryTable("__ef_migrations_history", "command"))
            .AddInterceptors(sp.GetRequiredService<DomainEventInterceptor>()));

        services.AddScoped<ICommandRepository, CommandRepository>();
        services.AddScoped<ICommandOutboxRepository, CommandOutboxRepository>();
        services.AddScoped<ICommandInboxRepository, CommandInboxRepository>();
        services.AddScoped<IDeviceCapabilityStateRepository, DeviceCapabilityStateRepository>();
        services.AddScoped<CapabilityService>();
        services.AddScoped<CreateCommandHandler>();
        services.AddScoped<CommandsModuleService>();
        services.AddScoped<ICommandsModule>(sp => sp.GetRequiredService<CommandsModuleService>());
        services.AddScoped<CancelCommandHandler>();
        services.AddOptions<CommandTimeoutOptions>()
            .BindConfiguration(CommandTimeoutOptions.SectionName)
            .ValidateDataAnnotations();
        if (runWorkers)
        {
            services.AddSingleton<CommandOutboxWorker>();
            services.AddHostedService(sp => sp.GetRequiredService<CommandOutboxWorker>());
            services.AddHostedService<CommandTimeoutWorker>();
        }

        return services;
    }
}
