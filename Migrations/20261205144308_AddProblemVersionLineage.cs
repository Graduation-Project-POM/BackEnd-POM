using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MIO.Migrations
{
    /// <inheritdoc />
    public partial class AddProblemVersionLineage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "OriginProblemId",
                table: "Problems",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "VersionNumber",
                table: "Problems",
                type: "int",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.CreateIndex(
                name: "IX_Problems_OriginProblemId_VersionNumber",
                table: "Problems",
                columns: new[] { "OriginProblemId", "VersionNumber" },
                unique: true,
                filter: "[OriginProblemId] IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Problems_OriginNotSelf",
                table: "Problems",
                sql: "[OriginProblemId] IS NULL OR [OriginProblemId] <> [ID]");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Problems_VersionLineage",
                table: "Problems",
                sql: "([OriginProblemId] IS NULL AND [VersionNumber] = 1) OR ([OriginProblemId] IS NOT NULL AND [VersionNumber] >= 2)");

            migrationBuilder.AddForeignKey(
                name: "FK_Problems_Problems_OriginProblemId",
                table: "Problems",
                column: "OriginProblemId",
                principalTable: "Problems",
                principalColumn: "ID",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Problems_Problems_OriginProblemId",
                table: "Problems");

            migrationBuilder.DropIndex(
                name: "IX_Problems_OriginProblemId_VersionNumber",
                table: "Problems");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Problems_OriginNotSelf",
                table: "Problems");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Problems_VersionLineage",
                table: "Problems");

            migrationBuilder.DropColumn(
                name: "OriginProblemId",
                table: "Problems");

            migrationBuilder.DropColumn(
                name: "VersionNumber",
                table: "Problems");
        }
    }
}
