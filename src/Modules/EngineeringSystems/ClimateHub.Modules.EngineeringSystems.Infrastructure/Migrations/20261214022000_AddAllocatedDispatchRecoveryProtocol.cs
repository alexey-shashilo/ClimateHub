using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace ClimateHub.Modules.EngineeringSystems.Infrastructure.Migrations;

[DbContext(typeof(EngineeringSystemsDbContext))]
[Migration("20261214022000_AddAllocatedDispatchRecoveryProtocol")]
public partial class AddAllocatedDispatchRecoveryProtocol : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
        => migrationBuilder.AddColumn<bool>("UsesDispatchRecoveryProtocol", "command_plans", "boolean",
            schema: "engineering", nullable: false, defaultValue: false);

    protected override void Down(MigrationBuilder migrationBuilder)
        => migrationBuilder.DropColumn("UsesDispatchRecoveryProtocol", "command_plans", "engineering");
}
