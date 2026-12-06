using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MIO.Migrations
{
    /// <inheritdoc />
    public partial class AllowEmailChangeTokenPurpose : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_UserTokens_Purpose",
                table: "UserTokens");

            migrationBuilder.AddCheckConstraint(
                name: "CK_UserTokens_Purpose",
                table: "UserTokens",
                sql: "[Purpose] IN ('EmailVerification', 'AccountActivation', 'PasswordReset', 'EmailChange')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_UserTokens_Purpose",
                table: "UserTokens");

            migrationBuilder.AddCheckConstraint(
                name: "CK_UserTokens_Purpose",
                table: "UserTokens",
                sql: "[Purpose] IN ('EmailVerification', 'AccountActivation', 'PasswordReset')");
        }
    }
}
