using System;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ClimateHub.Modules.EngineeringSystems.Infrastructure.Migrations
{
    /// <summary>
    /// Aligns the engineering_systems table with the current domain model. The earlier
    /// schema migration predates the addition of audit/lifecycle columns on EngineeringSystem.
    /// Adds the missing NOT NULL columns with server defaults and then removes the defaults so
    /// the application controls the values going forward.
    /// </summary>
    [DbContext(typeof(ClimateHub.Modules.EngineeringSystems.Infrastructure.EngineeringSystemsDbContext))]
    [Migration("20260813000000_AddEngineeringSystemAuditColumns")]
    public partial class AddEngineeringSystemAuditColumns : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "CreatedAt",
                schema: "engineering",
                table: "engineering_systems",
                type: "timestamp with time zone",
                nullable: false,
                defaultValueSql: "now()");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "UpdatedAt",
                schema: "engineering",
                table: "engineering_systems",
                type: "timestamp with time zone",
                nullable: false,
                defaultValueSql: "now()");

            migrationBuilder.AddColumn<string>(
                name: "Lifecycle",
                schema: "engineering",
                table: "engineering_systems",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Active");

            migrationBuilder.AddColumn<string>(
                name: "OperationalStatus",
                schema: "engineering",
                table: "engineering_systems",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Healthy");

            migrationBuilder.AddColumn<int>(
                name: "LegacyStatus",
                schema: "engineering",
                table: "engineering_systems",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            // The columns are now populated by the application; drop the transient defaults.
            migrationBuilder.Sql(
                "ALTER TABLE engineering.engineering_systems ALTER COLUMN \"CreatedAt\" DROP DEFAULT;");
            migrationBuilder.Sql(
                "ALTER TABLE engineering.engineering_systems ALTER COLUMN \"UpdatedAt\" DROP DEFAULT;");
            migrationBuilder.Sql(
                "ALTER TABLE engineering.engineering_systems ALTER COLUMN \"Lifecycle\" DROP DEFAULT;");
            migrationBuilder.Sql(
                "ALTER TABLE engineering.engineering_systems ALTER COLUMN \"OperationalStatus\" DROP DEFAULT;");
            migrationBuilder.Sql(
                "ALTER TABLE engineering.engineering_systems ALTER COLUMN \"LegacyStatus\" DROP DEFAULT;");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LegacyStatus",
                schema: "engineering",
                table: "engineering_systems");
            migrationBuilder.DropColumn(
                name: "OperationalStatus",
                schema: "engineering",
                table: "engineering_systems");
            migrationBuilder.DropColumn(
                name: "Lifecycle",
                schema: "engineering",
                table: "engineering_systems");
            migrationBuilder.DropColumn(
                name: "UpdatedAt",
                schema: "engineering",
                table: "engineering_systems");
            migrationBuilder.DropColumn(
                name: "CreatedAt",
                schema: "engineering",
                table: "engineering_systems");
        }
    }
}
