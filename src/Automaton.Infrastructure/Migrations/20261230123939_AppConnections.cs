using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Automaton.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AppConnections : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<List<string>>(
                name: "SensitiveOfferPaths",
                table: "WebApps",
                type: "text[]",
                nullable: false,
                defaultValueSql: "'{}'");

            migrationBuilder.CreateTable(
                name: "AppConnections",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AppId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "citext", maxLength: 60, nullable: false),
                    ProviderAppId = table.Column<Guid>(type: "uuid", nullable: false),
                    Offer = table.Column<string>(type: "citext", maxLength: 60, nullable: true),
                    ApprovedRules = table.Column<List<string>>(type: "text[]", nullable: false),
                    DeclinedRules = table.Column<List<string>>(type: "text[]", nullable: false),
                    ApprovedByAdministrator = table.Column<bool>(type: "boolean", nullable: false),
                    ApprovedOwner = table.Column<string>(type: "citext", maxLength: 200, nullable: true),
                    ApprovedAudience = table.Column<string>(type: "citext", maxLength: 20, nullable: true),
                    ChosenByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    DecidedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    DecidedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Revision = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AppConnections", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AppConnections_WebApps_AppId",
                        column: x => x.AppId,
                        principalTable: "WebApps",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_AppConnections_WebApps_ProviderAppId",
                        column: x => x.ProviderAppId,
                        principalTable: "WebApps",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AppConnections_AppId_Name",
                table: "AppConnections",
                columns: new[] { "AppId", "Name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AppConnections_ProviderAppId",
                table: "AppConnections",
                column: "ProviderAppId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AppConnections");

            migrationBuilder.DropColumn(
                name: "SensitiveOfferPaths",
                table: "WebApps");
        }
    }
}
