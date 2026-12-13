using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace ClimateHub.Modules.Climate.Infrastructure.Migrations;

[DbContext(typeof(ClimateDbContext))]
[Migration("20261207150600_EnsureUniqueRoomClimateGoal")]
public class EnsureUniqueRoomClimateGoal : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.CreateIndex(
        name: "IX_climate_goals_RoomId", schema: "climate", table: "climate_goals", column: "RoomId", unique: true);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropIndex(
        name: "IX_climate_goals_RoomId", schema: "climate", table: "climate_goals");
}
