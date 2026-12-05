using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using MIO.Core.Enums;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

// These tests pin what the application does today, so later changes are deliberate.
// Tests named KnownDefect_* assert behaviour that the audit classified as a defect;
// each will be inverted by the fix for the issue named in its trait.

[Collection(ApiCollection.Name)]
public class RegistrationAndApprovalTests(ApiFixture api)
{
    private static object Registration(string name, int role, string? password) => new
    {
        firstName = "Synthetic",
        lastName = "Student",
        email = $"{name}@example.test",
        userName = name,
        password,
        roleID = role,
        profileImageUrl = "",
    };

    [Fact]
    public async Task Student_registers_waits_for_approval_then_can_log_in_and_gets_one_email()
    {
        var name = "reg" + Guid.NewGuid().ToString("N")[..12];
        var anonymous = api.Data.AnonymousClient();

        var register = await anonymous.PostAsJsonAsync("/User/register", Registration(name, 3, TestSecrets.UserPassword));
        Assert.Equal(HttpStatusCode.OK, register.StatusCode);

        var beforeApproval = await api.Data.LoginRawAsync(name, TestSecrets.UserPassword);
        Assert.Equal("ACCOUNT_PENDING", await beforeApproval.ErrorCodeAsync());

        var studentId = await api.WithDbAsync(db => db.Students.Where(s => s.User.UserName == name).Select(s => s.Id).SingleAsync());
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        Assert.Equal(HttpStatusCode.OK, (await admin.PatchAsync($"/Student/{studentId}/accept", null)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await api.Data.LoginRawAsync(name, TestSecrets.UserPassword)).StatusCode);
        Assert.Equal(1, api.Factory.Email.CountTo($"{name}@example.test"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Public_registration_refuses_admin_and_trainer_roles(int role)
    {
        var name = "role" + Guid.NewGuid().ToString("N")[..12];
        var response = await api.Data.AnonymousClient()
            .PostAsJsonAsync("/User/register", Registration(name, role, TestSecrets.UserPassword));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("INVALID_ROLE", await response.ErrorCodeAsync());
        Assert.False(await api.WithDbAsync(db => db.Users.AnyAsync(u => u.UserName == name)));
    }

    [Fact]
    public async Task Duplicate_email_is_a_conflict()
    {
        var existing = await api.Data.CreateUserAsync(Role.Student);
        var response = await api.Data.AnonymousClient().PostAsJsonAsync("/User/register", new
        {
            firstName = "Synthetic", lastName = "Student", email = existing.Email,
            userName = "dup" + Guid.NewGuid().ToString("N")[..12], password = TestSecrets.UserPassword,
            roleID = 3, profileImageUrl = "",
        });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("EMAIL_EXISTS", await response.ErrorCodeAsync());
    }

    [Fact]
    [Trait(KnownDefect.Trait, "SEC-08")]
    public async Task KnownDefect_SEC08_public_registration_without_a_password_returns_a_generated_one()
    {
        var name = "nopw" + Guid.NewGuid().ToString("N")[..12];
        var response = await api.Data.AnonymousClient().PostAsJsonAsync("/User/register", Registration(name, 3, null));

        // Required behaviour (BR-15, D-16): 400. Current behaviour: 200 with a generated password.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.ReadJsonAsync();
        Assert.False(string.IsNullOrEmpty(body.GetProperty("generatedPassword").GetString()));
    }

    [Fact]
    [Trait(KnownDefect.Trait, "BUG-15")]
    public async Task KnownDefect_BUG15_accepting_an_already_accepted_student_sends_the_email_again()
    {
        var student = await api.Data.CreateUserAsync(Role.Student, accepted: false);
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));

        await admin.PatchAsync($"/Student/{student.StudentId}/accept", null);
        await admin.PatchAsync($"/Student/{student.StudentId}/accept", null);

        // Required behaviour (D-15): 1. Current behaviour: 2.
        Assert.Equal(2, api.Factory.Email.CountTo(student.Email));
    }
}

[Collection(ApiCollection.Name)]
public class ContestSubmissionTests(ApiFixture api)
{
    private static object Solution(int contestId, string text) => new { solutionText = text, contestId };

    [Fact]
    public async Task Member_submits_during_a_running_contest_and_resubmitting_updates_the_same_row()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), students: student);
        var client = await api.Data.ClientForAsync(student);

        var first = await client.PostAsJsonAsync($"/api/Problems/{contest.ProblemId}/submit", Solution(contest.ContestId, "first"));
        var second = await client.PostAsJsonAsync($"/api/Problems/{contest.ProblemId}/submit", Solution(contest.ContestId, "second"));

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var rows = await api.WithDbAsync(db => db.ProblemStudents
            .Where(s => s.ContestId == contest.ContestId && s.StudentId == student.StudentId).ToListAsync());
        Assert.Single(rows);
        Assert.Equal("second", rows[0].SubmittedSolutionText);
    }

    [Theory]
    [InlineData(1, 2, ContestStatus.Upcoming, "CONTEST_NOT_STARTED")]
    [InlineData(-2, -1, ContestStatus.Upcoming, "CONTEST_ENDED")]
    [InlineData(-1, 1, ContestStatus.Cancelled, "CONTEST_CANCELLED")]
    public async Task Submission_is_refused_outside_the_running_window_or_when_cancelled(
        int startsInHours, int endsInHours, ContestStatus status, string expectedCode)
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        var contest = await api.Data.CreateContestAsync(
            trainer, TimeSpan.FromHours(startsInHours), TimeSpan.FromHours(endsInHours), status, students: student);

        var response = await (await api.Data.ClientForAsync(student))
            .PostAsJsonAsync($"/api/Problems/{contest.ProblemId}/submit", Solution(contest.ContestId, "x"));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(expectedCode, await response.ErrorCodeAsync());
    }

    [Fact]
    public async Task Submission_window_follows_the_application_clock()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(1), TimeSpan.FromHours(2), students: student);
        var route = $"/api/Problems/{contest.ProblemId}/submit";

        // Not started yet.
        var early = await (await api.Data.ClientForAsync(student)).PostAsJsonAsync(route, Solution(contest.ContestId, "x"));
        Assert.Equal("CONTEST_NOT_STARTED", await early.ErrorCodeAsync());

        // Ninety minutes later the contest is running.
        using (api.Factory.Clock.Travel(TimeSpan.FromMinutes(90)))
        {
            var during = await (await api.Data.ClientForAsync(student)).PostAsJsonAsync(route, Solution(contest.ContestId, "x"));
            Assert.Equal(HttpStatusCode.OK, during.StatusCode);
        }

        // Three hours later it has ended.
        using (api.Factory.Clock.Travel(TimeSpan.FromHours(3)))
        {
            var late = await (await api.Data.ClientForAsync(student)).PostAsJsonAsync(route, Solution(contest.ContestId, "y"));
            Assert.Equal("CONTEST_ENDED", await late.ErrorCodeAsync());
        }
    }

    [Fact]
    public async Task Student_outside_the_contests_group_cannot_submit()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var outsider = await api.Data.CreateUserAsync(Role.Student);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1));

        var response = await (await api.Data.ClientForAsync(outsider))
            .PostAsJsonAsync($"/api/Problems/{contest.ProblemId}/submit", Solution(contest.ContestId, "x"));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("NOT_CONTEST_PARTICIPANT", await response.ErrorCodeAsync());
    }

    [Fact]
    public async Task Grading_is_only_possible_after_the_end_by_the_creator_and_within_the_points_range()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var otherTrainer = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);

        var running = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), students: student);
        var runningSubmission = await api.Data.AddContestSubmissionAsync(running, student, "answer");
        var ended = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-3), TimeSpan.FromHours(-1), students: student);
        var endedSubmission = await api.Data.AddContestSubmissionAsync(ended, student, "answer");

        var creator = await api.Data.ClientForAsync(trainer);
        var stranger = await api.Data.ClientForAsync(otherTrainer);
        static string Route(int id) => $"/api/Problems/submissions/{id}/grade";

        var tooEarly = await creator.PutAsJsonAsync(Route(runningSubmission), new { grade = 50 });
        Assert.Equal(HttpStatusCode.Forbidden, tooEarly.StatusCode);
        Assert.Equal("CONTEST_NOT_ENDED", await tooEarly.ErrorCodeAsync());

        var notOwner = await stranger.PutAsJsonAsync(Route(endedSubmission), new { grade = 50 });
        Assert.Equal(HttpStatusCode.Forbidden, notOwner.StatusCode);
        Assert.Equal("NOT_CONTEST_OWNER", await notOwner.ErrorCodeAsync());

        var outOfRange = await creator.PutAsJsonAsync(Route(endedSubmission), new { grade = 101 });
        Assert.Equal(HttpStatusCode.BadRequest, outOfRange.StatusCode);
        Assert.Equal("GRADE_OUT_OF_RANGE", await outOfRange.ErrorCodeAsync());

        var missingScore = await creator.PutAsJsonAsync(Route(endedSubmission), new { feedback = "nice" });
        Assert.Equal("SCORE_REQUIRED", await missingScore.ErrorCodeAsync());

        var graded = await creator.PutAsJsonAsync(Route(endedSubmission), new { grade = 80, feedback = "good" });
        Assert.Equal(HttpStatusCode.OK, graded.StatusCode);

        var stored = await api.WithDbAsync(db => db.ProblemStudents.SingleAsync(s => s.Id == endedSubmission));
        Assert.Equal(80, stored.Score);
        var totalPoints = await api.WithDbAsync(db =>
            db.Students.Where(s => s.Id == student.StudentId).Select(s => s.TotalPoints).SingleAsync());
        Assert.Equal(80, totalPoints);
    }

    [Fact]
    public async Task Ended_contest_cannot_be_edited_even_by_an_admin()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-3), TimeSpan.FromHours(-1));
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));

        var response = await admin.PutAsJsonAsync($"/Contest/{contest.ContestId}", new { title = "changed" });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("CONTEST_ENDED", await response.ErrorCodeAsync());
    }

    [Fact]
    public async Task Deleting_a_contest_archives_it_and_keeps_its_submissions()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-3), TimeSpan.FromHours(-1), students: student);
        var submissionId = await api.Data.AddContestSubmissionAsync(contest, student, "answer", score: 70);
        var client = await api.Data.ClientForAsync(trainer);

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/Contest/{contest.ContestId}")).StatusCode);

        Assert.True(await api.WithDbAsync(db =>
            db.Contests.Where(c => c.Id == contest.ContestId).Select(c => c.IsDeleted).SingleAsync()));
        Assert.True(await api.WithDbAsync(db => db.ProblemStudents.AnyAsync(s => s.Id == submissionId && s.Score == 70)));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/Contest/{contest.ContestId}")).StatusCode);
    }

    [Fact]
    [Trait(KnownDefect.Trait, "BUG-02")]
    public async Task KnownDefect_BUG02_a_contest_that_ends_before_it_starts_is_accepted()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var groupId = await api.Data.CreateGroupAsync(trainer);
        var now = api.Factory.Clock.UtcNow;

        var response = await (await api.Data.ClientForAsync(trainer)).PostAsJsonAsync("/Contest", new
        {
            title = "inverted " + Guid.NewGuid().ToString("N")[..8],
            status = 1,
            difficulty = 2,
            problemIds = Array.Empty<int>(),
            startAt = now.AddDays(2).ToString("O"),
            endAt = now.AddDays(1).ToString("O"),
            groupId,
        });

        // Required behaviour: 400. Current behaviour: 200.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    [Trait(KnownDefect.Trait, "SEC-04")]
    public async Task KnownDefect_SEC04_group_members_can_read_contest_problems_before_the_start()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(1), TimeSpan.FromHours(2), students: student);

        var response = await (await api.Data.ClientForAsync(student)).GetAsync($"/Contest/{contest.ContestId}/my-problems");

        // Required behaviour (BR-02): no statements before StartAt. Current behaviour: statements returned.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var problems = await response.ReadJsonAsync();
        Assert.Contains("SECRET-STATEMENT", problems[0].GetProperty("statement").GetString());
    }

    [Fact]
    [Trait(KnownDefect.Trait, "SEC-02")]
    public async Task KnownDefect_SEC02_a_participant_can_read_another_participants_solution_during_the_contest()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var alice = await api.Data.CreateUserAsync(Role.Student);
        var bob = await api.Data.CreateUserAsync(Role.Student);
        var contest = await api.Data.CreateContestAsync(
            trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), students: [alice, bob]);
        var marker = "ALICE-ANSWER-" + Guid.NewGuid().ToString("N");
        await api.Data.AddContestSubmissionAsync(contest, alice, marker);

        var response = await (await api.Data.ClientForAsync(bob)).GetAsync($"/api/Problems/{contest.ProblemId}/all-solutions");

        // Required behaviour (BR-01): never visible. Current behaviour: visible.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(marker, await response.Content.ReadAsStringAsync());
    }
}

[Collection(ApiCollection.Name)]
public class ProblemBankTests(ApiFixture api)
{
    [Fact]
    public async Task Student_cannot_open_an_unpublished_problem()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var draftId = await api.Data.CreateProblemAsync(trainer, published: false);
        var student = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));

        Assert.Equal(HttpStatusCode.NotFound, (await student.GetAsync($"/api/Problems/{draftId}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await (await api.Data.ClientForAsync(trainer)).GetAsync($"/api/Problems/{draftId}")).StatusCode);
    }

    [Fact]
    [Trait(KnownDefect.Trait, "SEC-03")]
    public async Task KnownDefect_SEC03_the_statement_of_an_unpublished_problem_leaks_through_my_drafts()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var draftId = await api.Data.CreateProblemAsync(trainer, published: false);
        var student = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));

        var response = await student.GetAsync($"/api/Problems/{draftId}/my-drafts");

        // Required behaviour: 404, like GET /api/Problems/{id}. Current behaviour: 200 with the statement.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("SECRET-STATEMENT", (await response.ReadJsonAsync()).GetProperty("statement").GetString());
    }

    [Fact]
    public async Task Other_students_bank_solutions_are_returned_only_on_request_and_never_when_hidden()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var problemId = await api.Data.CreateProblemAsync(trainer);
        var alice = await api.Data.CreateUserAsync(Role.Student);
        var bob = await api.Data.CreateUserAsync(Role.Student);
        var published = "ALICE-PUBLISHED-" + Guid.NewGuid().ToString("N");
        var hidden = "ALICE-HIDDEN-" + Guid.NewGuid().ToString("N");
        await api.Data.AddBankSubmissionAsync(problemId, alice, published);
        await api.Data.AddBankSubmissionAsync(problemId, alice, hidden, published: false);
        var bobClient = await api.Data.ClientForAsync(bob);

        var byDefault = await bobClient.GetAsync($"/api/Problems/{problemId}/bank/solutions");
        var onRequest = await bobClient.GetAsync($"/api/Problems/{problemId}/bank/solutions?includeOthers=true");
        var defaultText = await byDefault.Content.ReadAsStringAsync();
        var requestedText = await onRequest.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, byDefault.StatusCode);
        Assert.DoesNotContain(published, defaultText);
        Assert.Contains(published, requestedText);
        Assert.DoesNotContain(hidden, defaultText);
        Assert.DoesNotContain(hidden, requestedText);

        // The author still sees both of their own submissions.
        var aliceText = await (await (await api.Data.ClientForAsync(alice))
            .GetAsync($"/api/Problems/{problemId}/bank/solutions")).Content.ReadAsStringAsync();
        Assert.Contains(published, aliceText);
        Assert.Contains(hidden, aliceText);
    }

    [Fact]
    public async Task Student_can_submit_hide_and_delete_only_their_own_bank_solution()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var problemId = await api.Data.CreateProblemAsync(trainer);
        var alice = await api.Data.CreateUserAsync(Role.Student);
        var bob = await api.Data.CreateUserAsync(Role.Student);
        var aliceClient = await api.Data.ClientForAsync(alice);
        var bobClient = await api.Data.ClientForAsync(bob);
        string Visibility(int id) => $"/api/Problems/bank-submissions/{id}/visibility";

        var submit = await aliceClient.PostAsJsonAsync($"/api/Problems/{problemId}/bank-submit", new { solutionText = "mine" });
        Assert.Equal(HttpStatusCode.OK, submit.StatusCode);
        var submissionId = (await submit.ReadJsonAsync()).GetProperty("id").GetInt32();

        Assert.Equal(HttpStatusCode.Forbidden,
            (await bobClient.DeleteAsync($"/api/Problems/bank-submissions/{submissionId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await bobClient.PatchAsJsonAsync(Visibility(submissionId), new { isPublished = false })).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent,
            (await aliceClient.PatchAsJsonAsync(Visibility(submissionId), new { isPublished = false })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await aliceClient.DeleteAsync($"/api/Problems/bank-submissions/{submissionId}")).StatusCode);
        Assert.False(await api.WithDbAsync(db => db.ProblemBankSubmissions.AnyAsync(s => s.Id == submissionId)));
    }

    [Fact]
    public async Task Trainer_can_edit_only_their_own_problem()
    {
        var owner = await api.Data.CreateUserAsync(Role.Trainer);
        var other = await api.Data.CreateUserAsync(Role.Trainer);
        var problemId = await api.Data.CreateProblemAsync(owner);
        static object Update(string title) =>
            new { title, statement = "s", difficulty = 2, topic = "t", points = 100, isPublished = true };

        var forbidden = await (await api.Data.ClientForAsync(other)).PutAsJsonAsync($"/api/Problems/{problemId}", Update("hijack"));
        var allowed = await (await api.Data.ClientForAsync(owner)).PutAsJsonAsync($"/api/Problems/{problemId}", Update("renamed"));

        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
    }

    [Fact]
    [Trait(KnownDefect.Trait, "SEC-05")]
    public async Task KnownDefect_SEC05_any_student_can_read_another_students_national_id()
    {
        var alice = await api.Data.CreateUserAsync(Role.Student);
        var bob = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));

        var response = await bob.GetAsync($"/Student/{alice.StudentId}");

        // Required behaviour (BR-07): no national id, phone or email for other students. Current: returned.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.ReadJsonAsync();
        Assert.Equal("900000001", body.GetProperty("nationalId").GetString());
        Assert.Equal(alice.Email, body.GetProperty("basicUser").GetProperty("email").GetString());
    }

    [Fact]
    public async Task Image_upload_goes_to_the_fake_storage_and_rejects_non_image_extensions()
    {
        var student = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));
        var before = api.Factory.S3.Objects.Count;

        using var image = new MultipartFormDataContent();
        var png = new ByteArrayContent([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        png.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        image.Add(png, "file", "picture.png");
        var uploaded = await student.PostAsync("/api/Problems/upload-image", image);

        using var notAnImage = new MultipartFormDataContent();
        var text = new ByteArrayContent("hello"u8.ToArray());
        text.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        notAnImage.Add(text, "file", "notes.txt");
        var rejected = await student.PostAsync("/api/Problems/upload-image", notAnImage);

        Assert.Equal(HttpStatusCode.OK, uploaded.StatusCode);
        Assert.StartsWith(FakeS3Service.BaseUrl, (await uploaded.ReadJsonAsync()).GetProperty("url").GetString());
        Assert.Equal(before + 1, api.Factory.S3.Objects.Count);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
    }
}
