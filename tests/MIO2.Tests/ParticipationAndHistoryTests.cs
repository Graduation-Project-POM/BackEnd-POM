using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MIO.Core.Entities;
using MIO.Core.Enums;
using MIO2.Core.Entities;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>Helpers shared by the WP-3b test classes.</summary>
public abstract class ParticipationTestBase(ApiFixture api)
{
    protected ApiFixture Api { get; } = api;

    protected static object Solution(int contestId, string text) => new { solutionText = text, contestId };

    protected Task AddLegacyEnrollmentAsync(int contestId, TestUser student) => Api.WithDbAsync(async db =>
    {
        db.ContestStudents.Add(new ContestStudent { ContestId = contestId, StudentId = student.StudentId!.Value });
        await db.SaveChangesAsync();
    });

    protected Task AddMemberAsync(int groupId, TestUser student) => Api.WithDbAsync(async db =>
    {
        db.GroupStudents.Add(new GroupStudent { GroupId = groupId, StudentId = student.StudentId!.Value });
        await db.SaveChangesAsync();
    });

    protected Task SetGroupTrainerAsync(int groupId, TestUser trainer) => Api.WithDbAsync(db =>
        db.Groups.Where(g => g.Id == groupId).ExecuteUpdateAsync(u => u.SetProperty(g => g.TrainerId, trainer.TrainerId)));

    /// <summary>Adds a second (contest-only) problem to an existing contest and returns its id.</summary>
    protected async Task<int> AddSecondProblemAsync(TestUser trainer, TestContest contest)
    {
        var problemId = await Api.Data.CreateProblemAsync(trainer, bankProblem: false);
        await Api.WithDbAsync(async db =>
        {
            var entity = await db.Contests.Include(c => c.Problems).SingleAsync(c => c.Id == contest.ContestId);
            entity.Problems.Add(await db.Problems.SingleAsync(p => p.ID == problemId));
            await db.SaveChangesAsync();
        });
        return problemId;
    }

    protected Task<int> AddSubmissionAsync(int contestId, int problemId, TestUser student, string text) =>
        Api.Data.AddContestSubmissionAsync(new TestContest(contestId, 0, problemId), student, text);

    protected async Task<HttpResponseMessage> RemoveFromGroupAsync(HttpClient manager, int groupId, TestUser student) =>
        await manager.DeleteAsync($"/Group/{groupId}/students/{student.StudentId}");

    protected Task<int> MembershipCountAsync(int groupId, TestUser student) => Api.WithDbAsync(db =>
        db.GroupStudents.CountAsync(gs => gs.GroupId == groupId && gs.StudentId == student.StudentId));
}

/// <summary>BR-04 / D-20: taking part comes only from current group membership.</summary>
[Collection(ApiCollection.Name)]
public class ContestEligibilityTests(ApiFixture api) : ParticipationTestBase(api)
{
    [Fact]
    public async Task Accepted_member_of_the_contests_group_can_take_part()
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var student = await Api.Data.CreateUserAsync(Role.Student);
        var contest = await Api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), students: student);
        var client = await Api.Data.ClientForAsync(student);

        Assert.Equal(HttpStatusCode.OK,
            (await client.PostAsJsonAsync($"/api/Problems/{contest.ProblemId}/submit", Solution(contest.ContestId, "mine"))).StatusCode);
        Assert.Equal(1, (await (await client.GetAsync($"/Contest/{contest.ContestId}/my-problems")).ReadJsonAsync()).GetArrayLength());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/Contest/{contest.ContestId}/leaderboard")).StatusCode);
    }

    [Fact]
    public async Task Legacy_direct_enrollment_grants_nothing_and_is_left_untouched()
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var enrolledOnly = await Api.Data.CreateUserAsync(Role.Student);
        var contest = await Api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1));
        await AddLegacyEnrollmentAsync(contest.ContestId, enrolledOnly);
        var client = await Api.Data.ClientForAsync(enrolledOnly);

        var submit = await client.PostAsJsonAsync($"/api/Problems/{contest.ProblemId}/submit", Solution(contest.ContestId, "x"));
        Assert.Equal(HttpStatusCode.Forbidden, submit.StatusCode);
        Assert.Equal("NOT_CONTEST_PARTICIPANT", await submit.ErrorCodeAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/Contest/{contest.ContestId}/my-problems")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/Contest/{contest.ContestId}/leaderboard")).StatusCode);

        // The record is preserved; nobody was added to a group; nothing was submitted.
        Assert.Equal(1, await Api.WithDbAsync(db => db.ContestStudents.CountAsync(cs => cs.ContestId == contest.ContestId && cs.StudentId == enrolledOnly.StudentId)));
        Assert.Equal(0, await MembershipCountAsync(contest.GroupId, enrolledOnly));
        Assert.False(await Api.WithDbAsync(db => db.ProblemStudents.AnyAsync(ps => ps.ContestId == contest.ContestId)));
    }

    [Theory]
    [InlineData(Role.Trainer)]
    [InlineData(Role.Admin)]
    public async Task New_direct_enrollments_can_no_longer_be_created(Role role)
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var student = await Api.Data.CreateUserAsync(Role.Student);
        var contest = await Api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(1), TimeSpan.FromHours(2));
        var caller = role == Role.Trainer ? trainer : await Api.Data.CreateUserAsync(Role.Admin);

        var response = await (await Api.Data.ClientForAsync(caller))
            .PostAsJsonAsync($"/Contest/{contest.ContestId}/students", new { studentIds = new[] { student.StudentId } });

        Assert.Equal(HttpStatusCode.Gone, response.StatusCode);
        Assert.Equal("DIRECT_ENROLLMENT_RETIRED", await response.ErrorCodeAsync());
        Assert.False(await Api.WithDbAsync(db => db.ContestStudents.AnyAsync(cs => cs.ContestId == contest.ContestId)));
    }

    [Fact]
    public async Task Student_who_is_no_longer_accepted_cannot_take_part()
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var student = await Api.Data.CreateUserAsync(Role.Student);
        var contest = await Api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), students: student);
        var client = await Api.Data.ClientForAsync(student);
        await Api.WithDbAsync(db => db.Students.Where(s => s.Id == student.StudentId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.IsAccepted, false)));

        var submit = await client.PostAsJsonAsync($"/api/Problems/{contest.ProblemId}/submit", Solution(contest.ContestId, "x"));

        Assert.Equal(HttpStatusCode.Forbidden, submit.StatusCode);
        Assert.Equal("NOT_CONTEST_PARTICIPANT", await submit.ErrorCodeAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/Contest/{contest.ContestId}/my-problems")).StatusCode);
        Assert.False(await Api.WithDbAsync(db => db.ProblemStudents.AnyAsync(ps => ps.ContestId == contest.ContestId)));
    }

    [Fact]
    public async Task Deactivated_student_cannot_take_part()
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var student = await Api.Data.CreateUserAsync(Role.Student);
        var contest = await Api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), students: student);
        var client = await Api.Data.ClientForAsync(student);
        await Api.WithDbAsync(db => db.Users.Where(u => u.Id == student.UserId)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.IsActive, false)));

        var submit = await client.PostAsJsonAsync($"/api/Problems/{contest.ProblemId}/submit", Solution(contest.ContestId, "x"));

        Assert.Equal(HttpStatusCode.Unauthorized, submit.StatusCode);
        Assert.Equal("ACCOUNT_INACTIVE", await submit.ErrorCodeAsync());
        Assert.False(await Api.WithDbAsync(db => db.ProblemStudents.AnyAsync(ps => ps.ContestId == contest.ContestId)));
    }

    [Fact]
    public async Task Eligibility_through_another_group_assigned_to_the_same_contest_is_kept()
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var student = await Api.Data.CreateUserAsync(Role.Student);
        var contest = await Api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), students: student);
        // The contest is (as existing data may be) assigned to a second group as well, and the student is in both.
        var secondGroup = await Api.Data.CreateGroupAsync(trainer, student);
        await Api.WithDbAsync(async db =>
        {
            db.GroupContests.Add(new GroupContest { GroupId = secondGroup, ContestId = contest.ContestId });
            await db.SaveChangesAsync();
        });
        var manager = await Api.Data.ClientForAsync(trainer);
        var client = await Api.Data.ClientForAsync(student);
        var route = $"/api/Problems/{contest.ProblemId}/submit";

        Assert.Equal(HttpStatusCode.OK, (await RemoveFromGroupAsync(manager, contest.GroupId, student)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(route, Solution(contest.ContestId, "still eligible"))).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await RemoveFromGroupAsync(manager, secondGroup, student)).StatusCode);
        Assert.Equal("NOT_CONTEST_PARTICIPANT",
            await (await client.PostAsJsonAsync(route, Solution(contest.ContestId, "no longer"))).ErrorCodeAsync());
    }
}

/// <summary>OD-24: a participant is a student who submitted; counted once; never lost by removal.</summary>
[Collection(ApiCollection.Name)]
public class HistoricalParticipantTests(ApiFixture api) : ParticipationTestBase(api)
{
    private sealed record Counts(int Detail, int List, int GroupCard, int Leaderboard);

    private async Task<Counts> ReadCountsAsync(TestUser trainer, TestContest contest)
    {
        var client = await Api.Data.ClientForAsync(trainer);
        var detail = (await (await client.GetAsync($"/Contest/{contest.ContestId}")).ReadJsonAsync()).GetProperty("studentCount").GetInt32();
        var list = (await (await client.GetAsync("/Contest")).ReadJsonAsync()).EnumerateArray()
            .Single(c => c.GetProperty("id").GetInt32() == contest.ContestId).GetProperty("studentCount").GetInt32();
        var card = (await (await client.GetAsync($"/Group/{contest.GroupId}/contests")).ReadJsonAsync()).EnumerateArray()
            .Single(c => c.GetProperty("contestId").GetInt32() == contest.ContestId).GetProperty("participantCount").GetInt32();
        var leaderboard = (await (await client.GetAsync($"/Contest/{contest.ContestId}/leaderboard")).ReadJsonAsync()).GetArrayLength();
        return new Counts(detail, list, card, leaderboard);
    }

    private static void AssertAll(int expected, Counts counts)
    {
        Assert.Equal(expected, counts.Detail);
        Assert.Equal(expected, counts.List);
        Assert.Equal(expected, counts.GroupCard);
        Assert.Equal(expected, counts.Leaderboard);
    }

    [Fact]
    public async Task Participants_are_the_students_who_submitted_counted_once_and_identically_everywhere()
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var students = new List<TestUser>();
        for (var i = 0; i < 4; i++) students.Add(await Api.Data.CreateUserAsync(Role.Student));
        var contest = await Api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), students: [.. students]);
        var secondProblem = await AddSecondProblemAsync(trainer, contest);

        // Four members, nobody has submitted: no participants.
        AssertAll(0, await ReadCountsAsync(trainer, contest));

        // The first submission makes a participant.
        var first = await Api.Data.ClientForAsync(students[0]);
        await first.PostAsJsonAsync($"/api/Problems/{contest.ProblemId}/submit", Solution(contest.ContestId, "a"));
        AssertAll(1, await ReadCountsAsync(trainer, contest));

        // More work by the same student (a resubmission and a second problem) still counts once.
        await first.PostAsJsonAsync($"/api/Problems/{contest.ProblemId}/submit", Solution(contest.ContestId, "a again"));
        await first.PostAsJsonAsync($"/api/Problems/{secondProblem}/submit", Solution(contest.ContestId, "b"));
        AssertAll(1, await ReadCountsAsync(trainer, contest));

        // A second student.
        await (await Api.Data.ClientForAsync(students[1])).PostAsJsonAsync($"/api/Problems/{secondProblem}/submit", Solution(contest.ContestId, "c"));
        AssertAll(2, await ReadCountsAsync(trainer, contest));

        // A legacy enrollment without any submission adds nobody.
        var enrolledOnly = await Api.Data.CreateUserAsync(Role.Student);
        await AddLegacyEnrollmentAsync(contest.ContestId, enrolledOnly);
        await AddLegacyEnrollmentAsync(contest.ContestId, students[3]);
        AssertAll(2, await ReadCountsAsync(trainer, contest));
    }

    [Fact]
    public async Task Removed_and_deactivated_participants_stay_in_the_results_with_their_scores()
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var removed = await Api.Data.CreateUserAsync(Role.Student);
        var deactivated = await Api.Data.CreateUserAsync(Role.Student);
        var staying = await Api.Data.CreateUserAsync(Role.Student);
        var contest = await Api.Data.CreateContestAsync(
            trainer, TimeSpan.FromHours(-3), TimeSpan.FromHours(-1), students: [removed, deactivated, staying]);
        await Api.Data.AddContestSubmissionAsync(contest, removed, "r", score: 90);
        await Api.Data.AddContestSubmissionAsync(contest, deactivated, "d", score: 70);
        await Api.Data.AddContestSubmissionAsync(contest, staying, "s", score: 50);
        var manager = await Api.Data.ClientForAsync(trainer);

        Assert.Equal(HttpStatusCode.OK, (await RemoveFromGroupAsync(manager, contest.GroupId, removed)).StatusCode);
        await Api.WithDbAsync(db => db.Users.Where(u => u.Id == deactivated.UserId)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.IsActive, false)));

        AssertAll(3, await ReadCountsAsync(trainer, contest));
        var board = (await (await manager.GetAsync($"/Contest/{contest.ContestId}/leaderboard")).ReadJsonAsync()).EnumerateArray().ToList();
        Assert.Equal([removed.StudentId!.Value, deactivated.StudentId!.Value, staying.StudentId!.Value],
            board.Select(r => r.GetProperty("studentId").GetInt32()).ToArray());
        Assert.Equal([90, 70, 50], board.Select(r => r.GetProperty("score").GetInt32()).ToArray());
        Assert.Equal([1, 2, 3], board.Select(r => r.GetProperty("rank").GetInt32()).ToArray());
    }

    [Fact]
    [Trait("PendingDecision", "OD-38")]
    public async Task PendingDecision_withdrawing_the_only_submission_currently_ends_the_participation()
    {
        // Participation is derived from submissions, so withdrawing the only one during the
        // contest removes the student from the count. Whether such a student should remain a
        // historical participant is an open owner decision (OD-38); this pins today's behaviour.
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var student = await Api.Data.CreateUserAsync(Role.Student);
        var contest = await Api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), students: student);
        var client = await Api.Data.ClientForAsync(student);
        var submit = await client.PostAsJsonAsync($"/api/Problems/{contest.ProblemId}/submit", Solution(contest.ContestId, "x"));
        var submissionId = (await submit.ReadJsonAsync()).GetProperty("submissionId").GetInt32();
        AssertAll(1, await ReadCountsAsync(trainer, contest));

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/Problems/submissions/{submissionId}")).StatusCode);

        AssertAll(0, await ReadCountsAsync(trainer, contest));
    }
}

/// <summary>BR-23, D-05, D-06, OD-23: removing a student from the group.</summary>
[Collection(ApiCollection.Name)]
public class StudentRemovalTests(ApiFixture api) : ParticipationTestBase(api)
{
    [Fact]
    public async Task Only_those_who_manage_the_group_can_remove_a_student_during_a_running_contest()
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var student = await Api.Data.CreateUserAsync(Role.Student);
        var contest = await Api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), students: student);

        var stranger = await Api.Data.ClientForAsync(await Api.Data.CreateUserAsync(Role.Trainer));
        Assert.Equal(HttpStatusCode.Forbidden, (await RemoveFromGroupAsync(stranger, contest.GroupId, student)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await RemoveFromGroupAsync(await Api.Data.ClientForAsync(student), contest.GroupId, student)).StatusCode);
        Assert.Equal(1, await MembershipCountAsync(contest.GroupId, student));

        Assert.Equal(HttpStatusCode.OK,
            (await RemoveFromGroupAsync(await Api.Data.ClientForAsync(trainer), contest.GroupId, student)).StatusCode);
        Assert.Equal(0, await MembershipCountAsync(contest.GroupId, student));
    }

    [Fact]
    public async Task Removed_student_loses_participation_but_keeps_exactly_their_own_history()
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var alice = await Api.Data.CreateUserAsync(Role.Student);
        var bob = await Api.Data.CreateUserAsync(Role.Student);
        var firstProblem = await Api.Data.CreateProblemAsync(trainer, bankProblem: false);
        var contest = await Api.Data.CreateContestAsync(
            trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), problemId: firstProblem, students: [alice, bob]);
        var secondProblem = await AddSecondProblemAsync(trainer, contest);
        var aliceMarker = "ALICE-OWN-" + Guid.NewGuid().ToString("N");
        var bobMarker = "BOB-OTHER-" + Guid.NewGuid().ToString("N");
        var aliceSubmission = await AddSubmissionAsync(contest.ContestId, firstProblem, alice, aliceMarker);
        await AddSubmissionAsync(contest.ContestId, firstProblem, bob, bobMarker);
        await Api.WithDbAsync(db => db.ProblemStudents.Where(s => s.Id == aliceSubmission)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.Feedback, "kept feedback")));
        var client = await Api.Data.ClientForAsync(alice);

        // While she is a member she sees the whole contest.
        Assert.Equal(2, (await (await client.GetAsync($"/Contest/{contest.ContestId}/my-problems")).ReadJsonAsync()).GetArrayLength());

        Assert.Equal(HttpStatusCode.OK,
            (await RemoveFromGroupAsync(await Api.Data.ClientForAsync(trainer), contest.GroupId, alice)).StatusCode);

        // ── No participation any more ────────────────────────────────────────
        var newSubmission = await client.PostAsJsonAsync($"/api/Problems/{secondProblem}/submit", Solution(contest.ContestId, "new"));
        var edit = await client.PostAsJsonAsync($"/api/Problems/{firstProblem}/submit", Solution(contest.ContestId, "edited"));
        var withdraw = await client.DeleteAsync($"/api/Problems/submissions/{aliceSubmission}");
        var toggle = await client.PatchAsJsonAsync($"/api/Problems/submissions/{aliceSubmission}/visibility", new { isPublished = false });
        foreach (var response in new[] { newSubmission, edit, withdraw, toggle })
        {
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal("NOT_CONTEST_PARTICIPANT", await response.ErrorCodeAsync());
        }

        // ── No leaderboard, no group content, no other problems ──────────────
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/Contest/{contest.ContestId}/leaderboard")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/Group/{contest.GroupId}/students")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/Group/{contest.GroupId}/contests")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/Problems/{secondProblem}/all-solutions")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/Problems/{secondProblem}/my-drafts")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/Problems/{secondProblem}")).StatusCode);

        // ── Her own history: the problem she submitted to, her solution, grade and feedback ──
        var history = await client.GetAsync($"/Contest/{contest.ContestId}/my-problems");
        Assert.Equal(HttpStatusCode.OK, history.StatusCode);
        var rows = await history.ReadJsonAsync();
        Assert.Equal(1, rows.GetArrayLength());
        Assert.Equal(firstProblem, rows[0].GetProperty("problemId").GetInt32());
        Assert.Contains("SECRET-STATEMENT", rows[0].GetProperty("statement").GetString());
        Assert.Equal(aliceMarker, rows[0].GetProperty("solutionText").GetString());
        Assert.Equal("kept feedback", rows[0].GetProperty("feedback").GetString());

        foreach (var route in new[] { "/api/Problems/my/submissions", $"/api/Problems/{firstProblem}/all-solutions", $"/api/Problems/{firstProblem}/my-solutions" })
        {
            var text = await (await client.GetAsync(route)).Content.ReadAsStringAsync();
            Assert.Contains(aliceMarker, text);
            Assert.DoesNotContain(bobMarker, text); // never another student's work
        }

        // ── Nothing was deleted or changed ───────────────────────────────────
        var stored = await Api.WithDbAsync(db => db.ProblemStudents.Where(s => s.ContestId == contest.ContestId).OrderBy(s => s.Id).ToListAsync());
        Assert.Equal(2, stored.Count);
        Assert.Equal(aliceMarker, stored.Single(s => s.Id == aliceSubmission).SubmittedSolutionText);
        Assert.Equal("kept feedback", stored.Single(s => s.Id == aliceSubmission).Feedback);
        Assert.True(stored.Single(s => s.Id == aliceSubmission).IsPublished);

        // The remaining member is unaffected.
        Assert.Equal(HttpStatusCode.OK,
            (await (await Api.Data.ClientForAsync(bob)).PostAsJsonAsync($"/api/Problems/{secondProblem}/submit", Solution(contest.ContestId, "bob goes on"))).StatusCode);
    }

    [Fact]
    public async Task Removed_student_without_any_submission_keeps_nothing()
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var student = await Api.Data.CreateUserAsync(Role.Student);
        var contest = await Api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), students: student);
        var client = await Api.Data.ClientForAsync(student);
        await RemoveFromGroupAsync(await Api.Data.ClientForAsync(trainer), contest.GroupId, student);

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/Contest/{contest.ContestId}/my-problems")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/Contest/{contest.ContestId}/leaderboard")).StatusCode);
    }

    [Fact]
    public async Task Removal_racing_with_submissions_never_errors_and_never_leaves_participation_open()
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var manager = await Api.Data.ClientForAsync(trainer);

        for (var round = 0; round < 8; round++)
        {
            var student = await Api.Data.CreateUserAsync(Role.Student);
            var contest = await Api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), students: student);
            var client = await Api.Data.ClientForAsync(student);
            var route = $"/api/Problems/{contest.ProblemId}/submit";
            // The submission already exists, so the parallel requests below are edits of one row.
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(route, Solution(contest.ContestId, "before"))).StatusCode);

            var edits = Enumerable.Range(0, 6)
                .Select(i => client.PostAsJsonAsync(route, Solution(contest.ContestId, $"racing {i}")))
                .ToList();
            var removal = RemoveFromGroupAsync(manager, contest.GroupId, student);
            await Task.WhenAll(edits.Cast<Task>().Append(removal));

            Assert.Equal(HttpStatusCode.OK, (await removal).StatusCode);
            foreach (var edit in edits)
            {
                // Decided before the removal: accepted. Decided after it: refused. Nothing else —
                // in particular no server error and no deadlock.
                var response = await edit;
                Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Forbidden,
                    $"round {round}: unexpected {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
                if (response.StatusCode == HttpStatusCode.Forbidden)
                    Assert.Equal("NOT_CONTEST_PARTICIPANT", await response.ErrorCodeAsync());
            }

            // Once the removal has been answered, nothing gets through any more.
            var after = await client.PostAsJsonAsync(route, Solution(contest.ContestId, "after"));
            Assert.Equal("NOT_CONTEST_PARTICIPANT", await after.ErrorCodeAsync());
            var rows = await Api.WithDbAsync(db => db.ProblemStudents
                .Where(ps => ps.ContestId == contest.ContestId && ps.StudentId == student.StudentId).ToListAsync());
            Assert.Single(rows);
            Assert.NotEqual("after", rows[0].SubmittedSolutionText);
        }
    }
}

/// <summary>BR-05, D-07: who may grade, independent of the student's membership.</summary>
[Collection(ApiCollection.Name)]
public class GradingAuthorizationTests(ApiFixture api) : ParticipationTestBase(api)
{
    private sealed record Scenario(TestUser Creator, TestUser GroupTrainer, TestUser Student, TestContest Contest, int SubmissionId);

    /// <summary>A contest created by one trainer, in a group led by another.</summary>
    private async Task<Scenario> ArrangeAsync(int startsInHours, int endsInHours)
    {
        var creator = await Api.Data.CreateUserAsync(Role.Trainer);
        var groupTrainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var student = await Api.Data.CreateUserAsync(Role.Student);
        var contest = await Api.Data.CreateContestAsync(creator, TimeSpan.FromHours(startsInHours), TimeSpan.FromHours(endsInHours), students: student);
        await SetGroupTrainerAsync(contest.GroupId, groupTrainer);
        var submissionId = await Api.Data.AddContestSubmissionAsync(contest, student, "answer");
        return new Scenario(creator, groupTrainer, student, contest, submissionId);
    }

    private static string Grade(int id) => $"/api/Problems/submissions/{id}/grade";

    [Fact]
    public async Task Admin_creator_and_group_trainer_can_grade_an_ended_contest_and_an_unrelated_trainer_cannot()
    {
        var s = await ArrangeAsync(-3, -1);
        var admin = await Api.Data.ClientForAsync(await Api.Data.CreateUserAsync(Role.Admin));
        var creator = await Api.Data.ClientForAsync(s.Creator);
        var groupTrainer = await Api.Data.ClientForAsync(s.GroupTrainer);
        var stranger = await Api.Data.ClientForAsync(await Api.Data.CreateUserAsync(Role.Trainer));
        var listWithContest = $"/api/Problems/{s.Contest.ProblemId}/submissions?contestId={s.Contest.ContestId}";
        var listWithoutContest = $"/api/Problems/{s.Contest.ProblemId}/submissions";

        var grade = 10;
        foreach (var grader in new[] { admin, creator, groupTrainer })
        {
            Assert.Equal(1, (await (await grader.GetAsync(listWithContest)).ReadJsonAsync()).GetArrayLength());
            Assert.Equal(1, (await (await grader.GetAsync(listWithoutContest)).ReadJsonAsync()).GetArrayLength());
            grade += 10;
            Assert.Equal(HttpStatusCode.OK, (await grader.PutAsJsonAsync(Grade(s.SubmissionId), new { grade, feedback = "ok" })).StatusCode);
            Assert.Equal(grade, await Api.WithDbAsync(db => db.ProblemStudents.Where(x => x.Id == s.SubmissionId).Select(x => x.Score).SingleAsync()));
        }

        foreach (var route in new[] { listWithContest, listWithoutContest })
        {
            var refused = await stranger.GetAsync(route);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal("NOT_CONTEST_OWNER", await refused.ErrorCodeAsync());
        }
        var refusedGrade = await stranger.PutAsJsonAsync(Grade(s.SubmissionId), new { grade = 1 });
        Assert.Equal(HttpStatusCode.Forbidden, refusedGrade.StatusCode);
        Assert.Equal(40, await Api.WithDbAsync(db => db.ProblemStudents.Where(x => x.Id == s.SubmissionId).Select(x => x.Score).SingleAsync()));

        // A student can never grade.
        Assert.Equal(HttpStatusCode.Forbidden,
            (await (await Api.Data.ClientForAsync(s.Student)).PutAsJsonAsync(Grade(s.SubmissionId), new { grade = 100 })).StatusCode);
    }

    [Fact]
    public async Task Group_trainer_cannot_grade_before_the_end_or_after_cancellation()
    {
        var running = await ArrangeAsync(-1, 1);
        var groupTrainer = await Api.Data.ClientForAsync(running.GroupTrainer);

        var early = await groupTrainer.PutAsJsonAsync(Grade(running.SubmissionId), new { grade = 10 });
        Assert.Equal("CONTEST_NOT_ENDED", await early.ErrorCodeAsync());

        Assert.Equal(HttpStatusCode.OK, (await groupTrainer.PostAsync($"/Contest/{running.Contest.ContestId}/cancel", null)).StatusCode);
        using (Api.Factory.Clock.Travel(TimeSpan.FromHours(3)))
        {
            var cancelled = await (await Api.Data.ClientForAsync(running.GroupTrainer)).PutAsJsonAsync(Grade(running.SubmissionId), new { grade = 10 });
            Assert.Equal("CONTEST_CANCELLED", await cancelled.ErrorCodeAsync());
        }
        Assert.Null(await Api.WithDbAsync(db => db.ProblemStudents.Where(x => x.Id == running.SubmissionId).Select(x => x.Score).SingleAsync()));
    }

    [Fact]
    public async Task Submissions_of_removed_and_deactivated_students_stay_gradeable_after_the_end()
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var removed = await Api.Data.CreateUserAsync(Role.Student);
        var deactivated = await Api.Data.CreateUserAsync(Role.Student);
        var contest = await Api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-3), TimeSpan.FromHours(-1), students: [removed, deactivated]);
        var removedSubmission = await Api.Data.AddContestSubmissionAsync(contest, removed, "r");
        var deactivatedSubmission = await Api.Data.AddContestSubmissionAsync(contest, deactivated, "d");
        var grader = await Api.Data.ClientForAsync(trainer);
        await RemoveFromGroupAsync(grader, contest.GroupId, removed);
        await Api.WithDbAsync(db => db.Users.Where(u => u.Id == deactivated.UserId).ExecuteUpdateAsync(u => u.SetProperty(x => x.IsActive, false)));

        var list = await (await grader.GetAsync($"/api/Problems/{contest.ProblemId}/submissions?contestId={contest.ContestId}")).ReadJsonAsync();
        Assert.Equal(2, list.GetArrayLength());

        Assert.Equal(HttpStatusCode.OK, (await grader.PutAsJsonAsync(Grade(removedSubmission), new { grade = 60, feedback = "for removed" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await grader.PutAsJsonAsync(Grade(deactivatedSubmission), new { grade = 40 })).StatusCode);

        var stored = await Api.WithDbAsync(db => db.ProblemStudents.Where(x => x.ContestId == contest.ContestId).ToDictionaryAsync(x => x.Id));
        Assert.Equal(60, stored[removedSubmission].Score);
        Assert.Equal("for removed", stored[removedSubmission].Feedback);
        Assert.Equal(40, stored[deactivatedSubmission].Score);

        // The removed student can read the grade and feedback they received.
        var own = await (await (await Api.Data.ClientForAsync(removed)).GetAsync("/api/Problems/my/submissions")).Content.ReadAsStringAsync();
        Assert.Contains("for removed", own);
    }

    [Fact]
    public async Task Leaderboard_is_open_to_managers_and_current_members_only()
    {
        var s = await ArrangeAsync(-3, -1);
        var route = $"/Contest/{s.Contest.ContestId}/leaderboard";

        foreach (var allowed in new[] { s.Creator, s.GroupTrainer, s.Student, await Api.Data.CreateUserAsync(Role.Admin) })
            Assert.Equal(HttpStatusCode.OK, (await (await Api.Data.ClientForAsync(allowed)).GetAsync(route)).StatusCode);

        foreach (var refused in new[] { await Api.Data.CreateUserAsync(Role.Trainer), await Api.Data.CreateUserAsync(Role.Student) })
            Assert.Equal(HttpStatusCode.Forbidden, (await (await Api.Data.ClientForAsync(refused)).GetAsync(route)).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await Api.Data.AnonymousClient().GetAsync(route)).StatusCode);
    }
}

/// <summary>BR-13: students awaiting approval cannot be put into a group.</summary>
[Collection(ApiCollection.Name)]
public class GroupMembershipTests(ApiFixture api) : ParticipationTestBase(api)
{
    [Fact]
    public async Task Accepted_students_can_be_added_and_existing_members_are_reported_not_duplicated()
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var existing = await Api.Data.CreateUserAsync(Role.Student);
        var added = await Api.Data.CreateUserAsync(Role.Student);
        var groupId = await Api.Data.CreateGroupAsync(trainer, existing);

        var response = await (await Api.Data.ClientForAsync(trainer))
            .PostAsJsonAsync($"/Group/{groupId}/students", new { studentIds = new[] { existing.StudentId, added.StudentId } });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, await MembershipCountAsync(groupId, existing));
        Assert.Equal(1, await MembershipCountAsync(groupId, added));
    }

    [Theory]
    [InlineData(Role.Trainer)]
    [InlineData(Role.Admin)]
    public async Task Pending_student_cannot_be_added_alone_or_in_a_batch_and_nobody_is_added(Role role)
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var caller = role == Role.Trainer ? trainer : await Api.Data.CreateUserAsync(Role.Admin);
        var existing = await Api.Data.CreateUserAsync(Role.Student);
        var accepted = await Api.Data.CreateUserAsync(Role.Student);
        var pending = await Api.Data.CreateUserAsync(Role.Student, accepted: false);
        var groupId = await Api.Data.CreateGroupAsync(trainer, existing);
        var client = await Api.Data.ClientForAsync(caller);

        var single = await client.PostAsJsonAsync($"/Group/{groupId}/students", new { studentIds = new[] { pending.StudentId } });
        var batch = await client.PostAsJsonAsync($"/Group/{groupId}/students", new { studentIds = new[] { accepted.StudentId, pending.StudentId } });

        foreach (var response in new[] { single, batch })
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("STUDENT_NOT_ACCEPTED", await response.ErrorCodeAsync());
            Assert.Contains(pending.StudentId.ToString()!, await response.Content.ReadAsStringAsync());
        }
        Assert.Equal(0, await MembershipCountAsync(groupId, pending));
        Assert.Equal(0, await MembershipCountAsync(groupId, accepted)); // the batch is refused as a whole
        Assert.Equal(1, await MembershipCountAsync(groupId, existing)); // existing memberships untouched
    }

    [Fact]
    public async Task Trainer_cannot_add_students_to_another_trainers_group()
    {
        var owner = await Api.Data.CreateUserAsync(Role.Trainer);
        var student = await Api.Data.CreateUserAsync(Role.Student);
        var groupId = await Api.Data.CreateGroupAsync(owner);

        var response = await (await Api.Data.ClientForAsync(await Api.Data.CreateUserAsync(Role.Trainer)))
            .PostAsJsonAsync($"/Group/{groupId}/students", new { studentIds = new[] { student.StudentId } });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(0, await MembershipCountAsync(groupId, student));
    }
}

/// <summary>Archiving: not while running; allowed and non-destructive for cancelled contests.</summary>
[Collection(ApiCollection.Name)]
public class ContestArchiveTests(ApiFixture api) : ParticipationTestBase(api)
{
    private Task<Contest> LoadAsync(int contestId) => Api.WithDbAsync(db => db.Contests.SingleAsync(c => c.Id == contestId));

    [Fact]
    public async Task Running_contest_cannot_be_archived_by_anyone_through_any_route()
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var student = await Api.Data.CreateUserAsync(Role.Student);
        var contest = await Api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), students: student);
        await Api.Data.AddContestSubmissionAsync(contest, student, "work");
        var admin = await Api.Data.ClientForAsync(await Api.Data.CreateUserAsync(Role.Admin));

        foreach (var caller in new[] { await Api.Data.ClientForAsync(trainer), admin })
        {
            var direct = await caller.DeleteAsync($"/Contest/{contest.ContestId}");
            Assert.Equal(HttpStatusCode.Conflict, direct.StatusCode);
            Assert.Equal("CONTEST_RUNNING", await direct.ErrorCodeAsync());

            // Deleting the group would archive its contests: refused as well.
            var viaGroup = await caller.DeleteAsync($"/Group/{contest.GroupId}");
            Assert.Equal(HttpStatusCode.Conflict, viaGroup.StatusCode);
            Assert.Equal("CONTEST_RUNNING", await viaGroup.ErrorCodeAsync());
        }

        Assert.False((await LoadAsync(contest.ContestId)).IsDeleted);
        Assert.True(await Api.WithDbAsync(db => db.Groups.AnyAsync(g => g.Id == contest.GroupId)));
        Assert.Equal(1, await MembershipCountAsync(contest.GroupId, student));
        Assert.Equal(1, await Api.WithDbAsync(db => db.ProblemStudents.CountAsync(ps => ps.ContestId == contest.ContestId)));

        // The approved way to stop it is to cancel it; then it can be archived.
        var manager = await Api.Data.ClientForAsync(trainer);
        Assert.Equal(HttpStatusCode.OK, (await manager.PostAsync($"/Contest/{contest.ContestId}/cancel", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await manager.DeleteAsync($"/Contest/{contest.ContestId}")).StatusCode);
    }

    [Theory]
    [InlineData(1, 2)]    // upcoming
    [InlineData(-3, -1)]  // ended
    public async Task Upcoming_and_ended_contests_are_archived_as_before(int startsInHours, int endsInHours)
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var contest = await Api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(startsInHours), TimeSpan.FromHours(endsInHours));

        Assert.Equal(HttpStatusCode.NoContent,
            (await (await Api.Data.ClientForAsync(trainer)).DeleteAsync($"/Contest/{contest.ContestId}")).StatusCode);
        Assert.True((await LoadAsync(contest.ContestId)).IsDeleted);
    }

    [Fact]
    public async Task Cancelled_contest_can_be_archived_without_losing_anything_and_cannot_come_back()
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var student = await Api.Data.CreateUserAsync(Role.Student);
        var contest = await Api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), students: student);
        var marker = "KEPT-" + Guid.NewGuid().ToString("N");
        var submissionId = await Api.Data.AddContestSubmissionAsync(contest, student, marker);
        await Api.WithDbAsync(db => db.ProblemStudents.Where(s => s.Id == submissionId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.Score, 55).SetProperty(s => s.Feedback, "kept")));
        var manager = await Api.Data.ClientForAsync(trainer);
        await manager.PostAsync($"/Contest/{contest.ContestId}/cancel", null);
        var cancelled = await LoadAsync(contest.ContestId);

        // Editing a cancelled contest is refused; an unrelated trainer cannot archive it.
        Assert.Equal("CONTEST_CANCELLED", await (await manager.PutAsJsonAsync($"/Contest/{contest.ContestId}", new { title = "x" })).ErrorCodeAsync());
        Assert.Equal(HttpStatusCode.Forbidden,
            (await (await Api.Data.ClientForAsync(await Api.Data.CreateUserAsync(Role.Trainer))).DeleteAsync($"/Contest/{contest.ContestId}")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await manager.DeleteAsync($"/Contest/{contest.ContestId}")).StatusCode);

        // Non-destructive: the row, its cancellation and all work are still there.
        var archived = await LoadAsync(contest.ContestId);
        Assert.True(archived.IsDeleted);
        Assert.Equal(ContestStatus.Cancelled, archived.Status);
        Assert.Equal(cancelled.CancelledAt, archived.CancelledAt);
        Assert.Equal(cancelled.Title, archived.Title);
        var submission = await Api.WithDbAsync(db => db.ProblemStudents.SingleAsync(s => s.Id == submissionId));
        Assert.Equal(marker, submission.SubmittedSolutionText);
        Assert.Equal(55, submission.Score);
        Assert.Equal("kept", submission.Feedback);

        // Hidden from the listings; no way to edit, cancel again or reactivate.
        var list = await (await manager.GetAsync("/Contest")).ReadJsonAsync();
        Assert.DoesNotContain(list.EnumerateArray(), c => c.GetProperty("id").GetInt32() == contest.ContestId);
        Assert.Equal(HttpStatusCode.NotFound, (await manager.GetAsync($"/Contest/{contest.ContestId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await manager.PutAsJsonAsync($"/Contest/{contest.ContestId}", new { status = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await manager.PostAsync($"/Contest/{contest.ContestId}/cancel", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await manager.DeleteAsync($"/Contest/{contest.ContestId}")).StatusCode);
        var after = await LoadAsync(contest.ContestId);
        Assert.Equal(ContestStatus.Cancelled, after.Status);
        Assert.Equal(cancelled.CancelledAt, after.CancelledAt);

        // The student keeps their own record of it.
        var own = await (await (await Api.Data.ClientForAsync(student)).GetAsync("/api/Problems/my/submissions")).Content.ReadAsStringAsync();
        Assert.Contains(marker, own);
    }

    [Fact]
    public async Task Archiving_a_contest_cancelled_before_its_start_does_not_reveal_its_statements()
    {
        var trainer = await Api.Data.CreateUserAsync(Role.Trainer);
        var student = await Api.Data.CreateUserAsync(Role.Student);
        var contestOnly = await Api.Data.CreateProblemAsync(trainer, bankProblem: false);
        var contest = await Api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(1), TimeSpan.FromHours(2), problemId: contestOnly, students: student);
        var manager = await Api.Data.ClientForAsync(trainer);
        await manager.PostAsync($"/Contest/{contest.ContestId}/cancel", null);
        Assert.Equal(HttpStatusCode.NoContent, (await manager.DeleteAsync($"/Contest/{contest.ContestId}")).StatusCode);

        using (Api.Factory.Clock.Travel(TimeSpan.FromHours(5)))
        {
            var client = await Api.Data.ClientForAsync(student);
            var contestView = await client.GetAsync($"/Contest/{contest.ContestId}/my-problems");
            Assert.Equal(HttpStatusCode.NotFound, contestView.StatusCode);
            Assert.DoesNotContain("SECRET-STATEMENT", await contestView.Content.ReadAsStringAsync());
            foreach (var route in new[] { $"/api/Problems/{contestOnly}", $"/api/Problems/{contestOnly}/all-solutions", $"/api/Problems/{contestOnly}/my-drafts" })
                Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(route)).StatusCode);
        }
    }
}
