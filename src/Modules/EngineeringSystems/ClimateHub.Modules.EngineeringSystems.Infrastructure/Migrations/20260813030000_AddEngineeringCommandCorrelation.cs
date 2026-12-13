using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace ClimateHub.Modules.EngineeringSystems.Infrastructure.Migrations;

[DbContext(typeof(EngineeringSystemsDbContext))]
[Migration("20260813030000_AddEngineeringCommandCorrelation")]
public partial class AddEngineeringCommandCorrelation : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>("CommandId", "command_plan_steps", "uuid",
            schema: "engineering", nullable: true);
        migrationBuilder.AddColumn<DateTimeOffset>("ResourcesReleasedAt", "command_plans", "timestamp with time zone",
            schema: "engineering", nullable: true);
        migrationBuilder.CreateIndex("IX_command_plan_steps_CommandId", "command_plan_steps", "CommandId",
            schema: "engineering", unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex("IX_command_plan_steps_CommandId", "command_plan_steps", "engineering");
        migrationBuilder.DropColumn("CommandId", "command_plan_steps", "engineering");
        migrationBuilder.DropColumn("ResourcesReleasedAt", "command_plans", "engineering");
    }
}
