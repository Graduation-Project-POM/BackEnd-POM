using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using MIO.Core.Enums;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>SEC-02 / BR-01: a student never receives another student's contest submission.</summary>
[Collection(ApiCollection.Name)]
public class ContestSubmissionPrivacyTests(ApiFixture api)
{
    private sealed record Scenario(
        TestUser Trainer, TestUser Alice, TestUser Bob, TestContest Contest, string AliceMarker, string BobMarker);

    private async Task<Scenario> ArrangeAsync(int startsInHours, int endsInHours, bool contestOnlyProblem = false, bool bobSubmits = true)
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var alice = await api.Data.CreateUserAsync(Role.Student);
        var bob = await api.Data.CreateUserAsync(Role.Student);
        var problemId = await api.Data.CreateProblemAsync(trainer, bankProblem: !contestOnlyProblem);
        var contest = await api.Data.CreateContestAsync(
            trainer, TimeSpan.FromHours(startsInHours), TimeSpan.FromHours(endsInHours),
            problemId: problemId, students: [alice, bob]);
        var aliceMarker = "ALICE-ANSWER-" + Guid.NewGuid().ToString("N");
        var bobMarker = "BOB-ANSWER-" + Guid.NewGuid().ToString("N");
        await api.Data.AddContestSubmissionAsync(contest, alice, aliceMarker, score: endsInHours < 0 ? 90 : null);
        if (bobSubmits) await api.Data.AddContestSubmissionAsync(contest, bob, bobMarker);
        return new Scenario(trainer, alice, bob, contest, aliceMarker, bobMarker);
    }

    [Theory]
    [InlineData(-1, 1)]   // contest running
    [InlineData(-3, -1)]  // contest ended
    public async Task Participant_never_receives_another_participants_contest_submission(int startsInHours, int endsInHours)
    {
        var s = await ArrangeAsync(startsInHours, endsInHours);
        var bob = await api.Data.ClientForAsync(s.Bob);
        var problem = s.Contest.ProblemId;

        var routes = new[]
        {
            $"/api/Problems/{problem}/all-solutions",
            $"/api/Problems/{problem}/bank/solutions",
            $"/api/Problems/{problem}/bank/solutions?includeOthers=true",
            $"/api/Problems/{problem}/my-solutions",
            $"/api/Problems/{problem}/my-drafts",
            $"/api/Problems/{problem}/bank-submissions",
            "/api/Problems/my-solutions",
            "/api/Problems/my/submissions",
            $"/Contest/{s.Contest.ContestId}/my-problems",
        };

        foreach (var route in routes)
        {
            var response = await bob.GetAsync(route);
            Assert.DoesNotContain(s.AliceMarker, await response.Content.ReadAsStringAsync());

            // While the contest is running, the bank-only list is refused outright for a
            // participant (BR-19 / OD-22). Every other route still answers normally.
            var contestIsRunning = startsInHours < 0 && endsInHours > 0;
            if (contestIsRunning && route.EndsWith("/bank-submissions"))
            {
                Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
                Assert.Equal("RESTRICTED_DURING_CONTEST", await response.ErrorCodeAsync());
            }
            else
            {
                Assert.True(response.IsSuccessStatusCode, $"{route} -> {(int)response.StatusCode}");
            }
        }

        // "Others" never carries contest submissions, even on request.
        var others = (await (await bob.GetAsync($"/api/Problems/{problem}/bank/solutions?includeOthers=true")).ReadJsonAsync())
            .GetProperty("others");
        Assert.Equal(0, others.GetProperty("contestSubmissions").GetArrayLength());
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(-3, -1)]
    public async Task Student_still_receives_their_own_contest_submission(int startsInHours, int endsInHours)
    {
        var s = await ArrangeAsync(startsInHours, endsInHours);
        var alice = await api.Data.ClientForAsync(s.Alice);
        var problem = s.Contest.ProblemId;

        Assert.Contains(s.AliceMarker, await (await alice.GetAsync($"/api/Problems/{problem}/all-solutions")).Content.ReadAsStringAsync());
        Assert.Contains(s.AliceMarker, await (await alice.GetAsync($"/api/Problems/{problem}/bank/solutions")).Content.ReadAsStringAsync());
        Assert.Contains(s.AliceMarker, await (await alice.GetAsync($"/api/Problems/{problem}/my-solutions")).Content.ReadAsStringAsync());
        Assert.Contains(s.AliceMarker, await (await alice.GetAsync("/api/Problems/my/submissions")).Content.ReadAsStringAsync());
        Assert.Contains(s.AliceMarker, await (await alice.GetAsync($"/Contest/{s.Contest.ContestId}/my-problems")).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Student_outside_the_contest_receives_no_contest_submission()
    {
        var s = await ArrangeAsync(-3, -1);
        var outsider = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));
        var problem = s.Contest.ProblemId;

        foreach (var route in new[] { $"/api/Problems/{problem}/all-solutions", $"/api/Problems/{problem}/bank/solutions?includeOthers=true" })
        {
            var text = await (await outsider.GetAsync(route)).Content.ReadAsStringAsync();
            Assert.DoesNotContain(s.AliceMarker, text);
            Assert.DoesNotContain(s.BobMarker, text);
        }
    }

    [Fact]
    public async Task Contest_only_problem_is_reachable_only_as_own_history_and_shows_only_own_work()
    {
        var s = await ArrangeAsync(-3, -1, contestOnlyProblem: true, bobSubmits: false);
        var problem = s.Contest.ProblemId;

        // Bob took part but submitted nothing: the problem does not exist for him here.
        var bob = await api.Data.ClientForAsync(s.Bob);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync($"/api/Problems/{problem}/all-solutions")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync($"/api/Problems/{problem}/my-drafts")).StatusCode);

        // Alice submitted: she keeps her own history, and only hers.
        var alice = await api.Data.ClientForAsync(s.Alice);
        var response = await alice.GetAsync($"/api/Problems/{problem}/all-solutions");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.ReadJsonAsync();
        Assert.Equal(1, body.GetProperty("contestSubmissions").GetArrayLength());
        Assert.Equal(s.Alice.StudentId, body.GetProperty("contestSubmissions")[0].GetProperty("studentId").GetInt32());
        Assert.Equal(HttpStatusCode.OK, (await alice.GetAsync($"/api/Problems/{problem}/my-drafts")).StatusCode);
    }

    [Fact]
    public async Task Staff_access_to_contest_submissions_follows_contest_management()
    {
        var s = await ArrangeAsync(-3, -1);
        var problem = s.Contest.ProblemId;
        var creator = await api.Data.ClientForAsync(s.Trainer);
        var otherTrainer = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Trainer));
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));

        // Grading view: creator and admin yes, unrelated trainer no.
        Assert.Contains(s.AliceMarker, await (await creator.GetAsync($"/api/Problems/{problem}/submissions")).Content.ReadAsStringAsync());
        Assert.Contains(s.AliceMarker, await (await admin.GetAsync($"/api/Problems/{problem}/submissions")).Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await otherTrainer.GetAsync($"/api/Problems/{problem}/submissions")).StatusCode);

        // Solutions overview: same scope.
        Assert.Contains(s.AliceMarker, await (await creator.GetAsync($"/api/Problems/{problem}/all-solutions")).Content.ReadAsStringAsync());
        Assert.Contains(s.AliceMarker, await (await admin.GetAsync($"/api/Problems/{problem}/all-solutions")).Content.ReadAsStringAsync());
        var unrelated = await otherTrainer.GetAsync($"/api/Problems/{problem}/all-solutions");
        Assert.Equal(HttpStatusCode.OK, unrelated.StatusCode); // a published bank problem is visible to any trainer…
        Assert.DoesNotContain(s.AliceMarker, await unrelated.Content.ReadAsStringAsync()); // …its contest submissions are not.
    }
}

/// <summary>SEC-03 / BUG-16: one visibility rule for every endpoint that takes a problem id.</summary>
[Collection(ApiCollection.Name)]
public class ProblemVisibilityTests(ApiFixture api)
{
    private Task<int> CreateHiddenProblemAsync(TestUser owner, string state) => state switch
    {
        "draft" => api.Data.CreateProblemAsync(owner, published: false),
        "bankHidden" => api.Data.CreateProblemAsync(owner, bankVisible: false),
        "contestOnly" => api.Data.CreateProblemAsync(owner, bankProblem: false),
        "deleted" => api.Data.CreateProblemAsync(owner, deleted: true),
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };

    private static string[] ReadRoutes(int id) =>
    [
        $"/api/Problems/{id}",
        $"/api/Problems/{id}/all-solutions",
        $"/api/Problems/{id}/my-drafts",
        $"/api/Problems/{id}/my-solutions",
        $"/api/Problems/{id}/bank-submissions",
        $"/api/Problems/{id}/bank/solutions",
        $"/api/Problems/{id}/bank/solutions?includeOthers=true",
        $"/api/Problems/{id}/discussion",
    ];

    [Theory]
    [InlineData("draft")]
    [InlineData("bankHidden")]
    [InlineData("contestOnly")]
    [InlineData("deleted")]
    public async Task Hidden_problem_does_not_exist_for_a_student_on_any_route(string state)
    {
        var owner = await api.Data.CreateUserAsync(Role.Trainer);
        var problemId = await CreateHiddenProblemAsync(owner, state);
        var other = await api.Data.CreateUserAsync(Role.Student);
        await api.Data.AddBankSubmissionAsync(problemId, other, "SOMEONE-ELSES-" + state);
        var student = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));

        foreach (var route in ReadRoutes(problemId))
        {
            var response = await student.GetAsync(route);
            Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"GET {route} -> {(int)response.StatusCode}");
            var text = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain("SECRET-STATEMENT", text);
            Assert.DoesNotContain("SOMEONE-ELSES-", text);
        }

        // Writing is refused the same way, and nothing is stored (BUG-16).
        var submit = await student.PostAsJsonAsync($"/api/Problems/{problemId}/bank-submit", new { solutionText = "x" });
        var comment = await student.PostAsJsonAsync($"/api/Problems/{problemId}/discussion", new { body = "hello" });
        Assert.Equal(HttpStatusCode.NotFound, submit.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, comment.StatusCode);
        Assert.Equal(1, await api.WithDbAsync(db => db.ProblemBankSubmissions.CountAsync(b => b.ProblemId == problemId)));
        Assert.False(await api.WithDbAsync(db => db.ProblemComments.AnyAsync(c => c.ProblemId == problemId)));
    }

    [Fact]
    public async Task Published_bank_problem_is_fully_available_to_a_student()
    {
        var owner = await api.Data.CreateUserAsync(Role.Trainer);
        var problemId = await api.Data.CreateProblemAsync(owner);
        var student = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));

        foreach (var route in ReadRoutes(problemId).Where(r => !r.EndsWith("/my-solutions")))
            Assert.True((await student.GetAsync(route)).StatusCode == HttpStatusCode.OK, $"GET {route}");

        Assert.Equal(HttpStatusCode.OK,
            (await student.PostAsJsonAsync($"/api/Problems/{problemId}/bank-submit", new { solutionText = "mine" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await student.PostAsJsonAsync($"/api/Problems/{problemId}/discussion", new { body = "hello" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await student.GetAsync($"/api/Problems/{problemId}/my-solutions")).StatusCode);
    }

    [Fact]
    public async Task Student_keeps_only_their_own_history_of_a_problem_that_was_later_unpublished()
    {
        var owner = await api.Data.CreateUserAsync(Role.Trainer);
        var problemId = await api.Data.CreateProblemAsync(owner);
        var alice = await api.Data.CreateUserAsync(Role.Student);
        var bob = await api.Data.CreateUserAsync(Role.Student);
        var aliceMarker = "ALICE-BANK-" + Guid.NewGuid().ToString("N");
        var bobMarker = "BOB-BANK-" + Guid.NewGuid().ToString("N");
        await api.Data.AddBankSubmissionAsync(problemId, alice, aliceMarker);
        await api.Data.AddBankSubmissionAsync(problemId, bob, bobMarker);

        await api.WithDbAsync(db => db.Problems.Where(p => p.ID == problemId)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.IsPublished, false)));

        var client = await api.Data.ClientForAsync(alice);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/Problems/{problemId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/Problems/{problemId}/bank-submissions")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/Problems/{problemId}/bank/solutions?includeOthers=true")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.PostAsJsonAsync($"/api/Problems/{problemId}/bank-submit", new { solutionText = "again" })).StatusCode);

        var history = await client.GetAsync($"/api/Problems/{problemId}/all-solutions");
        Assert.Equal(HttpStatusCode.OK, history.StatusCode);
        var text = await history.Content.ReadAsStringAsync();
        Assert.Contains(aliceMarker, text);
        Assert.DoesNotContain(bobMarker, text);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/Problems/{problemId}/my-solutions")).StatusCode);
    }

    [Theory]
    [InlineData("draft")]
    [InlineData("bankHidden")]
    [InlineData("contestOnly")]
    public async Task Another_trainers_hidden_problem_does_not_exist_for_a_trainer_but_does_for_its_owner_and_admin(string state)
    {
        var owner = await api.Data.CreateUserAsync(Role.Trainer);
        var problemId = await CreateHiddenProblemAsync(owner, state);
        var otherTrainer = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Trainer));
        var ownerClient = await api.Data.ClientForAsync(owner);
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));

        string[] staffRoutes =
        [
            $"/api/Problems/{problemId}",
            $"/api/Problems/{problemId}/all-solutions",
            $"/api/Problems/{problemId}/discussion",
        ];

        foreach (var route in staffRoutes)
        {
            Assert.True((await otherTrainer.GetAsync(route)).StatusCode == HttpStatusCode.NotFound, $"other trainer GET {route}");
            Assert.True((await ownerClient.GetAsync(route)).StatusCode == HttpStatusCode.OK, $"owner GET {route}");
            Assert.True((await admin.GetAsync(route)).StatusCode == HttpStatusCode.OK, $"admin GET {route}");
        }

        Assert.Equal(HttpStatusCode.NotFound, (await otherTrainer.GetAsync($"/api/Problems/{problemId}/bank-submissions")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await otherTrainer.PostAsJsonAsync($"/api/Problems/{problemId}/discussion", new { body = "hello" })).StatusCode);
    }

    [Fact]
    public async Task Deleted_problem_does_not_exist_for_staff_either()
    {
        var owner = await api.Data.CreateUserAsync(Role.Trainer);
        var problemId = await api.Data.CreateProblemAsync(owner, deleted: true);
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));

        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/Problems/{problemId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/Problems/{problemId}/all-solutions")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/Problems/{problemId}/bank-submissions")).StatusCode);
    }

    [Fact]
    public async Task Trainer_can_open_another_trainers_published_bank_problem()
    {
        var owner = await api.Data.CreateUserAsync(Role.Trainer);
        var problemId = await api.Data.CreateProblemAsync(owner);
        var otherTrainer = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Trainer));

        Assert.Equal(HttpStatusCode.OK, (await otherTrainer.GetAsync($"/api/Problems/{problemId}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await otherTrainer.GetAsync($"/api/Problems/{problemId}/bank-submissions")).StatusCode);
    }
}

/// <summary>SEC-04 / BR-02: contest statements appear at the start and stay available.</summary>
[Collection(ApiCollection.Name)]
public class ContestStatementTimingTests(ApiFixture api)
{
    [Fact]
    public async Task Statements_are_hidden_before_the_start_and_available_from_the_start_onwards()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(1), TimeSpan.FromHours(2), students: student);
        var route = $"/Contest/{contest.ContestId}/my-problems";

        // Before the start: a successful, empty answer — no statement, title or image.
        var before = await (await api.Data.ClientForAsync(student)).GetAsync(route);
        Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        Assert.Equal(0, (await before.ReadJsonAsync()).GetArrayLength());
        Assert.DoesNotContain("SECRET-STATEMENT", await before.Content.ReadAsStringAsync());

        // One second before the start: still nothing.
        using (api.Factory.Clock.Travel(TimeSpan.FromMinutes(59)))
            Assert.Equal(0, (await (await (await api.Data.ClientForAsync(student)).GetAsync(route)).ReadJsonAsync()).GetArrayLength());

        // Running.
        using (api.Factory.Clock.Travel(TimeSpan.FromMinutes(61)))
        {
            var during = await (await (await api.Data.ClientForAsync(student)).GetAsync(route)).ReadJsonAsync();
            Assert.Equal(1, during.GetArrayLength());
            Assert.Contains("SECRET-STATEMENT", during[0].GetProperty("statement").GetString());
        }

        // After the end: still available for review.
        using (api.Factory.Clock.Travel(TimeSpan.FromHours(5)))
        {
            var after = await (await (await api.Data.ClientForAsync(student)).GetAsync(route)).ReadJsonAsync();
            Assert.Equal(1, after.GetArrayLength());
        }
    }

    [Fact]
    public async Task Contest_only_problem_of_an_upcoming_contest_is_unreachable_for_its_participants()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        var problemId = await api.Data.CreateProblemAsync(trainer, bankProblem: false);
        await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(1), TimeSpan.FromHours(2), problemId: problemId, students: student);
        var client = await api.Data.ClientForAsync(student);

        foreach (var route in new[]
                 {
                     $"/api/Problems/{problemId}", $"/api/Problems/{problemId}/all-solutions", $"/api/Problems/{problemId}/my-drafts",
                     $"/api/Problems/{problemId}/bank/solutions", $"/api/Problems/{problemId}/discussion",
                 })
        {
            var response = await client.GetAsync(route);
            Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"GET {route} -> {(int)response.StatusCode}");
        }
    }

    [Fact]
    public async Task Non_member_is_still_forbidden_and_staff_still_see_the_problems_before_the_start()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(1), TimeSpan.FromHours(2));
        var outsider = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));

        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync($"/Contest/{contest.ContestId}/my-problems")).StatusCode);

        var staffView = await (await (await api.Data.ClientForAsync(trainer)).GetAsync($"/Contest/{contest.ContestId}/problems")).ReadJsonAsync();
        Assert.Equal(1, staffView.GetArrayLength());
    }
}
