using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using MIO.Core.Enums;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>
/// OD-13: the contest-submission "visibility" switch (ProblemStudents.IsPublished) is kept, but
/// whatever its value, no other student can read the submission — in any contest state and
/// through any read endpoint. The grading view still shows every submission to the trainer.
/// </summary>
[Collection(ApiCollection.Name)]
public class ContestSubmissionVisibilityTests(ApiFixture api)
{
    public enum State { Running, Ended, Cancelled, Archived }

    private async Task<TestContest> ContestAsync(TestUser trainer, State state, params TestUser[] students)
    {
        var contest = state == State.Running
            ? await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), ContestStatus.Running, null, students)
            : await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-3), TimeSpan.FromHours(-1),
                state == State.Cancelled ? ContestStatus.Cancelled : ContestStatus.Ended, null, students);
        return contest;
    }

    private Task SetStateAsync(TestContest contest, State state) => api.WithDbAsync(async db =>
    {
        var row = await db.Contests.SingleAsync(c => c.Id == contest.ContestId);
        if (state == State.Cancelled) row.CancelledAt = api.Factory.Clock.UtcNow.AddHours(-2);
        if (state == State.Archived) { row.IsDeleted = true; row.DeletedAt = api.Factory.Clock.UtcNow; }
        await db.SaveChangesAsync();
        return 0;
    });

    private Task SetPublishedAsync(int submissionId, bool published) => api.WithDbAsync(async db =>
        await db.ProblemStudents.Where(s => s.Id == submissionId).ExecuteUpdateAsync(u => u.SetProperty(s => s.IsPublished, published)));

    private static IEnumerable<string> StudentReadRoutes(TestContest c) =>
    [
        $"/api/Problems/{c.ProblemId}/all-solutions",
        $"/api/Problems/{c.ProblemId}/my-solutions",
        $"/api/Problems/{c.ProblemId}/bank/solutions?includeOthers=true",
        $"/api/Problems/{c.ProblemId}/bank/solutions?includeOthers=false",
        $"/api/Problems/{c.ProblemId}/bank-submissions",
        $"/api/Problems/{c.ProblemId}/my-drafts",
        $"/api/Problems/{c.ProblemId}",
        "/api/Problems/my/submissions",
        "/api/Problems/my-solutions",
        "/api/Problems/bank/my-submissions",
        $"/Contest/{c.ContestId}/my-problems",
        $"/Contest/{c.ContestId}/problems",
        $"/Contest/{c.ContestId}/leaderboard",
        $"/Contest/{c.ContestId}/students",
    ];

    public static TheoryData<State, bool> Matrix()
    {
        var data = new TheoryData<State, bool>();
        foreach (var state in Enum.GetValues<State>())
            foreach (var published in new[] { true, false })
                data.Add(state, published);
        return data;
    }

    [Theory]
    [MemberData(nameof(Matrix))]
    public async Task Another_student_never_sees_a_contest_submission_whatever_its_visibility_or_the_contest_state(State state, bool published)
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var alice = await api.Data.CreateUserAsync(Role.Student);
        var bob = await api.Data.CreateUserAsync(Role.Student);
        var contest = await ContestAsync(trainer, state, alice, bob);
        var secret = "alice-contest-answer-" + Guid.NewGuid().ToString("N");
        var aliceSubmission = await api.Data.AddContestSubmissionAsync(contest, alice, secret, score: state == State.Running ? null : 7);
        await api.Data.AddContestSubmissionAsync(contest, bob, "bob-answer");
        await SetPublishedAsync(aliceSubmission, published);
        await SetStateAsync(contest, state);

        var bobClient = await api.Data.ClientForAsync(bob);
        foreach (var route in StudentReadRoutes(contest))
        {
            var response = await bobClient.GetAsync(route);
            Assert.True((int)response.StatusCode < 500, $"{route}: {(int)response.StatusCode}");
            var body = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain(secret, body);
            Assert.DoesNotContain(alice.Email, body);
        }

        // The reads above really ran: the same endpoints return the reader's own work.
        var bobsOwn = await bobClient.GetAsync($"/api/Problems/{contest.ProblemId}/all-solutions");
        Assert.Equal(HttpStatusCode.OK, bobsOwn.StatusCode);
        Assert.Contains("bob-answer", await (await bobClient.GetAsync("/api/Problems/my/submissions")).Content.ReadAsStringAsync());

        // The owner keeps her own history either way.
        var mine = await (await api.Data.ClientForAsync(alice)).GetAsync("/api/Problems/my/submissions");
        Assert.Contains(secret, await mine.Content.ReadAsStringAsync());

        // Grading is unaffected: the trainer sees every submission of the contest.
        var grading = await (await api.Data.ClientForAsync(trainer)).GetAsync($"/api/Problems/{contest.ProblemId}/submissions?contestId={contest.ContestId}");
        if (state != State.Archived)
            Assert.Contains(secret, await grading.Content.ReadAsStringAsync());
        else
            Assert.True((int)grading.StatusCode < 500);
    }

    [Fact]
    public async Task The_visibility_switch_is_kept_only_for_the_owner_and_does_not_publish_to_others()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var alice = await api.Data.CreateUserAsync(Role.Student);
        var bob = await api.Data.CreateUserAsync(Role.Student);
        var contest = await ContestAsync(trainer, State.Running, alice, bob);
        var secret = "alice-switch-" + Guid.NewGuid().ToString("N");
        var aliceSubmission = await api.Data.AddContestSubmissionAsync(contest, alice, secret);
        var aliceClient = await api.Data.ClientForAsync(alice);
        var bobClient = await api.Data.ClientForAsync(bob);
        string Route(int id) => $"/api/Problems/submissions/{id}/visibility";

        // The API and the column stay (OD-13): the owner can still switch it.
        Assert.True((await aliceClient.PatchAsJsonAsync(Route(aliceSubmission), new { isPublished = false })).IsSuccessStatusCode);
        Assert.False(await api.WithDbAsync(db => db.ProblemStudents.Where(s => s.Id == aliceSubmission).Select(s => s.IsPublished).SingleAsync()));
        Assert.True((await aliceClient.PatchAsJsonAsync(Route(aliceSubmission), new { isPublished = true })).IsSuccessStatusCode);

        // Nobody else can switch it.
        var foreign = await bobClient.PatchAsJsonAsync(Route(aliceSubmission), new { isPublished = false });
        Assert.Contains(foreign.StatusCode, new[] { HttpStatusCode.Forbidden, HttpStatusCode.NotFound });
        Assert.True(await api.WithDbAsync(db => db.ProblemStudents.Where(s => s.Id == aliceSubmission).Select(s => s.IsPublished).SingleAsync()));
        var trainerSwitch = await (await api.Data.ClientForAsync(trainer)).PatchAsJsonAsync(Route(aliceSubmission), new { isPublished = false });
        Assert.Equal(HttpStatusCode.Forbidden, trainerSwitch.StatusCode);

        // Published or not, the other student still cannot read it.
        foreach (var route in StudentReadRoutes(contest))
            Assert.DoesNotContain(secret, await (await bobClient.GetAsync(route)).Content.ReadAsStringAsync());
    }
}

/// <summary>
/// OD-18: a new Problem Bank solution is published unless the student saves it as a draft;
/// other students' published solutions are returned only when explicitly requested.
/// </summary>
[Collection(ApiCollection.Name)]
public class BankSubmissionDefaultTests(ApiFixture api)
{
    private Task<int> SolvedCountAsync(int problemId) =>
        api.WithDbAsync(db => db.Problems.Where(p => p.ID == problemId).Select(p => p.SolvedCount).SingleAsync());

    [Fact]
    public async Task A_new_solution_is_published_by_default_and_shown_to_others_only_on_request()
    {
        var problemId = await api.Data.CreateProblemAsync(await api.Data.CreateUserAsync(Role.Trainer));
        var alice = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));
        var bob = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));
        var text = "published-by-default-" + Guid.NewGuid().ToString("N");

        var submit = await alice.PostAsJsonAsync($"/api/Problems/{problemId}/bank-submit", new { solutionText = text });

        Assert.Equal(HttpStatusCode.OK, submit.StatusCode);
        var body = await submit.ReadJsonAsync();
        Assert.True(body.GetProperty("isPublished").GetBoolean());
        var id = body.GetProperty("id").GetInt32();
        Assert.True(await api.WithDbAsync(db => db.ProblemBankSubmissions.Where(s => s.Id == id).Select(s => s.IsPublished).SingleAsync()));
        Assert.Equal(1, await SolvedCountAsync(problemId));
        Assert.DoesNotContain(text, await (await bob.GetAsync($"/api/Problems/{problemId}/bank/solutions")).Content.ReadAsStringAsync());
        Assert.DoesNotContain(text, await (await bob.GetAsync($"/api/Problems/{problemId}/bank/solutions?includeOthers=false")).Content.ReadAsStringAsync());
        Assert.Contains(text, await (await bob.GetAsync($"/api/Problems/{problemId}/bank/solutions?includeOthers=true")).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_solution_saved_as_a_draft_is_never_visible_to_others_nor_counted_and_its_author_keeps_it()
    {
        var problemId = await api.Data.CreateProblemAsync(await api.Data.CreateUserAsync(Role.Trainer));
        var alice = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));
        var bob = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));
        var text = "saved-as-draft-" + Guid.NewGuid().ToString("N");

        var submit = await alice.PostAsJsonAsync($"/api/Problems/{problemId}/bank-submit", new { solutionText = text, saveAsDraft = true });

        Assert.Equal(HttpStatusCode.OK, submit.StatusCode);
        var body = await submit.ReadJsonAsync();
        Assert.False(body.GetProperty("isPublished").GetBoolean());
        var id = body.GetProperty("id").GetInt32();
        Assert.False(await api.WithDbAsync(db => db.ProblemBankSubmissions.Where(s => s.Id == id).Select(s => s.IsPublished).SingleAsync()));
        Assert.Equal(0, await SolvedCountAsync(problemId));
        foreach (var route in new[] { $"/api/Problems/{problemId}/bank/solutions?includeOthers=true", $"/api/Problems/{problemId}/bank-submissions", $"/api/Problems/{problemId}/all-solutions" })
            Assert.DoesNotContain(text, await (await bob.GetAsync(route)).Content.ReadAsStringAsync());
        Assert.Contains(text, await (await alice.GetAsync($"/api/Problems/{problemId}/my-drafts")).Content.ReadAsStringAsync());

        // Publishing it later is the existing switch.
        Assert.Equal(HttpStatusCode.NoContent, (await alice.PatchAsJsonAsync($"/api/Problems/bank-submissions/{id}/visibility", new { isPublished = true })).StatusCode);
        Assert.Equal(1, await SolvedCountAsync(problemId));
        Assert.Contains(text, await (await bob.GetAsync($"/api/Problems/{problemId}/bank/solutions?includeOthers=true")).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Save_as_draft_false_publishes_and_the_flag_does_not_affect_contest_submissions()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        var client = await api.Data.ClientForAsync(student);
        var problemId = await api.Data.CreateProblemAsync(trainer);
        var explicitPublish = await client.PostAsJsonAsync($"/api/Problems/{problemId}/bank-submit", new { solutionText = "x", saveAsDraft = false });
        Assert.True((await explicitPublish.ReadJsonAsync()).GetProperty("isPublished").GetBoolean());

        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), ContestStatus.Running, null, student);
        var submit = await client.PostAsJsonAsync($"/api/Problems/{contest.ProblemId}/submit",
            new { solutionText = "contest", contestId = contest.ContestId, saveAsDraft = true });
        Assert.True(submit.IsSuccessStatusCode, $"{(int)submit.StatusCode}");
        Assert.True(await api.WithDbAsync(db => db.ProblemStudents
            .Where(s => s.ContestId == contest.ContestId && s.StudentId == student.StudentId).Select(s => s.IsPublished).SingleAsync()));
    }
}
