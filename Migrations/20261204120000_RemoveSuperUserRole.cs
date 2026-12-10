using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MIO.Infrastructure;

#nullable disable

namespace MIO.Migrations
{
    /// <summary>
    /// Data-only migration: removes the unused SuperUser role and renumbers
    /// the roles to Admin = 1, Trainer = 2, Student = 3 (was Admin = 1,
    /// SuperUser = 2, Trainer = 3, Student = 4). Any leftover SuperUser
    /// account is demoted to Student (least privilege; the startup backfill
    /// creates its Student profile).
    /// </summary>
    [DbContext(typeof(AppDbContext))]
    [Migration("20261204120000_RemoveSuperUserRole")]
    public partial class RemoveSuperUserRole : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
UPDATE [Users] SET [RoleID] = CASE [RoleID]
    WHEN 2 THEN 3   -- SuperUser -> Student
    WHEN 3 THEN 2   -- Trainer
    WHEN 4 THEN 3   -- Student
    ELSE [RoleID] END
WHERE [RoleID] IN (2, 3, 4);");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
UPDATE [Users] SET [RoleID] = CASE [RoleID]
    WHEN 2 THEN 3   -- Trainer
    WHEN 3 THEN 4   -- Student
    ELSE [RoleID] END
WHERE [RoleID] IN (2, 3);");
        }
    }
}
