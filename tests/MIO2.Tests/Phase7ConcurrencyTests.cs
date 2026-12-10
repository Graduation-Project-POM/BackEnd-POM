using System.Net;
using System.Net.Http.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using MIO.Core.Enums;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>
/// Phase 7 (BUG-09 R1–R5, 7-D3): simultaneous requests on one disposable database with
/// READ_COMMITTED_SNAPSHOT on (see <see cref="RaceHost"/>). Every race runs at least 50 times;
/// after each one the stored rows must satisfy the invariant of that race, no request may answer
/// with a server error, every stored statistic must equal the oracle, and no application lock
/// may be left behind.
/// </summary>
public class Phase7ConcurrencyTests(RaceHost host) : IClassFixture<RaceHost>
{
    private const int Repetitions = 50;

    private PmoApiFactory F => host.Factory;
    private TestData Data => host.Data;

    private static async Task<HttpResponseMessage[]> RaceAsync(params Func<Task<HttpResponseMessage>>[] operations)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = operations.Select(op => Task.Run(async () => { await gate.Task; return await op(); })).ToArray();
        gate.SetResult();
        return await Task.WhenAll(tasks);
    }

    private static async Task AssertAllowedAsync(HttpResponseMessage response, string what, params HttpStatusCode[] allowed)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(allowed.Contains(response.StatusCode), $"{what}: unexpected {(int)response.StatusCode} {body}");
    }

    private async Task AssertConsistentAsync(string context)
    {
        (await P6.OracleAsync(F)).AssertAllStoredCounters(context);
        await using var connection = new SqlConnection(F.Database.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sys.dm_tran_locks WHERE resource_type = 'APPLICATION' AND resource_database_id = DB_ID()";
        Assert.Equal(0, (int)(await command.ExecuteScalarAsync())!);
    }

    private async Task<HttpClient> AdminAsync() => await Data.ClientForAsync(await Data.CreateUserAsync(Role.Admin));

    private static string Tag() => Guid.NewGuid().ToString("N")[..10];

    private static object NewAccount(string email, string? userName, string? phone, string lastName = "Person") => new
    {
        firstName = "Race", lastName, email, userName, phoneNumber = phone, roleID = (int)Role.Student, profileImageUrl = "",
    };

    private static string Phone() => "+9705" + Random.Shared.NextInt64(10_000_000, 99_999_999);

    /// <summary>Every account with the given addresses has exactly the profile of its role.</summary>
    private Task AssertProfilesCompleteAsync(params string[] emails) => P6.Db(F, async db =>
    {
        var rows = await db.Users.Where(u => emails.Contains(u.Email))
            .Select(u => new
            {
                u.Email, u.RoleID,
                Students = db.Students.Count(s => s.UserId == u.Id),
                Trainers = db.Trainers.Count(t => t.UserId == u.Id),
            }).ToListAsync();
        foreach (var row in rows)
        {
            Assert.Equal(row.RoleID == Role.Student ? 1 : 0, row.Students);
            Assert.Equal(row.RoleID == Role.Trainer ? 1 : 0, row.Trainers);
        }
        return 0;
    });

    // ── R1: account creation by an administrator ──────────────────────────────────────

    [Fact]
    public async Task R1a_same_email_one_account_and_EMAIL_EXISTS_for_the_other()
    {
        var admin = await AdminAsync();
        for (var i = 0; i < Repetitions; i++)
        {
            var email = $"r1a{Tag()}@example.test";
            var r = await RaceAsync(
                () => admin.PostAsJsonAsync("/User", NewAccount(email, "r1a" + Tag(), Phone())),
                () => admin.PostAsJsonAsync("/User", NewAccount(email, "r1a" + Tag(), Phone())));
            foreach (var x in r) await AssertAllowedAsync(x, "create", HttpStatusCode.OK, HttpStatusCode.Conflict);
            Assert.Single(r, x => x.StatusCode == HttpStatusCode.OK);
            Assert.Equal("EMAIL_EXISTS", await r.Single(x => x.StatusCode == HttpStatusCode.Conflict).ErrorCodeAsync());
            Assert.Equal(1, await P6.Db(F, db => db.Users.CountAsync(u => u.Email == email)));
            await AssertProfilesCompleteAsync(email);
            await AssertConsistentAsync($"R1a #{i}");
        }
    }

    [Fact]
    public async Task R1b_same_phone_one_account_and_PHONE_EXISTS_for_the_other()
    {
        var admin = await AdminAsync();
        for (var i = 0; i < Repetitions; i++)
        {
            var phone = Phone() + i;
            var a = $"r1b{Tag()}@example.test";
            var b = $"r1b{Tag()}@example.test";
            var r = await RaceAsync(
                () => admin.PostAsJsonAsync("/User", NewAccount(a, "r1b" + Tag(), phone)),
                () => admin.PostAsJsonAsync("/User", NewAccount(b, "r1b" + Tag(), phone)));
            foreach (var x in r) await AssertAllowedAsync(x, "create", HttpStatusCode.OK, HttpStatusCode.Conflict);
            Assert.Single(r, x => x.StatusCode == HttpStatusCode.OK);
            Assert.Equal("PHONE_EXISTS", await r.Single(x => x.StatusCode == HttpStatusCode.Conflict).ErrorCodeAsync());
            Assert.Equal(1, await P6.Db(F, db => db.Users.CountAsync(u => u.PhoneNumber == phone)));
            Assert.Equal(1, await P6.Db(F, db => db.Users.CountAsync(u => u.Email == a || u.Email == b)));
            await AssertProfilesCompleteAsync(a, b);
            await AssertConsistentAsync($"R1b #{i}");
        }
    }

    [Fact]
    public async Task R1c_same_requested_username_one_account_and_USERNAME_EXISTS_for_the_other()
    {
        var admin = await AdminAsync();
        for (var i = 0; i < Repetitions; i++)
        {
            var name = "r1c" + Tag();
            var a = $"r1c{Tag()}@example.test";
            var b = $"r1c{Tag()}@example.test";
            var r = await RaceAsync(
                () => admin.PostAsJsonAsync("/User", NewAccount(a, name, Phone())),
                () => admin.PostAsJsonAsync("/User", NewAccount(b, name, Phone())));
            foreach (var x in r) await AssertAllowedAsync(x, "create", HttpStatusCode.OK, HttpStatusCode.Conflict);
            Assert.Single(r, x => x.StatusCode == HttpStatusCode.OK);
            Assert.Equal("USERNAME_EXISTS", await r.Single(x => x.StatusCode == HttpStatusCode.Conflict).ErrorCodeAsync());
            Assert.Equal(1, await P6.Db(F, db => db.Users.CountAsync(u => u.UserName == name)));
            await AssertProfilesCompleteAsync(a, b);
            await AssertConsistentAsync($"R1c #{i}");
        }
    }

    [Fact]
    public async Task R1d_same_generated_username_both_accounts_are_created_with_different_names()
    {
        var admin = await AdminAsync();
        for (var i = 0; i < Repetitions; i++)
        {
            var last = "gen" + Tag();          // both requests generate "race.gen…" first
            var a = $"r1d{Tag()}@example.test";
            var b = $"r1d{Tag()}@example.test";
            var r = await RaceAsync(
                () => admin.PostAsJsonAsync("/User", NewAccount(a, null, Phone(), last)),
                () => admin.PostAsJsonAsync("/User", NewAccount(b, null, Phone(), last)));
            foreach (var x in r) await AssertAllowedAsync(x, "create", HttpStatusCode.OK);
            var names = await P6.Db(F, db => db.Users.Where(u => u.Email == a || u.Email == b).Select(u => u.UserName).ToListAsync());
            Assert.Equal(2, names.Count);
            Assert.Equal(2, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.All(names, n => Assert.StartsWith("race." + last, n));
            await AssertProfilesCompleteAsync(a, b);
            await AssertConsistentAsync($"R1d #{i}");
        }
    }

    // ── R2: adding students to a group ────────────────────────────────────────────────

    [Fact]
    public async Task R2_same_student_added_twice_and_adding_while_the_group_is_archived()
    {
        var admin = await AdminAsync();
        var trainer = await Data.CreateUserAsync(Role.Trainer);
        int added = 0, refused = 0;
        for (var i = 0; i < Repetitions; i++)
        {
            var student = await Data.CreateUserAsync(Role.Student);
            var group = await Data.CreateGroupAsync(trainer);
            var r = await RaceAsync(
                () => admin.PostAsJsonAsync($"/Group/{group}/students", new { studentIds = new[] { student.StudentId } }),
                () => admin.PostAsJsonAsync($"/Group/{group}/students", new { studentIds = new[] { student.StudentId } }));
            foreach (var x in r) await AssertAllowedAsync(x, "add", HttpStatusCode.OK);
            Assert.Equal(1, await P6.Db(F, db => db.GroupStudents.CountAsync(gs => gs.GroupId == group && gs.StudentId == student.StudentId)));

            var other = await Data.CreateUserAsync(Role.Student);
            var r2 = await RaceAsync(
                () => admin.PostAsJsonAsync($"/Group/{group}/students", new { studentIds = new[] { other.StudentId } }),
                () => admin.PostAsync($"/Group/{group}/archive", null));
            await AssertAllowedAsync(r2[1], "archive", HttpStatusCode.OK, HttpStatusCode.NoContent);
            await AssertAllowedAsync(r2[0], "add", HttpStatusCode.OK, HttpStatusCode.Conflict);
            var stored = await P6.Db(F, db => db.GroupStudents.CountAsync(gs => gs.GroupId == group && gs.StudentId == other.StudentId));
            if (r2[0].StatusCode == HttpStatusCode.OK) { added++; Assert.Equal(1, stored); }
            else { refused++; Assert.Equal("GROUP_ARCHIVED", await r2[0].ErrorCodeAsync()); Assert.Equal(0, stored); }
            Assert.True(await P6.Db(F, db => db.Groups.Where(g => g.Id == group).Select(g => g.IsArchived).SingleAsync()));
            await AssertConsistentAsync($"R2 #{i}");
        }
        Assert.Equal(Repetitions, added + refused);
    }

    [Fact]
    public async Task R2b_overlapping_bulk_additions_add_everyone_once_and_a_refused_request_adds_nobody()
    {
        var admin = await AdminAsync();
        var trainer = await Data.CreateUserAsync(Role.Trainer);
        for (var i = 0; i < Repetitions; i++)
        {
            var group = await Data.CreateGroupAsync(trainer);
            var a = await Data.CreateUserAsync(Role.Student);
            var b = await Data.CreateUserAsync(Role.Student);
            var c = await Data.CreateUserAsync(Role.Student);
            var r = await RaceAsync(
                () => admin.PostAsJsonAsync($"/Group/{group}/students", new { studentIds = new[] { a.StudentId, b.StudentId } }),
                () => admin.PostAsJsonAsync($"/Group/{group}/students", new { studentIds = new[] { b.StudentId, c.StudentId } }));
            foreach (var x in r) await AssertAllowedAsync(x, "bulk add", HttpStatusCode.OK);
            var members = await P6.Db(F, db => db.GroupStudents.Where(gs => gs.GroupId == group).Select(gs => gs.StudentId).ToListAsync());
            Assert.Equal(new[] { a.StudentId!.Value, b.StudentId!.Value, c.StudentId!.Value }.Order(), members.Order());

            // All-or-nothing: a request that names a student awaiting approval adds nobody, even a
            // student another request is adding at the same moment.
            var d = await Data.CreateUserAsync(Role.Student);
            var pending = await Data.CreateUserAsync(Role.Student, accepted: false);
            var r2 = await RaceAsync(
                () => admin.PostAsJsonAsync($"/Group/{group}/students", new { studentIds = new[] { d.StudentId, pending.StudentId } }),
                () => admin.PostAsJsonAsync($"/Group/{group}/students", new { studentIds = new[] { d.StudentId } }));
            await AssertAllowedAsync(r2[0], "mixed add", HttpStatusCode.BadRequest);
            Assert.Equal("STUDENT_NOT_ACCEPTED", await r2[0].ErrorCodeAsync());
            await AssertAllowedAsync(r2[1], "add", HttpStatusCode.OK);
            Assert.Equal(1, await P6.Db(F, db => db.GroupStudents.CountAsync(gs => gs.GroupId == group && gs.StudentId == d.StudentId)));
            Assert.Equal(0, await P6.Db(F, db => db.GroupStudents.CountAsync(gs => gs.GroupId == group && gs.StudentId == pending.StudentId)));
            await AssertConsistentAsync($"R2b #{i}");
        }
    }

    // ── R3: linking a contest to a group ──────────────────────────────────────────────

    private async Task<int> UnlinkedUpcomingContestAsync(TestUser trainer)
    {
        var contest = await Data.CreateContestAsync(trainer, TimeSpan.FromDays(1), TimeSpan.FromDays(2));
        await P6.Db(F, async db =>
        {
            db.GroupContests.RemoveRange(db.GroupContests.Where(gc => gc.ContestId == contest.ContestId));
            return await db.SaveChangesAsync();
        });
        return contest.ContestId;
    }

    private Task<List<int>> LinksAsync(int contestId) =>
        P6.Db(F, db => db.GroupContests.Where(gc => gc.ContestId == contestId).Select(gc => gc.GroupId).ToListAsync());

    [Fact]
    public async Task R3a_same_contest_linked_to_the_same_group_twice_or_to_two_groups()
    {
        var admin = await AdminAsync();
        var trainer = await Data.CreateUserAsync(Role.Trainer);
        for (var i = 0; i < Repetitions; i++)
        {
            var g1 = await Data.CreateGroupAsync(trainer);
            var g2 = await Data.CreateGroupAsync(trainer);

            var same = await UnlinkedUpcomingContestAsync(trainer);
            var r = await RaceAsync(
                () => admin.PostAsJsonAsync($"/Group/{g1}/contests", new { contestId = same }),
                () => admin.PostAsJsonAsync($"/Group/{g1}/contests", new { contestId = same }));
            foreach (var x in r) await AssertAllowedAsync(x, "link", HttpStatusCode.OK, HttpStatusCode.Conflict);
            Assert.Single(r, x => x.StatusCode == HttpStatusCode.OK);
            Assert.Equal(new[] { g1 }, await LinksAsync(same));

            var two = await UnlinkedUpcomingContestAsync(trainer);
            var r2 = await RaceAsync(
                () => admin.PostAsJsonAsync($"/Group/{g1}/contests", new { contestId = two }),
                () => admin.PostAsJsonAsync($"/Group/{g2}/contests", new { contestId = two }));
            foreach (var x in r2) await AssertAllowedAsync(x, "link", HttpStatusCode.OK, HttpStatusCode.Conflict);
            Assert.Single(r2, x => x.StatusCode == HttpStatusCode.OK);
            var winner = r2[0].StatusCode == HttpStatusCode.OK ? g1 : g2;
            Assert.Equal(new[] { winner }, await LinksAsync(two));
            await AssertConsistentAsync($"R3a #{i}");
        }
    }

    [Fact]
    public async Task R3b_linking_while_the_contest_is_cancelled_archived_or_moved_or_the_group_archived()
    {
        var admin = await AdminAsync();
        var trainer = await Data.CreateUserAsync(Role.Trainer);
        for (var i = 0; i < Repetitions; i++)
        {
            var target = await Data.CreateGroupAsync(trainer);

            // Cancellation: a cancelled contest is never linked afterwards.
            var c1 = await UnlinkedUpcomingContestAsync(trainer);
            var r = await RaceAsync(
                () => admin.PostAsJsonAsync($"/Group/{target}/contests", new { contestId = c1 }),
                () => admin.PostAsync($"/Contest/{c1}/cancel", null));
            await AssertAllowedAsync(r[0], "link/cancel", HttpStatusCode.OK, HttpStatusCode.Conflict);
            await AssertAllowedAsync(r[1], "cancel", HttpStatusCode.OK);
            if (r[0].StatusCode == HttpStatusCode.OK) Assert.Equal(new[] { target }, await LinksAsync(c1));
            else { Assert.Equal("CONTEST_CANCELLED", await r[0].ErrorCodeAsync()); Assert.Empty(await LinksAsync(c1)); }

            // Archival of the contest.
            var c2 = await UnlinkedUpcomingContestAsync(trainer);
            r = await RaceAsync(
                () => admin.PostAsJsonAsync($"/Group/{target}/contests", new { contestId = c2 }),
                () => admin.DeleteAsync($"/Contest/{c2}"));
            await AssertAllowedAsync(r[0], "link/archive", HttpStatusCode.OK, HttpStatusCode.NotFound);
            await AssertAllowedAsync(r[1], "archive", HttpStatusCode.OK, HttpStatusCode.NoContent);
            Assert.Equal(r[0].StatusCode == HttpStatusCode.OK ? 1 : 0, (await LinksAsync(c2)).Count);

            // A move of a linked contest and a link to a third group: exactly one link remains.
            var linked = await Data.CreateContestAsync(trainer, TimeSpan.FromDays(1), TimeSpan.FromDays(2));
            var moveTo = await Data.CreateGroupAsync(trainer);
            r = await RaceAsync(
                () => admin.PutAsJsonAsync($"/Contest/{linked.ContestId}", new { groupId = moveTo }),
                () => admin.PostAsJsonAsync($"/Group/{target}/contests", new { contestId = linked.ContestId }));
            await AssertAllowedAsync(r[0], "move", HttpStatusCode.OK);
            await AssertAllowedAsync(r[1], "link", HttpStatusCode.Conflict);
            Assert.Equal(new[] { moveTo }, await LinksAsync(linked.ContestId));

            // Archival of the group.
            var c3 = await UnlinkedUpcomingContestAsync(trainer);
            var archived = await Data.CreateGroupAsync(trainer);
            r = await RaceAsync(
                () => admin.PostAsJsonAsync($"/Group/{archived}/contests", new { contestId = c3 }),
                () => admin.PostAsync($"/Group/{archived}/archive", null));
            await AssertAllowedAsync(r[0], "link/archive-group", HttpStatusCode.OK, HttpStatusCode.Conflict);
            await AssertAllowedAsync(r[1], "archive-group", HttpStatusCode.OK, HttpStatusCode.NoContent, HttpStatusCode.Conflict);
            var links = await LinksAsync(c3);
            if (r[0].StatusCode == HttpStatusCode.OK) Assert.Equal(new[] { archived }, links);
            else Assert.Empty(links);
            await AssertConsistentAsync($"R3b #{i}");
        }
    }

    [Fact]
    public async Task R3c_linking_while_the_contest_starts()
    {
        var admin = await AdminAsync();
        var trainer = await Data.CreateUserAsync(Role.Trainer);
        for (var i = 0; i < Repetitions; i++)
        {
            var group = await Data.CreateGroupAsync(trainer);
            var contest = await UnlinkedUpcomingContestAsync(trainer);
            // Starts within a few milliseconds of the request (the clock of the API is real time).
            await P6.SetContestAsync(F, contest, c => c.StartAt = F.Clock.UtcNow.AddMilliseconds(Random.Shared.Next(0, 40)));
            var r = await RaceAsync(() => admin.PostAsJsonAsync($"/Group/{group}/contests", new { contestId = contest }));
            await AssertAllowedAsync(r[0], "link", HttpStatusCode.OK, HttpStatusCode.Conflict);
            var links = await LinksAsync(contest);
            if (r[0].StatusCode == HttpStatusCode.OK) Assert.Equal(new[] { group }, links);
            else { Assert.Equal("CONTEST_RUNNING", await r[0].ErrorCodeAsync()); Assert.Empty(links); }
            await AssertConsistentAsync($"R3c #{i}");
        }
    }

    // ── R4: editing a contest ──────────────────────────────────────────────────────────

    private Task<(string Title, List<int> Problems, List<int> Groups, bool Deleted, ContestStatus Status)> ContestStateAsync(int contestId) =>
        P6.Db(F, async db =>
        {
            var c = await db.Contests.Include(x => x.Problems).SingleAsync(x => x.Id == contestId);
            var groups = await db.GroupContests.Where(gc => gc.ContestId == contestId).Select(gc => gc.GroupId).ToListAsync();
            return (c.Title, c.Problems.Select(p => p.ID).OrderBy(x => x).ToList(), groups, c.IsDeleted, c.Status);
        });

    [Fact]
    public async Task R4a_two_simultaneous_edits_apply_whole_one_after_the_other()
    {
        var trainerUser = await Data.CreateUserAsync(Role.Trainer);
        var trainer = await Data.ClientForAsync(trainerUser);
        for (var i = 0; i < Repetitions; i++)
        {
            var contest = await Data.CreateContestAsync(trainerUser, TimeSpan.FromDays(1), TimeSpan.FromDays(2));
            var pa = await Data.CreateProblemAsync(trainerUser);
            var pb = await Data.CreateProblemAsync(trainerUser);
            var ga = await Data.CreateGroupAsync(trainerUser);
            var gb = await Data.CreateGroupAsync(trainerUser);
            var r = await RaceAsync(
                () => trainer.PutAsJsonAsync($"/Contest/{contest.ContestId}", new { title = $"A{i}", problemIds = new[] { pa }, groupId = ga }),
                () => trainer.PutAsJsonAsync($"/Contest/{contest.ContestId}", new { title = $"B{i}", problemIds = new[] { pb }, groupId = gb }));
            foreach (var x in r) await AssertAllowedAsync(x, "edit", HttpStatusCode.OK);
            var state = await ContestStateAsync(contest.ContestId);
            // Whichever came last, its title, problems and group are all there together.
            if (state.Title == $"A{i}") { Assert.Equal(new[] { pa }, state.Problems); Assert.Equal(new[] { ga }, state.Groups); }
            else { Assert.Equal($"B{i}", state.Title); Assert.Equal(new[] { pb }, state.Problems); Assert.Equal(new[] { gb }, state.Groups); }
            await AssertConsistentAsync($"R4a #{i}");
        }
    }

    [Fact]
    public async Task R4b_edit_while_cancelled_archived_or_the_target_group_archived()
    {
        var admin = await AdminAsync();
        var trainerUser = await Data.CreateUserAsync(Role.Trainer);
        var trainer = await Data.ClientForAsync(trainerUser);
        for (var i = 0; i < Repetitions; i++)
        {
            // Cancellation.
            var c1 = await Data.CreateContestAsync(trainerUser, TimeSpan.FromDays(1), TimeSpan.FromDays(2));
            var r = await RaceAsync(
                () => trainer.PutAsJsonAsync($"/Contest/{c1.ContestId}", new { title = $"E{i}" }),
                () => trainer.PostAsync($"/Contest/{c1.ContestId}/cancel", null));
            await AssertAllowedAsync(r[1], "cancel", HttpStatusCode.OK);
            await AssertAllowedAsync(r[0], "edit/cancel", HttpStatusCode.OK, HttpStatusCode.Conflict);
            var s1 = await ContestStateAsync(c1.ContestId);
            Assert.Equal(ContestStatus.Cancelled, s1.Status);
            Assert.Equal(r[0].StatusCode == HttpStatusCode.OK, s1.Title == $"E{i}");

            // Archival.
            var c2 = await Data.CreateContestAsync(trainerUser, TimeSpan.FromDays(1), TimeSpan.FromDays(2));
            r = await RaceAsync(
                () => trainer.PutAsJsonAsync($"/Contest/{c2.ContestId}", new { title = $"F{i}" }),
                () => trainer.DeleteAsync($"/Contest/{c2.ContestId}"));
            await AssertAllowedAsync(r[1], "archive", HttpStatusCode.OK, HttpStatusCode.NoContent);
            await AssertAllowedAsync(r[0], "edit/archive", HttpStatusCode.OK, HttpStatusCode.NotFound);
            var s2 = await ContestStateAsync(c2.ContestId);
            Assert.True(s2.Deleted);
            Assert.Equal(r[0].StatusCode == HttpStatusCode.OK, s2.Title == $"F{i}");

            // A move to a group that is being archived.
            var c3 = await Data.CreateContestAsync(trainerUser, TimeSpan.FromDays(1), TimeSpan.FromDays(2));
            var target = await Data.CreateGroupAsync(trainerUser);
            r = await RaceAsync(
                () => trainer.PutAsJsonAsync($"/Contest/{c3.ContestId}", new { groupId = target }),
                () => admin.PostAsync($"/Group/{target}/archive", null));
            await AssertAllowedAsync(r[1], "archive-group", HttpStatusCode.OK, HttpStatusCode.NoContent, HttpStatusCode.Conflict);
            await AssertAllowedAsync(r[0], "move/archive-group", HttpStatusCode.OK, HttpStatusCode.Conflict);
            var s3 = await ContestStateAsync(c3.ContestId);
            if (r[0].StatusCode == HttpStatusCode.OK) Assert.Equal(new[] { target }, s3.Groups);
            else { Assert.Equal("GROUP_ARCHIVED", await r[0].ErrorCodeAsync()); Assert.Equal(new[] { c3.GroupId }, s3.Groups); }
            await AssertConsistentAsync($"R4b #{i}");
        }
    }

    [Fact]
    public async Task R4c_edit_while_the_contest_starts_or_ends()
    {
        var trainerUser = await Data.CreateUserAsync(Role.Trainer);
        var trainer = await Data.ClientForAsync(trainerUser);
        for (var i = 0; i < Repetitions; i++)
        {
            // Starts within a few milliseconds: either the upcoming rules or the running rules
            // apply, never a mixture (a running contest keeps its problems).
            var c1 = await Data.CreateContestAsync(trainerUser, TimeSpan.FromDays(1), TimeSpan.FromDays(2));
            await P6.SetContestAsync(F, c1.ContestId, c => c.StartAt = F.Clock.UtcNow.AddMilliseconds(Random.Shared.Next(0, 40)));
            var other = await Data.CreateProblemAsync(trainerUser);
            var r = await RaceAsync(() => trainer.PutAsJsonAsync($"/Contest/{c1.ContestId}", new { title = $"S{i}", problemIds = new[] { other } }));
            await AssertAllowedAsync(r[0], "edit/start", HttpStatusCode.OK, HttpStatusCode.BadRequest, HttpStatusCode.Conflict);
            var s1 = await ContestStateAsync(c1.ContestId);
            if (s1.Title == $"S{i}") Assert.True(s1.Problems.SequenceEqual(new[] { other }) || s1.Problems.SequenceEqual(new[] { c1.ProblemId }));
            else Assert.Equal(new[] { c1.ProblemId }, s1.Problems);

            // Ends within a few milliseconds: an ended contest is never changed.
            var c2 = await Data.CreateContestAsync(trainerUser, TimeSpan.FromDays(-1), TimeSpan.FromDays(1), ContestStatus.Running);
            await P6.SetContestAsync(F, c2.ContestId, c => c.EndAt = F.Clock.UtcNow.AddMilliseconds(Random.Shared.Next(0, 40)));
            r = await RaceAsync(() => trainer.PutAsJsonAsync($"/Contest/{c2.ContestId}", new { title = $"T{i}" }));
            await AssertAllowedAsync(r[0], "edit/end", HttpStatusCode.OK, HttpStatusCode.Forbidden, HttpStatusCode.BadRequest);
            var s2 = await ContestStateAsync(c2.ContestId);
            Assert.Equal(r[0].StatusCode == HttpStatusCode.OK, s2.Title == $"T{i}");
            await AssertConsistentAsync($"R4c #{i}");
        }
    }

    // ── R5: role profiles ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task R5_simultaneous_role_changes_leave_exactly_the_profile_of_the_final_role()
    {
        var admin = await AdminAsync();
        for (var i = 0; i < Repetitions; i++)
        {
            var user = await Data.CreateUserAsync(Role.Student);
            object Body(Role role) => new
            {
                firstName = "Test", lastName = user.UserName, email = user.Email, userName = user.UserName,
                profileImageUrl = "", roleID = (int)role,
            };
            var second = i % 2 == 0 ? Role.Trainer : Role.Student;
            var r = await RaceAsync(
                () => admin.PutAsJsonAsync($"/User/{user.UserId}", Body(Role.Trainer)),
                () => admin.PutAsJsonAsync($"/User/{user.UserId}", Body(second)));
            foreach (var x in r) await AssertAllowedAsync(x, "role change", HttpStatusCode.OK, HttpStatusCode.Conflict);
            var state = await P6.Db(F, async db => new
            {
                Role = await db.Users.Where(u => u.Id == user.UserId).Select(u => u.RoleID).SingleAsync(),
                Students = await db.Students.CountAsync(s => s.UserId == user.UserId),
                Trainers = await db.Trainers.CountAsync(t => t.UserId == user.UserId),
            });
            // The old profile stays (history); the final role always has exactly one profile.
            Assert.True(state.Students <= 1 && state.Trainers <= 1, $"#{i}: {state}");
            Assert.Equal(1, state.Role == Role.Trainer ? state.Trainers : state.Students);
            await AssertConsistentAsync($"R5 #{i}");
        }
    }

    // ── 7-D3: two simultaneous first submissions ─────────────────────────────────────

    [Fact]
    public async Task D3_two_simultaneous_first_submissions_keep_one_row_with_one_of_the_two_answers()
    {
        var trainer = await Data.CreateUserAsync(Role.Trainer);
        var user = await Data.CreateUserAsync(Role.Student);
        var student = await Data.ClientForAsync(user);
        for (var i = 0; i < Repetitions; i++)
        {
            var contest = await P6.RunningContestAsync(Data, trainer, user);
            var r = await RaceAsync(
                () => student.PostAsJsonAsync($"/api/Problems/{contest.ProblemId}/submit", new { solutionText = $"first-{i}", contestId = contest.ContestId }),
                () => student.PostAsJsonAsync($"/api/Problems/{contest.ProblemId}/submit", new { solutionText = $"second-{i}", contestId = contest.ContestId }));
            foreach (var x in r) await AssertAllowedAsync(x, "submit", HttpStatusCode.OK);
            var rows = await P6.Db(F, db => db.ProblemStudents
                .Where(ps => ps.ContestId == contest.ContestId && ps.StudentId == user.StudentId)
                .Select(ps => ps.SubmittedSolutionText).ToListAsync());
            var text = Assert.Single(rows);
            Assert.Contains(text, new[] { $"first-{i}", $"second-{i}" });
            await AssertConsistentAsync($"D3 #{i}");
        }
    }
}
