using System.Text.Json;
using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using MIO.Core.Enums;
using MIO2.Core.Entities;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>SEC-07 and BUG-02: what may be attached to a contest, and valid dates.</summary>
[Collection(ApiCollection.Name)]
public class ContestCreationValidationTests(ApiFixture api)
{
    private object ContestBody(int groupId, IEnumerable<int> problemIds, DateTime? startAt = null, DateTime? endAt = null, string? title = null)
    {
        var now = api.Factory.Clock.UtcNow;
        return new
        {
            title = title ?? "contest " + Guid.NewGuid().ToString("N")[..10],
            status = 1,
            difficulty = 2,
            problemIds = problemIds.ToArray(),
            startAt = (startAt ?? now.AddDays(1)).ToString("O"),
            endAt = (endAt ?? now.AddDays(2)).ToString("O"),
            groupId,
        };
    }

    [Fact]
    public async Task Trainer_cannot_attach_another_trainers_draft_and_gains_no_access_to_it()
    {
        var owner = await api.Data.CreateUserAsync(Role.Trainer);
        var attacker = await api.Data.CreateUserAsync(Role.Trainer);
        var draftId = await api.Data.CreateProblemAsync(owner, published: false);
        var contestOnlyId = await api.Data.CreateProblemAsync(owner, bankProblem: false);
        var hiddenId = await api.Data.CreateProblemAsync(owner, bankVisible: false);
        var groupId = await api.Data.CreateGroupAsync(attacker);
        var client = await api.Data.ClientForAsync(attacker);
        var title = "attack " + Guid.NewGuid().ToString("N")[..10];

        foreach (var problemId in new[] { draftId, contestOnlyId, hiddenId })
        {
            var response = await client.PostAsJsonAsync("/Contest", ContestBody(groupId, [problemId], title: title));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("INVALID_PROBLEM_IDS", await response.ErrorCodeAsync());
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/Problems/{problemId}")).StatusCode);
        }

        Assert.False(await api.WithDbAsync(db => db.Contests.AnyAsync(c => c.Title == title)));
    }

    [Fact]
    public async Task Trainer_can_attach_own_problems_and_published_bank_problems()
    {
        var other = await api.Data.CreateUserAsync(Role.Trainer);
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var othersPublished = await api.Data.CreateProblemAsync(other);
        var ownDraft = await api.Data.CreateProblemAsync(trainer, published: false);
        var ownContestOnly = await api.Data.CreateProblemAsync(trainer, bankProblem: false);
        var groupId = await api.Data.CreateGroupAsync(trainer);

        var response = await (await api.Data.ClientForAsync(trainer))
            .PostAsJsonAsync("/Contest", ContestBody(groupId, [othersPublished, ownDraft, ownContestOnly]));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var contestId = (await response.ReadJsonAsync()).GetProperty("contestID").GetInt32();
        Assert.Equal(3, await api.WithDbAsync(db => db.Contests.Where(c => c.Id == contestId).SelectMany(c => c.Problems).CountAsync()));
    }

    [Fact]
    public async Task Admin_can_attach_any_existing_problem()
    {
        var owner = await api.Data.CreateUserAsync(Role.Trainer);
        var draftId = await api.Data.CreateProblemAsync(owner, published: false);
        var groupId = await api.Data.CreateGroupAsync(owner);
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));

        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/Contest", ContestBody(groupId, [draftId]))).StatusCode);
    }

    [Theory]
    [InlineData(Role.Trainer)]
    [InlineData(Role.Admin)]
    public async Task Unknown_or_deleted_problem_ids_are_rejected_not_ignored(Role role)
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var caller = role == Role.Trainer ? trainer : await api.Data.CreateUserAsync(Role.Admin);
        var groupId = await api.Data.CreateGroupAsync(trainer);
        var valid = await api.Data.CreateProblemAsync(trainer);
        var deleted = await api.Data.CreateProblemAsync(trainer, deleted: true);
        var client = await api.Data.ClientForAsync(caller);
        var title = "unknown " + Guid.NewGuid().ToString("N")[..10];

        var unknown = await client.PostAsJsonAsync("/Contest", ContestBody(groupId, [valid, 2_000_000_000], title: title));
        var removed = await client.PostAsJsonAsync("/Contest", ContestBody(groupId, [valid, deleted], title: title));

        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Equal("INVALID_PROBLEM_IDS", await unknown.ErrorCodeAsync());
        Assert.Contains("2000000000", await unknown.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest, removed.StatusCode);
        Assert.False(await api.WithDbAsync(db => db.Contests.AnyAsync(c => c.Title == title)));
    }

    [Fact]
    public async Task Updating_a_contest_validates_added_problems_and_keeps_existing_ones()
    {
        var owner = await api.Data.CreateUserAsync(Role.Trainer);
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var foreignDraft = await api.Data.CreateProblemAsync(owner, published: false);
        var legacyForeignDraft = await api.Data.CreateProblemAsync(owner, published: false);
        var ownExtra = await api.Data.CreateProblemAsync(trainer);
        // A contest that already contains a foreign draft (data from before this rule).
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(1), TimeSpan.FromHours(2), problemId: legacyForeignDraft);
        var client = await api.Data.ClientForAsync(trainer);
        var route = $"/Contest/{contest.ContestId}";

        var rejected = await client.PutAsJsonAsync(route, new { problemIds = new[] { legacyForeignDraft, foreignDraft } });
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal("INVALID_PROBLEM_IDS", await rejected.ErrorCodeAsync());
        Assert.Equal(1, await api.WithDbAsync(db => db.Contests.Where(c => c.Id == contest.ContestId).SelectMany(c => c.Problems).CountAsync()));

        var accepted = await client.PutAsJsonAsync(route, new { problemIds = new[] { legacyForeignDraft, ownExtra } });
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal(2, await api.WithDbAsync(db => db.Contests.Where(c => c.Id == contest.ContestId).SelectMany(c => c.Problems).CountAsync()));
    }

    [Theory]
    [InlineData(2, 1)]   // ends before it starts
    [InlineData(1, 1)]   // ends when it starts
    public async Task Contest_must_end_after_it_starts(int startInDays, int endInDays)
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var groupId = await api.Data.CreateGroupAsync(trainer);
        var day = api.Factory.Clock.UtcNow.Date;
        var title = "dates " + Guid.NewGuid().ToString("N")[..10];

        var response = await (await api.Data.ClientForAsync(trainer)).PostAsJsonAsync(
            "/Contest", ContestBody(groupId, [], day.AddDays(startInDays), day.AddDays(endInDays), title));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("INVALID_CONTEST_DATES", await response.ErrorCodeAsync());
        Assert.False(await api.WithDbAsync(db => db.Contests.AnyAsync(c => c.Title == title)));
    }

    [Theory]
    [InlineData("\"\"", "\"2031-01-02T00:00:00Z\"")]            // empty start
    [InlineData("\"2031-01-01T00:00:00Z\"", "\"\"")]            // empty end
    [InlineData("null", "\"2031-01-02T00:00:00Z\"")]            // null start
    [InlineData("\"2031-01-01T00:00:00Z\"", null)]              // end omitted
    public async Task Contest_dates_are_required(string startJson, string? endJson)
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var groupId = await api.Data.CreateGroupAsync(trainer);
        var title = "nodate " + Guid.NewGuid().ToString("N")[..10];
        var endPart = endJson is null ? "" : $", \"endAt\": {endJson}";
        var json = $"{{ \"title\": \"{title}\", \"status\": 1, \"problemIds\": [], \"groupId\": {groupId}, \"startAt\": {startJson}{endPart} }}";

        var response = await (await api.Data.ClientForAsync(trainer)).PostAsync(
            "/Contest", new StringContent(json, System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(await api.WithDbAsync(db => db.Contests.AnyAsync(c => c.Title == title)));
    }

    [Fact]
    public async Task Valid_contest_is_created_with_the_requested_dates()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var groupId = await api.Data.CreateGroupAsync(trainer);
        var start = new DateTime(2031, 3, 1, 9, 0, 0, DateTimeKind.Utc);
        var end = new DateTime(2031, 3, 1, 12, 0, 0, DateTimeKind.Utc);

        var response = await (await api.Data.ClientForAsync(trainer)).PostAsJsonAsync("/Contest", ContestBody(groupId, [], start, end));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var contestId = (await response.ReadJsonAsync()).GetProperty("contestID").GetInt32();
        var stored = await api.WithDbAsync(db => db.Contests.SingleAsync(c => c.Id == contestId));
        Assert.Equal(start, DateTime.SpecifyKind(stored.StartAt, DateTimeKind.Utc));
        Assert.Equal(end, DateTime.SpecifyKind(stored.EndAt, DateTimeKind.Utc));
    }

    [Fact]
    public async Task Updating_a_contest_cannot_make_it_end_before_it_starts()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(24), TimeSpan.FromHours(48));
        var before = await api.WithDbAsync(db => db.Contests.SingleAsync(c => c.Id == contest.ContestId));

        var response = await (await api.Data.ClientForAsync(trainer)).PutAsJsonAsync(
            $"/Contest/{contest.ContestId}", new { endAt = before.StartAt.AddHours(-1).ToString("O") + "Z" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("INVALID_CONTEST_DATES", await response.ErrorCodeAsync());
        var after = await api.WithDbAsync(db => db.Contests.SingleAsync(c => c.Id == contest.ContestId));
        Assert.Equal(before.EndAt, after.EndAt);
    }
}

/// <summary>SEC-08: public registration needs a password and is throttled.</summary>
[Collection(ApiCollection.Name)]
public class RegistrationHardeningTests(ApiFixture api)
{
    private static object Registration(string name, object? password) => new
    {
        firstName = "Synthetic", lastName = "Student", email = $"{name}@example.test", userName = name,
        password, roleID = 3, profileImageUrl = "",
    };

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Public_registration_without_a_password_is_refused_and_creates_nothing(string? password)
    {
        var name = "nopw" + Guid.NewGuid().ToString("N")[..12];

        var response = await api.Data.AnonymousClient().PostAsJsonAsync("/User/register", Registration(name, password));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("PASSWORD_REQUIRED", await response.ErrorCodeAsync());
        Assert.DoesNotContain("generatedPassword", await response.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        Assert.False(await api.WithDbAsync(db => db.Users.AnyAsync(u => u.UserName == name)));
    }

    [Fact]
    public async Task Public_registration_with_a_short_password_is_refused()
    {
        var name = "short" + Guid.NewGuid().ToString("N")[..12];
        var response = await api.Data.AnonymousClient().PostAsJsonAsync("/User/register", Registration(name, "abc123"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(await api.WithDbAsync(db => db.Users.AnyAsync(u => u.UserName == name)));
    }

    [Fact]
    public async Task Successful_registration_never_returns_a_password()
    {
        var name = "okpw" + Guid.NewGuid().ToString("N")[..12];
        var response = await api.Data.AnonymousClient().PostAsJsonAsync("/User/register", Registration(name, TestSecrets.UserPassword));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("password", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(TestSecrets.UserPassword, text);
    }

    [Fact]
    public async Task Admin_created_account_without_a_password_gets_no_generated_password()
    {
        // OD-29 replaced the generated password by an activation link; the full workflow
        // is covered in AccountActivationTests.
        var name = "adm" + Guid.NewGuid().ToString("N")[..12];
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));

        var response = await admin.PostAsJsonAsync("/User", Registration(name, null));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.ReadJsonAsync();
        Assert.False(body.TryGetProperty("generatedPassword", out _));
        Assert.True(body.GetProperty("activationEmailSent").GetBoolean());
    }
}

public class RegistrationRateLimitTests
{
    private sealed class LowRegistrationLimitFactory : PmoApiFactory
    {
        protected override IDictionary<string, string?> Overrides => new Dictionary<string, string?>
        {
            ["RateLimiting:Registration:PermitLimit"] = "2",
            ["RateLimiting:Registration:WindowSeconds"] = "600",
        };
    }

    [Fact]
    public async Task Registration_attempts_over_the_limit_are_rejected_with_429_without_affecting_login()
    {
        using var factory = new LowRegistrationLimitFactory();
        var client = factory.CreateApiClient();
        // Invalid bodies are rejected by validation before any database access, but still count.
        var invalid = new { firstName = "x" };

        var first = await client.PostAsJsonAsync("/User/register", invalid);
        var second = await client.PostAsJsonAsync("/User/register", invalid);
        var third = await client.PostAsJsonAsync("/User/register", invalid);
        var login = await client.PostAsJsonAsync("/Auth/auth", new { userName = "", password = "" });

        Assert.Equal(HttpStatusCode.BadRequest, first.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, second.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, third.StatusCode);
        Assert.Equal("RATE_LIMITED", await third.ErrorCodeAsync());
        Assert.Equal(HttpStatusCode.BadRequest, login.StatusCode); // the login limit is separate
    }
}

/// <summary>SEC-05: personal data of students by caller.</summary>
[Collection(ApiCollection.Name)]
public class StudentPersonalDataTests(ApiFixture api)
{
    [Fact]
    public async Task Another_student_receives_the_profile_without_national_id_phone_or_email()
    {
        var alice = await api.Data.CreateUserAsync(Role.Student);
        var bob = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));

        var response = await bob.GetAsync($"/Student/{alice.StudentId}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        var body = await response.ReadJsonAsync();
        Assert.Equal(System.Text.Json.JsonValueKind.Null, body.GetProperty("nationalId").ValueKind);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, body.GetProperty("basicUser").GetProperty("email").ValueKind);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, body.GetProperty("basicUser").GetProperty("phoneNumber").ValueKind);
        Assert.DoesNotContain("900000001", text);
        Assert.DoesNotContain(alice.Email, text);
        // The public part of the profile is still there.
        Assert.Equal(alice.StudentId, body.GetProperty("id").GetInt32());
        Assert.Equal("Synthetic School", body.GetProperty("schoolName").GetString());
    }

    [Fact]
    public async Task Student_and_admin_receive_the_full_profile()
    {
        var alice = await api.Data.CreateUserAsync(Role.Student);
        var self = await api.Data.ClientForAsync(alice);
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));

        foreach (var client in new[] { self, admin })
        {
            var body = await (await client.GetAsync($"/Student/{alice.StudentId}")).ReadJsonAsync();
            Assert.Equal("900000001", body.GetProperty("nationalId").GetString());
            Assert.Equal(alice.Email, body.GetProperty("basicUser").GetProperty("email").GetString());
            Assert.StartsWith("+9705", body.GetProperty("basicUser").GetProperty("phoneNumber").GetString());
        }

        var me = await (await self.GetAsync("/Student/me")).ReadJsonAsync();
        Assert.Equal("900000001", me.GetProperty("nationalId").GetString());
    }

    [Fact]
    public async Task Trainer_does_not_receive_national_id_phone_or_email_of_a_student()
    {
        // BR-07 / OD-12 (replaces the SEC-05 known-defect test). The full field policy
        // is covered endpoint by endpoint in TrainerStudentPrivacyTests.
        var alice = await api.Data.CreateUserAsync(Role.Student);
        var trainer = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Trainer));

        var response = await trainer.GetAsync($"/Student/{alice.StudentId}");
        var body = await response.ReadJsonAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("nationalId").ValueKind);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("basicUser").GetProperty("email").ValueKind);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("basicUser").GetProperty("phoneNumber").ValueKind);
        Assert.DoesNotContain(alice.Email, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Students_do_not_receive_other_students_email_in_bank_solution_lists_but_staff_do()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var problemId = await api.Data.CreateProblemAsync(trainer);
        var alice = await api.Data.CreateUserAsync(Role.Student);
        var bob = await api.Data.CreateUserAsync(Role.Student);
        await api.Data.AddBankSubmissionAsync(problemId, alice, "a");
        await api.Data.AddBankSubmissionAsync(problemId, bob, "b");
        var bobClient = await api.Data.ClientForAsync(bob);
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));

        foreach (var route in new[]
                 {
                     $"/api/Problems/{problemId}/bank-submissions",
                     $"/api/Problems/{problemId}/all-solutions",
                     $"/api/Problems/{problemId}/bank/solutions?includeOthers=true",
                 })
        {
            var text = await (await bobClient.GetAsync(route)).Content.ReadAsStringAsync();
            Assert.DoesNotContain(alice.Email, text);
            Assert.Contains(bob.Email, text); // his own address is his to see
        }

        var staffText = await (await admin.GetAsync($"/api/Problems/{problemId}/bank-submissions")).Content.ReadAsStringAsync();
        Assert.Contains(alice.Email, staffText);
        Assert.Contains(bob.Email, staffText);
    }

    [Fact]
    public async Task Contest_enrollment_list_returns_plain_rows_without_personal_data()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(1), TimeSpan.FromHours(2), students: student);
        await api.WithDbAsync(async db =>
        {
            db.ContestStudents.Add(new ContestStudent { ContestId = contest.ContestId, StudentId = student.StudentId!.Value });
            await db.SaveChangesAsync();
        });

        var response = await (await api.Data.ClientForAsync(trainer)).GetAsync($"/Contest/{contest.ContestId}/students");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        var row = (await response.ReadJsonAsync()).GetProperty("contestStudents")[0];
        Assert.Equal(student.StudentId, row.GetProperty("studentId").GetInt32());
        Assert.Contains("Test", row.GetProperty("studentName").GetString());
        Assert.DoesNotContain("nationalId", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("900000001", text);
        Assert.DoesNotContain(student.Email, text);
    }
}
