using System;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ClimateHub.Modules.EngineeringSystems.Infrastructure.Migrations
{
    /// <summary>
    /// Reconciles the schema produced by the earlier engineering migrations with the
    /// current domain model. The base schema migration predates the growth of the
    /// CommandPlan/CommandPlanStep/EngineeringResource/SystemCapability aggregates, so
    /// the tables it created are missing columns the runtime relies on. Adds the missing
    /// columns to align the physical schema with the EF model snapshot.
    /// </summary>
    [DbContext(typeof(ClimateHub.Modules.EngineeringSystems.Infrastructure.EngineeringSystemsDbContext))]
    [Migration("20260813020000_ReconcileEngineeringCommandPlanSchema")]
    public partial class ReconcileEngineeringCommandPlanSchema : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // ── command_plans: add columns required by the domain model ─────────────
            migrationBuilder.AddColumn<Guid>(
                name: "BuildingId",
                schema: "engineering",
                table: "command_plans",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "RoomId",
                schema: "engineering",
                table: "command_plans",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "StrategyStrategyId",
                schema: "engineering",
                table: "command_plans",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ResourceAllocationId",
                schema: "engineering",
                table: "command_plans",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RequestedEffect",
                schema: "engineering",
                table: "command_plans",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "NeedId",
                schema: "engineering",
                table: "command_plans",
                type: "character varying(50)",
                maxLength: 50,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CorrelationId",
                schema: "engineering",
                table: "command_plans",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CausationId",
                schema: "engineering",
                table: "command_plans",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "IdempotencyKey",
                schema: "engineering",
                table: "command_plans",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PlannedAt",
                schema: "engineering",
                table: "command_plans",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "StartedAt",
                schema: "engineering",
                table: "command_plans",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "FailedAt",
                schema: "engineering",
                table: "command_plans",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "CancelledAt",
                schema: "engineering",
                table: "command_plans",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ExpiresAt",
                schema: "engineering",
                table: "command_plans",
                type: "timestamp with time zone",
                nullable: true);

            // ── command_plan_steps: rename Order -> Sequence and add model columns ──
            migrationBuilder.RenameColumn(
                name: "Order",
                schema: "engineering",
                table: "command_plan_steps",
                newName: "Sequence");

            migrationBuilder.AddColumn<string>(
                name: "DeviceRole",
                schema: "engineering",
                table: "command_plan_steps",
                type: "character varying(50)",
                maxLength: 50,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ExecutionMode",
                schema: "engineering",
                table: "command_plan_steps",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Sequential");

            migrationBuilder.AddColumn<bool>(
                name: "Required",
                schema: "engineering",
                table: "command_plan_steps",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "Status",
                schema: "engineering",
                table: "command_plan_steps",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Pending");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "StartedAt",
                schema: "engineering",
                table: "command_plan_steps",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "CompletedAt",
                schema: "engineering",
                table: "command_plan_steps",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FailureCode",
                schema: "engineering",
                table: "command_plan_steps",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            // ── engineering_resources: add Version concurrency column ───────────────
            migrationBuilder.AddColumn<long>(
                name: "Version",
                schema: "engineering",
                table: "engineering_resources",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            // ── engineering_capabilities: add Version concurrency column ─────────────
            migrationBuilder.AddColumn<long>(
                name: "Version",
                schema: "engineering",
                table: "engineering_capabilities",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            // ── owned configuration tables (EngineeringSystem owns ThermalConfiguration
            //    and VentilationConfiguration) ──────────────────────────────────────
            migrationBuilder.CreateTable(
                name: "ventilation_configurations",
                schema: "engineering",
                columns: table => new
                {
                    EngineeringSystemId = table.Column<Guid>(type: "uuid", nullable: false),
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SystemMode = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    DesignSupplyAirflow = table.Column<double>(type: "double precision", nullable: false),
                    DesignExhaustAirflow = table.Column<double>(type: "double precision", nullable: false),
                    MinimumSupplyAirflow = table.Column<double>(type: "double precision", nullable: false),
                    MinimumExhaustAirflow = table.Column<double>(type: "double precision", nullable: false),
                    MaximumImbalancePct = table.Column<double>(type: "double precision", nullable: false),
                    HasHeatRecovery = table.Column<bool>(type: "boolean", nullable: false),
                    HasSupplyHeater = table.Column<bool>(type: "boolean", nullable: false),
                    HasSupplyAirTemperatureSensor = table.Column<bool>(type: "boolean", nullable: false),
                    HasOutdoorTemperatureSensor = table.Column<bool>(type: "boolean", nullable: false),
                    FrostProtectionEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    FrostProtectionTemperature = table.Column<double>(type: "double precision", nullable: false),
                    MinimumSupplyAirTemperature = table.Column<double>(type: "double precision", nullable: false),
                    MaximumSupplyAirTemperature = table.Column<double>(type: "double precision", nullable: false),
                    DefaultHeatRecoveryEfficiency = table.Column<double>(type: "double precision", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ventilation_configurations", x => x.EngineeringSystemId);
                    table.ForeignKey(
                        name: "FK_ventilation_configurations_engineering_systems_EngineeringSystemId",
                        column: x => x.EngineeringSystemId,
                        principalSchema: "engineering",
                        principalTable: "engineering_systems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "thermal_configurations",
                schema: "engineering",
                columns: table => new
                {
                    EngineeringSystemId = table.Column<Guid>(type: "uuid", nullable: false),
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    DesignSupplyTemperature = table.Column<double>(type: "double precision", nullable: false),
                    DesignReturnTemperature = table.Column<double>(type: "double precision", nullable: false),
                    MinimumSupplyTemperature = table.Column<double>(type: "double precision", nullable: false),
                    MaximumSupplyTemperature = table.Column<double>(type: "double precision", nullable: false),
                    DesignHeatLoad = table.Column<double>(type: "double precision", nullable: false),
                    SystemThermalMass = table.Column<double>(type: "double precision", nullable: false),
                    WeatherCompensationEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    WeatherCompensationMinOutdoor = table.Column<double>(type: "double precision", nullable: false),
                    WeatherCompensationMaxOutdoor = table.Column<double>(type: "double precision", nullable: false),
                    WeatherCompensationMinSupply = table.Column<double>(type: "double precision", nullable: false),
                    WeatherCompensationMaxSupply = table.Column<double>(type: "double precision", nullable: false),
                    WeatherCompensationSlope = table.Column<double>(type: "double precision", nullable: false),
                    WeatherCompensationParallelShift = table.Column<double>(type: "double precision", nullable: false),
                    FreezeProtectionEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    FreezeProtectionTemperature = table.Column<double>(type: "double precision", nullable: false),
                    FreezeProtectionSupplyTemperature = table.Column<double>(type: "double precision", nullable: false),
                    MaximumReturnTemperature = table.Column<double>(type: "double precision", nullable: false),
                    MaximumTempRiseRate = table.Column<double>(type: "double precision", nullable: false),
                    HasBufferTank = table.Column<bool>(type: "boolean", nullable: false),
                    BufferTankVolume = table.Column<double>(type: "double precision", nullable: false),
                    HasDHW = table.Column<bool>(type: "boolean", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_thermal_configurations", x => x.EngineeringSystemId);
                    table.ForeignKey(
                        name: "FK_thermal_configurations_engineering_systems_EngineeringSystemId",
                        column: x => x.EngineeringSystemId,
                        principalSchema: "engineering",
                        principalTable: "engineering_systems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            // Indexes matching the model snapshot
            migrationBuilder.CreateIndex(
                name: "IX_command_plans_NeedId",
                schema: "engineering",
                table: "command_plans",
                column: "NeedId");

            migrationBuilder.CreateIndex(
                name: "IX_command_plans_IdempotencyKey",
                schema: "engineering",
                table: "command_plans",
                column: "IdempotencyKey",
                unique: true,
                filter: "\"IdempotencyKey\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_command_plan_steps_DeviceRole",
                schema: "engineering",
                table: "command_plan_steps",
                column: "DeviceRole");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "thermal_configurations", schema: "engineering");
            migrationBuilder.DropTable(name: "ventilation_configurations", schema: "engineering");

            migrationBuilder.DropIndex(
                name: "IX_command_plan_steps_DeviceRole",
                schema: "engineering",
                table: "command_plan_steps");
            migrationBuilder.DropIndex(
                name: "IX_command_plans_IdempotencyKey",
                schema: "engineering",
                table: "command_plans");
            migrationBuilder.DropIndex(
                name: "IX_command_plans_NeedId",
                schema: "engineering",
                table: "command_plans");

            migrationBuilder.DropColumn(name: "Version", schema: "engineering", table: "engineering_capabilities");
            migrationBuilder.DropColumn(name: "Version", schema: "engineering", table: "engineering_resources");

            migrationBuilder.DropColumn(name: "FailureCode", schema: "engineering", table: "command_plan_steps");
            migrationBuilder.DropColumn(name: "CompletedAt", schema: "engineering", table: "command_plan_steps");
            migrationBuilder.DropColumn(name: "StartedAt", schema: "engineering", table: "command_plan_steps");
            migrationBuilder.DropColumn(name: "Status", schema: "engineering", table: "command_plan_steps");
            migrationBuilder.DropColumn(name: "Required", schema: "engineering", table: "command_plan_steps");
            migrationBuilder.DropColumn(name: "ExecutionMode", schema: "engineering", table: "command_plan_steps");
            migrationBuilder.DropColumn(name: "DeviceRole", schema: "engineering", table: "command_plan_steps");
            migrationBuilder.RenameColumn(name: "Sequence", schema: "engineering", table: "command_plan_steps", newName: "Order");

            migrationBuilder.DropColumn(name: "ExpiresAt", schema: "engineering", table: "command_plans");
            migrationBuilder.DropColumn(name: "CancelledAt", schema: "engineering", table: "command_plans");
            migrationBuilder.DropColumn(name: "FailedAt", schema: "engineering", table: "command_plans");
            migrationBuilder.DropColumn(name: "StartedAt", schema: "engineering", table: "command_plans");
            migrationBuilder.DropColumn(name: "PlannedAt", schema: "engineering", table: "command_plans");
            migrationBuilder.DropColumn(name: "IdempotencyKey", schema: "engineering", table: "command_plans");
            migrationBuilder.DropColumn(name: "CausationId", schema: "engineering", table: "command_plans");
            migrationBuilder.DropColumn(name: "CorrelationId", schema: "engineering", table: "command_plans");
            migrationBuilder.DropColumn(name: "NeedId", schema: "engineering", table: "command_plans");
            migrationBuilder.DropColumn(name: "RequestedEffect", schema: "engineering", table: "command_plans");
            migrationBuilder.DropColumn(name: "ResourceAllocationId", schema: "engineering", table: "command_plans");
            migrationBuilder.DropColumn(name: "StrategyStrategyId", schema: "engineering", table: "command_plans");
            migrationBuilder.DropColumn(name: "RoomId", schema: "engineering", table: "command_plans");
            migrationBuilder.DropColumn(name: "BuildingId", schema: "engineering", table: "command_plans");
        }
    }
}
