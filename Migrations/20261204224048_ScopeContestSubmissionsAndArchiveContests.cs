using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MIO.Migrations
{
    /// <summary>
    /// 1. Contests can be archived (soft-deleted): IsDeleted + DeletedAt.
    /// 2. Contest submissions (ProblemStudents) get a ContestId, so a problem reused
    ///    in several contests keeps separate submissions, grades and leaderboard
    ///    results per contest. Uniqueness becomes (ContestId, ProblemId, StudentId).
    ///
    /// Existing rows are linked to a contest only when that is unambiguous:
    ///   - the problem belongs to exactly one contest, or
    ///   - it belongs to several, but the student participates in exactly one of them.
    /// Anything else is NOT guessed: the migration stops, lists the submissions it
    /// could not link, and rolls back (the database is left unchanged). To resolve,
    /// add ProblemStudents.ContestId (int NULL) by hand, fill it for those rows, and run
    /// it again: pre-filled values are kept, only empty ones are linked automatically.
    /// </summary>
    public partial class ScopeContestSubmissionsAndArchiveContests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsDeleted",
                table: "Contests",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "DeletedAt",
                table: "Contests",
                type: "datetime2",
                nullable: true);

            // Nullable first, so existing rows can be linked before the NOT NULL rule.
            // Skipped if an admin already added and filled it by hand (see the report below).
            migrationBuilder.Sql(@"
IF COL_LENGTH('ProblemStudents', 'ContestId') IS NULL
    ALTER TABLE ProblemStudents ADD ContestId int NULL;");

            // Unless the column was pre-filled by hand, link each submission to its contest.
            migrationBuilder.Sql(@"
WITH Candidates AS (
    SELECT ps.Id AS SubmissionId,
           cp.ContestsId AS ContestId,
           CASE WHEN EXISTS (SELECT 1 FROM ContestStudents cs
                             WHERE cs.ContestId = cp.ContestsId AND cs.StudentId = ps.StudentId)
                  OR EXISTS (SELECT 1 FROM GroupContests gc
                             JOIN GroupStudents gs ON gs.GroupId = gc.GroupId
                             WHERE gc.ContestId = cp.ContestsId AND gs.StudentId = ps.StudentId)
                THEN 1 ELSE 0 END AS IsParticipant
    FROM ProblemStudents ps
    JOIN ContestProblem cp ON cp.ProblemsID = ps.ProblemId
    WHERE ps.ContestId IS NULL
),
PerSubmission AS (
    SELECT SubmissionId,
           COUNT(*) AS ContestCount,
           SUM(IsParticipant) AS ParticipantCount,
           MIN(ContestId) AS OnlyContest,
           MIN(CASE WHEN IsParticipant = 1 THEN ContestId END) AS ParticipantContest
    FROM Candidates
    GROUP BY SubmissionId
)
UPDATE ps
SET ContestId = CASE WHEN x.ContestCount = 1 THEN x.OnlyContest
                     WHEN x.ParticipantCount = 1 THEN x.ParticipantContest END
FROM ProblemStudents ps
JOIN PerSubmission x ON x.SubmissionId = ps.Id;");

            // Report instead of guessing: stop (and roll back) if any row is still unlinked.
            migrationBuilder.Sql(@"
IF EXISTS (SELECT 1 FROM ProblemStudents WHERE ContestId IS NULL)
BEGIN
    DECLARE @list nvarchar(max) = (
        SELECT STRING_AGG(CONCAT('submission ', Id, ' (problem ', ProblemId, ', student ', StudentId, ')'), '; ')
        FROM ProblemStudents WHERE ContestId IS NULL);
    DECLARE @msg nvarchar(2048) = LEFT(CONCAT(
        N'ScopeContestSubmissions: these contest submissions cannot be linked to exactly one contest. ',
        N'Nothing was changed. To resolve: ALTER TABLE ProblemStudents ADD ContestId int NULL; set ContestId for these rows; then run the migration again: ', @list), 2048);
    THROW 50001, @msg, 1;
END");

            migrationBuilder.AlterColumn<int>(
                name: "ContestId",
                table: "ProblemStudents",
                type: "int",
                nullable: false,
                oldClrType: typeof(int),
                oldType: "int",
                oldNullable: true);

            migrationBuilder.DropIndex(
                name: "IX_ProblemStudents_ProblemId_StudentId",
                table: "ProblemStudents");

            migrationBuilder.CreateIndex(
                name: "IX_ProblemStudents_ContestId_ProblemId_StudentId",
                table: "ProblemStudents",
                columns: new[] { "ContestId", "ProblemId", "StudentId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ProblemStudents_ProblemId",
                table: "ProblemStudents",
                column: "ProblemId");

            migrationBuilder.AddForeignKey(
                name: "FK_ProblemStudents_Contests_ContestId",
                table: "ProblemStudents",
                column: "ContestId",
                principalTable: "Contests",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The old rule (one submission per problem per student) can't hold rows that
            // only differ by contest; refuse rather than delete student work.
            migrationBuilder.Sql(@"
IF EXISTS (SELECT 1 FROM ProblemStudents GROUP BY ProblemId, StudentId HAVING COUNT(*) > 1)
    THROW 50002, N'Cannot roll back: some students have submissions to the same problem in more than one contest.', 1;");

            migrationBuilder.DropForeignKey(
                name: "FK_ProblemStudents_Contests_ContestId",
                table: "ProblemStudents");

            migrationBuilder.DropIndex(
                name: "IX_ProblemStudents_ContestId_ProblemId_StudentId",
                table: "ProblemStudents");

            migrationBuilder.DropIndex(
                name: "IX_ProblemStudents_ProblemId",
                table: "ProblemStudents");

            migrationBuilder.DropColumn(
                name: "ContestId",
                table: "ProblemStudents");

            // Note: archived contests become visible again once IsDeleted is dropped.
            migrationBuilder.DropColumn(
                name: "DeletedAt",
                table: "Contests");

            migrationBuilder.DropColumn(
                name: "IsDeleted",
                table: "Contests");

            migrationBuilder.CreateIndex(
                name: "IX_ProblemStudents_ProblemId_StudentId",
                table: "ProblemStudents",
                columns: new[] { "ProblemId", "StudentId" },
                unique: true);
        }
    }
}
