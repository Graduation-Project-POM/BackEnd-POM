using System.Net;
using System.Net.Http.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MIO.Core.Entities;
using MIO.Core.Enums;
using MIO.Infrastructure;
using MIO2.Core.Entities;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>Helpers shared by the WP-3c problem tests.</summary>
public abstract class ProblemTestBase(ApiFixture api)
{
    protected ApiFixture Api { get; } = api;

    protected static string Problem(int id) => $"/api/Problems/{id}";
    protected static string Versions(int id) => $"/api/Problems/{id}/versions";

    /// <summary>A complete update payload; by default it repeats what the test builders store.</summary>
    protected static Dictionary<string, object?> Edit(Problem current) => new()
    {
        ["title"] = current.Title,
        ["statement"] = current.Statement,
        ["constraints"] = current.Constraints,
        ["examples"] = null,
        ["difficulty"] = (int)current.Difficulty,
        ["topic"] = current.Topic,
        ["photoFileKey"] = current.PhotoFileKey,
        ["points"] = current.Points,
        ["isPublished"] = current.IsPublished,
    };

    protected Task<Problem> LoadAsync(int id) =>
        Api.WithDbAsync(db => db.Problems.AsNoTracking().SingleAsync(p => p.ID == id));

    /// <summary>Everything about a problem row that must never change once it is protected.</summary>
    protected async Task<string> FingerprintAsync(int id)
    {
        var p = await LoadAsync(id);
        return string.Join("|", p.Title, p.Statement, p.Constraints, p.Examples, p.Difficulty, p.Topic, p.PhotoFileKey,
            p.Points, p.IsPublished, p.IsBankProblem, p.IsBankVisible, p.IsDeleted, p.TrainerID, p.OriginProblemId,
            p.VersionNumber, p.UpdatedAt?.Ticks);
    }

    protected Task SetCancelledAsync(int contestId, DateTime? cancelledAt) => Api.WithDbAsync(db =>
        db.Contests.Where(c => c.Id == contestId).ExecuteUpdateAsync(u => u
            .SetProperty(c => c.Status, ContestStatus.Cancelled)
            .SetProperty(c => c.CancelledAt, cancelledAt)));

    protected Task<int[]> ContestProblemIdsAsync(int contestId) => Api.WithDbAsync(db =>
        db.Contests.Where(c => c.Id == contestId).SelectMany(c => c.Problems.Select(p => p.ID)).OrderBy(id => id).ToArrayAsync());
}

/// <summary>D-11, OD-25, BR-14: a problem a contest relies on is frozen for everyone.</summary>
[Collection(ApiCollection.Name)]
public class ProblemProtectionTests(ApiFixture api) : ProblemTestBase(api)
{
    private async Task AssertFrozenAsync(HttpClient client, int problemId)
    {
        var before = await FingerprintAsync(problemId);
        var payload = Edit(await LoadAsync(problemId));
        payload["title"] = "changed title";

        var response = await client.PutAsJsonAsync(Problem(problemId), payload);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("PROBLEM_PROTECTED", await response.ErrorCodeAsync());
        Assert.Equal(before, await FingerprintAsync(problemId));
    }

    private async Task AssertEditableAsync(HttpClient client, int problemId)
    {
        var payload = Edit(await LoadAsync(problemId));
        var title = "edited " + Guid.NewGuid().ToString("N");
        payload["title"] = title;

        var response = await client.PutAsJsonAsync(Problem(problemId), payload);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(title, (await LoadAsync(problemId)).Title);
    }

    [Fact]
    public async Task Problem_outside_any_contest_or_in_an_upcoming_contest_stays_editable_by_owner_and_admin()
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var owner = await Api.Data.ClientForAsync(trainer);
        var admin = await Api.Data.ClientForAsync(await Api.Data.CreateUserAsync(Role.Admin));
        var free = await Api.Data.CreateProblemAsync(trainer);
        var upcoming = await Api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(1), TimeSpan.FromHours(2));

        foreach (var client in new[] { owner, admin })
        {
            await AssertEditableAsync(client, free);
            await AssertEditableAsync(client, upcoming.ProblemId);
        }

        var details = await (await owner.GetAsync(Problem(free))).ReadJsonAsync();
        Assert.False(details.GetProperty("isProtected").GetBoolean());
        Assert.Equal(1, details.GetProperty("versionNumber").GetInt32());
    }

    [Theory]
    [InlineData(-1, 1)]   // running
    [InlineData(-3, -1)]  // ended
    public async Task Problem_of_a_started_contest_is_frozen_for_trainer_and_admin(int startsInHours, int endsInHours)
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var contest = await Api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(startsInHours), TimeSpan.FromHours(endsInHours));
        var owner = await Api.Data.ClientForAsync(trainer);
        var admin = await Api.Data.ClientForAsync(await Api.Data.CreateUserAsync(Role.Admin));

        await AssertFrozenAsync(owner, contest.ProblemId);
        await AssertFrozenAsync(admin, contest.ProblemId);

        var details = await (await owner.GetAsync(Problem(contest.ProblemId))).ReadJsonAsync();
        Assert.True(details.GetProperty("isProtected").GetBoolean());
        var listed = (await (await owner.GetAsync("/api/Problems")).ReadJsonAsync()).EnumerateArray()
            .Single(p => p.GetProperty("id").GetInt32() == contest.ProblemId);
        Assert.True(listed.GetProperty("isProtected").GetBoolean());
    }

    [Fact]
    public async Task Protection_starts_exactly_at_the_contest_start()
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var contest = await Api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(1), TimeSpan.FromHours(2));
        var owner = await Api.Data.ClientForAsync(trainer);

        await AssertEditableAsync(owner, contest.ProblemId);
        // (Access tokens are short-lived, so a new login is needed after moving the clock.)
        using (Api.Factory.Clock.Travel(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(5)))
            await AssertFrozenAsync(await Api.Data.ClientForAsync(trainer), contest.ProblemId);
    }

    [Fact]
    public async Task Cancellation_after_the_start_keeps_the_problem_frozen_and_before_the_start_leaves_it_editable()
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var owner = await Api.Data.ClientForAsync(trainer);
        var started = await Api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1));
        var notStarted = await Api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(1), TimeSpan.FromHours(2));

        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsync($"/Contest/{started.ContestId}/cancel", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsync($"/Contest/{notStarted.ContestId}/cancel", null)).StatusCode);

        await AssertFrozenAsync(owner, started.ProblemId);
        await AssertEditableAsync(owner, notStarted.ProblemId);

        // Still editable after the cancelled contest's original start time has passed.
        using (Api.Factory.Clock.Travel(TimeSpan.FromHours(3)))
            await AssertEditableAsync(await Api.Data.ClientForAsync(trainer), notStarted.ProblemId);
    }

    [Fact]
    public async Task Cancelled_contest_without_a_recorded_cancellation_time_protects_its_problem()
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var contest = await Api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(1), TimeSpan.FromHours(2));
        await SetCancelledAsync(contest.ContestId, cancelledAt: null);

        await AssertFrozenAsync(await Api.Data.ClientForAsync(trainer), contest.ProblemId);
    }

    [Fact]
    public async Task One_contest_that_requires_protection_is_enough_among_several()
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var owner = await Api.Data.ClientForAsync(trainer);
        var problemId = await Api.Data.CreateProblemAsync(trainer);
        var cancelledEarly = await Api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(1), TimeSpan.FromHours(2), problemId: problemId);
        await Api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(5), TimeSpan.FromHours(6), problemId: problemId);
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsync($"/Contest/{cancelledEarly.ContestId}/cancel", null)).StatusCode);

        // Only a contest cancelled before its start and an upcoming one: editable.
        await AssertEditableAsync(owner, problemId);

        // A third contest that has ended makes the same problem protected.
        await Api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-3), TimeSpan.FromHours(-1), problemId: problemId);
        await AssertFrozenAsync(owner, problemId);
    }

    [Fact]
    public async Task Archiving_the_contest_does_not_lift_the_protection()
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var contest = await Api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-3), TimeSpan.FromHours(-1));
        var owner = await Api.Data.ClientForAsync(trainer);

        var archive = await owner.DeleteAsync($"/Contest/{contest.ContestId}");
        Assert.True(archive.IsSuccessStatusCode, $"archive -> {(int)archive.StatusCode}");
        Assert.True(await Api.WithDbAsync(db => db.Contests.Where(c => c.Id == contest.ContestId).Select(c => c.IsDeleted).SingleAsync()));

        await AssertFrozenAsync(owner, contest.ProblemId);
        await AssertFrozenAsync(await Api.Data.ClientForAsync(await Api.Data.CreateUserAsync(Role.Admin)), contest.ProblemId);
    }

    [Theory]
    [InlineData("title")]
    [InlineData("statement")]
    [InlineData("constraints")]
    [InlineData("examples")]
    [InlineData("difficulty")]
    [InlineData("topic")]
    [InlineData("photoFileKey")]
    [InlineData("points")]
    [InlineData("isPublished")]
    [InlineData("nothing")]
    public async Task Every_field_of_a_protected_problem_is_rejected_even_an_unchanged_request(string field)
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var contest = await Api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-3), TimeSpan.FromHours(-1));
        var admin = await Api.Data.ClientForAsync(await Api.Data.CreateUserAsync(Role.Admin));
        var before = await FingerprintAsync(contest.ProblemId);
        var payload = Edit(await LoadAsync(contest.ProblemId));
        switch (field)
        {
            case "title": payload["title"] = "other"; break;
            case "statement": payload["statement"] = "other statement"; break;
            case "constraints": payload["constraints"] = "n < 10"; break;
            case "examples": payload["examples"] = new[] { new { input = "1", output = "2" } }; break;
            case "difficulty": payload["difficulty"] = (int)Difficulty.Hard; break;
            case "topic": payload["topic"] = "Other topic"; break;
            case "photoFileKey": payload["photoFileKey"] = "problems/other.png"; break;
            case "points": payload["points"] = 55; break;
            case "isPublished": payload["isPublished"] = false; break;
        }

        var response = await admin.PutAsJsonAsync(Problem(contest.ProblemId), payload);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("PROBLEM_PROTECTED", await response.ErrorCodeAsync());
        Assert.Equal(before, await FingerprintAsync(contest.ProblemId));
    }

    [Fact]
    public async Task Deleting_a_protected_problem_never_removes_the_row_or_its_place_in_the_contest()
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var contest = await Api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-3), TimeSpan.FromHours(-1));
        var owner = await Api.Data.ClientForAsync(trainer);

        // No submissions at all: before WP-3c this removed the row and the contest link.
        var response = await owner.DeleteAsync(Problem(contest.ProblemId));

        Assert.True(response.IsSuccessStatusCode, $"delete -> {(int)response.StatusCode}");
        var row = await LoadAsync(contest.ProblemId);
        Assert.True(row.IsDeleted);
        Assert.Equal([contest.ProblemId], await ContestProblemIdsAsync(contest.ContestId));
    }

    [Fact]
    public async Task Problem_of_a_running_contest_cannot_be_deleted()
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var contest = await Api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1));

        var response = await (await Api.Data.ClientForAsync(trainer)).DeleteAsync(Problem(contest.ProblemId));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("PROBLEM_IN_RUNNING_CONTEST", await response.ErrorCodeAsync());
        Assert.False((await LoadAsync(contest.ProblemId)).IsDeleted);
    }

    [Fact]
    public async Task Points_cannot_change_once_a_submission_is_graded_but_other_fields_still_can()
    {
        // BR-14 on its own: a graded submission exists although no contest protects the problem.
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var student = await Api.Data.CreateUserAsync(Role.Student);
        var contest = await Api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(1), TimeSpan.FromHours(2), students: student);
        await Api.Data.AddContestSubmissionAsync(contest, student, "graded", score: 40);
        var owner = await Api.Data.ClientForAsync(trainer);

        var changePoints = Edit(await LoadAsync(contest.ProblemId));
        changePoints["points"] = 60;
        var refused = await owner.PutAsJsonAsync(Problem(contest.ProblemId), changePoints);

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("POINTS_LOCKED", await refused.ErrorCodeAsync());
        Assert.Equal(100, (await LoadAsync(contest.ProblemId)).Points);

        var changeTitle = Edit(await LoadAsync(contest.ProblemId));
        changeTitle["title"] = "new title, same points";
        Assert.Equal(HttpStatusCode.OK, (await owner.PutAsJsonAsync(Problem(contest.ProblemId), changeTitle)).StatusCode);
    }

    [Theory]
    [InlineData(-1, 1, false, "CONTEST_RUNNING")]
    [InlineData(-3, -1, false, "CONTEST_ENDED")]
    [InlineData(1, 2, true, "CONTEST_CANCELLED")]
    public async Task Problem_of_a_started_or_cancelled_contest_cannot_be_replaced(
        int startsInHours, int endsInHours, bool cancel, string expectedCode)
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var contest = await Api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(startsInHours), TimeSpan.FromHours(endsInHours));
        var replacement = await Api.Data.CreateProblemAsync(trainer);
        var owner = await Api.Data.ClientForAsync(trainer);
        if (cancel)
            Assert.Equal(HttpStatusCode.OK, (await owner.PostAsync($"/Contest/{contest.ContestId}/cancel", null)).StatusCode);

        var response = await owner.PutAsJsonAsync($"/Contest/{contest.ContestId}", new { problemIds = new[] { replacement } });

        Assert.Equal(expectedCode, await response.ErrorCodeAsync());
        Assert.Equal([contest.ProblemId], await ContestProblemIdsAsync(contest.ContestId));
    }
}

/// <summary>D-11, OD-26: a protected problem changes through a new version, a problem of its own.</summary>
[Collection(ApiCollection.Name)]
public class ProblemVersioningTests(ApiFixture api) : ProblemTestBase(api)
{
    private sealed record Scenario(TestUser Trainer, TestUser Student, TestContest Contest, int SubmissionId, int BankSubmissionId, int CommentId);

    /// <summary>An ended contest whose problem has a graded submission, a bank solution and a comment.</summary>
    private async Task<Scenario> ArrangeAsync()
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var student = await Api.Data.CreateUserAsync(Role.Student);
        var contest = await Api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-3), TimeSpan.FromHours(-1), students: student);
        var submissionId = await Api.Data.AddContestSubmissionAsync(contest, student, "contest answer", score: 70);
        var bankId = await Api.Data.AddBankSubmissionAsync(contest.ProblemId, student, "bank answer");
        var commentId = await Api.WithDbAsync(async db =>
        {
            var comment = new ProblemComment { ProblemId = contest.ProblemId, UserId = student.UserId, Body = "a comment", CreatedAt = Api.Factory.Clock.UtcNow };
            db.ProblemComments.Add(comment);
            await db.SaveChangesAsync();
            return comment.Id;
        });
        return new Scenario(trainer, student, contest, submissionId, bankId, commentId);
    }

    [Fact]
    public async Task Owner_creates_a_new_version_and_nothing_about_the_original_changes()
    {
        var s = await ArrangeAsync();
        var owner = await Api.Data.ClientForAsync(s.Trainer);
        var original = s.Contest.ProblemId;
        var before = await FingerprintAsync(original);

        var response = await owner.PostAsync(Versions(original), null);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.ReadJsonAsync();
        var versionId = body.GetProperty("id").GetInt32();
        Assert.NotEqual(original, versionId);
        Assert.Equal(original, body.GetProperty("sourceProblemId").GetInt32());
        Assert.Equal(original, body.GetProperty("originProblemId").GetInt32());
        Assert.Equal(2, body.GetProperty("versionNumber").GetInt32());
        Assert.False(body.GetProperty("isPublished").GetBoolean());

        // The original is untouched, still in its contest, and keeps all its history.
        Assert.Equal(before, await FingerprintAsync(original));
        Assert.Equal([original], await ContestProblemIdsAsync(s.Contest.ContestId));
        var (submission, bank, comment) = await Api.WithDbAsync(async db => (
            await db.ProblemStudents.SingleAsync(x => x.Id == s.SubmissionId),
            await db.ProblemBankSubmissions.SingleAsync(x => x.Id == s.BankSubmissionId),
            await db.ProblemComments.SingleAsync(x => x.Id == s.CommentId)));
        Assert.Equal((original, 70, s.Contest.ContestId), (submission.ProblemId, submission.Score, submission.ContestId));
        Assert.Equal(original, bank.ProblemId);
        Assert.Equal(original, comment.ProblemId);

        // The version copies the content, belongs to the same owner and starts empty.
        var (source, version) = (await LoadAsync(original), await LoadAsync(versionId));
        Assert.Equal((source.Title, source.Statement, source.Topic, source.Difficulty, source.Points, source.TrainerID),
            (version.Title, version.Statement, version.Topic, version.Difficulty, version.Points, version.TrainerID));
        Assert.Equal((source.IsBankProblem, source.IsBankVisible), (version.IsBankProblem, version.IsBankVisible));
        Assert.False(version.IsPublished);
        Assert.Equal(0, version.SolvedCount);
        Assert.Equal(0, await Api.WithDbAsync(async db =>
            await db.ProblemStudents.CountAsync(x => x.ProblemId == versionId) +
            await db.ProblemBankSubmissions.CountAsync(x => x.ProblemId == versionId) +
            await db.ProblemComments.CountAsync(x => x.ProblemId == versionId) +
            await db.Contests.CountAsync(c => c.Problems.Any(p => p.ID == versionId))));

        var details = await (await owner.GetAsync(Problem(versionId))).ReadJsonAsync();
        Assert.Equal(original, details.GetProperty("originProblemId").GetInt32());
        Assert.Equal(2, details.GetProperty("versionNumber").GetInt32());
        Assert.False(details.GetProperty("isProtected").GetBoolean());
    }

    [Fact]
    public async Task Version_of_a_version_points_at_the_root_and_gets_the_next_number()
    {
        var s = await ArrangeAsync();
        var admin = await Api.Data.ClientForAsync(await Api.Data.CreateUserAsync(Role.Admin));
        var root = s.Contest.ProblemId;
        var second = (await (await admin.PostAsync(Versions(root), null)).ReadJsonAsync()).GetProperty("id").GetInt32();

        // Version 2 becomes protected itself by being used in an ended contest.
        await Api.Data.CreateContestAsync(s.Trainer, TimeSpan.FromHours(-3), TimeSpan.FromHours(-1), problemId: second);
        var third = await (await admin.PostAsync(Versions(second), null)).ReadJsonAsync();

        Assert.Equal(second, third.GetProperty("sourceProblemId").GetInt32());
        Assert.Equal(root, third.GetProperty("originProblemId").GetInt32());
        Assert.Equal(3, third.GetProperty("versionNumber").GetInt32());
        // An admin's version keeps the original owner.
        Assert.Equal(s.Trainer.TrainerId, (await LoadAsync(third.GetProperty("id").GetInt32())).TrainerID);
    }

    [Fact]
    public async Task Only_the_owner_or_an_admin_can_create_a_version_and_only_of_a_protected_problem()
    {
        var s = await ArrangeAsync();
        var original = s.Contest.ProblemId;
        var otherTrainer = await Api.Data.ClientForAsync(await Api.Data.CreateUserAsync(Role.Trainer));
        var student = await Api.Data.ClientForAsync(s.Student);
        var countBefore = await Api.WithDbAsync(db => db.Problems.CountAsync());

        // Another trainer can see the published bank problem but does not own it.
        var foreign = await otherTrainer.PostAsync(Versions(original), null);
        Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);
        Assert.Equal("FORBIDDEN", await foreign.ErrorCodeAsync());

        // A private problem of someone else does not exist for them, so it cannot be copied.
        var privateContest = await Api.Data.CreateContestAsync(s.Trainer, TimeSpan.FromHours(-3), TimeSpan.FromHours(-1),
            problemId: await Api.Data.CreateProblemAsync(s.Trainer, published: false, bankProblem: false));
        Assert.Equal(HttpStatusCode.NotFound, (await otherTrainer.PostAsync(Versions(privateContest.ProblemId), null)).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await student.PostAsync(Versions(original), null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Api.Data.AnonymousClient().PostAsync(Versions(original), null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await (await Api.Data.ClientForAsync(s.Trainer)).PostAsync(Versions(int.MaxValue), null)).StatusCode);

        // An unprotected problem is edited directly; no version is created for it.
        var free = await Api.Data.CreateProblemAsync(s.Trainer);
        var notNeeded = await (await Api.Data.ClientForAsync(s.Trainer)).PostAsync(Versions(free), null);
        Assert.Equal(HttpStatusCode.Conflict, notNeeded.StatusCode);
        Assert.Equal("PROBLEM_NOT_PROTECTED", await notNeeded.ErrorCodeAsync());

        // +2: the problem and the free problem created by this test; no version among them.
        Assert.Equal(countBefore + 2, await Api.WithDbAsync(db => db.Problems.CountAsync()));
        Assert.Equal(0, await Api.WithDbAsync(db => db.Problems.CountAsync(p => p.OriginProblemId == original)));
    }

    [Fact]
    public async Task Concurrent_version_requests_get_distinct_consecutive_numbers()
    {
        var s = await ArrangeAsync();
        var owner = await Api.Data.ClientForAsync(s.Trainer);
        var root = s.Contest.ProblemId;

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => owner.PostAsync(Versions(root), null)));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Created, r.StatusCode));
        var numbers = await Api.WithDbAsync(db =>
            db.Problems.Where(p => p.OriginProblemId == root).Select(p => p.VersionNumber).OrderBy(n => n).ToArrayAsync());
        Assert.Equal(Enumerable.Range(2, 8).ToArray(), numbers);
    }

    [Fact]
    public async Task New_version_is_private_until_its_owner_publishes_it_and_can_be_used_in_a_future_contest()
    {
        var s = await ArrangeAsync();
        var owner = await Api.Data.ClientForAsync(s.Trainer);
        var student = await Api.Data.ClientForAsync(s.Student);
        var otherTrainer = await Api.Data.ClientForAsync(await Api.Data.CreateUserAsync(Role.Trainer));
        var original = s.Contest.ProblemId;
        var versionId = (await (await owner.PostAsync(Versions(original), null)).ReadJsonAsync()).GetProperty("id").GetInt32();

        // Draft: invisible to students and to other trainers, on every route.
        foreach (var client in new[] { student, otherTrainer })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Problem(versionId))).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{Problem(versionId)}/discussion")).StatusCode);
            Assert.DoesNotContain((await (await client.GetAsync("/api/Problems")).ReadJsonAsync()).EnumerateArray(),
                p => p.GetProperty("id").GetInt32() == versionId);
        }
        Assert.Equal(HttpStatusCode.NotFound,
            (await student.PostAsJsonAsync($"{Problem(versionId)}/bank-submit", new { solutionText = "x" })).StatusCode);

        // The owner edits and publishes it like any unprotected problem.
        var payload = Edit(await LoadAsync(versionId));
        payload["statement"] = "corrected statement";
        payload["points"] = 80;
        payload["isPublished"] = true;
        Assert.Equal(HttpStatusCode.OK, (await owner.PutAsJsonAsync(Problem(versionId), payload)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await student.GetAsync(Problem(versionId))).StatusCode);

        // The original keeps its statement and points; its contest is not switched.
        var source = await LoadAsync(original);
        Assert.StartsWith("SECRET-STATEMENT", source.Statement);
        Assert.Equal(100, source.Points);
        Assert.Equal([original], await ContestProblemIdsAsync(s.Contest.ContestId));

        // The version can be attached to a new, upcoming contest.
        var groupId = await Api.Data.CreateGroupAsync(s.Trainer);
        var now = Api.Factory.Clock.UtcNow;
        var created = await owner.PostAsJsonAsync("/Contest", new
        {
            title = "Future contest", groupId, problemIds = new[] { versionId },
            startAt = now.AddDays(1), endAt = now.AddDays(1).AddHours(2),
        });
        Assert.True(created.IsSuccessStatusCode, $"create contest -> {(int)created.StatusCode}");
        Assert.Equal(1, await Api.WithDbAsync(db => db.Contests.CountAsync(c => c.Problems.Any(p => p.ID == versionId))));
        Assert.Equal([original], await ContestProblemIdsAsync(s.Contest.ContestId));
    }

    [Fact]
    public async Task Each_version_counts_as_its_own_solved_problem_once_and_drafts_do_not_count()
    {
        var s = await ArrangeAsync();
        var owner = await Api.Data.ClientForAsync(s.Trainer);
        var original = s.Contest.ProblemId;
        var versionId = (await (await owner.PostAsync(Versions(original), null)).ReadJsonAsync()).GetProperty("id").GetInt32();
        var publish = Edit(await LoadAsync(versionId));
        publish["isPublished"] = true;
        Assert.Equal(HttpStatusCode.OK, (await owner.PutAsJsonAsync(Problem(versionId), publish)).StatusCode);

        var solver = await Api.Data.CreateUserAsync(Role.Student);
        var client = await Api.Data.ClientForAsync(solver);
        Task<int> SolvedAsync() => Api.WithDbAsync(db => db.Students.Where(x => x.Id == solver.StudentId).Select(x => x.ProblemSolved).SingleAsync());
        async Task<int> SubmitAsync(int problemId)
        {
            var response = await client.PostAsJsonAsync($"{Problem(problemId)}/bank-submit", new { solutionText = "solution" });
            Assert.True(response.IsSuccessStatusCode, $"bank-submit -> {(int)response.StatusCode}");
            return (await response.ReadJsonAsync()).GetProperty("id").GetInt32();
        }

        await SubmitAsync(original);
        Assert.Equal(1, await SolvedAsync());

        // A second solution to the same version does not count again.
        await SubmitAsync(original);
        Assert.Equal(1, await SolvedAsync());

        // A solution to the other version is a second solved problem.
        var onVersion = await SubmitAsync(versionId);
        Assert.Equal(2, await SolvedAsync());
        Assert.Equal(1, (await LoadAsync(versionId)).SolvedCount);

        // Turned into a draft, it no longer counts; published again, it does.
        var visibility = $"/api/Problems/bank-submissions/{onVersion}/visibility";
        Assert.True((await client.PatchAsJsonAsync(visibility, new { isPublished = false })).IsSuccessStatusCode);
        Assert.Equal(1, await SolvedAsync());
        Assert.Equal(0, (await LoadAsync(versionId)).SolvedCount);
        Assert.True((await client.PatchAsJsonAsync(visibility, new { isPublished = true })).IsSuccessStatusCode);
        Assert.Equal(2, await SolvedAsync());
    }

    [Fact]
    public async Task Root_with_versions_is_never_hard_deleted()
    {
        // No submission exists, so only protection and the lineage keep the row.
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var owner = await Api.Data.ClientForAsync(trainer);
        var contest = await Api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-3), TimeSpan.FromHours(-1));
        var versionId = (await (await owner.PostAsync(Versions(contest.ProblemId), null)).ReadJsonAsync()).GetProperty("id").GetInt32();

        Assert.True((await owner.DeleteAsync(Problem(contest.ProblemId))).IsSuccessStatusCode);

        Assert.True((await LoadAsync(contest.ProblemId)).IsDeleted);
        Assert.Equal(contest.ProblemId, (await LoadAsync(versionId)).OriginProblemId);
    }
}

/// <summary>M-02: the lineage columns, their constraints, and the migration itself.</summary>
[Collection(ApiCollection.Name)]
public class ProblemLineageSchemaTests(ApiFixture api) : ProblemTestBase(api)
{
    private const string PreviousMigration = "20261205135526_AddContestCancelledAt";
    private const string LineageMigration = "20261205144308_AddProblemVersionLineage";

    private static Problem NewProblem(int? origin, int version) => new()
    {
        Title = "lineage", Statement = "s", Topic = "t", Difficulty = Difficulty.Easy, Points = 10,
        OriginProblemId = origin, VersionNumber = version, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
    };

    private async Task AssertRejectedAsync(Func<AppDbContext, Task> change, string expectedConstraint)
    {
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => Api.WithDbAsync(async db =>
        {
            await change(db);
            await db.SaveChangesAsync();
        }));
        Assert.Contains(expectedConstraint, error.InnerException?.Message ?? error.Message);
    }

    [Fact]
    public async Task Lineage_migration_follows_the_cancellation_migration_and_existing_style_rows_are_roots()
    {
        var applied = await Api.WithDbAsync(async db => (await db.Database.GetAppliedMigrationsAsync()).ToList());
        Assert.Equal(applied.IndexOf(PreviousMigration) + 1, applied.IndexOf(LineageMigration));

        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var row = await LoadAsync(await Api.Data.CreateProblemAsync(trainer));
        Assert.Null(row.OriginProblemId);
        Assert.Equal(1, row.VersionNumber);
    }

    [Fact]
    public async Task Database_rejects_invalid_lineage_rows()
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var root = await Api.Data.CreateProblemAsync(trainer);
        var otherRoot = await Api.Data.CreateProblemAsync(trainer);
        await Api.WithDbAsync(async db =>
        {
            db.Problems.Add(NewProblem(root, 2));
            await db.SaveChangesAsync();
        });

        // A root is version 1; a later version has an origin and is 2 or higher.
        await AssertRejectedAsync(db => { db.Problems.Add(NewProblem(null, 2)); return Task.CompletedTask; }, "CK_Problems_VersionLineage");
        await AssertRejectedAsync(db => { db.Problems.Add(NewProblem(root, 1)); return Task.CompletedTask; }, "CK_Problems_VersionLineage");
        // One number per lineage.
        await AssertRejectedAsync(db => { db.Problems.Add(NewProblem(root, 2)); return Task.CompletedTask; }, "IX_Problems_OriginProblemId_VersionNumber");
        // The origin must exist.
        await AssertRejectedAsync(db => { db.Problems.Add(NewProblem(int.MaxValue, 2)); return Task.CompletedTask; }, "FK_Problems_Problems_OriginProblemId");
        // A problem is never its own origin.
        await AssertRejectedAsync(async db =>
        {
            var row = await db.Problems.SingleAsync(p => p.ID == otherRoot);
            row.OriginProblemId = otherRoot;
            row.VersionNumber = 2;
        }, "CK_Problems_OriginNotSelf");
        // Removing a root never removes (or is allowed to orphan) its versions.
        await AssertRejectedAsync(async db => db.Problems.Remove(await db.Problems.SingleAsync(p => p.ID == root)), "FK_Problems_Problems_OriginProblemId");

        // The same number in another lineage is fine.
        await Api.WithDbAsync(async db =>
        {
            db.Problems.Add(NewProblem(otherRoot, 2));
            await db.SaveChangesAsync();
        });
        Assert.Equal(1, await Api.WithDbAsync(db => db.Problems.CountAsync(p => p.OriginProblemId == root)));
    }

    [Fact]
    public async Task Migration_keeps_every_row_of_a_populated_database_and_can_be_rolled_back_and_reapplied()
    {
        var database = new TestDatabase();
        try
        {
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(database.ConnectionString).Options;

            // Populate a database through the current model …
            await using (var db = new AppDbContext(options))
            {
                await db.Database.MigrateAsync();
                var user = new User
                {
                    FirstName = "Synthetic", LastName = "Student", Email = "synthetic@example.test", UserName = "synthetic",
                    PasswordHash = [1], PasswordSalt = [1], ProfileImageUrl = "", RoleID = Role.Student, IsActive = true,
                    CreatedAt = DateTime.UtcNow, LastUpdatedAt = DateTime.UtcNow,
                };
                db.Users.Add(user);
                await db.SaveChangesAsync();
                var student = new Student { UserId = user.Id, GradeLevel = "10", City = "Testville", SchoolName = "Synthetic School", NationalId = "900000001", IsAccepted = true, JoinYear = DateOnly.FromDateTime(DateTime.UtcNow) };
                var problems = Enumerable.Range(1, 3).Select(i => new Problem
                {
                    Title = $"problem {i}", Statement = $"statement {i}", Topic = "Testing", Difficulty = Difficulty.Medium,
                    Points = 10 * i, IsPublished = true, IsBankProblem = true, IsBankVisible = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
                }).ToList();
                var contest = new Contest { Title = "ended", StartAt = DateTime.UtcNow.AddHours(-3), EndAt = DateTime.UtcNow.AddHours(-1) };
                contest.Problems.Add(problems[0]);
                contest.Problems.Add(problems[1]);
                db.AddRange(student, contest);
                db.Problems.AddRange(problems);
                await db.SaveChangesAsync();
                db.ProblemStudents.Add(new ProblemStudent { ContestId = contest.Id, ProblemId = problems[0].ID, StudentId = student.Id, SubmittedSolutionText = "a", Score = 7, Feedback = "good", SubmittedAt = DateTime.UtcNow, GradedAt = DateTime.UtcNow });
                db.ProblemBankSubmissions.Add(new ProblemBankSubmission { ProblemId = problems[2].ID, StudentId = student.Id, SolutionText = "b", SubmittedAt = DateTime.UtcNow });
                db.ProblemComments.Add(new ProblemComment { ProblemId = problems[2].ID, UserId = user.Id, Body = "c", CreatedAt = DateTime.UtcNow });
                await db.SaveChangesAsync();
            }

            const string dataQuery = """
                SELECT (SELECT STRING_AGG(CONCAT(ID, ':', Title, ':', Statement, ':', Points, ':', IsPublished, ':', IsBankProblem, ':', IsDeleted), '|') WITHIN GROUP (ORDER BY ID) FROM Problems),
                       (SELECT STRING_AGG(CONCAT(ContestsId, '-', ProblemsID), '|') WITHIN GROUP (ORDER BY ProblemsID) FROM ContestProblem),
                       (SELECT STRING_AGG(CONCAT(Id, ':', ProblemId, ':', ContestId, ':', StudentId, ':', Score, ':', Feedback), '|') FROM ProblemStudents),
                       (SELECT STRING_AGG(CONCAT(Id, ':', ProblemId, ':', StudentId, ':', SolutionText), '|') FROM ProblemBankSubmissions),
                       (SELECT STRING_AGG(CONCAT(Id, ':', ProblemId, ':', UserId, ':', Body), '|') FROM ProblemComments)
                """;
            const string columnQuery =
                "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('Problems') AND name IN ('OriginProblemId', 'VersionNumber')";
            const string objectQuery = """
                SELECT (SELECT COUNT(*) FROM sys.check_constraints WHERE parent_object_id = OBJECT_ID('Problems') AND name LIKE 'CK[_]Problems[_]%')
                     + (SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID('Problems') AND name = 'IX_Problems_OriginProblemId_VersionNumber')
                     + (SELECT COUNT(*) FROM sys.foreign_keys WHERE name = 'FK_Problems_Problems_OriginProblemId')
                """;

            var populated = Query(database, dataQuery);
            Assert.Equal(2, Scalar(database, columnQuery));
            Assert.Equal(4, Scalar(database, objectQuery));

            // … roll the lineage migration back: only its own objects go, every row stays.
            await using (var db = new AppDbContext(options))
                await db.GetService<IMigrator>().MigrateAsync(PreviousMigration);
            Assert.Equal(0, Scalar(database, columnQuery));
            Assert.Equal(0, Scalar(database, objectQuery));
            Assert.Equal(populated, Query(database, dataQuery));

            // … and apply it to that populated pre-M-02 database.
            await using (var db = new AppDbContext(options))
            {
                await db.GetService<IMigrator>().MigrateAsync(LineageMigration);
                Assert.Contains(LineageMigration, await db.Database.GetAppliedMigrationsAsync());
            }
            Assert.Equal(populated, Query(database, dataQuery));
            Assert.Equal(2, Scalar(database, columnQuery));
            Assert.Equal(4, Scalar(database, objectQuery));
            // Every existing problem is the first version of its own lineage.
            Assert.Equal(3, Scalar(database, "SELECT COUNT(*) FROM Problems WHERE OriginProblemId IS NULL AND VersionNumber = 1"));
            Assert.Equal(3, Scalar(database, "SELECT COUNT(*) FROM Problems"));
        }
        finally
        {
            database.Drop();
        }
    }

    private static int Scalar(TestDatabase database, string sql)
    {
        using var connection = new SqlConnection(database.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt32(command.ExecuteScalar());
    }

    private static string Query(TestDatabase database, string sql)
    {
        using var connection = new SqlConnection(database.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        return string.Join(" || ", Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? "<null>" : reader.GetString(i)));
    }
}
