using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace ClimateHub.Modules.EngineeringSystems.Infrastructure;

public class EngineeringSystemsDbContextFactory : IDesignTimeDbContextFactory<EngineeringSystemsDbContext>
{
    public EngineeringSystemsDbContext CreateDbContext(string[] args)
    {
        var optionsBuilder = new DbContextOptionsBuilder<EngineeringSystemsDbContext>();
        var connectionString = args.Length > 0
            ? args[0]
            : "Host=localhost;Port=5432;Database=climate_hub;Username=climate_hub;Password=climate_hub_dev";

        optionsBuilder.UseNpgsql(connectionString, npgsql =>
            npgsql.MigrationsHistoryTable("__ef_migrations_history", "engineering"));

        return new EngineeringSystemsDbContext(optionsBuilder.Options);
    }
}
