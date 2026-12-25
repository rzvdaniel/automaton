using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Automaton.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class CompanySignInTables : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CompanySignInSettings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    IsWorking = table.Column<bool>(type: "boolean", nullable: false),
                    Provider = table.Column<string>(type: "citext", maxLength: 32, nullable: false),
                    TenantOrDomain = table.Column<string>(type: "citext", maxLength: 256, nullable: false),
                    ClientId = table.Column<string>(type: "citext", maxLength: 256, nullable: false),
                    ProtectedClientSecret = table.Column<string>(type: "character varying(4096)", maxLength: 4096, nullable: false),
                    RequireForEveryone = table.Column<bool>(type: "boolean", nullable: false),
                    UpdatedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastTestAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastTestPassed = table.Column<bool>(type: "boolean", nullable: true),
                    LastTestError = table.Column<string>(type: "citext", maxLength: 512, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CompanySignInSettings", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "UserCompanyLinks",
                columns: table => new
                {
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Provider = table.Column<string>(type: "citext", maxLength: 32, nullable: false),
                    ProviderUserId = table.Column<string>(type: "citext", maxLength: 256, nullable: false),
                    TenantOrDomain = table.Column<string>(type: "citext", maxLength: 256, nullable: false),
                    PasswordAllowed = table.Column<bool>(type: "boolean", nullable: false),
                    LinkedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastCheckedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ProtectedProviderRefreshToken = table.Column<string>(type: "character varying(4096)", maxLength: 4096, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UserCompanyLinks", x => x.UserId);
                    table.ForeignKey(
                        name: "FK_UserCompanyLinks_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CompanySignInSettings_IsWorking",
                table: "CompanySignInSettings",
                column: "IsWorking",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_UserCompanyLinks_Provider_ProviderUserId",
                table: "UserCompanyLinks",
                columns: new[] { "Provider", "ProviderUserId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CompanySignInSettings");

            migrationBuilder.DropTable(
                name: "UserCompanyLinks");
        }
    }
}
