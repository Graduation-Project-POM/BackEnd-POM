using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using MIO.Core.Entities;
using MIO.Core.Enums;
using MIO.Infrastructure.Services;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>
/// Owner decision 2026-12-09 (1): a trainer who owns groups, contests or problems is never
/// permanently deleted — the same history rule as for students. The refusal is 409
/// ACCOUNT_HAS_HISTORY on every deletion endpoint, changes nothing, and deactivation remains
/// available and keeps every ownership relationship.
/// </summary>
[Collection(ApiCollection.Name)]
public class TrainerDeletionProtectionTests(ApiFixture api)
{
    private async Task<HttpClient> AdminAsync() => await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));

    private static async Task AssertRefusedAsync(HttpResponseMessage response, string because)
    {
        Assert.True(response.StatusCode == HttpStatusCode.Conflict, $"{because}: {(int)response.StatusCode}");
        Assert.Equal("ACCOUNT_HAS_HISTORY", await response.ErrorCodeAsync());
    }

    private Task<(int Groups, int Contests, int Problems)> OwnedAsync(int trainerId) => api.WithDbAsync(async db => (
        await db.Groups.CountAsync(g => g.TrainerId == trainerId),
        await db.Contests.CountAsync(c => c.TrainerId == trainerId),
        await db.Problems.CountAsync(p => p.TrainerID == trainerId)));

    /// <summary>Gives the trainer exactly one owned record of the given kind; nothing else.</summary>
    private async Task OwnAsync(TestUser trainer, string kind)
    {
        var other = await api.Data.CreateUserAsync(Role.Trainer);
        var now = api.Factory.Clock.UtcNow;
        switch (kind)
        {
            case "group":
                await api.Data.CreateGroupAsync(trainer);
                break;
            case "archived group":
                var groupId = await api.Data.CreateGroupAsync(trainer);
                await api.WithDbAsync(db => db.Groups.Where(g => g.Id == groupId)
                    .ExecuteUpdateAsync(s => s.SetProperty(g => g.IsArchived, true).SetProperty(g => g.ArchivedAt, (DateTime?)now)));
                break;
            case "contest":
            case "cancelled contest":
            case "archived contest":
                // Group and problem belong to another trainer: only the contest is this trainer's.
                var contest = await api.Data.CreateContestAsync(other, TimeSpan.FromHours(-3), TimeSpan.FromHours(-2));
                await api.WithDbAsync(db => db.Contests.Where(c => c.Id == contest.ContestId).ExecuteUpdateAsync(s => s
                    .SetProperty(c => c.TrainerId, trainer.TrainerId)
                    .SetProperty(c => c.Status, kind == "cancelled contest" ? ContestStatus.Cancelled : ContestStatus.Ended)
                    .SetProperty(c => c.IsDeleted, kind == "archived contest")));
                break;
            case "problem":
                await api.Data.CreateProblemAsync(trainer);
                break;
            case "soft-deleted problem":
                await api.Data.CreateProblemAsync(trainer, deleted: true);
                break;
            case "unpublished draft":
                await api.Data.CreateProblemAsync(trainer, published: false, bankVisible: false);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    [Theory]
    [InlineData("group")]
    [InlineData("archived group")]
    [InlineData("contest")]
    [InlineData("cancelled contest")]
    [InlineData("archived contest")]
    [InlineData("problem")]
    [InlineData("soft-deleted problem")]
    [InlineData("unpublished draft")]
    public async Task A_trainer_owning_any_group_contest_or_problem_is_not_deleted_and_nothing_changes(string kind)
    {
        var admin = await AdminAsync();
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        await OwnAsync(trainer, kind);
        var before = await OwnedAsync(trainer.TrainerId!.Value);
        Assert.Equal(1, before.Groups + before.Contests + before.Problems);

        await AssertRefusedAsync(await admin.DeleteAsync($"/Trainer/{trainer.TrainerId}"), $"/Trainer ({kind})");
        await AssertRefusedAsync(await admin.DeleteAsync($"/User/{trainer.UserId}"), $"/User ({kind})");

        Assert.True(await api.WithDbAsync(db => db.Users.AnyAsync(u => u.Id == trainer.UserId && u.IsActive)));
        Assert.True(await api.WithDbAsync(db => db.Trainers.AnyAsync(t => t.Id == trainer.TrainerId && t.UserId == trainer.UserId)));
        Assert.Equal(before, await OwnedAsync(trainer.TrainerId.Value));
    }

    [Fact]
    public async Task Deactivation_instead_keeps_every_ownership_and_ends_the_trainers_access()
    {
        var admin = await AdminAsync();
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-3), TimeSpan.FromHours(-2));
        var trainerClient = await api.Data.ClientForAsync(trainer);
        var before = await OwnedAsync(trainer.TrainerId!.Value);
        Assert.Equal((1, 1, 1), before);

        await AssertRefusedAsync(await admin.DeleteAsync($"/User/{trainer.UserId}"), "delete");

        var row = await api.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == trainer.UserId));
        var payload = new Dictionary<string, object?> { ["firstName"] = row.FirstName, ["lastName"] = row.LastName, ["email"] = row.Email, ["userName"] = row.UserName, ["phoneNumber"] = row.PhoneNumber, ["profileImageUrl"] = "", ["isActive"] = false };
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/User/{trainer.UserId}", payload)).StatusCode);

        Assert.Equal(before, await OwnedAsync(trainer.TrainerId.Value));
        Assert.Equal(trainer.TrainerId, await api.WithDbAsync(db => db.Groups.Where(g => g.Id == contest.GroupId).Select(g => g.TrainerId).SingleAsync()));
        Assert.Equal(HttpStatusCode.Unauthorized, (await trainerClient.GetAsync("/User/me")).StatusCode);
        // Still refused while deactivated: deactivation is not a step towards deletion.
        await AssertRefusedAsync(await admin.DeleteAsync($"/Trainer/{trainer.TrainerId}"), "after deactivation");
    }

    [Fact]
    public async Task An_old_trainer_profile_with_content_protects_an_account_whose_role_changed()
    {
        var admin = await AdminAsync();
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var problemId = await api.Data.CreateProblemAsync(trainer);
        await api.WithDbAsync(db => db.Users.Where(u => u.Id == trainer.UserId).ExecuteUpdateAsync(u => u.SetProperty(x => x.RoleID, Role.Student)));

        await AssertRefusedAsync(await admin.DeleteAsync($"/User/{trainer.UserId}"), "former trainer");
        Assert.True(await api.WithDbAsync(db => db.Problems.AnyAsync(p => p.ID == problemId && p.TrainerID == trainer.TrainerId)));
    }

    [Fact]
    public async Task A_trainer_without_protected_history_is_deleted_through_either_endpoint()
    {
        var admin = await AdminAsync();
        var viaTrainer = await api.Data.CreateUserAsync(Role.Trainer);
        var key = await Media.FileKeyAsync(await api.Data.ClientForAsync(viaTrainer));   // uploads never block (OD-75d)
        var viaUser = await api.Data.CreateUserAsync(Role.Trainer);

        Assert.Equal(HttpStatusCode.OK, (await admin.DeleteAsync($"/Trainer/{viaTrainer.TrainerId}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.DeleteAsync($"/User/{viaUser.UserId}")).StatusCode);

        foreach (var gone in new[] { viaTrainer, viaUser })
        {
            Assert.False(await api.WithDbAsync(db => db.Users.AnyAsync(u => u.Id == gone.UserId)));
            Assert.False(await api.WithDbAsync(db => db.Trainers.AnyAsync(t => t.UserId == gone.UserId)));
        }
        Assert.Null((await Owned.UploadRowAsync(api, key)).OwnerUserId);
    }

    [Fact]
    public async Task A_trainer_with_a_full_contest_setup_keeps_group_contest_and_problem_owned()
    {
        // Ownership is never cleared by a deletion any more.
        var admin = await AdminAsync();
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(1), TimeSpan.FromHours(2));
        await AssertRefusedAsync(await admin.DeleteAsync($"/User/{trainer.UserId}"), "delete");
        Assert.Equal((1, 1, 1), await OwnedAsync(trainer.TrainerId!.Value));
    }

    [Fact]
    public async Task A_group_assigned_while_the_trainer_is_being_deleted_is_never_orphaned()
    {
        var admin = await AdminAsync();
        for (var i = 0; i < 12; i++)
        {
            var trainer = await api.Data.CreateUserAsync(Role.Trainer);
            var name = "race-group-" + Guid.NewGuid().ToString("N")[..10];

            var create = admin.PostAsJsonAsync("/Group", new { name, description = "race", trainerId = trainer.TrainerId });
            var delete = admin.DeleteAsync($"/User/{trainer.UserId}");
            await Task.WhenAll(create, delete);

            Assert.True((int)(await create).StatusCode < 500, $"create {(int)(await create).StatusCode}");
            Assert.True((int)(await delete).StatusCode < 500, $"delete {(int)(await delete).StatusCode}");
            var group = await api.WithDbAsync(db => db.Groups.AsNoTracking().Where(g => g.Name == name).Select(g => new { g.TrainerId }).ToListAsync());
            var exists = await api.WithDbAsync(db => db.Users.AnyAsync(u => u.Id == trainer.UserId));

            if ((await create).IsSuccessStatusCode)
            {
                // The group landed first: the deletion was refused and the group is owned.
                Assert.True(exists);
                Assert.Equal("ACCOUNT_HAS_HISTORY", await (await delete).ErrorCodeAsync());
                Assert.Equal(trainer.TrainerId, Assert.Single(group).TrainerId);
            }
            else
            {
                // The deletion won: the assignment was refused and created nothing.
                Assert.Equal(HttpStatusCode.NotFound, (await create).StatusCode);
                Assert.False(exists);
                Assert.Empty(group);
            }
        }
    }

    [Fact]
    public async Task Reassigning_a_group_to_a_deleted_trainer_is_refused_without_an_error()
    {
        var admin = await AdminAsync();
        var groupId = await api.Data.CreateGroupAsync(await api.Data.CreateUserAsync(Role.Trainer));
        var gone = await api.Data.CreateUserAsync(Role.Trainer);
        Assert.Equal(HttpStatusCode.OK, (await admin.DeleteAsync($"/User/{gone.UserId}")).StatusCode);

        var response = await admin.PutAsJsonAsync($"/Group/{groupId}", new { name = "renamed", description = "d", trainerId = gone.TrainerId });
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.NotNull(await api.WithDbAsync(db => db.Groups.Where(g => g.Id == groupId).Select(g => g.TrainerId).SingleAsync()));
    }

    [Fact]
    public async Task A_bulk_deletion_mixing_deletable_users_and_a_trainer_with_history_deletes_only_the_deletable_ones()
    {
        // What the admin Users page sends for a multi-select delete: one DELETE /User/{id}
        // per selected user, all at once.
        var admin = await AdminAsync();
        var plainTrainer = await api.Data.CreateUserAsync(Role.Trainer);
        var plainStudent = await api.Data.CreateUserAsync(Role.Student);
        var owner = await api.Data.CreateUserAsync(Role.Trainer);
        await api.Data.CreateGroupAsync(owner);

        var selected = new[] { plainTrainer, owner, plainStudent };
        var responses = await Task.WhenAll(selected.Select(u => admin.DeleteAsync($"/User/{u.UserId}")));

        Assert.Equal(HttpStatusCode.OK, responses[0].StatusCode);
        Assert.Equal(HttpStatusCode.OK, responses[2].StatusCode);
        await AssertRefusedAsync(responses[1], "trainer with a group");

        Assert.False(await api.WithDbAsync(db => db.Users.AnyAsync(u => u.Id == plainTrainer.UserId || u.Id == plainStudent.UserId)));
        Assert.True(await api.WithDbAsync(db => db.Users.AnyAsync(u => u.Id == owner.UserId && u.IsActive)));
        Assert.Equal(1, (await OwnedAsync(owner.TrainerId!.Value)).Groups);
    }
}

/// <summary>
/// Phase 8: a group can only be given to an active trainer, on creation and on reassignment.
/// A deactivated trainer is refused with 409 ACCOUNT_INACTIVE (a deleted one stays 404). A
/// group whose current trainer was deactivated can still be edited and handed to an active one.
/// </summary>
[Collection(ApiCollection.Name)]
public class GroupTrainerMustBeActiveTests(ApiFixture api)
{
    private async Task<HttpClient> AdminAsync() => await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));

    private Task DeactivateAsync(TestUser user) => api.WithDbAsync(db =>
        db.Users.Where(u => u.Id == user.UserId).ExecuteUpdateAsync(s => s.SetProperty(u => u.IsActive, false)));

    private Task<int?> TrainerOfAsync(int groupId) =>
        api.WithDbAsync(db => db.Groups.Where(g => g.Id == groupId).Select(g => g.TrainerId).SingleAsync());

    [Fact]
    public async Task Creating_a_group_for_a_deactivated_trainer_is_refused_and_creates_nothing()
    {
        var admin = await AdminAsync();
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        await DeactivateAsync(trainer);
        var name = "inactive-" + Guid.NewGuid().ToString("N")[..10];

        var response = await admin.PostAsJsonAsync("/Group", new { name, description = "d", trainerId = trainer.TrainerId });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("ACCOUNT_INACTIVE", await response.ErrorCodeAsync());
        Assert.False(await api.WithDbAsync(db => db.Groups.AnyAsync(g => g.Name == name)));
    }

    [Fact]
    public async Task Reassigning_a_group_to_a_deactivated_trainer_is_refused_and_changes_nothing()
    {
        var admin = await AdminAsync();
        var owner = await api.Data.CreateUserAsync(Role.Trainer);
        var groupId = await api.Data.CreateGroupAsync(owner);
        var inactive = await api.Data.CreateUserAsync(Role.Trainer);
        await DeactivateAsync(inactive);

        var response = await admin.PutAsJsonAsync($"/Group/{groupId}", new { name = "renamed", description = "d", trainerId = inactive.TrainerId });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("ACCOUNT_INACTIVE", await response.ErrorCodeAsync());
        Assert.Equal(owner.TrainerId, await TrainerOfAsync(groupId));
        Assert.NotEqual("renamed", await api.WithDbAsync(db => db.Groups.Where(g => g.Id == groupId).Select(g => g.Name).SingleAsync()));
    }

    [Fact]
    public async Task A_group_of_a_deactivated_trainer_can_still_be_edited_and_reassigned_to_an_active_one()
    {
        var admin = await AdminAsync();
        var owner = await api.Data.CreateUserAsync(Role.Trainer);
        var groupId = await api.Data.CreateGroupAsync(owner);
        await DeactivateAsync(owner);

        // Keeping the current (deactivated) trainer: other details can be edited.
        var keep = await admin.PutAsJsonAsync($"/Group/{groupId}", new { name = "kept-" + groupId, description = "d", trainerId = owner.TrainerId });
        Assert.Equal(HttpStatusCode.OK, keep.StatusCode);
        Assert.Equal(owner.TrainerId, await TrainerOfAsync(groupId));

        var active = await api.Data.CreateUserAsync(Role.Trainer);
        var move = await admin.PutAsJsonAsync($"/Group/{groupId}", new { name = "moved-" + groupId, description = "d", trainerId = active.TrainerId });
        Assert.Equal(HttpStatusCode.OK, move.StatusCode);
        Assert.Equal(active.TrainerId, await TrainerOfAsync(groupId));
    }

    [Fact]
    public async Task The_admin_trainer_list_says_which_trainers_are_active()
    {
        var admin = await AdminAsync();
        var active = await api.Data.CreateUserAsync(Role.Trainer);
        var inactive = await api.Data.CreateUserAsync(Role.Trainer);
        await DeactivateAsync(inactive);

        var list = await admin.GetFromJsonAsync<JsonElement>("/Trainer");
        bool? IsActiveOf(int? trainerId) => list.EnumerateArray()
            .Single(t => t.GetProperty("id").GetInt32() == trainerId)
            .GetProperty("isActive").GetBoolean();

        Assert.True(IsActiveOf(active.TrainerId));
        Assert.False(IsActiveOf(inactive.TrainerId));
    }
}

/// <summary>
/// Owner decision 2026-12-09 (2): the student's average grade. Graded contest submissions in
/// contests that are not cancelled, earned points against maximum points; bank work and
/// ungraded submissions never count; null (shown as "—") without graded work.
/// </summary>
[Collection(ApiCollection.Name)]
public class StudentAverageGradeTests(ApiFixture api)
{
    private async Task<JsonElement> MeAsync(TestUser student) =>
        await (await (await api.Data.ClientForAsync(student)).GetAsync("/Student/me")).ReadJsonAsync();

    private static decimal? Percent(JsonElement me) =>
        me.GetProperty("averageGradePercent").ValueKind == JsonValueKind.Null ? null : me.GetProperty("averageGradePercent").GetDecimal();

    /// <summary>A graded (or ungraded) submission in a new ended contest with a problem of the given points.</summary>
    private async Task<TestContest> SubmitAsync(TestUser trainer, TestUser student, int points, int? score,
        ContestStatus status = ContestStatus.Ended, int? problemId = null)
    {
        var pid = problemId ?? await api.Data.CreateProblemAsync(trainer, points: points);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-3), TimeSpan.FromHours(-2), status, pid, student);
        await api.Data.AddContestSubmissionAsync(contest, student, "answer", score);
        return contest;
    }

    [Fact]
    public async Task Without_graded_contest_work_the_average_is_null_not_zero()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        Assert.Null(Percent(await MeAsync(student)));                       // nothing at all

        await api.Data.AddBankSubmissionAsync(await api.Data.CreateProblemAsync(trainer), student, "bank");
        await SubmitAsync(trainer, student, points: 100, score: null);      // ungraded

        var me = await MeAsync(student);
        Assert.Null(Percent(me));
        Assert.Equal(0, me.GetProperty("gradedCount").GetInt32());
        Assert.Equal(0, me.GetProperty("gradedMaxPoints").GetInt32());
    }

    [Fact]
    public async Task A_real_zero_is_zero_percent()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        await SubmitAsync(trainer, student, points: 100, score: 0);

        var me = await MeAsync(student);
        Assert.Equal(0m, Percent(me));
        Assert.Equal(1, me.GetProperty("gradedCount").GetInt32());
    }

    [Fact]
    public async Task Earned_points_over_maximum_points_with_bank_ungraded_and_cancelled_work_excluded()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        await SubmitAsync(trainer, student, points: 100, score: 80);
        await SubmitAsync(trainer, student, points: 50, score: 0);
        await SubmitAsync(trainer, student, points: 200, score: null);                                  // ungraded
        await SubmitAsync(trainer, student, points: 100, score: 100, status: ContestStatus.Cancelled);  // legacy grade in a cancelled contest
        await api.Data.AddBankSubmissionAsync(await api.Data.CreateProblemAsync(trainer, points: 1000), student, "bank");

        var me = await MeAsync(student);
        Assert.Equal(2, me.GetProperty("gradedCount").GetInt32());
        Assert.Equal(80, me.GetProperty("gradedPoints").GetInt32());
        Assert.Equal(150, me.GetProperty("gradedMaxPoints").GetInt32());
        Assert.Equal(53.3m, Percent(me));                                   // 80 / 150 = 53.33…
        // (Stored TotalPoints is recomputed by grading writes only; these rows are inserted
        // directly, so it is not compared here. Both use StudentStatistics.QualifyingGraded.)
    }

    [Fact]
    public async Task The_same_problem_graded_in_two_contests_counts_twice_like_total_points()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        var problemId = await api.Data.CreateProblemAsync(trainer, points: 100);
        await SubmitAsync(trainer, student, 100, 100, problemId: problemId);
        await SubmitAsync(trainer, student, 100, 50, problemId: problemId);

        var me = await MeAsync(student);
        Assert.Equal(2, me.GetProperty("gradedCount").GetInt32());
        Assert.Equal(75.0m, Percent(me));
    }

    [Fact]
    public async Task Archived_contests_and_soft_deleted_problems_keep_counting()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        var archived = await SubmitAsync(trainer, student, 100, 40);
        await api.WithDbAsync(db => db.Contests.Where(c => c.Id == archived.ContestId).ExecuteUpdateAsync(s => s.SetProperty(c => c.IsDeleted, true)));
        var deleted = await SubmitAsync(trainer, student, 100, 60);
        await api.WithDbAsync(db => db.Problems.Where(p => p.ID == deleted.ProblemId).ExecuteUpdateAsync(s => s.SetProperty(p => p.IsDeleted, true)));

        Assert.Equal(50.0m, Percent(await MeAsync(student)));
    }

    [Theory]
    [InlineData(1, 3, 33.3)]
    [InlineData(2, 3, 66.7)]
    [InlineData(1, 1000, 0.1)]
    [InlineData(1, 2000, 0.1)]      // 0.05 rounds half away from zero: a non-zero grade never shows 0
    [InlineData(999, 1000, 99.9)]
    [InlineData(1000, 1000, 100.0)]
    public void Percent_is_rounded_to_one_decimal_half_away_from_zero(int earned, int max, double expected)
    {
        Assert.Equal((decimal)expected, new GradeSummary(1, earned, max).AveragePercent);
        Assert.Null(new GradeSummary(0, 0, 0).AveragePercent);
    }

    [Fact]
    public async Task The_average_follows_the_result_visibility_rules()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        await SubmitAsync(trainer, student, 100, 70);   // the contest's group makes `trainer` the student's trainer

        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var asAdmin = await (await admin.GetAsync($"/Student/{student.StudentId}")).ReadJsonAsync();
        Assert.Equal(70.0m, Percent(asAdmin));

        var own = await (await (await api.Data.ClientForAsync(trainer)).GetAsync($"/Student/{student.StudentId}")).ReadJsonAsync();
        Assert.Equal(70.0m, Percent(own));

        // OD-44: a trainer who does not lead the student's groups sees no results.
        var stranger = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Trainer));
        var hidden = await (await stranger.GetAsync($"/Student/{student.StudentId}")).ReadJsonAsync();
        foreach (var field in new[] { "averageGradePercent", "gradedCount", "gradedPoints", "gradedMaxPoints" })
            Assert.Equal(JsonValueKind.Null, hidden.GetProperty(field).ValueKind);
    }
}

/// <summary>
/// Owner decision 2026-12-09 (3): every account e-mail is bilingual — Arabic first (right to
/// left), then English (left to right) — with one link and one token, and the activation
/// e-mail names the generated user name needed to sign in. No password is ever included.
/// </summary>
public class BilingualAccountEmailTests
{
    private const string Link = "https://app.example.test/x?token=TOKEN123";

    public static TheoryData<string> Kinds => new() { "verification", "activation", "reset", "change-confirm", "change-notice", "registration-attempt", "accepted" };

    private static (string Subject, string Body) Render(string kind) => kind switch
    {
        "verification" => AccountEmails.Verification("Sara", Link, TimeSpan.FromHours(24)),
        "activation" => AccountEmails.Activation("Sara", "sara.student", Link, TimeSpan.FromHours(72)),
        "reset" => AccountEmails.PasswordReset("Sara", Link, TimeSpan.FromMinutes(30)),
        "change-confirm" => AccountEmails.EmailChangeConfirmation("Sara", Link, TimeSpan.FromHours(24)),
        "change-notice" => AccountEmails.EmailChangeRequested("Sara", "new@example.test"),
        "registration-attempt" => AccountEmails.RegistrationAttempt("Sara", "https://app.example.test"),
        "accepted" => AccountEmails.Accepted("Sara"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Arabic_section_comes_first_right_to_left_then_English_left_to_right(string kind)
    {
        var (subject, body) = Render(kind);

        var arabic = body.IndexOf("<td dir=\"rtl\" lang=\"ar\"", StringComparison.Ordinal);
        var english = body.IndexOf("<td dir=\"ltr\" lang=\"en\"", StringComparison.Ordinal);
        Assert.True(arabic > 0, "Arabic section missing");
        Assert.True(english > arabic, "English section must follow the Arabic one");
        Assert.Contains("مرحبًا <strong>Sara</strong>", body);
        Assert.Contains("Dear <strong>Sara</strong>", body);
        Assert.Contains("<meta name=\"viewport\"", body);                   // responsive
        Assert.Contains("max-width:600px", body);
        Assert.DoesNotContain("<img", body);                                // nothing fetched on open
        Assert.DoesNotContain("<script", body, StringComparison.OrdinalIgnoreCase);

        // Subject: Arabic first, English text unchanged after it (clients and tests match on it).
        Assert.Matches(new Regex(@"^\p{IsArabic}"), subject);
        Assert.EndsWith("— Palestinian Mathematics Olympiad", subject);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void A_link_appears_at_most_once_so_a_token_is_never_duplicated(string kind)
    {
        var (_, body) = Render(kind);
        var hrefs = Regex.Matches(body, "href=\"").Count;
        var tokens = Regex.Matches(body, "token=").Count;
        var linked = kind is "verification" or "activation" or "reset" or "change-confirm";
        Assert.Equal(linked ? 1 : kind == "registration-attempt" ? 1 : 0, hrefs);
        Assert.Equal(linked ? 1 : 0, tokens);
    }

    [Fact]
    public void Activation_names_the_user_name_in_both_languages_and_explains_why_without_any_password()
    {
        var (subject, body) = AccountEmails.Activation("Sara", "sara.student", Link, TimeSpan.FromHours(72));
        Assert.Contains("Activate your account", subject);
        Assert.Equal(2, Regex.Matches(body, Regex.Escape("<span dir=\"ltr\" style=\"unicode-bidi:isolate;\">sara.student</span>")).Count);
        Assert.Contains("اسم المستخدم", body);
        Assert.Contains("to sign in", body);
        Assert.Contains("72 ساعة", body);
        Assert.Contains("valid for 72 hours", body);
        Assert.DoesNotContain("password is", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("كلمة المرور هي", body);
    }

    [Fact]
    public void Everything_that_comes_from_a_person_is_encoded()
    {
        var (_, body) = AccountEmails.Activation("<img src=x>", "a&b<script>", "https://x.test/a?token=T&x=\"y\"", TimeSpan.FromHours(1));
        Assert.DoesNotContain("<img", body);
        Assert.DoesNotContain("<script", body);
        Assert.Contains("&lt;img src=x&gt;", body);
        Assert.Contains("a&amp;b&lt;script&gt;", body);
        Assert.Contains("href=\"https://x.test/a?token=T&amp;x=&quot;y&quot;\"", body);

        var (_, notice) = AccountEmails.EmailChangeRequested("N", "x\"><img>@example.test");
        Assert.DoesNotContain("<img>", notice);
    }

    [Fact]
    public void Validity_is_stated_in_both_languages_with_the_existing_lifetimes()
    {
        var (_, reset) = AccountEmails.PasswordReset("S", Link, TimeSpan.FromMinutes(30));
        Assert.Contains("30 دقيقة", reset);
        Assert.Contains("valid for 30 minutes", reset);
    }

    [Fact]
    public void The_accepted_e_mail_sent_by_the_real_email_service_is_bilingual()
    {
        var service = new EmailService(Microsoft.Extensions.Logging.Abstractions.NullLogger<EmailService>.Instance, new MIO.Core.Settings.EmailSettings());
        Assert.Contains("Accepted in PMO", service.AcceptedInMIOSubject());
        var body = service.AcceptedInMIOBody("Rami <b>");
        Assert.Contains("Rami &lt;b&gt;", body);
        Assert.True(body.IndexOf("lang=\"ar\"", StringComparison.Ordinal) < body.IndexOf("<td dir=\"ltr\" lang=\"en\"", StringComparison.Ordinal));
    }
}

/// <summary>Owner decision 2026-12-09 (3), end to end: the activation e-mail of an account created by an administrator.</summary>
[Collection(ApiCollection.Name)]
public class ActivationEmailUserNameTests(ApiFixture api)
{
    [Fact]
    public async Task The_activation_e_mail_carries_the_generated_user_name_and_one_working_link()
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var tag = Guid.NewGuid().ToString("N")[..10];
        var email = $"gen{tag}@example.test";
        var created = await admin.PostAsJsonAsync("/User", new { firstName = "Lina", lastName = "Trainer", email, roleID = (int)Role.Trainer, profileImageUrl = "" });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var userName = await api.WithDbAsync(db => db.Users.Where(u => u.Email == email).Select(u => u.UserName).SingleAsync());

        var mail = await api.Factory.Email.WaitForAsync(email, "Activate your account");
        Assert.NotNull(mail);
        Assert.Contains(System.Net.WebUtility.HtmlEncode(userName), mail!.Body);
        Assert.Single(Regex.Matches(mail.Body, "token="));

        var token = FakeEmailService.TokenIn(mail);
        const string password = "Chosen-By-Lina-2026!";
        Assert.Equal(HttpStatusCode.OK, (await api.Data.AnonymousClient().PostAsJsonAsync("/Auth/activate", new { token, newPassword = password })).StatusCode);
        // The user name from the e-mail is what signs in.
        Assert.Equal(HttpStatusCode.OK, (await api.Data.AnonymousClient().PostAsJsonAsync("/Auth/auth", new { userName, password })).StatusCode);
    }
}
