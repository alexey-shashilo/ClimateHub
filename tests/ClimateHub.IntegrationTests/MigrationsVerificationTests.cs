using System.Data;
using System.Text.Json;
using ClimateHub.Migrator;
using ClimateHub.Modules.Climate.Infrastructure;
using ClimateHub.Modules.Commands.Domain;
using ClimateHub.Modules.Commands.Infrastructure;
using ClimateHub.Modules.Commands.Infrastructure.Repositories;
using ClimateHub.Modules.EngineeringSystems.Infrastructure;
using ClimateHub.SharedKernel.Primitives;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace ClimateHub.IntegrationTests;

[Trait("Category", "Integration")]
public class MigrationsVerificationTests : IAsyncLifetime
{
    private readonly IContainer _postgresContainer;
    private string _connectionString = string.Empty;

    public MigrationsVerificationTests()
    {
        _postgresContainer = new ContainerBuilder()
            .WithImage("postgres:17-alpine")
            .WithPortBinding(5432, true)
            .WithEnvironment("POSTGRES_DB", "climate_hub_test")
            .WithEnvironment("POSTGRES_USER", "climate_hub")
            .WithEnvironment("POSTGRES_PASSWORD", "climate_hub_test")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilPortIsAvailable(5432))
            .Build();
    }

    public async Task InitializeAsync()
    {
        await _postgresContainer.StartAsync();
        _connectionString =
            $"Host={_postgresContainer.Hostname};" +
            $"Port={_postgresContainer.GetMappedPublicPort(5432)};" +
            $"Database=climate_hub_test;Username=climate_hub;Password=climate_hub_test;";
    }

    [Fact]
    public async Task CommandOutbox_ConcurrentClaims_AdvanceCommandOnceAndDoNotSendCancelledCommands()
    {
        var options = new DbContextOptionsBuilder<CommandsDbContext>().UseNpgsql(_connectionString).Options;
        await using var first = new CommandsDbContext(options);
        await first.Database.MigrateAsync();
        await using var second = new CommandsDbContext(options);
        var firstRepo = new CommandOutboxRepository(first);
        var secondRepo = new CommandOutboxRepository(second);

        async Task<CommandOutbox> AddAsync(bool cancelled)
        {
            var command = Command.Create(CommandId.New(), BuildingId.From(Guid.NewGuid()),
                DeviceId.From(Guid.NewGuid()), "test.capability", "set", "{}");
            command.Validate();
            command.Queue();
            if (cancelled) command.Cancel();
            first.Commands.Add(command);
            await first.SaveChangesAsync();
            var item = new CommandOutbox
            {
                CommandId = command.Id,
                DeviceId = command.DeviceId,
                Topic = "test/execute",
                Payload = "{}",
                Status = "Pending",
                CreatedAt = DateTimeOffset.UtcNow,
                AvailableAt = DateTimeOffset.UtcNow
            };
            await firstRepo.AddAsync(item);
            return item;
        }

        var pending = await AddAsync(false);
        var cancelled = await AddAsync(true);
        var claims = await Task.WhenAll(firstRepo.TryAcquireAsync(pending.Id), secondRepo.TryAcquireAsync(pending.Id));
        Assert.Single(claims, claimed => claimed);
        var command = await second.Commands.AsNoTracking().SingleAsync(c => c.Id == pending.CommandId);
        Assert.Equal(CommandStatus.Published, command.Status);
        Assert.Equal(1, command.CurrentAttemptNumber);
        Assert.False(await secondRepo.TryAcquireAsync(cancelled.Id));
        Assert.Equal("Failed", (await second.Outbox.AsNoTracking().SingleAsync(o => o.Id == cancelled.Id)).Status);
    }

    public async Task DisposeAsync()
    {
        await _postgresContainer.DisposeAsync();
    }

    [Fact]
    public async Task CleanMigration_AppliesAllMigrations()
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        var tablesBefore = await GetTableNames(conn);
        Assert.DoesNotContain("building.buildings", tablesBefore);
        Assert.DoesNotContain("platform.internal_event_outbox", tablesBefore);

        await ClimateHub.Migrator.MigrationRunner.ApplyAllAsync(_connectionString);

        var tablesAfter = await GetTableNames(conn);
        Assert.NotEmpty(tablesAfter);

        // All bounded-context schemas required at runtime must be materialized.
        Assert.Contains("building.buildings", tablesAfter);
        Assert.Contains("device.devices", tablesAfter);
        Assert.Contains("environment.room_parameters", tablesAfter);
        Assert.Contains("needs.needs", tablesAfter);
        Assert.Contains("iam.users", tablesAfter);
        Assert.Contains("climate.climate_plans", tablesAfter);
        Assert.Contains("command.commands", tablesAfter);
        Assert.Contains("platform.internal_event_outbox", tablesAfter);
        Assert.Contains("audit.audit_events", tablesAfter);
    }

    [Fact]
    public async Task ExistingSchema_UpgradeDownAndDumpRestore_PreserveLegacyRows()
    {
        const string priorClimate = "20260802170000_AddClimateSchema";
        const string priorEngineering = "20260813020000_ReconcileEngineeringCommandPlanSchema";
        const string newClimate = "20261207150600_EnsureUniqueRoomClimateGoal";
        const string newEngineering = "20260813030000_AddEngineeringCommandCorrelation";
        const string dispatchRecovery = "20261214022000_AddAllocatedDispatchRecoveryProtocol";
        const string duplicateGoal = """
            INSERT INTO climate.climate_goals
            SELECT (jsonb_populate_record(NULL::climate.climate_goals,
                to_jsonb(g) || jsonb_build_object('Id', gen_random_uuid()))).*
            FROM climate.climate_goals AS g;
            """;

        using var provider = MigrationRunner.BuildServices(_connectionString).BuildServiceProvider();
        var climate = provider.GetRequiredService<ClimateDbContext>();
        var engineering = provider.GetRequiredService<EngineeringSystemsDbContext>();
        foreach (var context in MigrationRunner.AllContexts(provider))
            await context.GetService<IMigrator>().MigrateAsync(context switch
            {
                ClimateDbContext => priorClimate,
                EngineeringSystemsDbContext => priorEngineering,
                _ => null
            });

        await using var source = new NpgsqlConnection(_connectionString);
        await source.OpenAsync();
        await ExecuteAsync(source, """
            INSERT INTO climate.climate_goals (
                "Id", "BuildingId", "RoomId", "Status", "ActiveProfile", "TargetTemperature",
                "TargetTemperatureMin", "TargetTemperatureMax", "TargetHumidity", "TargetHumidityMin",
                "TargetHumidityMax", "TargetCo2", "TargetCo2Max", "TargetIlluminance", "SatisfactionPct",
                "CreatedAt", "UpdatedAt", "Version")
            VALUES (gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), 'Active', 'Comfort', 22,
                20, 24, 45, 40, 50, 700, 900, 400, 75, now(), now(), 3);

            WITH system_row AS (
                INSERT INTO engineering.engineering_systems (
                    "Id", "BuildingId", "Name", "SystemType", "Status", "ControlMode", "Priority", "Version",
                    "CreatedAt", "UpdatedAt", "Lifecycle", "OperationalStatus", "LegacyStatus")
                VALUES (gen_random_uuid(), gen_random_uuid(), 'Rehearsal HVAC', 'Ventilation', 'Active',
                    'Automatic', 1, 2, now(), now(), 'Active', 'Healthy', 0)
                RETURNING "Id"
            ), plan_row AS (
                INSERT INTO engineering.command_plans (
                    "Id", "EngineeringSystemId", "NeedType", "CapabilityCode", "Status", "RequestedValue",
                    "CreatedAt", "Version")
                SELECT gen_random_uuid(), "Id", 'HighCo2', 'ventilation', 'Executing', 45, now(), 4
                FROM system_row
                RETURNING "Id"
            )
            INSERT INTO engineering.command_plan_steps (
                "Id", "CommandPlanId", "CapabilityCode", "Operation", "RequestedValue", "Sequence", "Status")
            SELECT gen_random_uuid(), "Id", 'ventilation', 'set', 45, n, 'Pending'
            FROM plan_row CROSS JOIN generate_series(1, 2) AS n;
            """);
        var legacyRows = await ReadLegacyRowsAsync(source);
        Assert.Equal(new[] { 1, 1, 1, 2 }, legacyRows.Select(s => JsonSerializer.Deserialize<JsonElement[]>(s)!.Length));
        await AssertPredecessorAsync(source, priorClimate, priorEngineering);

        var blockedPreflight = await Assert.ThrowsAsync<InvalidOperationException>(
            () => MigrationRunner.CheckPreflightAsync(_connectionString));
        var blockedUpgrade = await Assert.ThrowsAsync<InvalidOperationException>(
            () => MigrationRunner.ApplyAllAsync(_connectionString));
        Assert.Contains("1 unfinished engineering command plan(s)", blockedPreflight.Message);
        Assert.Equal(blockedPreflight.Message, blockedUpgrade.Message);
        await AssertPredecessorAsync(source, priorClimate, priorEngineering);
        Assert.Equal(legacyRows, await ReadLegacyRowsAsync(source));

        // Simulate the legacy runtime finishing the plan before the maintenance window.
        await ExecuteAsync(source, """
            UPDATE engineering.command_plan_steps SET "Status" = 'Succeeded';
            UPDATE engineering.command_plans SET "Status" = 'Succeeded', "CompletedAt" = now();
            """);
        legacyRows = await ReadLegacyRowsAsync(source);

        const string archive = "/tmp/climate-preupgrade.dump";
        const string restoreDb = "climate_hub_rehearsal_restore";
        await RunPostgresToolAsync("pg_dump", "-U", "climate_hub", "-d", source.Database,
            "--format=custom", "--no-owner", "--no-acl", "--file", archive);

        await MigrationRunner.ApplyAllAsync(_connectionString);
        Assert.Contains(newClimate, await climate.Database.GetAppliedMigrationsAsync());
        Assert.Contains(newEngineering, await engineering.Database.GetAppliedMigrationsAsync());
        Assert.Contains(dispatchRecovery, await engineering.Database.GetAppliedMigrationsAsync());
        Assert.False(engineering.Database.HasPendingModelChanges());
        Assert.Equal(legacyRows, await ReadLegacyRowsAsync(source));
        Assert.Equal(2L, await ScalarAsync<long>(source,
            """SELECT count(*) FROM engineering.command_plan_steps WHERE "CommandId" IS NULL"""));
        Assert.Equal(1L, await ScalarAsync<long>(source,
            """SELECT count(*) FROM engineering.command_plans WHERE "ResourcesReleasedAt" IS NULL"""));
        Assert.Equal(1L, await ScalarAsync<long>(source,
            "SELECT count(*) FROM engineering.command_plans WHERE NOT \"UsesDispatchRecoveryProtocol\""));

        await ExecuteAsync(source, """UPDATE engineering.command_plans SET "Status" = 'Executing'""");
        await MigrationRunner.CheckPreflightAsync(_connectionString);
        await MigrationRunner.ApplyAllAsync(_connectionString);
        await ExecuteAsync(source, """UPDATE engineering.command_plans SET "Status" = 'Succeeded'""");

        var goalViolation = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(source, duplicateGoal));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, goalViolation.SqlState);
        Assert.Equal("IX_climate_goals_RoomId", goalViolation.ConstraintName);

        await ExecuteAsync(source, """
            UPDATE engineering.command_plan_steps SET "CommandId" = gen_random_uuid() WHERE "Sequence" = 1;
            UPDATE engineering.command_plans SET "ResourcesReleasedAt" = now();
            """);
        var commandViolation = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(source, """
            UPDATE engineering.command_plan_steps SET "CommandId" = (
                SELECT "CommandId" FROM engineering.command_plan_steps WHERE "Sequence" = 1)
            WHERE "Sequence" = 2;
            """));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, commandViolation.SqlState);
        Assert.Equal("IX_command_plan_steps_CommandId", commandViolation.ConstraintName);

        await climate.GetService<IMigrator>().MigrateAsync(priorClimate);
        await engineering.GetService<IMigrator>().MigrateAsync(priorEngineering);
        await AssertPredecessorAsync(source, priorClimate, priorEngineering);
        Assert.Equal(legacyRows, await ReadLegacyRowsAsync(source));

        await MigrationRunner.ApplyAllAsync(_connectionString);
        Assert.Contains(newClimate, await climate.Database.GetAppliedMigrationsAsync());
        Assert.Contains(newEngineering, await engineering.Database.GetAppliedMigrationsAsync());
        Assert.Contains(dispatchRecovery, await engineering.Database.GetAppliedMigrationsAsync());
        Assert.Equal(legacyRows, await ReadLegacyRowsAsync(source));
        Assert.Equal(2L, await ScalarAsync<long>(source,
            """SELECT count(*) FROM engineering.command_plan_steps WHERE "CommandId" IS NULL"""));
        Assert.Equal(1L, await ScalarAsync<long>(source,
            """SELECT count(*) FROM engineering.command_plans WHERE "ResourcesReleasedAt" IS NULL"""));

        await RunPostgresToolAsync("createdb", "-U", "climate_hub", restoreDb);
        await RunPostgresToolAsync("pg_restore", "-U", "climate_hub", "-d", restoreDb,
            "--exit-on-error", "--single-transaction", "--no-owner", "--no-acl", archive);
        var restoredConnection = new NpgsqlConnectionStringBuilder(_connectionString) { Database = restoreDb }.ConnectionString;
        await using var restored = new NpgsqlConnection(restoredConnection);
        await restored.OpenAsync();
        await AssertPredecessorAsync(restored, priorClimate, priorEngineering);
        Assert.Equal(legacyRows, await ReadLegacyRowsAsync(restored));
        await MigrationRunner.CheckPreflightAsync(restoredConnection);
        await AssertPredecessorAsync(restored, priorClimate, priorEngineering);

        // The predecessor permits duplicates. A real upgrade must reject, not silently discard, them.
        await ExecuteAsync(restored, duplicateGoal);
        var preflightViolation = await Assert.ThrowsAsync<InvalidOperationException>(
            () => MigrationRunner.CheckPreflightAsync(restoredConnection));
        var upgradeViolation = await Assert.ThrowsAsync<InvalidOperationException>(
            () => MigrationRunner.ApplyAllAsync(restoredConnection));
        Assert.Contains("duplicate climate goals for 1 room(s)", preflightViolation.Message);
        Assert.Equal(preflightViolation.Message, upgradeViolation.Message);
        Assert.Equal(2L, await ScalarAsync<long>(restored, "SELECT count(*) FROM climate.climate_goals"));
        Assert.Equal(priorClimate, await ScalarAsync<string>(restored,
            """SELECT max("MigrationId") FROM climate.__ef_migrations_history"""));
        Assert.True(await ScalarAsync<bool>(restored,
            """SELECT to_regclass('climate."IX_climate_goals_RoomId"') IS NULL"""));
        Assert.Equal(priorEngineering, await ScalarAsync<string>(restored,
            """SELECT max("MigrationId") FROM engineering.__ef_migrations_history"""));
    }

    private async Task RunPostgresToolAsync(params string[] args)
    {
        var result = await _postgresContainer.ExecAsync(args);
        Assert.True(result.ExitCode == 0, $"{args[0]} exited {result.ExitCode}: {result.Stdout}\n{result.Stderr}");
    }

    private static async Task AssertPredecessorAsync(NpgsqlConnection connection, string climate, string engineering)
    {
        Assert.Equal(climate, await ScalarAsync<string>(connection,
            """SELECT max("MigrationId") FROM climate.__ef_migrations_history"""));
        Assert.Equal(engineering, await ScalarAsync<string>(connection,
            """SELECT max("MigrationId") FROM engineering.__ef_migrations_history"""));
        Assert.True(await ScalarAsync<bool>(connection, """
            SELECT to_regclass('climate."IX_climate_goals_RoomId"') IS NULL
               AND to_regclass('engineering."IX_command_plan_steps_CommandId"') IS NULL
               AND NOT EXISTS (
                   SELECT FROM information_schema.columns WHERE table_schema = 'engineering'
                   AND ((table_name = 'command_plan_steps' AND column_name = 'CommandId')
                      OR (table_name = 'command_plans' AND column_name IN ('ResourcesReleasedAt', 'UsesDispatchRecoveryProtocol'))))
            """));
    }

    private static async Task<string[]> ReadLegacyRowsAsync(NpgsqlConnection connection) =>
    [
        await ScalarAsync<string>(connection, """SELECT jsonb_agg(to_jsonb(g) ORDER BY "Id")::text FROM climate.climate_goals AS g"""),
        await ScalarAsync<string>(connection, """SELECT jsonb_agg(to_jsonb(s) ORDER BY "Id")::text FROM engineering.engineering_systems AS s"""),
        await ScalarAsync<string>(connection, """SELECT jsonb_agg(to_jsonb(p) - 'ResourcesReleasedAt' - 'UsesDispatchRecoveryProtocol' ORDER BY "Id")::text FROM engineering.command_plans AS p"""),
        await ScalarAsync<string>(connection, """SELECT jsonb_agg(to_jsonb(s) - 'CommandId' ORDER BY "Id")::text FROM engineering.command_plan_steps AS s""")
    ];

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, string sql)
    {
        using var command = new NpgsqlCommand(sql, connection);
        return Assert.IsType<T>(await command.ExecuteScalarAsync());
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task SchemaAssertions_TablesColumnsTypesExist()
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        var schemaTable = conn.GetSchema("Tables");
        var tableNames = schemaTable.Rows.Cast<DataRow>()
            .Select(r => $"{r["TABLE_SCHEMA"]}.{r["TABLE_NAME"]}")
            .ToList();
    }

    [Fact]
    public async Task PendingModelDrift_DetectsIfMigrationNeeded()
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        var historyExists = await TableExists(conn, "__EFMigrationsHistory");

        if (!historyExists)
        {
            await conn.CloseAsync();
            return;
        }

        var historyRows = await GetMigrationHistory(conn);
        Assert.NotEmpty(historyRows);
    }

    private static async Task<List<string>> GetTableNames(NpgsqlConnection conn)
    {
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
        while (await reader.ReadAsync())
            tables.Add(reader.GetString(0));
        return tables;
    }

    private static async Task<bool> TableExists(NpgsqlConnection conn, string tableName)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*) FROM information_schema.tables
            WHERE table_name = @name AND table_type = 'BASE TABLE'
                 AND table_schema NOT IN ('pg_catalog', 'information_schema')
            """;
        cmd.Parameters.AddWithValue("@name", tableName);
        var count = (long)(await cmd.ExecuteScalarAsync())!;
        return count > 0;
    }

    private static async Task<List<string>> GetMigrationHistory(NpgsqlConnection conn)
    {
        var migrations = new List<string>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT migration_id FROM \"__EFMigrationsHistory\" ORDER BY migration_id";
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            migrations.Add(reader.GetString(0));
        return migrations;
    }
}
