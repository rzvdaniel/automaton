using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Automaton.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class GatewayTunnelKey : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "GatewayId",
                table: "Runners",
                type: "citext",
                maxLength: 12,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "GatewayKeyHash",
                table: "Runners",
                type: "citext",
                maxLength: 64,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "GatewayId",
                table: "Runners");

            migrationBuilder.DropColumn(
                name: "GatewayKeyHash",
                table: "Runners");
        }
    }
}
