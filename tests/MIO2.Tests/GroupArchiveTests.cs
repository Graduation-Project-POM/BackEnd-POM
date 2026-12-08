using System.Net;
using System.Net.Http.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MIO.Core.Entities;
using MIO.Core.Enums;
using MIO2.Core.Entities;
using MIO.Infrastructure;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>OD-46, OD-56, M-09: groups with history are archived, never deleted.</summary>
[Collection(ApiCollection.Name)]
public class GroupArchiveTests(ApiFixture api)
{
    private sealed record Scenario(TestUser Trainer, TestUser Student, TestContest Contest, int SubmissionId, string Marker);

    /// <summary>A group with one ended contest, a member, and that member's graded submission.</summary>
    private async Task<Scenario> ArrangeAsync(int startsInHours = -3, int endsInHours = -1)
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(startsInHours), TimeSpan.FromHours(endsInHours), students: student);
        var marker = "HISTORY-" + Guid.NewGuid().ToString("N");
        var submissionId = startsInHours < 0 ? await api.Data.AddContestSubmissionAsync(contest, student, marker, score: endsInHours < 0 ? 6 : null) : 0;
        return new Scenario(trainer, student, contest, submissionId, marker);
    }

    private static string Archive(int groupId) => $"/Group/{groupId}/archive";

    private Task<(bool Archived, DateTime? At)> StateAsync(int groupId) => api.WithDbAsync(async db =>
    {
        var g = await db.Groups.AsNoTracking().SingleAsync(x => x.Id == groupId);
        return (g.IsArchived, g.ArchivedAt);
    });

    [Fact]
    public async Task Group_with_an_ended_contest_is_archived_and_everything_in_it_is_kept()
    {
        var s = await ArrangeAsync();
        var owner = await api.Data.ClientForAsync(s.Trainer);

        // It cannot be deleted …
        Assert.Equal("GROUP_HAS_HISTORY", await (await owner.DeleteAsync($"/Group/{s.Contest.GroupId}")).ErrorCodeAsync());
        // … but it can be archived.
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsync(Archive(s.Contest.GroupId), null)).StatusCode);

        var (archived, at) = await StateAsync(s.Contest.GroupId);
        Assert.True(archived);
        Assert.NotNull(at);

        // Group, trainer, membership, link, contest (not archived!), submission, grade: all as before.
        Assert.Equal(s.Trainer.TrainerId, await api.WithDbAsync(db => db.Groups.Where(g => g.Id == s.Contest.GroupId).Select(g => g.TrainerId).SingleAsync()));
        Assert.True(await api.WithDbAsync(db => db.GroupStudents.AnyAsync(gs => gs.GroupId == s.Contest.GroupId && gs.StudentId == s.Student.StudentId)));
        Assert.True(await api.WithDbAsync(db => db.GroupContests.AnyAsync(gc => gc.GroupId == s.Contest.GroupId && gc.ContestId == s.Contest.ContestId)));
        Assert.False(await api.WithDbAsync(db => db.Contests.Where(c => c.Id == s.Contest.ContestId).Select(c => c.IsDeleted).SingleAsync()));
        Assert.Equal(6, await api.WithDbAsync(db => db.ProblemStudents.Where(x => x.Id == s.SubmissionId).Select(x => x.Score).SingleAsync()));

        // Still not deletable after archiving, by anyone.
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        foreach (var client in new[] { owner, admin })
            Assert.Equal("GROUP_HAS_HISTORY", await (await client.DeleteAsync($"/Group/{s.Contest.GroupId}")).ErrorCodeAsync());
        Assert.True(await api.WithDbAsync(db => db.Groups.AnyAsync(g => g.Id == s.Contest.GroupId)));

        // Archiving again changes nothing.
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsync(Archive(s.Contest.GroupId), null)).StatusCode);
        Assert.Equal(at, (await StateAsync(s.Contest.GroupId)).At);
    }

    [Fact]
    public async Task Archived_group_leaves_the_default_lists_but_its_history_stays_reviewable_and_gradable()
    {
        var s = await ArrangeAsync();
        var owner = await api.Data.ClientForAsync(s.Trainer);
        var student = await api.Data.ClientForAsync(s.Student);
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsync(Archive(s.Contest.GroupId), null)).StatusCode);
        static bool Has(System.Text.Json.JsonElement list, int id) => list.EnumerateArray().Any(g => g.GetProperty("id").GetInt32() == id);

        // Hidden from the default lists of trainer, admin and student …
        Assert.False(Has(await (await owner.GetAsync("/Group")).ReadJsonAsync(), s.Contest.GroupId));
        Assert.False(Has(await (await admin.GetAsync("/Group")).ReadJsonAsync(), s.Contest.GroupId));
        Assert.False(Has(await (await student.GetAsync("/Group/my")).ReadJsonAsync(), s.Contest.GroupId));
        // … shown on request, marked as archived.
        var all = await (await owner.GetAsync("/Group?includeArchived=true")).ReadJsonAsync();
        Assert.True(all.EnumerateArray().Single(g => g.GetProperty("id").GetInt32() == s.Contest.GroupId).GetProperty("isArchived").GetBoolean());
        Assert.True((await (await owner.GetAsync($"/Group/{s.Contest.GroupId}")).ReadJsonAsync()).GetProperty("isArchived").GetBoolean());
        // Another trainer still cannot see it, with or without the switch.
        var stranger = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Trainer));
        Assert.False(Has(await (await stranger.GetAsync("/Group?includeArchived=true")).ReadJsonAsync(), s.Contest.GroupId));
        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.GetAsync($"/Group/{s.Contest.GroupId}")).StatusCode);

        // The student still reviews the contest and their own work and result.
        Assert.Contains(s.Marker, await (await student.GetAsync($"/Contest/{s.Contest.ContestId}/my-problems")).Content.ReadAsStringAsync());
        Assert.Contains(s.Marker, await (await student.GetAsync("/api/Problems/my/submissions")).Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await student.GetAsync($"/Contest/{s.Contest.ContestId}/leaderboard")).StatusCode);
        Assert.Contains((await (await student.GetAsync($"/Group/student/{s.Student.StudentId}/contests")).ReadJsonAsync()).EnumerateArray(),
            c => c.GetProperty("contestId").GetInt32() == s.Contest.ContestId);

        // The group's trainer still lists and grades the submissions.
        var listed = await owner.GetAsync($"/api/Problems/{s.Contest.ProblemId}/submissions?contestId={s.Contest.ContestId}");
        Assert.Contains(s.Marker, await listed.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await owner.PutAsJsonAsync($"/api/Problems/submissions/{s.SubmissionId}/grade", new { grade = 9, feedback = "after archiving" })).StatusCode);
        Assert.Equal(9, await api.WithDbAsync(db => db.ProblemStudents.Where(x => x.Id == s.SubmissionId).Select(x => x.Score).SingleAsync()));
        Assert.Equal(1, (await (await owner.GetAsync($"/Group/{s.Contest.GroupId}/students")).ReadJsonAsync()).GetArrayLength());

        // Archiving the group opened nothing: an outsider still sees none of it.
        var outsider = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));
        Assert.DoesNotContain(s.Marker, await (await outsider.GetAsync($"/Contest/{s.Contest.ContestId}/my-problems")).Content.ReadAsStringAsync());
        Assert.False((await outsider.GetAsync($"/Contest/{s.Contest.ContestId}/leaderboard")).IsSuccessStatusCode);
    }

    [Fact]
    public async Task Group_with_a_contest_cancelled_after_its_start_is_archived_the_same_way()
    {
        var s = await ArrangeAsync(-1, 1);
        var owner = await api.Data.ClientForAsync(s.Trainer);
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsync($"/Contest/{s.Contest.ContestId}/cancel", null)).StatusCode);
        var cancelledAt = await api.WithDbAsync(db => db.Contests.Where(c => c.Id == s.Contest.ContestId).Select(c => c.CancelledAt).SingleAsync());

        Assert.Equal("GROUP_HAS_HISTORY", await (await owner.DeleteAsync($"/Group/{s.Contest.GroupId}")).ErrorCodeAsync());
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsync(Archive(s.Contest.GroupId), null)).StatusCode);

        Assert.True((await StateAsync(s.Contest.GroupId)).Archived);
        Assert.Equal(cancelledAt, await api.WithDbAsync(db => db.Contests.Where(c => c.Id == s.Contest.ContestId).Select(c => c.CancelledAt).SingleAsync()));
        Assert.True(await api.WithDbAsync(db => db.ProblemStudents.AnyAsync(x => x.Id == s.SubmissionId)));
        Assert.Contains(s.Marker, await (await (await api.Data.ClientForAsync(s.Student)).GetAsync("/api/Problems/my/submissions")).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Group_with_a_running_or_an_upcoming_contest_cannot_be_archived()
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));

        var running = await ArrangeAsync(-1, 1);
        foreach (var client in new[] { await api.Data.ClientForAsync(running.Trainer), admin })
        {
            var response = await client.PostAsync(Archive(running.Contest.GroupId), null);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal("CONTEST_RUNNING", await response.ErrorCodeAsync());
        }
        Assert.False((await StateAsync(running.Contest.GroupId)).Archived);

        // An ended contest plus an upcoming one in the same group: the upcoming one blocks.
        var mixed = await ArrangeAsync();
        var upcomingId = await api.WithDbAsync(async db =>
        {
            var contest = new Contest
            {
                Title = "upcoming", TrainerId = mixed.Trainer.TrainerId,
                StartAt = api.Factory.Clock.UtcNow.AddHours(1), EndAt = api.Factory.Clock.UtcNow.AddHours(2),
            };
            db.Contests.Add(contest);
            db.GroupContests.Add(new GroupContest { GroupId = mixed.Contest.GroupId, Contest = contest, AddDate = DateOnly.FromDateTime(api.Factory.Clock.UtcNow) });
            await db.SaveChangesAsync();
            return contest.Id;
        });
        var owner = await api.Data.ClientForAsync(mixed.Trainer);
        var refused = await owner.PostAsync(Archive(mixed.Contest.GroupId), null);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("GROUP_HAS_UPCOMING_CONTESTS", await refused.ErrorCodeAsync());
        Assert.False((await StateAsync(mixed.Contest.GroupId)).Archived);

        // Once the upcoming contest is cancelled (before its start) the group can be archived,
        // and that cancelled contest is left exactly as it is.
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsync($"/Contest/{upcomingId}/cancel", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsync(Archive(mixed.Contest.GroupId), null)).StatusCode);
        Assert.False(await api.WithDbAsync(db => db.Contests.Where(c => c.Id == upcomingId).Select(c => c.IsDeleted).SingleAsync()));
    }

    [Fact]
    public async Task Archived_group_accepts_no_new_members_removals_or_contests()
    {
        var s = await ArrangeAsync();
        var owner = await api.Data.ClientForAsync(s.Trainer);
        var newcomer = await api.Data.CreateUserAsync(Role.Student);
        var upcomingElsewhere = await api.Data.CreateContestAsync(s.Trainer, TimeSpan.FromHours(1), TimeSpan.FromHours(2));
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsync(Archive(s.Contest.GroupId), null)).StatusCode);
        var now = api.Factory.Clock.UtcNow;

        var attempts = new[]
        {
            await owner.PostAsJsonAsync($"/Group/{s.Contest.GroupId}/students", new { studentIds = new[] { newcomer.StudentId } }),
            await owner.DeleteAsync($"/Group/{s.Contest.GroupId}/students/{s.Student.StudentId}"),
            await owner.PutAsJsonAsync($"/Contest/{upcomingElsewhere.ContestId}", new { groupId = s.Contest.GroupId }),
            await owner.PostAsJsonAsync("/Contest", new
            {
                title = "New contest", groupId = s.Contest.GroupId, problemIds = new[] { s.Contest.ProblemId },
                startAt = now.AddDays(1), endAt = now.AddDays(1).AddHours(2),
            }),
        };

        foreach (var attempt in attempts)
        {
            Assert.Equal(HttpStatusCode.Conflict, attempt.StatusCode);
            Assert.Equal("GROUP_ARCHIVED", await attempt.ErrorCodeAsync());
        }
        Assert.Equal([s.Student.StudentId!.Value], await api.WithDbAsync(db =>
            db.GroupStudents.Where(gs => gs.GroupId == s.Contest.GroupId).Select(gs => gs.StudentId).ToArrayAsync()));
        Assert.Equal([s.Contest.ContestId], await api.WithDbAsync(db =>
            db.GroupContests.Where(gc => gc.GroupId == s.Contest.GroupId).Select(gc => gc.ContestId).ToArrayAsync()));
        Assert.Equal([upcomingElsewhere.GroupId], await api.WithDbAsync(db =>
            db.GroupContests.Where(gc => gc.ContestId == upcomingElsewhere.ContestId).Select(gc => gc.GroupId).ToArrayAsync()));
    }

    [Fact]
    public async Task Only_the_groups_trainer_or_an_admin_can_archive_it()
    {
        var s = await ArrangeAsync();

        foreach (var user in new[] { await api.Data.CreateUserAsync(Role.Trainer), s.Student })
            Assert.Equal(HttpStatusCode.Forbidden, (await (await api.Data.ClientForAsync(user)).PostAsync(Archive(s.Contest.GroupId), null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.Data.AnonymousClient().PostAsync(Archive(s.Contest.GroupId), null)).StatusCode);
        Assert.False((await StateAsync(s.Contest.GroupId)).Archived);

        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsync(Archive(int.MaxValue), null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync(Archive(s.Contest.GroupId), null)).StatusCode);
        Assert.True((await StateAsync(s.Contest.GroupId)).Archived);
    }

    [Fact]
    public async Task Group_archive_migration_keeps_every_group_and_can_be_rolled_back_and_reapplied()
    {
        const string previous = "20261205164018_AddUserTokens";
        const string archive = "20261205170559_AddGroupArchive";
        var applied = await api.WithDbAsync(async db => (await db.Database.GetAppliedMigrationsAsync()).ToList());
        Assert.Equal(applied.IndexOf(previous) + 1, applied.IndexOf(archive));

        var database = new TestDatabase();
        try
        {
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(database.ConnectionString).Options;
            await using (var db = new AppDbContext(options))
                await db.GetService<IMigrator>().MigrateAsync(previous);

            Execute(database, """
                INSERT INTO Users (FirstName, LastName, Email, UserName, PasswordHash, PasswordSalt, ProfileImageUrl, IsActive, CreatedAt, LastUpdatedAt, RoleID)
                VALUES ('Synthetic', 'Trainer', 't@example.test', 'syn.trainer', 0x01, 0x02, '', 1, SYSUTCDATETIME(), SYSUTCDATETIME(), 2),
                       ('Synthetic', 'Student', 's@example.test', 'syn.student', 0x01, 0x02, '', 1, SYSUTCDATETIME(), SYSUTCDATETIME(), 3);
                INSERT INTO Trainers (UserId, Specialization, IsAccepted) SELECT Id, 'Testing', 1 FROM Users WHERE UserName = 'syn.trainer';
                INSERT INTO Students (UserId, GradeLevel, City, SchoolName, NationalId, IsAccepted, ProblemSolved, Score, TotalPoints, JoinYear)
                SELECT Id, '10', 'Testville', 'Synthetic School', '900000001', 1, 0, 0, 0, '2026-01-01' FROM Users WHERE UserName = 'syn.student';
                INSERT INTO Groups (Name, Description, StartDate, TrainerId) SELECT 'Group A', 'first', '2026-01-01', Id FROM Trainers;
                INSERT INTO Groups (Name, Description, StartDate, TrainerId) VALUES ('Group B', NULL, '2026-02-01', NULL);
                INSERT INTO GroupStudents (GroupId, StudentId, JoinDate) SELECT g.Id, s.Id, SYSUTCDATETIME() FROM Groups g CROSS JOIN Students s WHERE g.Name = 'Group A';
                """);
            const string groups = """
                SELECT CONCAT((SELECT STRING_AGG(CONCAT(Id, ':', Name, ':', Description, ':', StartDate, ':', TrainerId), '|') WITHIN GROUP (ORDER BY Id) FROM Groups),
                              ' // ', (SELECT STRING_AGG(CONCAT(GroupId, '-', StudentId), '|') FROM GroupStudents))
                """;
            var before = Scalar(database, groups);

            await using (var db = new AppDbContext(options))
            {
                await db.Database.MigrateAsync();
                Assert.Empty(await db.Database.GetPendingMigrationsAsync());
                Assert.False(db.Database.HasPendingModelChanges());
            }
            Assert.Equal(before, Scalar(database, groups));
            Assert.Equal("2", Scalar(database, "SELECT COUNT(*) FROM Groups WHERE IsArchived = 0 AND ArchivedAt IS NULL"));

            await using (var db = new AppDbContext(options))
                await db.GetService<IMigrator>().MigrateAsync(previous);
            Assert.Equal("0", Scalar(database, "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('Groups') AND name IN ('IsArchived', 'ArchivedAt')"));
            Assert.Equal(before, Scalar(database, groups));

            await using (var db = new AppDbContext(options))
                await db.Database.MigrateAsync();
            Assert.Equal(before, Scalar(database, groups));
        }
        finally
        {
            database.Drop();
        }
    }

    private static void Execute(TestDatabase database, string sql)
    {
        using var connection = new SqlConnection(database.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static string Scalar(TestDatabase database, string sql)
    {
        using var connection = new SqlConnection(database.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar()) ?? "<null>";
    }
}
