using System.Net;
using System.Net.Http.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MIO.Core.Entities;
using MIO.Core.Enums;
using MIO.Core.Settings;
using MIO.Infrastructure;
using MIO.Infrastructure.Media;
using MIO2.Core.Entities;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>Helpers shared by the OD-75 / OD-77 / OD-74 / OD-76 tests.</summary>
internal static class Owned
{
    public static async Task<(int Id, string Key)> GalleryItemAsync(ApiFixture api, HttpClient admin, bool publish = false)
    {
        var key = await Media.FileKeyAsync(admin, "/Gallery/upload");
        var added = await admin.PostAsJsonAsync("/Gallery/upload-media",
            new { fileKey = key, title = "t", description = "d", category = (int)MediaCategory.GalleryImage, refType = "Event" });
        Assert.Equal(HttpStatusCode.OK, added.StatusCode);
        var id = (await added.ReadJsonAsync()).GetProperty("mediatId").GetInt32();
        if (publish)
            Assert.Equal(HttpStatusCode.OK, (await admin.PatchAsJsonAsync($"/Gallery/{id}/publication", new { isPublished = true })).StatusCode);
        return (id, key);
    }

    public static Task<MediaUpload> UploadRowAsync(ApiFixture api, string key) =>
        api.WithDbAsync(db => db.Uploads.AsNoTracking().SingleAsync(u => u.Id == Media.Id(key)));

    public static Task<Gallery> GalleryRowAsync(ApiFixture api, int id) =>
        api.WithDbAsync(db => db.Gallery.AsNoTracking().SingleAsync(g => g.Id == id));

    public static void Sql(ApiFixture api, string sql)
    {
        using var scope = api.Factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.ExecuteSqlRaw(sql);
    }
}

/// <summary>
/// OD-75 (Option 2) and OD-75d: upload records, files and history survive an eligible account
/// deletion; current ownership is cleared, never transferred or restored; the original
/// uploader is kept for audit only and grants nothing.
/// </summary>
[Collection(ApiCollection.Name)]
public class UploadOwnershipTests(ApiFixture api)
{
    [Fact]
    public async Task Eligible_account_with_uploads_is_deleted_and_every_upload_record_and_file_is_kept_without_owner()
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var user = await api.Data.CreateUserAsync(Role.Student);
        var client = await api.Data.ClientForAsync(user);
        var keys = new[] { await Media.FileKeyAsync(client), await Media.FileKeyAsync(client), await Media.FileKeyAsync(client, Media.ProfileRoute) };
        var profile = await api.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == user.UserId));
        var payload = new Dictionary<string, object?> { ["firstName"] = profile.FirstName, ["lastName"] = profile.LastName, ["email"] = profile.Email, ["userName"] = profile.UserName, ["phoneNumber"] = profile.PhoneNumber, ["profileImageUrl"] = keys[2] };
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync("/User/me", payload)).StatusCode);   // one attached upload

        Assert.Equal(HttpStatusCode.OK, (await admin.DeleteAsync($"/User/{user.UserId}")).StatusCode);

        foreach (var key in keys)
        {
            var row = await Owned.UploadRowAsync(api, key);
            Assert.Null(row.OwnerUserId);                                   // ownership cleared
            Assert.Equal(user.UserId, row.UploadedByUserId);                // history kept
            Assert.NotNull(row.VerifiedAt);
            Assert.True(File.Exists(Path.Combine(api.Factory.MediaRoot, row.StorageKey.Replace('/', Path.DirectorySeparatorChar))), "file kept");
        }
        Assert.Equal(MediaAttachKind.Profile, (await Owned.UploadRowAsync(api, keys[2])).AttachedKind);
    }

    [Fact]
    public async Task Problem_image_stays_visible_when_its_trainer_cannot_be_deleted_and_on_legacy_unowned_problems()
    {
        // Owner decision 2026-12-09: a trainer who owns a problem is no longer deleted (it used to
        // be, leaving the problem unowned). The image stays owned and visible; problems left
        // unowned by the old rule (simulated below) keep showing their image too.
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var trainerClient = await api.Data.ClientForAsync(trainer);
        var key = await Media.FileKeyAsync(trainerClient);
        var created = await trainerClient.PostAsJsonAsync("/api/Problems", new Dictionary<string, object?>
        {
            ["title"] = "Kept " + Guid.NewGuid().ToString("N")[..6], ["statement"] = "s", ["difficulty"] = (int)Difficulty.Easy,
            ["topic"] = "Media", ["points"] = 10, ["isPublished"] = true, ["isBankProblem"] = true, ["isBankVisible"] = true, ["photoFileKey"] = key,
        });
        var problemId = (await created.ReadJsonAsync()).GetProperty("problemId").GetInt32();

        var refused = await admin.DeleteAsync($"/User/{trainer.UserId}");
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("ACCOUNT_HAS_HISTORY", await refused.ErrorCodeAsync());
        Assert.Equal(trainer.UserId, (await Owned.UploadRowAsync(api, key)).OwnerUserId);

        var student = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));
        var link = (await (await student.GetAsync($"/api/Problems/{problemId}")).ReadJsonAsync()).GetProperty("photoUrl").GetString();
        Assert.StartsWith($"/media/{key}?", link);
        Assert.Equal(HttpStatusCode.OK, (await student.GetAsync(link)).StatusCode);

        // Legacy data from before the decision: problem and upload without an owner.
        await api.WithDbAsync(db => db.Problems.Where(p => p.ID == problemId).ExecuteUpdateAsync(s => s.SetProperty(p => p.TrainerID, (int?)null)));
        var uploadId = Media.Id(key);
        await api.WithDbAsync(db => db.Uploads.Where(u => u.Id == uploadId).ExecuteUpdateAsync(s => s.SetProperty(u => u.OwnerUserId, (int?)null)));
        var legacyLink = (await (await student.GetAsync($"/api/Problems/{problemId}")).ReadJsonAsync()).GetProperty("photoUrl").GetString();
        Assert.StartsWith($"/media/{key}?", legacyLink);
        Assert.Equal(HttpStatusCode.OK, (await student.GetAsync(legacyLink)).StatusCode);
    }

    [Fact]
    public async Task Ownerless_uploads_cannot_be_attached_by_anyone_even_under_a_reused_identifier_and_do_not_count_against_quotas()
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var user = await api.Data.CreateUserAsync(Role.Trainer);
        var key = await Media.FileKeyAsync(await api.Data.ClientForAsync(user));
        Assert.Equal(HttpStatusCode.OK, (await admin.DeleteAsync($"/User/{user.UserId}")).StatusCode);

        // Identifier reuse is simulated at the service level: whatever account might ever carry the
        // deleted account's numeric id, it owns nothing and starts with an empty quota.
        using (var scope = api.Factory.Services.CreateScope())
        {
            var media = scope.ServiceProvider.GetRequiredService<MediaService>();
            var error = await Assert.ThrowsAsync<AppException>(() => media.ResolveAsync(key, null, MediaAttachKind.Problem, user.UserId));
            Assert.Equal("INVALID_MEDIA_REFERENCE", error.ErrorCode);
            await media.EnsureStoredQuotaAsync(user.UserId);                // would throw if the old uploads counted
        }
        Assert.Equal(0, await api.WithDbAsync(db => db.Uploads.CountAsync(u => u.OwnerUserId == user.UserId)));
        Assert.Equal(1, await api.WithDbAsync(db => db.Uploads.CountAsync(u => u.UploadedByUserId == user.UserId)));

        // Another account (an administrator included) cannot use it either.
        var other = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Trainer));
        var response = await other.PostAsJsonAsync("/api/Problems", new Dictionary<string, object?>
        {
            ["title"] = "Steal", ["statement"] = "s", ["difficulty"] = (int)Difficulty.Easy, ["topic"] = "Media", ["points"] = 10,
            ["isPublished"] = false, ["isBankProblem"] = false, ["isBankVisible"] = false, ["photoFileKey"] = key,
        });
        Assert.Equal("INVALID_MEDIA_REFERENCE", await response.ErrorCodeAsync());
        Assert.Null((await Owned.UploadRowAsync(api, key)).OwnerUserId);
    }

    [Fact]
    public async Task Ownership_and_uploader_cannot_be_changed_through_tracked_entities_or_transferred_in_the_database()
    {
        var user = await api.Data.CreateUserAsync(Role.Student);
        var other = await api.Data.CreateUserAsync(Role.Student);
        var key = await Media.FileKeyAsync(await api.Data.ClientForAsync(user));

        // Application level: any change saved through the change tracker is refused.
        foreach (var property in new[] { nameof(MediaUpload.OwnerUserId), nameof(MediaUpload.UploadedByUserId), nameof(MediaUpload.StorageKey), nameof(MediaUpload.Purpose) })
        {
            using var scope = api.Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.Uploads.SingleAsync(u => u.Id == Media.Id(key));
            var entry = db.Entry(row).Property(property);
            entry.CurrentValue = property switch
            {
                nameof(MediaUpload.OwnerUserId) => (int?)other.UserId,
                nameof(MediaUpload.UploadedByUserId) => other.UserId,
                _ => "changed",
            };
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        }

        // Database level: ownership can only be the uploader or nothing.
        Assert.ThrowsAny<Exception>(() => Owned.Sql(api, $"UPDATE Uploads SET OwnerUserId = {other.UserId} WHERE Id = '{Media.Id(key)}'"));
        var row2 = await Owned.UploadRowAsync(api, key);
        Assert.Equal(user.UserId, row2.OwnerUserId);
        Assert.Equal(user.UserId, row2.UploadedByUserId);
    }

    [Fact]
    public async Task Deactivation_and_role_change_keep_ownership_and_existing_attachments()
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var user = await api.Data.CreateUserAsync(Role.Student);
        var client = await api.Data.ClientForAsync(user);
        var key = await Media.FileKeyAsync(client);

        // Role change (no dependent data): uploads are untouched and still usable by their owner.
        var row = await api.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == user.UserId));
        var payload = new Dictionary<string, object?> { ["firstName"] = row.FirstName, ["lastName"] = row.LastName, ["email"] = row.Email, ["userName"] = row.UserName, ["phoneNumber"] = row.PhoneNumber, ["profileImageUrl"] = "", ["roleID"] = (int)Role.Trainer };
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/User/{user.UserId}", payload)).StatusCode);
        Assert.Equal(user.UserId, (await Owned.UploadRowAsync(api, key)).OwnerUserId);
        var asTrainer = await api.Data.ClientForAsync(user);
        var problem = await asTrainer.PostAsJsonAsync("/api/Problems", new Dictionary<string, object?>
        {
            ["title"] = "After role change", ["statement"] = "s", ["difficulty"] = (int)Difficulty.Easy, ["topic"] = "Media", ["points"] = 10,
            ["isPublished"] = true, ["isBankProblem"] = true, ["isBankVisible"] = true, ["photoFileKey"] = key,
        });
        Assert.Equal(HttpStatusCode.Created, problem.StatusCode);
        var problemId = (await problem.ReadJsonAsync()).GetProperty("problemId").GetInt32();

        // Deactivation: ownership unchanged, the account can no longer upload, the attachment stays visible.
        await api.WithDbAsync(db => db.Users.Where(u => u.Id == user.UserId).ExecuteUpdateAsync(u => u.SetProperty(x => x.IsActive, false)));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Media.UploadAsync(asTrainer, TestImages.Png())).StatusCode);
        Assert.Equal(user.UserId, (await Owned.UploadRowAsync(api, key)).OwnerUserId);
        var viewer = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));
        Assert.StartsWith($"/media/{key}?", (await (await viewer.GetAsync($"/api/Problems/{problemId}")).ReadJsonAsync()).GetProperty("photoUrl").GetString());
    }

    [Fact]
    public async Task Uploads_racing_an_account_deletion_never_leave_an_owned_row_or_a_server_error()
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var user = await api.Data.CreateUserAsync(Role.Trainer);
        var client = await api.Data.ClientForAsync(user);
        var existing = await Media.FileKeyAsync(client);

        var uploads = Enumerable.Range(0, 4).Select(_ => Media.UploadAsync(client, TestImages.Png())).ToList();
        var attach = client.PostAsJsonAsync("/api/Problems", new Dictionary<string, object?>
        {
            ["title"] = "Race", ["statement"] = "s", ["difficulty"] = (int)Difficulty.Easy, ["topic"] = "Media", ["points"] = 10,
            ["isPublished"] = false, ["isBankProblem"] = false, ["isBankVisible"] = false, ["photoFileKey"] = existing,
        });
        var deletion = admin.DeleteAsync($"/User/{user.UserId}");
        var responses = await Task.WhenAll(uploads.Append(attach).Append(deletion));

        Assert.All(responses, r => Assert.True((int)r.StatusCode < 500,
            $"{(int)r.StatusCode}: " + string.Join(" | ", api.Factory.Logs.Lines.Where(l => l.StartsWith("Error") && l.Contains("Middle")).TakeLast(2))));
        var accepted = 0;
        foreach (var r in uploads.Select(t => t.Result))
            if (r.StatusCode == HttpStatusCode.OK) accepted++;
            else Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Equal(accepted + 1, await api.WithDbAsync(db => db.Uploads.CountAsync(u => u.UploadedByUserId == user.UserId)));

        // Owner decision 2026-12-09: an owned problem is protected history of a trainer. If the
        // problem was created first, the deletion is refused and nothing is disowned; otherwise
        // the deletion wins, the problem is refused, and every upload is kept but disowned.
        if ((await attach).StatusCode == HttpStatusCode.Created || (await attach).StatusCode == HttpStatusCode.OK)
        {
            Assert.Equal(HttpStatusCode.Conflict, (await deletion).StatusCode);
            Assert.Equal("ACCOUNT_HAS_HISTORY", await (await deletion).ErrorCodeAsync());
            Assert.True(await api.WithDbAsync(db => db.Users.AnyAsync(u => u.Id == user.UserId)));
            Assert.Equal(accepted + 1, await api.WithDbAsync(db => db.Uploads.CountAsync(u => u.OwnerUserId == user.UserId)));
        }
        else
        {
            Assert.Equal(HttpStatusCode.OK, (await deletion).StatusCode);
            Assert.False(await api.WithDbAsync(db => db.Users.AnyAsync(u => u.Id == user.UserId)));
            Assert.Equal(0, await api.WithDbAsync(db => db.Uploads.CountAsync(u => u.OwnerUserId == user.UserId)));
        }
    }

    [Fact]
    public async Task A_failing_deletion_rolls_back_completely()
    {
        var adminUser = await api.Data.CreateUserAsync(Role.Admin);
        var admin = await api.Data.ClientForAsync(adminUser);
        var target = await api.Data.CreateUserAsync(Role.Admin);
        var targetClient = await api.Data.ClientForAsync(target);
        var key = await Media.FileKeyAsync(targetClient);
        var (galleryId, galleryKey) = await Owned.GalleryItemAsync(api, targetClient, publish: true);

        var trigger = $"TR_Test_FailDelete_{target.UserId}";
        Owned.Sql(api, $"CREATE TRIGGER {trigger} ON Users AFTER DELETE AS IF EXISTS (SELECT 1 FROM deleted WHERE Id = {target.UserId}) THROW 51000, 'synthetic failure', 1;");
        try
        {
            var response = await admin.DeleteAsync($"/User/{target.UserId}");
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain("synthetic", body);
            Assert.DoesNotContain("SQL", body, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Owned.Sql(api, $"DROP TRIGGER {trigger};");
        }

        Assert.True(await api.WithDbAsync(db => db.Users.AnyAsync(u => u.Id == target.UserId)));
        Assert.Equal(target.UserId, (await Owned.UploadRowAsync(api, key)).OwnerUserId);
        Assert.Equal(target.UserId, (await Owned.UploadRowAsync(api, galleryKey)).OwnerUserId);
        var gallery = await Owned.GalleryRowAsync(api, galleryId);
        Assert.Equal(target.UserId, gallery.UploadedByID);
        Assert.True(gallery.IsPublished);
    }
}

/// <summary>
/// BR-09 / D-06 with OD-15 unresolved: permanent deletion is refused (fail closed) for any
/// account whose student profile has contest submissions, participation records or bank
/// submissions, on every deletion endpoint; nothing is changed by a refused deletion.
/// </summary>
[Collection(ApiCollection.Name)]
public class HistoricalDataDeletionGuardTests(ApiFixture api)
{
    private async Task<(TestUser Student, TestContest Contest)> StudentWithContestSubmissionAsync()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromMinutes(-30), TimeSpan.FromMinutes(30), students: student);
        var client = await api.Data.ClientForAsync(student);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/Problems/{contest.ProblemId}/submit",
            new { solutionText = "answer", contestId = contest.ContestId })).StatusCode);
        return (student, contest);
    }

    private static async Task AssertRefusedAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("ACCOUNT_HAS_HISTORY", await response.ErrorCodeAsync());
    }

    [Fact]
    public async Task Student_with_a_contest_submission_is_not_deleted_through_any_endpoint_and_nothing_changes()
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var (student, contest) = await StudentWithContestSubmissionAsync();
        var key = await Media.FileKeyAsync(await api.Data.ClientForAsync(student));
        await api.WithDbAsync(db => db.ProblemStudents.Where(p => p.StudentId == student.StudentId)
            .ExecuteUpdateAsync(p => p.SetProperty(x => x.Score, 7).SetProperty(x => x.Feedback, "good")));

        await AssertRefusedAsync(await admin.DeleteAsync($"/User/{student.UserId}"));
        await AssertRefusedAsync(await admin.DeleteAsync($"/Student/{student.StudentId}"));

        Assert.True(await api.WithDbAsync(db => db.Users.AnyAsync(u => u.Id == student.UserId)));
        var submission = await api.WithDbAsync(db => db.ProblemStudents.AsNoTracking().SingleAsync(p => p.StudentId == student.StudentId && p.ContestId == contest.ContestId));
        Assert.Equal(7, submission.Score);
        Assert.Equal("good", submission.Feedback);
        Assert.Equal(student.UserId, (await Owned.UploadRowAsync(api, key)).OwnerUserId);

        // Deactivation remains available and keeps everything.
        var row = await api.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == student.UserId));
        var payload = new Dictionary<string, object?> { ["firstName"] = row.FirstName, ["lastName"] = row.LastName, ["email"] = row.Email, ["userName"] = row.UserName, ["phoneNumber"] = row.PhoneNumber, ["profileImageUrl"] = "", ["isActive"] = false };
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/User/{student.UserId}", payload)).StatusCode);
        Assert.Equal(1, await api.WithDbAsync(db => db.ProblemStudents.CountAsync(p => p.StudentId == student.StudentId)));
    }

    [Fact]
    public async Task Bank_submissions_and_legacy_participation_records_also_protect_the_account()
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);

        var banker = await api.Data.CreateUserAsync(Role.Student);
        var problemId = await api.Data.CreateProblemAsync(trainer);
        Assert.Equal(HttpStatusCode.OK, (await (await api.Data.ClientForAsync(banker)).PostAsJsonAsync($"/api/Problems/{problemId}/bank-submit", new { solutionText = "draft" })).StatusCode);
        await AssertRefusedAsync(await admin.DeleteAsync($"/User/{banker.UserId}"));
        Assert.Equal(1, await api.WithDbAsync(db => db.ProblemBankSubmissions.CountAsync(b => b.StudentId == banker.StudentId)));

        var enrolled = await api.Data.CreateUserAsync(Role.Student);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-2), TimeSpan.FromHours(-1));
        Owned.Sql(api, $"INSERT INTO ContestStudents (ContestId, StudentId, ProblemSolved, Score, TimeToFinishTheContest) VALUES ({contest.ContestId}, {enrolled.StudentId}, 0, 0, 0)");
        await AssertRefusedAsync(await admin.DeleteAsync($"/Student/{enrolled.StudentId}"));
        Assert.Equal(1, await api.WithDbAsync(db => db.ContestStudents.CountAsync(c => c.StudentId == enrolled.StudentId)));
    }

    [Fact]
    public async Task An_old_student_profile_with_history_protects_an_account_whose_role_changed()
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var (student, _) = await StudentWithContestSubmissionAsync();
        await api.WithDbAsync(db => db.Users.Where(u => u.Id == student.UserId).ExecuteUpdateAsync(u => u.SetProperty(x => x.RoleID, Role.Trainer)));

        await AssertRefusedAsync(await admin.DeleteAsync($"/User/{student.UserId}"));
        Assert.Equal(1, await api.WithDbAsync(db => db.ProblemStudents.CountAsync(p => p.StudentId == student.StudentId)));
    }

    [Fact]
    public async Task Accounts_without_history_remain_deletable_and_existing_guards_still_apply()
    {
        var adminUser = await api.Data.CreateUserAsync(Role.Admin);
        var admin = await api.Data.ClientForAsync(adminUser);
        var applicant = await api.Data.CreateUserAsync(Role.Student, accepted: false);
        Assert.Equal(HttpStatusCode.OK, (await admin.DeleteAsync($"/Student/{applicant.StudentId}")).StatusCode);

        // Owner decision 2026-12-09: a trainer without groups, contests or problems is deleted;
        // one who owns a problem is refused and keeps it (it used to be deleted, problem unowned).
        var emptyTrainer = await api.Data.CreateUserAsync(Role.Trainer);
        Assert.Equal(HttpStatusCode.OK, (await admin.DeleteAsync($"/Trainer/{emptyTrainer.TrainerId}")).StatusCode);
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var problemId = await api.Data.CreateProblemAsync(trainer);
        await AssertRefusedAsync(await admin.DeleteAsync($"/Trainer/{trainer.TrainerId}"));
        Assert.True(await api.WithDbAsync(db => db.Problems.AnyAsync(p => p.ID == problemId && p.TrainerID == trainer.TrainerId)));

        Assert.Equal("CANNOT_DELETE_SELF", await (await admin.DeleteAsync($"/User/{adminUser.UserId}")).ErrorCodeAsync());
    }

    [Fact]
    public async Task A_submission_racing_the_deletion_is_never_erased()
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        var problemId = await api.Data.CreateProblemAsync(trainer);
        var client = await api.Data.ClientForAsync(student);

        var submit = client.PostAsJsonAsync($"/api/Problems/{problemId}/bank-submit", new { solutionText = "race" });
        var delete = admin.DeleteAsync($"/User/{student.UserId}");
        await Task.WhenAll(submit, delete);

        Assert.True((int)(await submit).StatusCode < 500, $"submit {(int)(await submit).StatusCode}");
        Assert.True((int)(await delete).StatusCode < 500, $"delete {(int)(await delete).StatusCode}");
        var stored = await api.WithDbAsync(db => db.ProblemBankSubmissions.CountAsync(b => b.StudentId == student.StudentId));
        var exists = await api.WithDbAsync(db => db.Users.AnyAsync(u => u.Id == student.UserId));
        // Either the submission landed first (deletion refused, everything kept) or the deletion won
        // and the submission was refused; never a stored submission that the deletion erased.
        if ((await submit).StatusCode == HttpStatusCode.OK)
        {
            Assert.True(exists);
            Assert.Equal(1, stored);
            Assert.Equal("ACCOUNT_HAS_HISTORY", await (await delete).ErrorCodeAsync());
        }
        else
        {
            Assert.False(exists);
            Assert.Equal(0, stored);
        }
    }
}

/// <summary>OD-74 + M-12: publication, editing, removal; who sees what.</summary>
[Collection(ApiCollection.Name)]
public class GalleryPublicationTests(ApiFixture api)
{
    [Fact]
    public async Task Published_items_are_public_with_a_working_link_and_unpublished_or_removed_ones_are_not()
    {
        var adminUser = await api.Data.CreateUserAsync(Role.Admin);
        var admin = await api.Data.ClientForAsync(adminUser);
        var (id, key) = await Owned.GalleryItemAsync(api, admin);
        var anonymous = api.Data.AnonymousClient();
        var student = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));
        var trainer = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Trainer));

        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync($"/Gallery/{id}")).StatusCode);

        var published = await admin.PatchAsJsonAsync($"/Gallery/{id}/publication", new { isPublished = true });
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);
        var row = await Owned.GalleryRowAsync(api, id);
        Assert.True(row.IsPublished);
        Assert.Equal(adminUser.UserId, row.PublishedByUserId);
        Assert.NotNull(row.PublishedAt);

        foreach (var client in new[] { anonymous, student, trainer })
        {
            var read = await client.GetAsync($"/Gallery/{id}");
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
            var link = (await read.ReadJsonAsync()).GetProperty("mediaUrl").GetString()!;
            Assert.StartsWith($"/media/{key}?", link);
            Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync(link)).StatusCode);
            Assert.Equal("no-store, private", read.Headers.CacheControl?.ToString());
        }

        // Unpublishing stops new links at once; the audit of the last publication is kept.
        Assert.Equal(HttpStatusCode.OK, (await admin.PatchAsJsonAsync($"/Gallery/{id}/publication", new { isPublished = false })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync($"/Gallery/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await student.GetAsync($"/Gallery/{id}")).StatusCode);
        row = await Owned.GalleryRowAsync(api, id);
        Assert.False(row.IsPublished);
        Assert.Equal(adminUser.UserId, row.PublishedByUserId);

        // Removal unpublishes, keeps the record and the file; a removed record cannot be published.
        Assert.Equal(HttpStatusCode.OK, (await admin.PatchAsJsonAsync($"/Gallery/{id}/publication", new { isPublished = true })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.DeleteAsync($"/Gallery/{id}")).StatusCode);
        row = await Owned.GalleryRowAsync(api, id);
        Assert.True(row.IsDeleted);
        Assert.False(row.IsPublished);
        Assert.NotNull(row.PublishedAt);
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync($"/Gallery/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PatchAsJsonAsync($"/Gallery/{id}/publication", new { isPublished = true })).StatusCode);
        Assert.Throws<Microsoft.Data.SqlClient.SqlException>(() => Owned.Sql(api, $"UPDATE Gallery SET IsPublished = 1 WHERE Id = {id}"));
        Assert.True(await api.WithDbAsync(db => db.Uploads.AnyAsync(u => u.Id == Media.Id(key))));
    }

    [Fact]
    public async Task Administrators_edit_title_and_description_and_nobody_else_manages()
    {
        var adminUser = await api.Data.CreateUserAsync(Role.Admin);
        var admin = await api.Data.ClientForAsync(adminUser);
        var (id, _) = await Owned.GalleryItemAsync(api, admin);

        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/Gallery/{id}", new { title = "New title", description = "New text" })).StatusCode);
        var row = await Owned.GalleryRowAsync(api, id);
        Assert.Equal(("New title", "New text"), (row.Title, row.Description));
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"/Gallery/{id}", new { title = new string('x', 201) })).StatusCode);

        var student = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));
        var trainer = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Trainer));
        foreach (var client in new[] { student, trainer })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"/Gallery/{id}", new { title = "x" })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PatchAsJsonAsync($"/Gallery/{id}/publication", new { isPublished = true })).StatusCode);
        }
        var anonymous = api.Data.AnonymousClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PutAsJsonAsync($"/Gallery/{id}", new { title = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PatchAsJsonAsync($"/Gallery/{id}/publication", new { isPublished = true })).StatusCode);

        await api.WithDbAsync(db => db.Users.Where(u => u.Id == adminUser.UserId).ExecuteUpdateAsync(u => u.SetProperty(x => x.IsActive, false)));
        Assert.Equal(HttpStatusCode.Unauthorized, (await admin.PatchAsJsonAsync($"/Gallery/{id}/publication", new { isPublished = true })).StatusCode);
        row = await Owned.GalleryRowAsync(api, id);
        Assert.Equal("New title", row.Title);
        Assert.False(row.IsPublished);
    }

    [Fact]
    public async Task Legacy_records_cannot_be_published_and_are_never_served()
    {
        var adminUser = await api.Data.CreateUserAsync(Role.Admin);
        var admin = await api.Data.ClientForAsync(adminUser);
        var legacyId = await api.WithDbAsync(async db =>
        {
            var legacy = new Gallery { FileKey = "gallery/images/legacy.png", Category = MediaCategory.GalleryImage, Type = 'I', UploadedByID = adminUser.UserId, AddedByUserId = adminUser.UserId, RefType = "Event", RefID = 1 };
            db.Gallery.Add(legacy);
            await db.SaveChangesAsync();
            return legacy.Id;
        });
        var response = await admin.PatchAsJsonAsync($"/Gallery/{legacyId}/publication", new { isPublished = true });
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("GALLERY_NOT_PUBLISHABLE", await response.ErrorCodeAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await api.Data.AnonymousClient().GetAsync($"/Gallery/{legacyId}")).StatusCode);
        Assert.False((await Owned.GalleryRowAsync(api, legacyId)).IsPublished);
    }

    [Fact]
    public async Task Creator_and_publication_state_cannot_be_changed_through_tracked_entities()
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var (id, _) = await Owned.GalleryItemAsync(api, admin);
        foreach (var property in new[] { nameof(Gallery.AddedByUserId), nameof(Gallery.UploadedByID), nameof(Gallery.IsPublished), nameof(Gallery.PublishedByUserId) })
        {
            using var scope = api.Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.Gallery.SingleAsync(g => g.Id == id);
            db.Entry(row).Property(property).CurrentValue = property switch
            {
                nameof(Gallery.IsPublished) => true,
                nameof(Gallery.AddedByUserId) => 1,
                _ => (int?)1,
            };
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        }
        Assert.ThrowsAny<Exception>(() => Owned.Sql(api, $"UPDATE Gallery SET UploadedByID = (SELECT MIN(Id) FROM Users WHERE Id <> AddedByUserId) WHERE Id = {id}"));
    }
}

/// <summary>OD-77: deleting an eligible administrator keeps every gallery record, file and state.</summary>
[Collection(ApiCollection.Name)]
public class GalleryAdministratorDeletionTests(ApiFixture api)
{
    [Fact]
    public async Task Published_unpublished_and_removed_items_survive_their_administrators_deletion_unchanged()
    {
        var keeper = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var leaving = await api.Data.CreateUserAsync(Role.Admin);
        var leavingClient = await api.Data.ClientForAsync(leaving);
        var (publishedId, publishedKey) = await Owned.GalleryItemAsync(api, leavingClient, publish: true);
        var (draftId, draftKey) = await Owned.GalleryItemAsync(api, leavingClient);
        var (removedId, _) = await Owned.GalleryItemAsync(api, leavingClient, publish: true);
        Assert.Equal(HttpStatusCode.OK, (await leavingClient.DeleteAsync($"/Gallery/{removedId}")).StatusCode);
        var before = await api.WithDbAsync(db => db.Gallery.AsNoTracking().Where(g => g.AddedByUserId == leaving.UserId).OrderBy(g => g.Id).ToListAsync());

        Assert.Equal(HttpStatusCode.OK, (await keeper.DeleteAsync($"/User/{leaving.UserId}")).StatusCode);

        var after = await api.WithDbAsync(db => db.Gallery.AsNoTracking().Where(g => g.AddedByUserId == leaving.UserId).OrderBy(g => g.Id).ToListAsync());
        Assert.Equal(before.Select(g => g.Id), after.Select(g => g.Id));
        foreach (var (b, a) in before.Zip(after))
        {
            Assert.Null(a.UploadedByID);
            Assert.Equal((b.FileKey, b.Title, b.Description, b.Category, b.RefType, b.RefID, b.IsDeleted, b.IsPublished, b.PublishedAt, b.PublishedByUserId),
                         (a.FileKey, a.Title, a.Description, a.Category, a.RefType, a.RefID, a.IsDeleted, a.IsPublished, a.PublishedAt, a.PublishedByUserId));
        }

        var anonymous = api.Data.AnonymousClient();
        var read = await anonymous.GetAsync($"/Gallery/{publishedId}");
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync((await read.ReadJsonAsync()).GetProperty("mediaUrl").GetString())).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync($"/Gallery/{draftId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync($"/Gallery/{removedId}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await keeper.GetAsync($"/Gallery/{draftId}")).StatusCode);   // still manageable

        // Uploads kept, ownerless, not re-attachable by the remaining administrator.
        foreach (var key in new[] { publishedKey, draftKey })
        {
            var row = await Owned.UploadRowAsync(api, key);
            Assert.Null(row.OwnerUserId);
            Assert.Equal(leaving.UserId, row.UploadedByUserId);
        }
        var steal = await keeper.PostAsJsonAsync("/Gallery/upload-media", new { fileKey = draftKey, title = "t", category = (int)MediaCategory.GalleryImage, refType = "Event" });
        Assert.Equal("INVALID_MEDIA_REFERENCE", await steal.ErrorCodeAsync());
    }

    [Fact]
    public async Task Publication_racing_the_publishers_deletion_keeps_the_record_and_never_fails_with_a_server_error()
    {
        var keeper = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var leaving = await api.Data.CreateUserAsync(Role.Admin);
        var leavingClient = await api.Data.ClientForAsync(leaving);
        var (id, _) = await Owned.GalleryItemAsync(api, leavingClient);

        var publish = leavingClient.PatchAsJsonAsync($"/Gallery/{id}/publication", new { isPublished = true });
        var delete = keeper.DeleteAsync($"/User/{leaving.UserId}");
        await Task.WhenAll(publish, delete);

        Assert.True((int)(await publish).StatusCode < 500);
        Assert.Equal(HttpStatusCode.OK, (await delete).StatusCode);
        var row = await Owned.GalleryRowAsync(api, id);
        Assert.Null(row.UploadedByID);
        Assert.Equal(leaving.UserId, row.AddedByUserId);
        Assert.Equal((await publish).StatusCode == HttpStatusCode.OK, row.IsPublished);
    }
}

/// <summary>
/// OD-76: direct (S3) gallery uploads — fake storage only. The link targets a staging key; the
/// served object is written by the server from exactly the bytes it verified, so a reused link
/// cannot replace verified content.
/// </summary>
public class DirectUploadReplacementTests
{
    private sealed class S3Factory : PmoApiFactory
    {
        protected override IDictionary<string, string?> Overrides => new Dictionary<string, string?>
        {
            ["Media:Provider"] = "S3",
            ["Media:S3PrivatePrefixVerified"] = "true",
            ["AWS:AccessKey"] = "test-access",
            ["AWS:SecretKey"] = "test-secret",
            ["AWS:BucketName"] = "test-bucket",
            ["AWS:Region"] = "eu-north-1",
        };

        // Exercises the protections a future, size-enforcing direct upload would rely on (AWS-D6).
        protected override void ConfigureExtraServices(IServiceCollection services)
        {
            services.RemoveAll<MIO.Infrastructure.Media.IDirectUploadPolicy>();
            services.AddSingleton<MIO.Infrastructure.Media.IDirectUploadPolicy, EnforcedDirectUploadPolicyForTests>();
        }
    }

    private static async Task<(S3Factory Factory, TestData Data, HttpClient Admin)> StartAsync()
    {
        var factory = new S3Factory();
        using (var scope = factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
        var data = new TestData(factory);
        return (factory, data, await data.ClientForAsync(await data.CreateUserAsync(Role.Admin)));
    }

    private static async Task<(string Key, string Staging, string Final)> LinkAsync(S3Factory factory, HttpClient admin)
    {
        var r = await admin.PostAsJsonAsync("/Gallery/upload-url", new { fileName = "x.png", contentType = "image/png", size = 100, category = (int)MediaCategory.GalleryImage });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var body = await r.ReadJsonAsync();
        Assert.Equal(600, body.GetProperty("expiresInSeconds").GetInt32());
        Assert.False(body.GetProperty("verified").GetBoolean());
        var key = body.GetProperty("fileKey").GetString()!;
        var (staging, lifetime) = factory.S3.UploadLinks.Last();
        Assert.Equal(TimeSpan.FromMinutes(10), lifetime);
        using var scope = factory.Services.CreateScope();
        var final = (await scope.ServiceProvider.GetRequiredService<AppDbContext>().Uploads.SingleAsync(u => u.Id == Media.Id(key))).StorageKey;
        return (key, staging, final);
    }

    private static object Item(string key) => new { fileKey = key, title = "t", category = (int)MediaCategory.GalleryImage, refType = "Event" };

    [Fact]
    public async Task Verified_content_cannot_be_replaced_through_the_upload_link_or_between_check_and_write()
    {
        var (factory, _, admin) = await StartAsync();
        try
        {
            var (key, staging, final) = await LinkAsync(factory, admin);
            var original = TestImages.Png(3, 3);
            factory.S3.Objects[staging] = (original, "image/png");
            Assert.False(factory.S3.Objects.ContainsKey(final));                 // nothing served before verification

            // The client swaps the staging object right after the backend read it.
            factory.S3.AfterRead = k => { if (k == staging) factory.S3.Objects[staging] = ("<script>x</script>"u8.ToArray(), "image/png"); };
            var added = await admin.PostAsJsonAsync("/Gallery/upload-media", Item(key));
            factory.S3.AfterRead = null;
            Assert.Equal(HttpStatusCode.OK, added.StatusCode);
            Assert.Equal(original, factory.S3.Objects[final].Content);           // exactly the verified bytes
            var id = (await added.ReadJsonAsync()).GetProperty("mediatId").GetInt32();

            // Reusing the upload link after verification only changes the staging object.
            factory.S3.Objects[staging] = (TestImages.Png(9, 9), "image/png");
            Assert.Equal(HttpStatusCode.OK, (await admin.PatchAsJsonAsync($"/Gallery/{id}/publication", new { isPublished = true })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/Gallery/upload-media", Item(key))).StatusCode);   // reuse: no re-verification
            Assert.Equal(original, factory.S3.Objects[final].Content);
            using var scope = factory.Services.CreateScope();
            var row = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Uploads.AsNoTracking().SingleAsync(u => u.Id == Media.Id(key));
            Assert.Equal(original.LongLength, row.SizeBytes);
            Assert.NotNull(row.VerifiedAt);

            var link = (await new TestData(factory).AnonymousClient().GetAsync($"/Gallery/{id}")).ReadJsonAsync();
            Assert.StartsWith(FakeS3Service.BaseUrl + final, (await link).GetProperty("mediaUrl").GetString());
        }
        finally
        {
            factory.Dispose();
            factory.Database.Drop();
        }
    }

    [Fact]
    public async Task Concurrent_verifications_write_the_final_object_once()
    {
        var (factory, _, admin) = await StartAsync();
        try
        {
            var (key, staging, final) = await LinkAsync(factory, admin);
            factory.S3.Objects[staging] = (TestImages.Png(4, 4), "image/png");
            var writes = 0;
            factory.S3.AfterRead = _ => Interlocked.Increment(ref writes);
            var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => admin.PostAsJsonAsync("/Gallery/upload-media", Item(key))));
            factory.S3.AfterRead = null;
            Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
            Assert.Equal(1, writes);                                             // one verification read, one write
            Assert.Equal(TestImages.Png(4, 4), factory.S3.Objects[final].Content);
        }
        finally
        {
            factory.Dispose();
            factory.Database.Drop();
        }
    }

    [Fact]
    public async Task Unverified_or_invalid_objects_are_never_attached_published_or_served_and_failures_are_sanitized()
    {
        var (factory, data, admin) = await StartAsync();
        try
        {
            var student = await data.ClientForAsync(await data.CreateUserAsync(Role.Student));
            Assert.Equal(HttpStatusCode.Forbidden, (await student.PostAsJsonAsync("/Gallery/upload-url",
                new { fileName = "x.png", contentType = "image/png", size = 100, category = (int)MediaCategory.GalleryImage })).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await data.AnonymousClient().PostAsJsonAsync("/Gallery/upload-url",
                new { fileName = "x.png", contentType = "image/png", size = 100, category = (int)MediaCategory.GalleryImage })).StatusCode);

            var (wrongKey, wrongStaging, wrongFinal) = await LinkAsync(factory, admin);
            factory.S3.Objects[wrongStaging] = (TestImages.Gif(), "image/png");             // declared PNG, stored GIF
            Assert.Equal("UNSUPPORTED_MEDIA_TYPE", await (await admin.PostAsJsonAsync("/Gallery/upload-media", Item(wrongKey))).ErrorCodeAsync());
            Assert.False(factory.S3.Objects.ContainsKey(wrongFinal));

            var (badKey, badStaging, badFinal) = await LinkAsync(factory, admin);
            var truncated = TestImages.Png();
            factory.S3.Objects[badStaging] = (truncated[..^6], "image/png");
            Assert.Equal("INVALID_IMAGE", await (await admin.PostAsJsonAsync("/Gallery/upload-media", Item(badKey))).ErrorCodeAsync());
            Assert.False(factory.S3.Objects.ContainsKey(badFinal));

            var (failKey, failStaging, _) = await LinkAsync(factory, admin);
            factory.S3.Objects[failStaging] = (TestImages.Png(), "image/png");
            factory.S3.Fail = true;
            var failed = await admin.PostAsJsonAsync("/Gallery/upload-media", Item(failKey));
            factory.S3.Fail = false;
            Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
            Assert.DoesNotContain("internal detail", await failed.Content.ReadAsStringAsync());

            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            foreach (var key in new[] { wrongKey, badKey, failKey })
            {
                var row = await db.Uploads.AsNoTracking().SingleAsync(u => u.Id == Media.Id(key));
                Assert.Null(row.VerifiedAt);
                Assert.Null(row.AttachedKind);
            }
            Assert.Equal(0, await db.Gallery.CountAsync());
        }
        finally
        {
            factory.Dispose();
            factory.Database.Drop();
        }
    }

    [Fact]
    public async Task Upload_links_count_against_the_upload_quota_and_videos_are_disabled()
    {
        var (factory, _, admin) = await StartAsync();
        try
        {
            for (var i = 0; i < 30; i++)
                Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/Gallery/upload-url",
                    new { fileName = "x.png", contentType = "image/png", size = 100, category = (int)MediaCategory.GalleryImage })).StatusCode);
            var limited = await admin.PostAsJsonAsync("/Gallery/upload-url",
                new { fileName = "x.png", contentType = "image/png", size = 100, category = (int)MediaCategory.GalleryImage });
            Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);

            var video = await admin.PostAsJsonAsync("/Gallery/upload-media", new { fileKey = Guid.NewGuid().ToString("N"), category = (int)MediaCategory.GalleryVideo, refType = "Event" });
            Assert.Equal("GALLERY_VIDEO_UPLOAD_DISABLED", await video.ErrorCodeAsync());
        }
        finally
        {
            factory.Dispose();
            factory.Database.Drop();
        }
    }
}

/// <summary>Characterizes what structural inspection does not do (documented limitation, not a goal).</summary>
public class ImageValidationScopeTests
{
    [Fact]
    public void Known_limitation_compressed_pixel_data_is_not_decoded()
    {
        var options = new MediaOptions();
        // PNG whose IDAT is not a valid zlib stream but whose chunk checksums are correct.
        var png = TestImages.PngWithRawIdat([0xDE, 0xAD, 0xBE, 0xEF]);
        Assert.Equal("png", ImageInspector.Inspect(png, options).Format);
        // A flipped bit inside a checksummed chunk is still caught.
        var corrupted = TestImages.Png();
        corrupted[^20] ^= 0x01;
        Assert.Throws<ImageInspector.InvalidImageException>(() => ImageInspector.Inspect(corrupted, options));
    }
}

/// <summary>M-12 on disposable databases: fresh, populated upgrade, constraints, rollback and refusals.</summary>
[Collection(ApiCollection.Name)]
public class GalleryPublicationMigrationTests(ApiFixture api)
{
    private const string Previous = "20261206114306_AddMediaUploads";
    private const string Publication = "20261206124629_AddGalleryPublication";

    private static string Scalar(TestDatabase database, string sql)
    {
        using var connection = new SqlConnection(database.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar()) ?? "<null>";
    }

    private static void Execute(TestDatabase database, string sql)
    {
        using var connection = new SqlConnection(database.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [Fact]
    public async Task Fresh_database_has_the_publication_migration_directly_after_the_uploads_migration()
    {
        var applied = await api.WithDbAsync(async db => (await db.Database.GetAppliedMigrationsAsync()).ToList());
        Assert.Equal(applied.IndexOf(Previous) + 1, applied.IndexOf(Publication));
        // Only the e-mail outbox (approved 2026-12-09) has been added after it.
        Assert.Equal(["20261209181216_AddEmailOutbox"], applied.Skip(applied.IndexOf(Publication) + 1));
        Assert.False(await api.WithDbAsync(db => Task.FromResult(db.Database.HasPendingModelChanges())));
    }

    [Fact]
    public async Task Upgrade_keeps_every_record_unpublished_and_rollback_never_discards_meaningful_state()
    {
        var database = new TestDatabase();
        try
        {
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(database.ConnectionString).Options;
            async Task MigrateAsync(string target)
            {
                await using var db = new AppDbContext(options);
                await db.GetService<IMigrator>().MigrateAsync(target);
            }
            await MigrateAsync(Previous);

            Execute(database, """
                INSERT INTO Users (FirstName, LastName, Email, UserName, PasswordHash, PasswordSalt, ProfileImageUrl, IsActive, CreatedAt, LastUpdatedAt, RoleID, EmailVerificationExempt, MustChangePassword)
                VALUES ('Synthetic', 'One', 'one@example.test', 'syn.one', 0x01, 0x02, '', 1, SYSUTCDATETIME(), SYSUTCDATETIME(), 1, 1, 0),
                       ('Synthetic', 'Two', 'two@example.test', 'syn.two', 0x01, 0x02, '', 1, SYSUTCDATETIME(), SYSUTCDATETIME(), 1, 1, 0);
                INSERT INTO Gallery (FileKey, Title, Category, Size, Type, Description, UploadedByID, RefType, RefID, IsDeleted)
                SELECT 'gallery/images/a.png', 'Visible legacy', 4, 10, 'I', 'D', MIN(Id), 'Event', 1, 0 FROM Users UNION ALL
                SELECT 'gallery/videos/b.mp4', 'Removed legacy', 5, 20, 'V', NULL, MAX(Id), 'Event', 2, 1 FROM Users UNION ALL
                SELECT 'gallery/images/c.png', NULL, 4, NULL, 'I', 'E', MAX(Id), 'News', 0, 0 FROM Users;
                """);
            const string checksum = """
                SELECT CONCAT((SELECT COUNT(*) FROM Gallery), ':',
                  (SELECT CHECKSUM_AGG(CHECKSUM(Id, FileKey, Title, Description, Category, Size, Type, UploadedByID, RefType, RefID, IsDeleted)) FROM Gallery), '|',
                  (SELECT COUNT(*) FROM Users), ':', (SELECT CHECKSUM_AGG(CHECKSUM(Id, Email)) FROM Users))
                """;
            var before = Scalar(database, checksum);
            var ids = Scalar(database, "SELECT STRING_AGG(Id, ',') WITHIN GROUP (ORDER BY Id) FROM Gallery");

            await MigrateAsync(Publication);

            Assert.Equal(before, Scalar(database, checksum));
            Assert.Equal(ids, Scalar(database, "SELECT STRING_AGG(Id, ',') WITHIN GROUP (ORDER BY Id) FROM Gallery"));
            Assert.Equal("0", Scalar(database, "SELECT COUNT(*) FROM Gallery WHERE IsPublished = 1 OR PublishedAt IS NOT NULL OR PublishedByUserId IS NOT NULL"));
            Assert.Equal("0", Scalar(database, "SELECT COUNT(*) FROM Gallery WHERE AddedByUserId <> UploadedByID"));
            Assert.Equal("CK_Gallery_PublicationAudit,CK_Gallery_PublishedHasAudit,CK_Gallery_PublishedNotRemoved,CK_Gallery_Uploader", Scalar(database,
                "SELECT STRING_AGG(name COLLATE DATABASE_DEFAULT, ',') WITHIN GROUP (ORDER BY name) FROM sys.check_constraints WHERE parent_object_id = OBJECT_ID('Gallery')"));
            Assert.Equal("1:NO_ACTION:YES", Scalar(database,
                "SELECT CONCAT((SELECT COUNT(*) FROM sys.foreign_keys WHERE parent_object_id = OBJECT_ID('Gallery')), ':', (SELECT TOP 1 delete_referential_action_desc COLLATE DATABASE_DEFAULT FROM sys.foreign_keys WHERE parent_object_id = OBJECT_ID('Gallery')), ':', (SELECT IS_NULLABLE COLLATE DATABASE_DEFAULT FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'Gallery' AND COLUMN_NAME = 'UploadedByID'))"));
            Assert.Equal("1", Scalar(database, "SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID('Gallery') AND name = 'IX_Gallery_Published' AND has_filter = 1"));

            // Constraints.
            Assert.Throws<SqlException>(() => Execute(database, "UPDATE Gallery SET IsPublished = 1, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 1 WHERE IsDeleted = 1"));
            Assert.Throws<SqlException>(() => Execute(database, "UPDATE Gallery SET IsPublished = 1 WHERE Title = 'Visible legacy'"));   // no audit
            Assert.Throws<SqlException>(() => Execute(database, "UPDATE Gallery SET PublishedAt = SYSUTCDATETIME() WHERE Title = 'Visible legacy'"));   // half audit
            Assert.Throws<SqlException>(() => Execute(database, "UPDATE Gallery SET UploadedByID = (SELECT MAX(Id) FROM Users) WHERE Title = 'Visible legacy'"));   // transfer
            Assert.Equal(before, Scalar(database, checksum));

            // No meaningful new state: rollback and re-apply are clean.
            await MigrateAsync(Previous);
            Assert.Equal("0", Scalar(database, "SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'Gallery' AND COLUMN_NAME IN ('IsPublished', 'PublishedAt', 'PublishedByUserId', 'AddedByUserId')"));
            Assert.Equal("NO", Scalar(database, "SELECT IS_NULLABLE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'Gallery' AND COLUMN_NAME = 'UploadedByID'"));
            Assert.Equal(before, Scalar(database, checksum));
            await MigrateAsync(Publication);

            // Each kind of meaningful state refuses the rollback and loses nothing.
            var states = new (string Name, string Set, string Reset)[]
            {
                ("published", "UPDATE Gallery SET IsPublished = 1, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 7 WHERE Title = 'Visible legacy'",
                              "UPDATE Gallery SET IsPublished = 0, PublishedAt = NULL, PublishedByUserId = NULL"),
                ("previously published", "UPDATE Gallery SET PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 7 WHERE Title = 'Visible legacy'",
                              "UPDATE Gallery SET PublishedAt = NULL, PublishedByUserId = NULL"),
                ("cleared uploader", "UPDATE Gallery SET UploadedByID = NULL WHERE Title IS NULL",
                              "UPDATE Gallery SET UploadedByID = AddedByUserId"),
            };
            foreach (var (name, set, reset) in states)
            {
                Execute(database, set);
                var snapshot = Scalar(database, "SELECT STRING_AGG(CONCAT(Id, '/', IsPublished, '/', PublishedAt, '/', PublishedByUserId, '/', UploadedByID, '/', AddedByUserId), ';') WITHIN GROUP (ORDER BY Id) FROM Gallery");
                await Assert.ThrowsAnyAsync<Exception>(() => MigrateAsync(Previous));
                Assert.Equal(snapshot, Scalar(database, "SELECT STRING_AGG(CONCAT(Id, '/', IsPublished, '/', PublishedAt, '/', PublishedByUserId, '/', UploadedByID, '/', AddedByUserId), ';') WITHIN GROUP (ORDER BY Id) FROM Gallery"));
                Assert.Equal("1", Scalar(database, $"SELECT COUNT(*) FROM __EFMigrationsHistory WHERE MigrationId = '{Publication}'"));
                Execute(database, reset);
                _ = name;
            }
            Assert.Equal(before, Scalar(database, checksum));
        }
        finally
        {
            database.Drop();
        }
    }
}
