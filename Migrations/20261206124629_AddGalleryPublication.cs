using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MIO.Migrations
{
    /// <summary>
    /// M-12 (Phase 5; OD-74, OD-77): Gallery publication state and audit, and the
    /// administrator relationship split into an immutable creator (AddedByUserId, back-filled
    /// from UploadedByID) and a live, clearable link (UploadedByID, now nullable, FK kept).
    /// Additive: every existing row keeps its id and values and starts unpublished; nothing is
    /// deleted or recreated. Rollback is refused whenever it would lose publication state,
    /// publication history or a cleared relationship.
    /// </summary>
    public partial class AddGalleryPublication : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<int>(
                name: "UploadedByID",
                table: "Gallery",
                type: "int",
                nullable: true,
                oldClrType: typeof(int),
                oldType: "int");

            migrationBuilder.AddColumn<int>(
                name: "AddedByUserId",
                table: "Gallery",
                type: "int",
                nullable: false,
                defaultValue: 0);

            // The creator of every existing record is its current administrator relationship.
            migrationBuilder.Sql("UPDATE [Gallery] SET [AddedByUserId] = [UploadedByID];");

            migrationBuilder.AddColumn<bool>(
                name: "IsPublished",
                table: "Gallery",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "PublishedAt",
                table: "Gallery",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PublishedByUserId",
                table: "Gallery",
                type: "int",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Gallery_Published",
                table: "Gallery",
                column: "Id",
                filter: "[IsPublished] = 1 AND [IsDeleted] = 0");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Gallery_PublicationAudit",
                table: "Gallery",
                sql: "([PublishedAt] IS NULL AND [PublishedByUserId] IS NULL) OR ([PublishedAt] IS NOT NULL AND [PublishedByUserId] IS NOT NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Gallery_PublishedHasAudit",
                table: "Gallery",
                sql: "[IsPublished] = 0 OR [PublishedAt] IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Gallery_PublishedNotRemoved",
                table: "Gallery",
                sql: "[IsPublished] = 0 OR [IsDeleted] = 0");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Gallery_Uploader",
                table: "Gallery",
                sql: "[UploadedByID] IS NULL OR [UploadedByID] = [AddedByUserId]");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Dropping the new columns must not discard meaningful state: a current or past
            // publication (its audit), or a relationship cleared by an account deletion (which
            // could not be restored to NOT NULL without inventing an owner). Never deleted to pass.
            migrationBuilder.Sql(@"
IF EXISTS (SELECT 1 FROM [Gallery]
           WHERE [IsPublished] = 1 OR [PublishedAt] IS NOT NULL OR [PublishedByUserId] IS NOT NULL
              OR [UploadedByID] IS NULL OR [UploadedByID] <> [AddedByUserId])
    THROW 51000, 'M-12 rollback refused: gallery publication state, publication history or cleared creator relationships would be lost.', 1;");

            migrationBuilder.DropIndex(
                name: "IX_Gallery_Published",
                table: "Gallery");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Gallery_PublicationAudit",
                table: "Gallery");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Gallery_PublishedHasAudit",
                table: "Gallery");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Gallery_PublishedNotRemoved",
                table: "Gallery");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Gallery_Uploader",
                table: "Gallery");

            migrationBuilder.DropColumn(
                name: "AddedByUserId",
                table: "Gallery");

            migrationBuilder.DropColumn(
                name: "IsPublished",
                table: "Gallery");

            migrationBuilder.DropColumn(
                name: "PublishedAt",
                table: "Gallery");

            migrationBuilder.DropColumn(
                name: "PublishedByUserId",
                table: "Gallery");

            migrationBuilder.AlterColumn<int>(
                name: "UploadedByID",
                table: "Gallery",
                type: "int",
                nullable: false,
                defaultValue: 0,
                oldClrType: typeof(int),
                oldType: "int",
                oldNullable: true);
        }
    }
}
