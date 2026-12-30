using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Automaton.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AppConnectionTokens : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "LastUsedAtUtc",
                table: "AppConnections",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProtectedToken",
                table: "AppConnections",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TokenHash",
                table: "AppConnections",
                type: "citext",
                maxLength: 64,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LastUsedAtUtc",
                table: "AppConnections");

            migrationBuilder.DropColumn(
                name: "ProtectedToken",
                table: "AppConnections");

            migrationBuilder.DropColumn(
                name: "TokenHash",
                table: "AppConnections");
        }
    }
}
