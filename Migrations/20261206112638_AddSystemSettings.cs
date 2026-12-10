using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MIO.Migrations
{
    /// <inheritdoc />
    public partial class AddSystemSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SystemSettings",
                columns: table => new
                {
                    Key = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Value = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedByUserId = table.Column<int>(type: "int", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SystemSettings", x => x.Key);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ProblemBankSubmissions_StudentId_ProblemId",
                table: "ProblemBankSubmissions",
                columns: new[] { "StudentId", "ProblemId" });

            // D-01: the approved default limit, stored once. UpdatedByUserId stays null for the seed.
            migrationBuilder.Sql(
                "INSERT INTO SystemSettings ([Key], [Value], UpdatedAt, UpdatedByUserId) " +
                "VALUES (N'ProblemBank.MaxSubmissionsPerStudentPerProblem', N'5', SYSUTCDATETIME(), NULL);");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Rolling back would discard settings chosen by an administrator. Refuse instead of
            // deleting them; only the untouched seed may be removed with the table.
            migrationBuilder.Sql(
                "IF EXISTS (SELECT 1 FROM SystemSettings WHERE UpdatedByUserId IS NOT NULL " +
                "OR [Key] <> N'ProblemBank.MaxSubmissionsPerStudentPerProblem' OR [Value] <> N'5') " +
                "THROW 51000, 'SystemSettings contains administrator changes; rollback refused so that nothing is lost.', 1;");

            migrationBuilder.DropTable(
                name: "SystemSettings");

            migrationBuilder.DropIndex(
                name: "IX_ProblemBankSubmissions_StudentId_ProblemId",
                table: "ProblemBankSubmissions");
        }
    }
}
