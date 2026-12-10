using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MIO.Migrations
{
    /// <summary>
    /// M-08 (Phase 5, OD-75 Option 2): the Uploads registry — current owner (nullable FK to
    /// Users, NO ACTION, cleared on account deletion), immutable original uploader, provider,
    /// server-generated storage key, purpose, detected type, size, verification and first
    /// attachment of every uploaded file. Additive only: no existing column or row is changed;
    /// existing image values stay as they are (legacy, OD-66) and the table starts empty.
    /// </summary>
    public partial class AddMediaUploads : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Uploads",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OwnerUserId = table.Column<int>(type: "int", nullable: true),
                    UploadedByUserId = table.Column<int>(type: "int", nullable: false),
                    Provider = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: false),
                    StorageKey = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: false),
                    Purpose = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    ContentType = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    SizeBytes = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    VerifiedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    AttachedKind = table.Column<string>(type: "nvarchar(30)", maxLength: 30, nullable: true),
                    FirstAttachedAt = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Uploads", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Uploads_Users_OwnerUserId",
                        column: x => x.OwnerUserId,
                        principalTable: "Users",
                        principalColumn: "Id");
                    table.CheckConstraint("CK_Uploads_AttachedKind", "[AttachedKind] IS NULL OR [AttachedKind] IN ('Problem', 'ContestSolution', 'BankSolution', 'Comment', 'Profile', 'Gallery')");
                    table.CheckConstraint("CK_Uploads_Owner", "[OwnerUserId] IS NULL OR [OwnerUserId] = [UploadedByUserId]");
                    table.CheckConstraint("CK_Uploads_Provider", "[Provider] IN ('Local', 'S3')");
                    table.CheckConstraint("CK_Uploads_Purpose", "[Purpose] IN ('Content', 'ProfileImage', 'Gallery')");
                    table.CheckConstraint("CK_Uploads_SizeBytes", "[SizeBytes] >= 0");
                });

            migrationBuilder.CreateIndex(
                name: "IX_Uploads_OwnerUserId_CreatedAt",
                table: "Uploads",
                columns: new[] { "OwnerUserId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_Uploads_UploadedByUserId_CreatedAt",
                table: "Uploads",
                columns: new[] { "UploadedByUserId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_Uploads_StorageKey",
                table: "Uploads",
                column: "StorageKey",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Rolling back must never discard ownership records of uploaded files: refused
            // as soon as one upload has been registered (they would have to be exported and
            // reviewed first).
            migrationBuilder.Sql(@"
IF EXISTS (SELECT 1 FROM [Uploads])
    THROW 51000, 'M-08 rollback refused: the Uploads table contains registered uploads.', 1;");

            migrationBuilder.DropTable(
                name: "Uploads");
        }
    }
}
