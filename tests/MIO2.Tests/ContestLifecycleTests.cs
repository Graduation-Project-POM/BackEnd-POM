using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MIO.Core.Enums;
using MIO.Infrastructure;
using MIO2.Core.Entities;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>The one definition of contest state and its UTC boundaries (BR-06).</summary>
public class ContestLifecycleRuleTests
{
    private static readonly DateTime Start = new(2031, 5, 1, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime End = new(2031, 5, 1, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(-1, ContestStatus.Upcoming)]          // one second before the start
    [InlineData(0, ContestStatus.Running)]            // exactly at the start: inclusive
    [InlineData(1, ContestStatus.Running)]
    [InlineData(3 * 3600 - 1, ContestStatus.Running)] // one second before the end
    [InlineData(3 * 3600, ContestStatus.Ended)]       // exactly at the end: exclusive
    [InlineData(3 * 3600 + 1, ContestStatus.Ended)]
    public void Status_is_derived_from_the_dates_with_start_inclusive_and_end_exclusive(int secondsAfterStart, ContestStatus expected)
    {
        var now = Start.AddSeconds(secondsAfterStart);
        // Whatever non-cancelled value is stored is ignored.
        foreach (var stored in new[] { ContestStatus.Upcoming, ContestStatus.Running, ContestStatus.Ended })
            Assert.Equal(expected, ContestLifecycle.GetStatus(stored, Start, End, now));
    }

    [Theory]
    [InlineData(-3600)]
    [InlineData(0)]
    [InlineData(3600)]
    [InlineData(10 * 3600)]
    public void Cancelled_overrides_the_dates_at_any_time(int secondsAfterStart) =>
        Assert.Equal(ContestStatus.Cancelled,
            ContestLifecycle.GetStatus(ContestStatus.Cancelled, Start, End, Start.AddSeconds(secondsAfterStart)));

    [Fact]
    public void Statements_are_visible_from_the_start_and_afterwards_unless_cancelled_before_the_start()
    {
        var beforeStart = Start.AddSeconds(-1);
        var afterEnd = End.AddDays(30);

        // Not cancelled: hidden before the start, visible from the start, and after the end.
        Assert.False(ContestLifecycle.StatementsVisibleToStudents(ContestStatus.Upcoming, Start, null, beforeStart));
        Assert.True(ContestLifecycle.StatementsVisibleToStudents(ContestStatus.Upcoming, Start, null, Start));
        Assert.True(ContestLifecycle.StatementsVisibleToStudents(ContestStatus.Upcoming, Start, null, afterEnd));

        // Cancelled before the start: never, not even after the original start or end time.
        var cancelledEarly = Start.AddHours(-2);
        Assert.False(ContestLifecycle.StatementsVisibleToStudents(ContestStatus.Cancelled, Start, cancelledEarly, beforeStart));
        Assert.False(ContestLifecycle.StatementsVisibleToStudents(ContestStatus.Cancelled, Start, cancelledEarly, Start.AddHours(1)));
        Assert.False(ContestLifecycle.StatementsVisibleToStudents(ContestStatus.Cancelled, Start, cancelledEarly, afterEnd));

        // Cancelled after the start: available for review.
        var cancelledLate = Start.AddHours(1);
        Assert.True(ContestLifecycle.StatementsVisibleToStudents(ContestStatus.Cancelled, Start, cancelledLate, Start.AddHours(2)));
        Assert.True(ContestLifecycle.StatementsVisibleToStudents(ContestStatus.Cancelled, Start, cancelledLate, afterEnd));

        // Cancelled with no recorded time (older data): conservative — not shown.
        Assert.False(ContestLifecycle.StatementsVisibleToStudents(ContestStatus.Cancelled, Start, null, afterEnd));
    }
}

[Collection(ApiCollection.Name)]
public class ContestStatusAndEditingTests(ApiFixture api)
{
    private async Task<JsonElement> GetContestAsync(HttpClient client, int contestId) =>
        await (await client.GetAsync($"/Contest/{contestId}")).ReadJsonAsync();

    private Task<Contest> LoadAsync(int contestId) =>
        api.WithDbAsync(db => db.Contests.Include(c => c.Problems).SingleAsync(c => c.Id == contestId));

    [Fact]
    public async Task Returned_status_follows_the_dates_not_the_stored_value()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        // Stored as "Ended" although it is running now.
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), ContestStatus.Ended);
        var client = await api.Data.ClientForAsync(trainer);

        Assert.Equal((int)ContestStatus.Running, (await GetContestAsync(client, contest.ContestId)).GetProperty("status").GetInt32());

        var list = await (await client.GetAsync("/Contest")).ReadJsonAsync();
        var row = list.EnumerateArray().Single(c => c.GetProperty("id").GetInt32() == contest.ContestId);
        Assert.Equal((int)ContestStatus.Running, row.GetProperty("status").GetInt32());

        using (api.Factory.Clock.Travel(TimeSpan.FromHours(2)))
        {
            var later = await api.Data.ClientForAsync(trainer);
            Assert.Equal((int)ContestStatus.Ended, (await GetContestAsync(later, contest.ContestId)).GetProperty("status").GetInt32());
        }
    }

    [Fact]
    public async Task Status_sent_by_the_client_is_ignored_on_create_and_update()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var groupId = await api.Data.CreateGroupAsync(trainer);
        var client = await api.Data.ClientForAsync(trainer);
        var now = api.Factory.Clock.UtcNow;

        var created = await client.PostAsJsonAsync("/Contest", new
        {
            title = "status " + Guid.NewGuid().ToString("N")[..10], status = (int)ContestStatus.Cancelled,
            problemIds = Array.Empty<int>(), startAt = now.AddDays(1).ToString("O"), endAt = now.AddDays(2).ToString("O"), groupId,
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var contestId = (await created.ReadJsonAsync()).GetProperty("contestID").GetInt32();
        Assert.Equal(ContestStatus.Upcoming, (await LoadAsync(contestId)).Status);

        var updated = await client.PutAsJsonAsync($"/Contest/{contestId}", new { status = (int)ContestStatus.Ended });
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.Equal((int)ContestStatus.Upcoming, (await updated.ReadJsonAsync()).GetProperty("status").GetInt32());
        Assert.Equal(ContestStatus.Upcoming, (await LoadAsync(contestId)).Status);
    }

    [Fact]
    public async Task Editing_the_status_to_cancelled_is_refused_and_points_to_the_cancel_action()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(1), TimeSpan.FromHours(2));

        var response = await (await api.Data.ClientForAsync(trainer))
            .PutAsJsonAsync($"/Contest/{contest.ContestId}", new { status = (int)ContestStatus.Cancelled });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("USE_CANCEL_ACTION", await response.ErrorCodeAsync());
        var stored = await LoadAsync(contest.ContestId);
        Assert.Equal(ContestStatus.Upcoming, stored.Status);
        Assert.Null(stored.CancelledAt);
    }

    [Fact]
    public async Task Upcoming_contest_can_be_edited_completely()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(24), TimeSpan.FromHours(48));
        var otherGroup = await api.Data.CreateGroupAsync(trainer);
        var extraProblem = await api.Data.CreateProblemAsync(trainer);
        var newStart = new DateTime(2032, 1, 1, 8, 0, 0, DateTimeKind.Utc);
        var newEnd = new DateTime(2032, 1, 1, 11, 0, 0, DateTimeKind.Utc);

        var response = await (await api.Data.ClientForAsync(trainer)).PutAsJsonAsync($"/Contest/{contest.ContestId}", new
        {
            title = "renamed", description = "new description", difficulty = (int)Difficulty.Hard,
            startAt = newStart.ToString("O"), endAt = newEnd.ToString("O"),
            groupId = otherGroup, problemIds = new[] { extraProblem },
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var stored = await LoadAsync(contest.ContestId);
        Assert.Equal("renamed", stored.Title);
        Assert.Equal("new description", stored.Description);
        Assert.Equal(Difficulty.Hard, stored.Difficulty);
        Assert.Equal(newStart, stored.StartAt);
        Assert.Equal(newEnd, stored.EndAt);
        Assert.Equal([extraProblem], stored.Problems.Select(p => p.ID).ToArray());
        Assert.Equal(otherGroup, await api.WithDbAsync(db =>
            db.GroupContests.Where(gc => gc.ContestId == contest.ContestId).Select(gc => gc.GroupId).SingleAsync()));
    }

    [Fact]
    public async Task Running_contest_allows_title_description_and_a_later_end_time()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1));
        var before = await LoadAsync(contest.ContestId);
        var extended = before.EndAt.AddHours(2);

        var response = await (await api.Data.ClientForAsync(trainer)).PutAsJsonAsync($"/Contest/{contest.ContestId}", new
        {
            title = "running renamed", description = "running description",
            endAt = DateTime.SpecifyKind(extended, DateTimeKind.Utc).ToString("O"),
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var after = await LoadAsync(contest.ContestId);
        Assert.Equal("running renamed", after.Title);
        Assert.Equal("running description", after.Description);
        Assert.Equal(extended, after.EndAt);
        Assert.Equal(before.StartAt, after.StartAt);
    }

    [Fact]
    public async Task Running_contest_accepts_the_whole_form_when_locked_fields_are_unchanged()
    {
        // Clients send the complete form on save; repeating current values must not be an error.
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1));
        var client = await api.Data.ClientForAsync(trainer);
        var current = await GetContestAsync(client, contest.ContestId);

        var response = await client.PutAsJsonAsync($"/Contest/{contest.ContestId}", new
        {
            title = "same form, new title",
            description = "d",
            status = current.GetProperty("status").GetInt32(),
            difficulty = current.GetProperty("difficulty").GetInt32(),
            startAt = current.GetProperty("startAt").GetString(),
            endAt = current.GetProperty("endAt").GetString(),
            groupId = current.GetProperty("groupId").GetInt32(),
            problemIds = new[] { contest.ProblemId },
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("same form, new title", (await LoadAsync(contest.ContestId)).Title);
    }

    [Theory]
    [InlineData("startAt")]
    [InlineData("earlierEndAt")]
    [InlineData("difficulty")]
    [InlineData("group")]
    [InlineData("addProblem")]
    [InlineData("removeProblem")]
    public async Task Running_contest_refuses_every_other_change_and_saves_nothing(string change)
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1));
        var before = await LoadAsync(contest.ContestId);
        var otherGroup = await api.Data.CreateGroupAsync(trainer);
        var extraProblem = await api.Data.CreateProblemAsync(trainer);
        static string Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc).ToString("O");

        object body = change switch
        {
            "startAt" => new { title = "must not be saved", startAt = Utc(before.StartAt.AddMinutes(-30)) },
            "earlierEndAt" => new { title = "must not be saved", endAt = Utc(before.EndAt.AddMinutes(-10)) },
            "difficulty" => new { title = "must not be saved", difficulty = (int)Difficulty.Hard },
            "group" => new { title = "must not be saved", groupId = otherGroup },
            "addProblem" => new { title = "must not be saved", problemIds = new[] { contest.ProblemId, extraProblem } },
            "removeProblem" => new { title = "must not be saved", problemIds = Array.Empty<int>() },
            _ => throw new ArgumentOutOfRangeException(nameof(change)),
        };

        var response = await (await api.Data.ClientForAsync(trainer)).PutAsJsonAsync($"/Contest/{contest.ContestId}", body);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("CONTEST_RUNNING", await response.ErrorCodeAsync());
        var after = await LoadAsync(contest.ContestId);
        Assert.Equal(before.Title, after.Title);
        Assert.Equal(before.StartAt, after.StartAt);
        Assert.Equal(before.EndAt, after.EndAt);
        Assert.Equal(before.Difficulty, after.Difficulty);
        Assert.Equal([contest.ProblemId], after.Problems.Select(p => p.ID).ToArray());
        Assert.Equal(contest.GroupId, await api.WithDbAsync(db =>
            db.GroupContests.Where(gc => gc.ContestId == contest.ContestId).Select(gc => gc.GroupId).SingleAsync()));
    }

    [Fact]
    public async Task Admin_is_bound_by_the_same_running_contest_rule()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1));
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));

        var response = await admin.PutAsJsonAsync($"/Contest/{contest.ContestId}", new { difficulty = (int)Difficulty.Hard });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("CONTEST_RUNNING", await response.ErrorCodeAsync());
    }

    [Theory]
    [InlineData(-1, 1, HttpStatusCode.Conflict, "CONTEST_RUNNING")]
    [InlineData(-3, -1, HttpStatusCode.Forbidden, "CONTEST_ENDED")]
    public async Task Group_link_of_a_started_contest_cannot_be_added_or_removed(
        int startsInHours, int endsInHours, HttpStatusCode expectedStatus, string expectedCode)
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(startsInHours), TimeSpan.FromHours(endsInHours));
        var otherGroup = await api.Data.CreateGroupAsync(trainer);
        var client = await api.Data.ClientForAsync(trainer);

        var remove = await client.DeleteAsync($"/Group/{contest.GroupId}/contests/{contest.ContestId}");
        var add = await client.PostAsJsonAsync($"/Group/{otherGroup}/contests", new { contestId = contest.ContestId });

        Assert.Equal(expectedStatus, remove.StatusCode);
        Assert.Equal(expectedCode, await remove.ErrorCodeAsync());
        Assert.Equal(expectedStatus, add.StatusCode);
        Assert.Equal(expectedCode, await add.ErrorCodeAsync());
        Assert.Equal([contest.GroupId], await api.WithDbAsync(db =>
            db.GroupContests.Where(gc => gc.ContestId == contest.ContestId).Select(gc => gc.GroupId).ToArrayAsync()));
    }

    [Fact]
    public async Task One_boundary_for_submitting_editing_and_grading_around_the_end_time()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), students: student);
        var submissionId = await api.Data.AddContestSubmissionAsync(contest, student, "answer");
        var submitRoute = $"/api/Problems/{contest.ProblemId}/submit";
        var gradeRoute = $"/api/Problems/submissions/{submissionId}/grade";

        // One minute before the end: still running.
        using (api.Factory.Clock.Travel(TimeSpan.FromMinutes(59)))
        {
            var submit = await (await api.Data.ClientForAsync(student)).PostAsJsonAsync(submitRoute, new { solutionText = "late edit", contestId = contest.ContestId });
            var staff = await api.Data.ClientForAsync(trainer);
            var grade = await staff.PutAsJsonAsync(gradeRoute, new { grade = 10 });
            var edit = await staff.PutAsJsonAsync($"/Contest/{contest.ContestId}", new { title = "still editable" });

            Assert.Equal(HttpStatusCode.OK, submit.StatusCode);
            Assert.Equal("CONTEST_NOT_ENDED", await grade.ErrorCodeAsync());
            Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
        }

        // One minute after the end: closed for submitting and editing, open for grading.
        using (api.Factory.Clock.Travel(TimeSpan.FromMinutes(61)))
        {
            var submit = await (await api.Data.ClientForAsync(student)).PostAsJsonAsync(submitRoute, new { solutionText = "too late", contestId = contest.ContestId });
            var staff = await api.Data.ClientForAsync(trainer);
            var edit = await staff.PutAsJsonAsync($"/Contest/{contest.ContestId}", new { title = "too late" });
            var grade = await staff.PutAsJsonAsync(gradeRoute, new { grade = 10 });

            Assert.Equal("CONTEST_ENDED", await submit.ErrorCodeAsync());
            Assert.Equal("CONTEST_ENDED", await edit.ErrorCodeAsync());
            Assert.Equal(HttpStatusCode.OK, grade.StatusCode);
        }
    }
}

/// <summary>Cancellation: D-08, D-09, BR-20 and the owner's decision on who may cancel when.</summary>
[Collection(ApiCollection.Name)]
public class ContestCancellationTests(ApiFixture api)
{
    private Task<Contest> LoadAsync(int contestId) =>
        api.WithDbAsync(db => db.Contests.SingleAsync(c => c.Id == contestId));

    private static string Cancel(int contestId) => $"/Contest/{contestId}/cancel";

    [Theory]
    [InlineData(1, 2)]    // upcoming
    [InlineData(-1, 1)]   // running
    public async Task Upcoming_and_running_contests_can_be_cancelled_and_the_time_is_recorded_in_utc(int startsInHours, int endsInHours)
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(startsInHours), TimeSpan.FromHours(endsInHours));
        var before = api.Factory.Clock.UtcNow;

        var response = await (await api.Data.ClientForAsync(trainer)).PostAsync(Cancel(contest.ContestId), null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.ReadJsonAsync();
        Assert.Equal((int)ContestStatus.Cancelled, body.GetProperty("status").GetInt32());
        Assert.EndsWith("Z", body.GetProperty("cancelledAt").GetString());

        var stored = await LoadAsync(contest.ContestId);
        Assert.Equal(ContestStatus.Cancelled, stored.Status);
        Assert.NotNull(stored.CancelledAt);
        Assert.InRange(stored.CancelledAt!.Value, before.AddSeconds(-5), api.Factory.Clock.UtcNow.AddSeconds(5));
        Assert.Equal(startsInHours > 0, stored.CancelledAt.Value < stored.StartAt);
    }

    [Fact]
    public async Task Ended_contest_cannot_be_cancelled()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-3), TimeSpan.FromHours(-1));
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));

        foreach (var client in new[] { await api.Data.ClientForAsync(trainer), admin })
        {
            var response = await client.PostAsync(Cancel(contest.ContestId), null);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal("CONTEST_ENDED", await response.ErrorCodeAsync());
        }

        var stored = await LoadAsync(contest.ContestId);
        Assert.NotEqual(ContestStatus.Cancelled, stored.Status);
        Assert.Null(stored.CancelledAt);
    }

    [Fact]
    public async Task Only_those_who_manage_the_contest_can_cancel_it()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var member = await api.Data.CreateUserAsync(Role.Student);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(1), TimeSpan.FromHours(2), students: member);

        Assert.Equal(HttpStatusCode.Unauthorized, (await api.Data.AnonymousClient().PostAsync(Cancel(contest.ContestId), null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await (await api.Data.ClientForAsync(member)).PostAsync(Cancel(contest.ContestId), null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await (await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Trainer))).PostAsync(Cancel(contest.ContestId), null)).StatusCode);
        Assert.Null((await LoadAsync(contest.ContestId)).CancelledAt);

        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync(Cancel(contest.ContestId), null)).StatusCode);
    }

    [Fact]
    public async Task Cancellation_is_permanent_and_no_request_can_change_or_reactivate_the_contest()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(1), TimeSpan.FromHours(2));
        var otherGroup = await api.Data.CreateGroupAsync(trainer);
        var client = await api.Data.ClientForAsync(trainer);
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        await client.PostAsync(Cancel(contest.ContestId), null);
        var cancelled = await LoadAsync(contest.ContestId);
        var now = api.Factory.Clock.UtcNow;

        object[] attempts =
        [
            new { status = (int)ContestStatus.Upcoming },
            new { status = (int)ContestStatus.Running },
            new { title = "revived" },
            new { startAt = now.AddDays(3).ToString("O"), endAt = now.AddDays(4).ToString("O") },
            new { endAt = now.AddDays(9).ToString("O") },
        ];

        foreach (var caller in new[] { client, admin })
        foreach (var attempt in attempts)
        {
            var response = await caller.PutAsJsonAsync($"/Contest/{contest.ContestId}", attempt);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal("CONTEST_CANCELLED", await response.ErrorCodeAsync());
        }

        // Cancelling again changes nothing either.
        var again = await client.PostAsync(Cancel(contest.ContestId), null);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("CONTEST_CANCELLED", await again.ErrorCodeAsync());

        // The group link cannot be used to change it.
        Assert.Equal("CONTEST_CANCELLED",
            await (await client.DeleteAsync($"/Group/{contest.GroupId}/contests/{contest.ContestId}")).ErrorCodeAsync());
        Assert.Equal("CONTEST_CANCELLED",
            await (await client.PostAsJsonAsync($"/Group/{otherGroup}/contests", new { contestId = contest.ContestId })).ErrorCodeAsync());

        var after = await LoadAsync(contest.ContestId);
        Assert.Equal(ContestStatus.Cancelled, after.Status);
        Assert.Equal(cancelled.CancelledAt, after.CancelledAt);
        Assert.Equal(cancelled.Title, after.Title);
        Assert.Equal(cancelled.StartAt, after.StartAt);
        Assert.Equal(cancelled.EndAt, after.EndAt);

        // It stays cancelled when its dates pass — never "running" or "ended".
        using (api.Factory.Clock.Travel(TimeSpan.FromMinutes(90)))
            Assert.Equal((int)ContestStatus.Cancelled,
                (await (await (await api.Data.ClientForAsync(trainer)).GetAsync($"/Contest/{contest.ContestId}")).ReadJsonAsync()).GetProperty("status").GetInt32());
        using (api.Factory.Clock.Travel(TimeSpan.FromHours(5)))
            Assert.Equal((int)ContestStatus.Cancelled,
                (await (await (await api.Data.ClientForAsync(trainer)).GetAsync($"/Contest/{contest.ContestId}")).ReadJsonAsync()).GetProperty("status").GetInt32());
    }

    [Fact]
    public async Task Cancelled_contest_rejects_submitting_updating_withdrawing_and_grading_and_keeps_existing_work()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var alice = await api.Data.CreateUserAsync(Role.Student);
        var bob = await api.Data.CreateUserAsync(Role.Student);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), students: [alice, bob]);
        var aliceSubmission = await api.Data.AddContestSubmissionAsync(contest, alice, "alice answer");
        // A grade recorded earlier must survive the cancellation untouched.
        await api.WithDbAsync(db => db.ProblemStudents.Where(s => s.Id == aliceSubmission)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.Score, 77).SetProperty(s => s.Feedback, "kept")));
        var bobSubmission = await api.Data.AddContestSubmissionAsync(contest, bob, "bob answer");

        Assert.Equal(HttpStatusCode.OK,
            (await (await api.Data.ClientForAsync(trainer)).PostAsync(Cancel(contest.ContestId), null)).StatusCode);

        var bobClient = await api.Data.ClientForAsync(bob);
        var resubmit = await bobClient.PostAsJsonAsync($"/api/Problems/{contest.ProblemId}/submit", new { solutionText = "changed", contestId = contest.ContestId });
        var withdraw = await bobClient.DeleteAsync($"/api/Problems/submissions/{bobSubmission}");
        Assert.Equal(HttpStatusCode.Conflict, resubmit.StatusCode);
        Assert.Equal("CONTEST_CANCELLED", await resubmit.ErrorCodeAsync());
        Assert.Equal(HttpStatusCode.Conflict, withdraw.StatusCode);
        Assert.Equal("CONTEST_CANCELLED", await withdraw.ErrorCodeAsync());

        // Grading stays closed, also after the original end time, for the creator and for an admin.
        using (api.Factory.Clock.Travel(TimeSpan.FromHours(3)))
        {
            var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
            foreach (var grader in new[] { await api.Data.ClientForAsync(trainer), admin })
            {
                var grade = await grader.PutAsJsonAsync($"/api/Problems/submissions/{bobSubmission}/grade", new { grade = 50 });
                Assert.Equal(HttpStatusCode.Conflict, grade.StatusCode);
                Assert.Equal("CONTEST_CANCELLED", await grade.ErrorCodeAsync());
            }
        }

        var rows = await api.WithDbAsync(db => db.ProblemStudents.Where(s => s.ContestId == contest.ContestId).OrderBy(s => s.Id).ToListAsync());
        Assert.Equal(2, rows.Count);
        Assert.Equal(77, rows.Single(r => r.Id == aliceSubmission).Score);
        Assert.Equal("kept", rows.Single(r => r.Id == aliceSubmission).Feedback);
        Assert.Equal("bob answer", rows.Single(r => r.Id == bobSubmission).SubmittedSolutionText);
        Assert.Null(rows.Single(r => r.Id == bobSubmission).Score);
    }

    [Fact]
    public async Task Contest_cancelled_before_its_start_never_shows_its_statements_to_students()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        var contestOnly = await api.Data.CreateProblemAsync(trainer, bankProblem: false);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(1), TimeSpan.FromHours(2), problemId: contestOnly, students: student);
        await (await api.Data.ClientForAsync(trainer)).PostAsync(Cancel(contest.ContestId), null);
        var myProblems = $"/Contest/{contest.ContestId}/my-problems";
        string[] directRoutes =
        [
            $"/api/Problems/{contestOnly}", $"/api/Problems/{contestOnly}/all-solutions", $"/api/Problems/{contestOnly}/my-drafts",
            $"/api/Problems/{contestOnly}/bank/solutions", $"/api/Problems/{contestOnly}/discussion",
        ];

        // Now, at the original start time, during the original window and after its end.
        foreach (var jump in new[] { TimeSpan.Zero, TimeSpan.FromMinutes(61), TimeSpan.FromMinutes(90), TimeSpan.FromHours(5) })
        {
            using (api.Factory.Clock.Travel(jump))
            {
                var client = await api.Data.ClientForAsync(student);
                var response = await client.GetAsync(myProblems);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal(0, (await response.ReadJsonAsync()).GetArrayLength());
                Assert.DoesNotContain("SECRET-STATEMENT", await response.Content.ReadAsStringAsync());

                foreach (var route in directRoutes)
                    Assert.True((await client.GetAsync(route)).StatusCode == HttpStatusCode.NotFound, $"+{jump}: GET {route}");

                var submit = await client.PostAsJsonAsync($"/api/Problems/{contestOnly}/submit", new { solutionText = "x", contestId = contest.ContestId });
                Assert.Equal("CONTEST_CANCELLED", await submit.ErrorCodeAsync());
            }
        }

        // Those who manage the contest keep their view.
        var staff = await (await (await api.Data.ClientForAsync(trainer)).GetAsync($"/Contest/{contest.ContestId}/problems")).ReadJsonAsync();
        Assert.Equal(1, staff.GetArrayLength());
        Assert.Equal(HttpStatusCode.OK, (await (await api.Data.ClientForAsync(trainer)).GetAsync($"/api/Problems/{contestOnly}")).StatusCode);
    }

    [Fact]
    public async Task Cancelling_a_contest_does_not_hide_an_independently_published_bank_problem()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        var bankProblem = await api.Data.CreateProblemAsync(trainer);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(1), TimeSpan.FromHours(2), problemId: bankProblem, students: student);
        await (await api.Data.ClientForAsync(trainer)).PostAsync(Cancel(contest.ContestId), null);
        var client = await api.Data.ClientForAsync(student);

        Assert.Equal(0, (await (await client.GetAsync($"/Contest/{contest.ContestId}/my-problems")).ReadJsonAsync()).GetArrayLength());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/Problems/{bankProblem}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await client.PostAsJsonAsync($"/api/Problems/{bankProblem}/bank-submit", new { solutionText = "bank work" })).StatusCode);
    }

    [Fact]
    public async Task Contest_cancelled_after_its_start_stays_available_for_review()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), students: student);
        var marker = "MY-ANSWER-" + Guid.NewGuid().ToString("N");
        await api.Data.AddContestSubmissionAsync(contest, student, marker);
        await (await api.Data.ClientForAsync(trainer)).PostAsync(Cancel(contest.ContestId), null);

        foreach (var jump in new[] { TimeSpan.Zero, TimeSpan.FromHours(5) })
        {
            using (api.Factory.Clock.Travel(jump))
            {
                var client = await api.Data.ClientForAsync(student);
                var problems = await client.GetAsync($"/Contest/{contest.ContestId}/my-problems");
                var text = await problems.Content.ReadAsStringAsync();
                Assert.Equal(1, (await problems.ReadJsonAsync()).GetArrayLength());
                Assert.Contains("SECRET-STATEMENT", text);
                Assert.Contains(marker, text);
                Assert.Contains(marker, await (await client.GetAsync("/api/Problems/my/submissions")).Content.ReadAsStringAsync());
            }
        }
    }

    [Fact]
    public async Task Cancelled_contest_without_a_recorded_time_is_treated_conservatively()
    {
        // Data from before the timestamp existed: cancelled, started long ago, no CancelledAt.
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        var contest = await api.Data.CreateContestAsync(
            trainer, TimeSpan.FromHours(-3), TimeSpan.FromHours(-1), ContestStatus.Cancelled, students: student);
        Assert.Null((await LoadAsync(contest.ContestId)).CancelledAt);

        var response = await (await api.Data.ClientForAsync(student)).GetAsync($"/Contest/{contest.ContestId}/my-problems");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, (await response.ReadJsonAsync()).GetArrayLength());
        // Nothing was invented for it.
        Assert.Null((await LoadAsync(contest.ContestId)).CancelledAt);
    }

    [Fact]
    public async Task Archived_contest_cannot_be_cancelled()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(1), TimeSpan.FromHours(2));
        var client = await api.Data.ClientForAsync(trainer);
        await client.DeleteAsync($"/Contest/{contest.ContestId}");

        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync(Cancel(contest.ContestId), null)).StatusCode);
    }
}

/// <summary>M-01 on its own disposable database: additive, reversible, and data-preserving.</summary>
public class CancelledAtMigrationTests
{
    private const string Previous = "20261204225521_SoftDeleteProblems";

    [Fact]
    public async Task Migration_adds_one_nullable_column_and_keeps_existing_contests_unchanged()
    {
        var database = new TestDatabase();
        try
        {
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(database.ConnectionString).Options;
            await using var db = new AppDbContext(options);
            var migrator = db.GetService<IMigrator>();

            async Task<T> Scalar<T>(string sql)
            {
                var connection = db.Database.GetDbConnection();
                if (connection.State != System.Data.ConnectionState.Open) await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = sql;
                var value = await command.ExecuteScalarAsync();
                return value is null or DBNull ? default! : (T)Convert.ChangeType(value, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T));
            }

            // The schema as it was before M-01, with contests in it — one of them cancelled.
            await migrator.MigrateAsync(Previous);
            Assert.Equal(0, await Scalar<int>("SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('Contests') AND name = 'CancelledAt'"));
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO Contests (Title, Status, Difficulty, StartAt, EndAt, IsDeleted) VALUES " +
                "('before M-01 running', 2, 2, '2031-01-01T09:00:00', '2031-01-01T12:00:00', 0), " +
                "('before M-01 cancelled', 4, 3, '2031-02-01T09:00:00', '2031-02-01T12:00:00', 0)");

            // Apply M-01.
            await migrator.MigrateAsync();
            Assert.Equal(1, await Scalar<int>(
                "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('Contests') AND name = 'CancelledAt' AND is_nullable = 1"));
            Assert.Equal(2, await Scalar<int>("SELECT COUNT(*) FROM Contests"));
            // No timestamp is invented for existing rows, including the already-cancelled one.
            Assert.Equal(0, await Scalar<int>("SELECT COUNT(*) FROM Contests WHERE CancelledAt IS NOT NULL"));
            Assert.Equal(1, await Scalar<int>(
                "SELECT COUNT(*) FROM Contests WHERE Title = 'before M-01 cancelled' AND Status = 4 AND Difficulty = 3 AND StartAt = '2031-02-01T09:00:00'"));
            Assert.Equal(1, await Scalar<int>(
                "SELECT COUNT(*) FROM Contests WHERE Title = 'before M-01 running' AND Status = 2 AND EndAt = '2031-01-01T12:00:00'"));

            // Reversible: rolling back removes only the column.
            await migrator.MigrateAsync(Previous);
            Assert.Equal(0, await Scalar<int>("SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('Contests') AND name = 'CancelledAt'"));
            Assert.Equal(2, await Scalar<int>("SELECT COUNT(*) FROM Contests"));
        }
        finally
        {
            database.Drop();
        }
    }
}
