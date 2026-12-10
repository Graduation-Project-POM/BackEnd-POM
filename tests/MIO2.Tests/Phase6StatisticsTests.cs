using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MIO.Core.Entities;
using MIO.Core.Enums;
using MIO.Infrastructure;
using MIO.Infrastructure.Services;
using MIO2.Core.Entities;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>
/// Phase 6 (§35): the approved statistics definitions, kept by every write path and returned
/// consistently. Writes go through the API, so each test also proves the counters were
/// maintained in the same request; expected values come from the independent oracle.
/// </summary>
[Collection(ApiCollection.Name)]
public class Phase6StatisticsTests(ApiFixture api)
{
    private PmoApiFactory F => api.Factory;

    private async Task<StatisticsOracle> OracleAsync() => await P6.OracleAsync(F);

    private async Task AssertCountersAsync(IEnumerable<int> students, IEnumerable<int> problems, string context)
        => (await OracleAsync()).AssertStoredCounters(students, problems, context);

    private async Task<HttpClient> AdminAsync() => await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));

    private async Task<JsonElement> MeAsync(HttpClient student) => await P6.GetJsonAsync(student, "/Student/me");

    private static void AssertStats(JsonElement dto, int bank, int contest, int total, int points)
    {
        Assert.Equal(bank, dto.GetProperty("bankSolved").GetInt32());
        Assert.Equal(contest, dto.GetProperty("contestSolved").GetInt32());
        Assert.Equal(total, dto.GetProperty("totalSolved").GetInt32());
        Assert.Equal(total, dto.GetProperty("problemSolved").GetInt32());   // alias
        Assert.Equal(points, dto.GetProperty("totalPoints").GetInt32());
        Assert.Equal(points, dto.GetProperty("score").GetInt32());          // alias
    }

    // ── Bank statistics ──────────────────────────────────────────────────────

    [Fact]
    public async Task Bank_solved_counts_published_solutions_once_per_problem_through_every_transition()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var user = await api.Data.CreateUserAsync(Role.Student);
        var student = await api.Data.ClientForAsync(user);
        var a = await api.Data.CreateProblemAsync(trainer);
        var b = await api.Data.CreateProblemAsync(trainer);
        int[] problems = [a, b];
        var sid = user.StudentId!.Value;

        var first = await P6.BankSubmitAsync(student, a);
        var second = await P6.BankSubmitAsync(student, a);            // same problem: still one
        AssertStats(await MeAsync(student), bank: 1, contest: 0, total: 1, points: 0);
        Assert.Equal(1, await P6.SolvedCountAsync(F, a));

        var draft = await P6.BankSubmitAsync(student, b, draft: true); // created directly as a draft
        AssertStats(await MeAsync(student), 1, 0, 1, 0);
        Assert.Equal(0, await P6.SolvedCountAsync(F, b));
        await AssertCountersAsync([sid], problems, "after draft");

        // Hiding one of two published solutions keeps the problem; hiding the other removes it.
        Assert.Equal(HttpStatusCode.NoContent, (await student.PatchAsJsonAsync($"/api/Problems/bank-submissions/{first}/visibility", new { isPublished = false })).StatusCode);
        AssertStats(await MeAsync(student), 1, 0, 1, 0);
        Assert.Equal(HttpStatusCode.NoContent, (await student.PatchAsJsonAsync($"/api/Problems/bank-submissions/{second}/visibility", new { isPublished = false })).StatusCode);
        AssertStats(await MeAsync(student), 0, 0, 0, 0);
        Assert.Equal(0, await P6.SolvedCountAsync(F, a));

        // Publishing a draft adds it.
        Assert.Equal(HttpStatusCode.NoContent, (await student.PatchAsJsonAsync($"/api/Problems/bank-submissions/{draft}/visibility", new { isPublished = true })).StatusCode);
        AssertStats(await MeAsync(student), 1, 0, 1, 0);
        Assert.Equal(1, await P6.SolvedCountAsync(F, b));
        await AssertCountersAsync([sid], problems, "after publishing");

        // Deleting a hidden (draft) solution changes nothing; deleting the published one does.
        Assert.Equal(HttpStatusCode.NoContent, (await student.DeleteAsync($"/api/Problems/bank-submissions/{first}")).StatusCode);
        AssertStats(await MeAsync(student), 1, 0, 1, 0);
        Assert.Equal(HttpStatusCode.NoContent, (await student.DeleteAsync($"/api/Problems/bank-submissions/{draft}")).StatusCode);
        AssertStats(await MeAsync(student), 0, 0, 0, 0);
        Assert.Equal(0, await P6.SolvedCountAsync(F, b));
        await AssertCountersAsync([sid], problems, "after deletions");
    }

    [Fact]
    public async Task Drafts_still_use_submission_slots()
    {
        var problem = await api.Data.CreateProblemAsync(await api.Data.CreateUserAsync(Role.Trainer));
        var student = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));
        var limit = (await P6.GetJsonAsync(student, $"/api/Problems/{problem}/bank/submission-limit")).GetProperty("limit").GetInt32();

        for (var i = 0; i < limit; i++)
            await P6.BankSubmitAsync(student, problem, draft: true);

        var refused = await student.PostAsJsonAsync($"/api/Problems/{problem}/bank-submit", new { solutionText = "one more" });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("BANK_SUBMISSION_LIMIT_REACHED", await refused.ErrorCodeAsync());
        Assert.Equal(0, await P6.SolvedCountAsync(F, problem));
    }

    // ── Contest statistics ───────────────────────────────────────────────────

    [Fact]
    public async Task Contest_solved_counts_ungraded_and_zero_graded_submissions_and_points_add_grades()
    {
        var trainerUser = await api.Data.CreateUserAsync(Role.Trainer);
        var user = await api.Data.CreateUserAsync(Role.Student);
        var contest = await P6.RunningContestAsync(api.Data, trainerUser, user);
        var second = await api.Data.CreateProblemAsync(trainerUser, bankProblem: false);
        await P6.AddProblemsAsync(F, contest.ContestId, second);
        var student = await api.Data.ClientForAsync(user);
        var trainer = await api.Data.ClientForAsync(trainerUser);

        var s1 = await P6.SubmitAsync(student, contest.ProblemId, contest.ContestId);
        var s2 = await P6.SubmitAsync(student, second, contest.ContestId);
        AssertStats(await MeAsync(student), 0, 2, 2, 0);   // running, ungraded: counted
        Assert.Equal(1, await P6.SolvedCountAsync(F, second));

        await P6.EndAsync(F, contest.ContestId);
        await P6.GradeAsync(trainer, s1, 0);
        await P6.GradeAsync(trainer, s2, 7);
        AssertStats(await MeAsync(student), 0, 2, 2, 7);   // a zero grade still counts as solved
        await P6.GradeAsync(trainer, s2, 9);               // a grade change replaces the points
        AssertStats(await MeAsync(student), 0, 2, 2, 9);
        await AssertCountersAsync([user.StudentId!.Value], [contest.ProblemId, second], "after grading");
    }

    [Fact]
    public async Task The_same_problem_in_two_contests_is_solved_once_and_each_grade_counts()
    {
        var trainerUser = await api.Data.CreateUserAsync(Role.Trainer);
        var user = await api.Data.CreateUserAsync(Role.Student);
        var first = await P6.RunningContestAsync(api.Data, trainerUser, user);
        var other = await api.Data.CreateContestAsync(trainerUser, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), ContestStatus.Upcoming, first.ProblemId, user);
        var student = await api.Data.ClientForAsync(user);
        var trainer = await api.Data.ClientForAsync(trainerUser);

        var s1 = await P6.SubmitAsync(student, first.ProblemId, first.ContestId);
        var s2 = await P6.SubmitAsync(student, first.ProblemId, other.ContestId);
        AssertStats(await MeAsync(student), 0, 1, 1, 0);

        // Withdrawing one of the two keeps the problem solved through the other.
        Assert.Equal(HttpStatusCode.NoContent, (await student.DeleteAsync($"/api/Problems/submissions/{s2}")).StatusCode);
        AssertStats(await MeAsync(student), 0, 1, 1, 0);
        s2 = await P6.SubmitAsync(student, first.ProblemId, other.ContestId);

        await P6.EndAsync(F, first.ContestId);
        await P6.EndAsync(F, other.ContestId);
        await P6.GradeAsync(trainer, s1, 5);
        await P6.GradeAsync(trainer, s2, 6);
        AssertStats(await MeAsync(student), 0, 1, 1, 11);
        Assert.Equal(1, await P6.SolvedCountAsync(F, first.ProblemId));
    }

    [Fact]
    public async Task Withdrawing_the_only_submission_removes_the_problem()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var user = await api.Data.CreateUserAsync(Role.Student);
        var contest = await P6.RunningContestAsync(api.Data, trainer, user);
        var student = await api.Data.ClientForAsync(user);

        var id = await P6.SubmitAsync(student, contest.ProblemId, contest.ContestId);
        Assert.Equal(1, await P6.SolvedCountAsync(F, contest.ProblemId));
        Assert.Equal(HttpStatusCode.NoContent, (await student.DeleteAsync($"/api/Problems/submissions/{id}")).StatusCode);

        AssertStats(await MeAsync(student), 0, 0, 0, 0);
        Assert.Equal(0, await P6.SolvedCountAsync(F, contest.ProblemId));
    }

    [Fact]
    public async Task Cancelling_a_running_contest_removes_its_contribution_and_keeps_its_history()
    {
        var trainerUser = await api.Data.CreateUserAsync(Role.Trainer);
        var alice = await api.Data.CreateUserAsync(Role.Student);
        var bob = await api.Data.CreateUserAsync(Role.Student);
        var bankFirst = await api.Data.CreateProblemAsync(trainerUser);
        var aliceClient = await api.Data.ClientForAsync(alice);
        var bobClient = await api.Data.ClientForAsync(bob);
        // Alice also solved the first problem in the bank (before the contest restricts it).
        await P6.BankSubmitAsync(aliceClient, bankFirst);

        var contest = await api.Data.CreateContestAsync(trainerUser, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), ContestStatus.Upcoming, bankFirst, alice, bob);
        var second = await api.Data.CreateProblemAsync(trainerUser, bankProblem: false);
        await P6.AddProblemsAsync(F, contest.ContestId, second);
        var a1 = await P6.SubmitAsync(aliceClient, bankFirst, contest.ContestId, "alice-1");
        await P6.SubmitAsync(aliceClient, second, contest.ContestId, "alice-2");
        await P6.SubmitAsync(bobClient, second, contest.ContestId, "bob-2");
        AssertStats(await MeAsync(aliceClient), 1, 2, 2, 0);
        Assert.Equal(2, await P6.SolvedCountAsync(F, second));

        var trainer = await api.Data.ClientForAsync(trainerUser);
        await P6.CancelAsync(trainer, contest.ContestId);

        AssertStats(await MeAsync(aliceClient), 1, 0, 1, 0);   // the bank solution stays
        AssertStats(await MeAsync(bobClient), 0, 0, 0, 0);
        Assert.Equal(1, await P6.SolvedCountAsync(F, bankFirst));
        Assert.Equal(0, await P6.SolvedCountAsync(F, second));
        await AssertCountersAsync([alice.StudentId!.Value, bob.StudentId!.Value], [bankFirst, second], "after cancel");

        // History is untouched: the rows exist and the owner still sees them.
        Assert.Equal(3, await P6.Db(F, db => db.ProblemStudents.CountAsync(ps => ps.ContestId == contest.ContestId)));
        Assert.Contains("alice-1", await (await aliceClient.GetAsync("/api/Problems/my/submissions")).Content.ReadAsStringAsync());

        // A second cancellation is refused and changes nothing.
        var again = await trainer.PostAsync($"/Contest/{contest.ContestId}/cancel", null);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("CONTEST_CANCELLED", await again.ErrorCodeAsync());
        AssertStats(await MeAsync(aliceClient), 1, 0, 1, 0);

        // No submitting, withdrawing or grading afterwards.
        Assert.Equal(HttpStatusCode.Conflict, (await aliceClient.PostAsJsonAsync($"/api/Problems/{second}/submit", new { solutionText = "late", contestId = contest.ContestId })).StatusCode);
        Assert.NotEqual(HttpStatusCode.NoContent, (await aliceClient.DeleteAsync($"/api/Problems/submissions/{a1}")).StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, (await trainer.PutAsJsonAsync($"/api/Problems/submissions/{a1}/grade", new { grade = 1 })).StatusCode);
    }

    [Fact]
    public async Task Legacy_grades_of_a_cancelled_contest_count_nowhere_and_archived_contests_keep_counting()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var user = await api.Data.CreateUserAsync(Role.Student);
        var cancelled = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-5), TimeSpan.FromHours(-4), ContestStatus.Cancelled, null, user);
        var cancelledArchived = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-5), TimeSpan.FromHours(-4), ContestStatus.Cancelled, null, user);
        var archived = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-5), TimeSpan.FromHours(-4), ContestStatus.Upcoming, null, user);
        await api.Data.AddContestSubmissionAsync(cancelled, user, "x", score: 40);
        await api.Data.AddContestSubmissionAsync(cancelledArchived, user, "x", score: 30);
        await api.Data.AddContestSubmissionAsync(archived, user, "x", score: 20);
        await P6.SetContestAsync(F, cancelledArchived.ContestId, c => { c.IsDeleted = true; c.DeletedAt = F.Clock.UtcNow; });
        await P6.SetContestAsync(F, archived.ContestId, c => { c.IsDeleted = true; c.DeletedAt = F.Clock.UtcNow; });

        await RecomputeAsync([user.StudentId!.Value], [cancelled.ProblemId, cancelledArchived.ProblemId, archived.ProblemId]);

        AssertStats(await MeAsync(await api.Data.ClientForAsync(user)), 0, 1, 1, 20);
        Assert.Equal(0, await P6.SolvedCountAsync(F, cancelled.ProblemId));
        Assert.Equal(0, await P6.SolvedCountAsync(F, cancelledArchived.ProblemId));
        Assert.Equal(1, await P6.SolvedCountAsync(F, archived.ProblemId));
        // The grades themselves are preserved.
        Assert.Equal(90, await P6.Db(F, db => db.ProblemStudents.Where(ps => ps.StudentId == user.StudentId).SumAsync(ps => ps.Score ?? 0)));
    }

    /// <summary>The production recomputation, as the reconciliation tool runs it.</summary>
    private Task RecomputeAsync(IReadOnlyCollection<int> students, IReadOnlyCollection<int> problems) => P6.Db(F, async db =>
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        var stats = new StudentStatistics(db);
        await stats.LockAsync(students, problems);
        await stats.RecomputeAsync(students, problems);
        await transaction.CommitAsync();
        return 0;
    });

    [Fact]
    public async Task Submissions_to_a_problem_removed_from_the_contest_or_soft_deleted_keep_counting()
    {
        var trainerUser = await api.Data.CreateUserAsync(Role.Trainer);
        var user = await api.Data.CreateUserAsync(Role.Student);
        var contest = await P6.RunningContestAsync(api.Data, trainerUser, user);
        var removed = await api.Data.CreateProblemAsync(trainerUser, bankProblem: false);
        await P6.AddProblemsAsync(F, contest.ContestId, removed);
        var student = await api.Data.ClientForAsync(user);
        await P6.SubmitAsync(student, contest.ProblemId, contest.ContestId);
        await P6.SubmitAsync(student, removed, contest.ContestId);
        await P6.EndAsync(F, contest.ContestId);

        // Legacy situation: the problem is no longer linked to the contest.
        await P6.Db(F, async db =>
        {
            var c = await db.Contests.Include(x => x.Problems).SingleAsync(x => x.Id == contest.ContestId);
            c.Problems.Remove(c.Problems.Single(p => p.ID == removed));
            return await db.SaveChangesAsync();
        });
        // The other problem is soft-deleted through the API (it has submissions, so it is kept).
        Assert.True((await (await api.Data.ClientForAsync(trainerUser)).DeleteAsync($"/api/Problems/{contest.ProblemId}")).IsSuccessStatusCode);
        Assert.True(await P6.Db(F, db => db.Problems.Where(p => p.ID == contest.ProblemId).Select(p => p.IsDeleted).SingleAsync()));

        await RecomputeAsync([user.StudentId!.Value], [contest.ProblemId, removed]);
        AssertStats(await MeAsync(student), 0, 2, 2, 0);
        Assert.Equal(1, await P6.SolvedCountAsync(F, removed));
        Assert.Equal(1, await P6.SolvedCountAsync(F, contest.ProblemId));

        // Both stay in My Solved Problems and in the contest's results.
        var solved = await P6.GetJsonAsync(student, "/api/Problems/my-solutions");
        var ids = solved.EnumerateArray().Select(x => x.GetProperty("problemId").GetInt32()).ToList();
        Assert.Contains(removed, ids);
        Assert.Contains(contest.ProblemId, ids);
        var rows = (await P6.GetJsonAsync(await api.Data.ClientForAsync(trainerUser), $"/Contest/{contest.ContestId}/students")).GetProperty("contestStudents");
        Assert.Equal(2, rows.EnumerateArray().Single(r => r.GetProperty("studentId").GetInt32() == user.StudentId).GetProperty("problemSolved").GetInt32());
    }

    [Fact]
    public async Task Removed_group_members_and_deactivated_students_keep_their_results_but_leave_the_ranking()
    {
        var trainerUser = await api.Data.CreateUserAsync(Role.Trainer);
        var removed = await api.Data.CreateUserAsync(Role.Student);
        var deactivated = await api.Data.CreateUserAsync(Role.Student);
        var contest = await P6.RunningContestAsync(api.Data, trainerUser, removed, deactivated);
        var s1 = await P6.SubmitAsync(await api.Data.ClientForAsync(removed), contest.ProblemId, contest.ContestId);
        var s2 = await P6.SubmitAsync(await api.Data.ClientForAsync(deactivated), contest.ProblemId, contest.ContestId);
        await P6.EndAsync(F, contest.ContestId);
        var trainer = await api.Data.ClientForAsync(trainerUser);
        await P6.GradeAsync(trainer, s1, 4);
        await P6.GradeAsync(trainer, s2, 6);

        Assert.True((await trainer.DeleteAsync($"/Group/{contest.GroupId}/students/{removed.StudentId}")).IsSuccessStatusCode);
        var admin = await AdminAsync();
        await P6.Db(F, db => db.Users.Where(u => u.Id == deactivated.UserId).ExecuteUpdateAsync(u => u.SetProperty(x => x.IsActive, false)));

        await AssertCountersAsync([removed.StudentId!.Value, deactivated.StudentId!.Value], [contest.ProblemId], "after leaving");
        var removedView = await P6.GetJsonAsync(admin, $"/Student/{removed.StudentId}");
        AssertStats(removedView, 0, 1, 1, 4);
        Assert.Equal(JsonValueKind.Number, removedView.GetProperty("rank").ValueKind);   // still an active student

        var deactivatedView = await P6.GetJsonAsync(admin, $"/Student/{deactivated.StudentId}");
        AssertStats(deactivatedView, 0, 1, 1, 6);
        Assert.Equal(JsonValueKind.Null, deactivatedView.GetProperty("rank").ValueKind);  // not in the pool
        var basic = (await P6.GetJsonAsync(admin, $"/User/{deactivated.UserId}")).GetProperty("basicStudent");
        Assert.Equal(6, basic.GetProperty("totalPoints").GetInt32());
        Assert.Equal(0, basic.GetProperty("rank").GetInt32());                             // 0 = not ranked here

        // Both are still on the contest's leaderboard.
        var board = await P6.GetJsonAsync(trainer, $"/Contest/{contest.ContestId}/leaderboard");
        Assert.Equal(2, board.GetArrayLength());
    }

    // ── Combined statistics ──────────────────────────────────────────────────

    [Fact]
    public async Task Bank_three_contest_three_total_four_on_every_endpoint()
    {
        var trainerUser = await api.Data.CreateUserAsync(Role.Trainer);
        var user = await api.Data.CreateUserAsync(Role.Student);
        var student = await api.Data.ClientForAsync(user);
        var a = await api.Data.CreateProblemAsync(trainerUser);
        var b = await api.Data.CreateProblemAsync(trainerUser);
        var c = await api.Data.CreateProblemAsync(trainerUser);
        var d = await api.Data.CreateProblemAsync(trainerUser, bankProblem: false);
        foreach (var p in new[] { a, b, c }) await P6.BankSubmitAsync(student, p);
        await P6.BankSubmitAsync(student, b);   // several bank solutions to one problem

        var contest = await api.Data.CreateContestAsync(trainerUser, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), ContestStatus.Upcoming, b, user);
        await P6.AddProblemsAsync(F, contest.ContestId, c, d);
        foreach (var p in new[] { b, c, d }) await P6.SubmitAsync(student, p, contest.ContestId);

        var admin = await AdminAsync();
        var trainer = await api.Data.ClientForAsync(trainerUser);   // the student is in this trainer's group
        var sid = user.StudentId!.Value;
        var views = new List<JsonElement>
        {
            await MeAsync(student),
            await P6.GetJsonAsync(student, $"/Student/{sid}"),
            await P6.GetJsonAsync(admin, $"/Student/{sid}"),
            await P6.GetJsonAsync(trainer, $"/Student/{sid}"),
            (await P6.GetJsonAsync(admin, "/Student")).EnumerateArray().Single(x => x.GetProperty("id").GetInt32() == sid),
            (await P6.GetJsonAsync(admin, "/Student/accepted")).EnumerateArray().Single(x => x.GetProperty("id").GetInt32() == sid),
            (await P6.GetJsonAsync(trainer, "/Student/city/Testville")).EnumerateArray().Single(x => x.GetProperty("id").GetInt32() == sid),
            (await (await trainer.PostAsJsonAsync("/Student/batch", new { ids = new[] { sid } })).ReadJsonAsync()).GetProperty("students")[0],
        };
        foreach (var view in views)
            AssertStats(view, bank: 3, contest: 3, total: 4, points: 0);
        var ranks = views.Select(v => v.GetProperty("rank").GetInt32()).Distinct().ToList();
        Assert.Single(ranks);

        foreach (var basic in new[]
                 {
                     (await P6.GetJsonAsync(student, "/User/me")).GetProperty("basicStudent"),
                     (await P6.GetJsonAsync(admin, $"/User/{user.UserId}")).GetProperty("basicStudent"),
                     (await P6.GetJsonAsync(admin, "/User")).EnumerateArray().Single(u => u.GetProperty("id").GetInt32() == user.UserId).GetProperty("basicStudent"),
                 })
        {
            AssertStats(basic, 3, 3, 4, 0);
            Assert.Equal(ranks[0], basic.GetProperty("rank").GetInt32());
        }

        var oracle = await OracleAsync();
        Assert.Equal(3, oracle.BankSolved(sid));
        Assert.Equal(3, oracle.ContestSolved(sid));
        oracle.AssertStoredCounters([sid], [a, b, c, d], "3/3/4");
    }

    [Fact]
    public async Task Problem_versions_are_separate_problems()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var root = await api.Data.CreateProblemAsync(trainer);
        var version = await P6.Db(F, async db =>
        {
            var source = await db.Problems.AsNoTracking().SingleAsync(p => p.ID == root);
            var v = new Problem
            {
                Title = source.Title + "-v2", Statement = source.Statement, Topic = source.Topic, Difficulty = source.Difficulty,
                Points = source.Points, TrainerID = source.TrainerID, IsBankProblem = true, IsBankVisible = true,
                IsPublished = true, OriginProblemId = root, VersionNumber = 2, CreatedAt = F.Clock.UtcNow, UpdatedAt = F.Clock.UtcNow,
            };
            db.Problems.Add(v);
            await db.SaveChangesAsync();
            return v.ID;
        });
        var user = await api.Data.CreateUserAsync(Role.Student);
        var student = await api.Data.ClientForAsync(user);
        await P6.BankSubmitAsync(student, root);
        await P6.BankSubmitAsync(student, version);

        AssertStats(await MeAsync(student), 2, 0, 2, 0);
        Assert.Equal(1, await P6.SolvedCountAsync(F, root));
        Assert.Equal(1, await P6.SolvedCountAsync(F, version));
    }

    [Fact]
    public async Task The_contest_visibility_flag_changes_no_statistic()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var user = await api.Data.CreateUserAsync(Role.Student);
        var contest = await P6.RunningContestAsync(api.Data, trainer, user);
        var student = await api.Data.ClientForAsync(user);
        var id = await P6.SubmitAsync(student, contest.ProblemId, contest.ContestId);

        Assert.True((await student.PatchAsJsonAsync($"/api/Problems/submissions/{id}/visibility", new { isPublished = false })).IsSuccessStatusCode);
        AssertStats(await MeAsync(student), 0, 1, 1, 0);
        Assert.Equal(1, await P6.SolvedCountAsync(F, contest.ProblemId));
        Assert.Single((await P6.GetJsonAsync(await api.Data.ClientForAsync(trainer), $"/Contest/{contest.ContestId}/leaderboard")).EnumerateArray());
    }

    // ── Ranking ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Ranking_is_competition_ranking_over_the_eligible_pool_only()
    {
        var admin = await AdminAsync();
        var top = await P6.Db(F, db => db.Students.MaxAsync(s => (int?)s.TotalPoints)) ?? 0;
        var basePoints = Math.Max(top, 0) + 1_000;
        var ranked = new List<TestUser>();
        for (var i = 0; i < 4; i++) ranked.Add(await api.Data.CreateUserAsync(Role.Student));
        var pending = await api.Data.CreateUserAsync(Role.Student, accepted: false);
        var inactive = await api.Data.CreateUserAsync(Role.Student, active: false);
        var unverified = await api.Data.CreateUserAsync(Role.Student, verified: false);
        var exempt = await api.Data.CreateUserAsync(Role.Student, verified: false, exempt: true);
        var former = await api.Data.CreateUserAsync(Role.Student);
        int[] points = [basePoints + 3, basePoints + 2, basePoints + 2, basePoints + 1];
        var everyone = ranked.Concat([pending, inactive, unverified, exempt, former]).ToList();

        try
        {
            for (var i = 0; i < 4; i++)
            {
                var sid = ranked[i].StudentId; var value = points[i];
                await P6.Db(F, db => db.Students.Where(s => s.Id == sid).ExecuteUpdateAsync(u => u.SetProperty(s => s.TotalPoints, value)));
            }
            // Ineligible accounts with far more points never push eligible students down.
            foreach (var u in new[] { pending, inactive, unverified, former })
            {
                var sid = u.StudentId;
                await P6.Db(F, db => db.Students.Where(s => s.Id == sid).ExecuteUpdateAsync(x => x.SetProperty(s => s.TotalPoints, int.MaxValue)));
            }
            await P6.Db(F, db => db.Users.Where(u => u.Id == former.UserId).ExecuteUpdateAsync(x => x.SetProperty(u => u.RoleID, Role.Trainer)));

            var batch = (await (await admin.PostAsJsonAsync("/Student/batch", new { ids = everyone.Select(u => u.StudentId).ToArray() })).ReadJsonAsync()).GetProperty("students");
            int? RankOf(TestUser u) => P6.IntOrNull(batch.EnumerateArray().Single(x => x.GetProperty("id").GetInt32() == u.StudentId), "rank");

            Assert.Equal([1, 2, 2, 4], ranked.Select(u => RankOf(u)!.Value).ToArray());
            Assert.Null(RankOf(pending));
            Assert.Null(RankOf(inactive));
            Assert.Null(RankOf(unverified));
            // A legacy account exempt from verification may sign in, so it is ranked.
            Assert.NotNull(RankOf(exempt));
            // The former student is no longer listed as a student at all (OD-50) ...
            Assert.DoesNotContain(batch.EnumerateArray(), x => x.GetProperty("id").GetInt32() == former.StudentId);
            // ... and the single-student view says "not ranked" for it.
            Assert.Equal(JsonValueKind.Null, (await P6.GetJsonAsync(admin, $"/Student/{former.StudentId}")).GetProperty("rank").ValueKind);

            // The same ranks on the single-student endpoints and with an int.MaxValue total.
            Assert.Equal(1, (await P6.GetJsonAsync(admin, $"/Student/{ranked[0].StudentId}")).GetProperty("rank").GetInt32());
            Assert.Equal(2, (await P6.GetJsonAsync(await api.Data.ClientForAsync(ranked[2]), "/Student/me")).GetProperty("rank").GetInt32());
            var maxSid = ranked[3].StudentId;
            await P6.Db(F, db => db.Students.Where(s => s.Id == maxSid).ExecuteUpdateAsync(u => u.SetProperty(s => s.TotalPoints, int.MaxValue)));
            var max = await P6.GetJsonAsync(admin, $"/Student/{maxSid}");
            Assert.Equal(int.MaxValue, max.GetProperty("totalPoints").GetInt32());
            Assert.Equal(int.MaxValue, max.GetProperty("score").GetInt32());
            Assert.Equal(1, max.GetProperty("rank").GetInt32());

            var oracle = await OracleAsync();
            foreach (var u in everyone)
                Assert.Equal(oracle.Rank(u.StudentId!.Value), P6.IntOrNull(await P6.GetJsonAsync(admin, $"/Student/{u.StudentId}"), "rank"));
        }
        finally
        {
            // These synthetic totals must not leak into other tests' rankings.
            var ids = everyone.Select(u => u.StudentId!.Value).ToList();
            await P6.Db(F, db => db.Students.Where(s => ids.Contains(s.Id)).ExecuteUpdateAsync(u => u.SetProperty(s => s.TotalPoints, 0)));
        }
    }

    // ── Group statistics ─────────────────────────────────────────────────────

    [Fact]
    public async Task Group_solved_counts_distinct_problems_of_the_groups_non_cancelled_contests_only()
    {
        var trainerUser = await api.Data.CreateUserAsync(Role.Trainer);
        var user = await api.Data.CreateUserAsync(Role.Student);
        var groupId = await api.Data.CreateGroupAsync(trainerUser, user);
        var shared = await api.Data.CreateProblemAsync(trainerUser, bankProblem: false);
        var only = await api.Data.CreateProblemAsync(trainerUser, bankProblem: false);
        var bankOnly = await api.Data.CreateProblemAsync(trainerUser);
        var student = await api.Data.ClientForAsync(user);
        await P6.BankSubmitAsync(student, bankOnly);   // bank work is not group work

        Task<TestContest> ContestAsync(int pid) => api.Data.CreateContestAsync(trainerUser, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), ContestStatus.Upcoming, pid, user);
        var c1 = await ContestAsync(shared);
        var c2 = await ContestAsync(shared);
        await P6.AddProblemsAsync(F, c2.ContestId, only);
        var cancelled = await api.Data.CreateContestAsync(trainerUser, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), ContestStatus.Upcoming, null, user);
        var archived = await api.Data.CreateContestAsync(trainerUser, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), ContestStatus.Upcoming, null, user);
        foreach (var c in new[] { c1, c2, cancelled, archived })
            await P6.LinkToGroupAsync(F, c.ContestId, groupId);

        await P6.SubmitAsync(student, shared, c1.ContestId);
        await P6.SubmitAsync(student, shared, c2.ContestId);
        await P6.SubmitAsync(student, only, c2.ContestId);
        await P6.SubmitAsync(student, cancelled.ProblemId, cancelled.ContestId);
        await P6.SubmitAsync(student, archived.ProblemId, archived.ContestId);
        var trainer = await api.Data.ClientForAsync(trainerUser);
        await P6.CancelAsync(trainer, cancelled.ContestId);
        await P6.EndAsync(F, archived.ContestId);
        Assert.True((await trainer.DeleteAsync($"/Contest/{archived.ContestId}")).IsSuccessStatusCode);

        var members = await P6.GetJsonAsync(trainer, $"/Group/{groupId}/students");
        var row = members.EnumerateArray().Single(m => m.GetProperty("studentId").GetInt32() == user.StudentId);
        // shared (once), only, archived's problem — not the cancelled one, not bank work.
        Assert.Equal(3, row.GetProperty("problemSolved").GetInt32());
        Assert.Equal((await OracleAsync()).GroupSolved(groupId, user.StudentId!.Value), row.GetProperty("problemSolved").GetInt32());
        // The group response carries no global statistic.
        Assert.False(row.TryGetProperty("totalPoints", out _));
        Assert.False(row.TryGetProperty("rank", out _));

        // A trainer of another group sees neither the members nor the student's results.
        var outsider = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Trainer));
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync($"/Group/{groupId}/students")).StatusCode);
    }

    // ── Authorization of the new fields ──────────────────────────────────────

    [Fact]
    public async Task A_trainer_gets_no_statistic_or_alias_of_students_outside_their_groups()
    {
        var trainerUser = await api.Data.CreateUserAsync(Role.Trainer);
        var other = await api.Data.CreateUserAsync(Role.Student);
        var mine = await api.Data.CreateUserAsync(Role.Student);
        await api.Data.CreateGroupAsync(trainerUser, mine);
        var problem = await api.Data.CreateProblemAsync(trainerUser);
        await P6.BankSubmitAsync(await api.Data.ClientForAsync(other), problem);
        var trainer = await api.Data.ClientForAsync(trainerUser);
        string[] fields = ["bankSolved", "contestSolved", "totalSolved", "problemSolved", "score", "totalPoints", "rank"];

        var views = new Dictionary<string, JsonElement>
        {
            ["profile"] = await P6.GetJsonAsync(trainer, $"/Student/{other.StudentId}"),
            ["accepted"] = (await P6.GetJsonAsync(trainer, "/Student/accepted")).EnumerateArray().Single(x => x.GetProperty("id").GetInt32() == other.StudentId),
            ["city"] = (await P6.GetJsonAsync(trainer, "/Student/city/Testville")).EnumerateArray().Single(x => x.GetProperty("id").GetInt32() == other.StudentId),
            ["batch"] = (await (await trainer.PostAsJsonAsync("/Student/batch", new { ids = new[] { other.StudentId } })).ReadJsonAsync()).GetProperty("students")[0],
        };
        foreach (var (name, view) in views)
            foreach (var field in fields)
                Assert.True(view.GetProperty(field).ValueKind == JsonValueKind.Null, $"{name}.{field}");

        var own = await P6.GetJsonAsync(trainer, $"/Student/{mine.StudentId}");
        foreach (var field in fields)
            Assert.Equal(JsonValueKind.Number, own.GetProperty(field).ValueKind);

        // Users and their student blocks are for administrators (and the account itself) only.
        Assert.Equal(HttpStatusCode.Forbidden, (await trainer.GetAsync("/User")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await trainer.GetAsync($"/User/{other.UserId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.Data.AnonymousClient().GetAsync($"/Student/{other.StudentId}")).StatusCode);
    }

    // ── Legacy ContestStudents ───────────────────────────────────────────────

    [Fact]
    public async Task Contest_students_are_computed_from_submissions_and_legacy_rows_stay_untouched()
    {
        var trainerUser = await api.Data.CreateUserAsync(Role.Trainer);
        var legacyOnly = await api.Data.CreateUserAsync(Role.Student);
        var participant = await api.Data.CreateUserAsync(Role.Student);
        var withdrawn = await api.Data.CreateUserAsync(Role.Student);
        var contest = await P6.RunningContestAsync(api.Data, trainerUser, legacyOnly, participant, withdrawn);
        var second = await api.Data.CreateProblemAsync(trainerUser, bankProblem: false);
        await P6.AddProblemsAsync(F, contest.ContestId, second);
        await P6.Db(F, async db =>
        {
            // Legacy enrollment rows carrying stale counters.
            db.ContestStudents.Add(new ContestStudent { ContestId = contest.ContestId, StudentId = legacyOnly.StudentId!.Value, ProblemSolved = 5, Score = 50, TimeToFinishTheContest = 3 });
            db.ContestStudents.Add(new ContestStudent { ContestId = contest.ContestId, StudentId = participant.StudentId!.Value, ProblemSolved = 9, Score = 90 });
            return await db.SaveChangesAsync();
        });
        var p = await api.Data.ClientForAsync(participant);
        var s1 = await P6.SubmitAsync(p, contest.ProblemId, contest.ContestId);
        await P6.SubmitAsync(p, second, contest.ContestId);
        var w = await api.Data.ClientForAsync(withdrawn);
        var only = await P6.SubmitAsync(w, contest.ProblemId, contest.ContestId);
        Assert.Equal(HttpStatusCode.NoContent, (await w.DeleteAsync($"/api/Problems/submissions/{only}")).StatusCode);
        await P6.EndAsync(F, contest.ContestId);
        var trainer = await api.Data.ClientForAsync(trainerUser);
        await P6.GradeAsync(trainer, s1, 12);

        var rows = (await P6.GetJsonAsync(trainer, $"/Contest/{contest.ContestId}/students")).GetProperty("contestStudents").EnumerateArray().ToList();
        JsonElement Row(TestUser u) => rows.Single(r => r.GetProperty("studentId").GetInt32() == u.StudentId);

        Assert.False(Row(legacyOnly).GetProperty("isParticipant").GetBoolean());
        Assert.Equal(0, Row(legacyOnly).GetProperty("problemSolved").GetInt32());
        Assert.Equal(0, Row(legacyOnly).GetProperty("score").GetInt32());
        Assert.True(Row(participant).GetProperty("isParticipant").GetBoolean());
        Assert.Equal(2, Row(participant).GetProperty("problemSolved").GetInt32());
        Assert.Equal(12, Row(participant).GetProperty("score").GetInt32());
        Assert.DoesNotContain(rows, r => r.GetProperty("studentId").GetInt32() == withdrawn.StudentId);

        // The legacy rows themselves are unchanged, and the leaderboard ignores them.
        var legacy = await P6.Db(F, db => db.ContestStudents.AsNoTracking().Where(cs => cs.ContestId == contest.ContestId).OrderBy(cs => cs.StudentId).ToListAsync());
        Assert.Equal(2, legacy.Count);
        Assert.Contains(legacy, l => l.StudentId == legacyOnly.StudentId && l.ProblemSolved == 5 && l.Score == 50);
        Assert.Contains(legacy, l => l.StudentId == participant.StudentId && l.ProblemSolved == 9 && l.Score == 90);
        var board = await P6.GetJsonAsync(trainer, $"/Contest/{contest.ContestId}/leaderboard");
        Assert.Single(board.EnumerateArray());
        Assert.Equal(12, board[0].GetProperty("score").GetInt32());

        // Direct enrollment stays retired.
        Assert.Equal(HttpStatusCode.Gone, (await trainer.PostAsJsonAsync($"/Contest/{contest.ContestId}/students", new { studentIds = new[] { legacyOnly.StudentId } })).StatusCode);
    }

    // ── My Solved Problems ───────────────────────────────────────────────────

    [Fact]
    public async Task My_solved_problems_uses_the_qualifying_sources_and_history_keeps_everything()
    {
        var trainerUser = await api.Data.CreateUserAsync(Role.Trainer);
        var user = await api.Data.CreateUserAsync(Role.Student);
        var student = await api.Data.ClientForAsync(user);
        var draftOnly = await api.Data.CreateProblemAsync(trainerUser);
        var both = await api.Data.CreateProblemAsync(trainerUser);
        var draftText = "draft-" + Guid.NewGuid().ToString("N");
        await P6.BankSubmitAsync(student, draftOnly, draft: true, text: draftText);
        await P6.BankSubmitAsync(student, both);   // published bank solution ...

        var contest = await api.Data.CreateContestAsync(trainerUser, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), ContestStatus.Upcoming, both, user);
        var cancelledOnly = await api.Data.CreateProblemAsync(trainerUser, bankProblem: false);
        await P6.AddProblemsAsync(F, contest.ContestId, cancelledOnly);
        var cancelledText = "cancelled-" + Guid.NewGuid().ToString("N");
        await P6.SubmitAsync(student, both, contest.ContestId);   // ... and a cancelled-contest one
        await P6.SubmitAsync(student, cancelledOnly, contest.ContestId, cancelledText);
        await P6.CancelAsync(await api.Data.ClientForAsync(trainerUser), contest.ContestId);

        var ids = (await P6.GetJsonAsync(student, "/api/Problems/my-solutions")).EnumerateArray()
            .Select(x => x.GetProperty("problemId").GetInt32()).ToList();
        Assert.Contains(both, ids);
        Assert.DoesNotContain(draftOnly, ids);
        Assert.DoesNotContain(cancelledOnly, ids);

        // Personal history keeps the excluded work.
        Assert.Contains(draftText, await (await student.GetAsync($"/api/Problems/{draftOnly}/my-drafts")).Content.ReadAsStringAsync());
        Assert.Contains(cancelledText, await (await student.GetAsync("/api/Problems/my/submissions")).Content.ReadAsStringAsync());
    }

    // ── Cancelled leaderboards ───────────────────────────────────────────────

    [Fact]
    public async Task A_contest_cancelled_after_start_keeps_a_read_only_leaderboard_for_its_viewers_only()
    {
        var trainerUser = await api.Data.CreateUserAsync(Role.Trainer);
        var member = await api.Data.CreateUserAsync(Role.Student);
        var leaver = await api.Data.CreateUserAsync(Role.Student);
        var contest = await P6.RunningContestAsync(api.Data, trainerUser, member, leaver);
        var memberClient = await api.Data.ClientForAsync(member);
        await P6.SubmitAsync(memberClient, contest.ProblemId, contest.ContestId);
        await P6.SubmitAsync(await api.Data.ClientForAsync(leaver), contest.ProblemId, contest.ContestId);
        var trainer = await api.Data.ClientForAsync(trainerUser);
        await P6.CancelAsync(trainer, contest.ContestId);
        Assert.True((await trainer.DeleteAsync($"/Group/{contest.GroupId}/students/{leaver.StudentId}")).IsSuccessStatusCode);

        foreach (var viewer in new[] { trainer, memberClient, await AdminAsync() })
        {
            var board = await P6.GetJsonAsync(viewer, $"/Contest/{contest.ContestId}/leaderboard");
            Assert.Equal(2, board.GetArrayLength());
            Assert.All(board.EnumerateArray(), r => Assert.True(r.GetProperty("contestCancelled").GetBoolean()));
        }
        var details = await P6.GetJsonAsync(trainer, $"/Contest/{contest.ContestId}");
        Assert.Equal((int)ContestStatus.Cancelled, details.GetProperty("status").GetInt32());

        // A removed student keeps only their own history; outsiders see nothing.
        Assert.Equal(HttpStatusCode.Forbidden, (await (await api.Data.ClientForAsync(leaver)).GetAsync($"/Contest/{contest.ContestId}/leaderboard")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await (await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student))).GetAsync($"/Contest/{contest.ContestId}/leaderboard")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await (await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Trainer))).GetAsync($"/Contest/{contest.ContestId}/leaderboard")).StatusCode);

        // It counts in no global statistic.
        AssertStats(await MeAsync(memberClient), 0, 0, 0, 0);
        Assert.Equal(0, await P6.SolvedCountAsync(F, contest.ProblemId));
    }

    [Fact]
    public async Task A_contest_cancelled_before_start_shows_students_no_leaderboard()
    {
        var trainerUser = await api.Data.CreateUserAsync(Role.Trainer);
        var member = await api.Data.CreateUserAsync(Role.Student);
        var contest = await api.Data.CreateContestAsync(trainerUser, TimeSpan.FromHours(1), TimeSpan.FromHours(2), ContestStatus.Upcoming, null, member);
        await P6.CancelAsync(await api.Data.ClientForAsync(trainerUser), contest.ContestId);
        // Legacy data: a submission that should not exist must not surface either.
        await api.Data.AddContestSubmissionAsync(contest, member, "legacy");

        using (F.Clock.Travel(TimeSpan.FromHours(3)))
        {
            var student = await api.Data.ClientForAsync(member);
            Assert.Empty((await P6.GetJsonAsync(student, $"/Contest/{contest.ContestId}/leaderboard")).EnumerateArray());
            Assert.Empty((await P6.GetJsonAsync(student, $"/Contest/{contest.ContestId}/my-problems")).EnumerateArray());
        }
    }
}
