using System.Net;
using System.Net.Http.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MIO.Core.Entities;
using MIO.Core.Enums;
using MIO.Infrastructure;
using MIO2.Core.Entities;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>
/// OD-15 Option A (approved): an account with protected history — contest submissions (graded
/// or not), contest participation (also legacy), bank submissions (also drafts), comments,
/// replies, group memberships — is never permanently deleted, whatever the state of the
/// contest or group; the refusal is 409 ACCOUNT_HAS_HISTORY, changes nothing and does not
/// deactivate. Accounts without such history stay deletable; uploads and gallery never block.
/// </summary>
[Collection(ApiCollection.Name)]
public class AccountDeletionPolicyTests(ApiFixture api)
{
    /// <summary>Every row tied to the account, with full contents (CHECKSUM over all columns).</summary>
    private async Task<string> SnapshotAsync(int userId)
    {
        var connectionString = await api.WithDbAsync(db => Task.FromResult(db.Database.GetConnectionString()!));
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DECLARE @s TABLE (Id int);
            INSERT @s SELECT Id FROM Students WHERE UserId = @u;
            DECLARE @c TABLE (Id int);
            INSERT @c SELECT Id FROM ProblemComments WHERE UserId = @u;
            SELECT CONCAT(
              (SELECT COUNT(*) FROM Users WHERE Id = @u), ':', (SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM Users WHERE Id = @u), '|',
              (SELECT COUNT(*) FROM Students WHERE UserId = @u), ':', (SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM Students WHERE UserId = @u), '|',
              (SELECT COUNT(*) FROM Trainers WHERE UserId = @u), ':', (SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM Trainers WHERE UserId = @u), '|',
              (SELECT COUNT(*) FROM ProblemStudents WHERE StudentId IN (SELECT Id FROM @s)), ':', (SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM ProblemStudents WHERE StudentId IN (SELECT Id FROM @s)), '|',
              (SELECT COUNT(*) FROM ContestStudents WHERE StudentId IN (SELECT Id FROM @s)), ':', (SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM ContestStudents WHERE StudentId IN (SELECT Id FROM @s)), '|',
              (SELECT COUNT(*) FROM ProblemBankSubmissions WHERE StudentId IN (SELECT Id FROM @s)), ':', (SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM ProblemBankSubmissions WHERE StudentId IN (SELECT Id FROM @s)), '|',
              (SELECT COUNT(*) FROM GroupStudents WHERE StudentId IN (SELECT Id FROM @s)), ':', (SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM GroupStudents WHERE StudentId IN (SELECT Id FROM @s)), '|',
              (SELECT COUNT(*) FROM ProblemComments WHERE UserId = @u OR ParentCommentId IN (SELECT Id FROM @c)), ':', (SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM ProblemComments WHERE UserId = @u OR ParentCommentId IN (SELECT Id FROM @c)), '|',
              (SELECT COUNT(*) FROM Uploads WHERE UploadedByUserId = @u), ':', (SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM Uploads WHERE UploadedByUserId = @u), '|',
              (SELECT COUNT(*) FROM Gallery WHERE AddedByUserId = @u), ':', (SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM Gallery WHERE AddedByUserId = @u), '|',
              (SELECT COUNT(*) FROM UserTokens WHERE UserId = @u))
            """;
        command.Parameters.AddWithValue("@u", userId);
        return Convert.ToString(await command.ExecuteScalarAsync())!;
    }

    private static async Task AssertRefusedAsync(HttpResponseMessage response, string label)
    {
        Assert.True(response.StatusCode == HttpStatusCode.Conflict, $"{label}: {(int)response.StatusCode}");
        Assert.Equal("ACCOUNT_HAS_HISTORY", await response.ErrorCodeAsync());
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("deactivated", body);
        foreach (var leak in new[] { "SELECT", "Exception", "ProblemStudents", "GroupStudents", "constraint" })
            Assert.DoesNotContain(leak, body, StringComparison.OrdinalIgnoreCase);
    }

    private Task<HttpResponseMessage> CommentAsync(HttpClient client, int problemId, string body, int? parent = null) =>
        client.PostAsJsonAsync($"/api/Problems/{problemId}/discussion", new { body, parentCommentId = parent });

    private static async Task<int> CommentIdAsync(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"comment {(int)response.StatusCode}");
        return (await response.ReadJsonAsync()).GetProperty("id").GetInt32();
    }

    [Theory]
    [InlineData("contest-submission")]
    [InlineData("graded-contest-submission")]
    [InlineData("legacy-participation")]
    [InlineData("bank-submission")]
    [InlineData("bank-draft")]
    [InlineData("comment")]
    [InlineData("reply")]
    [InlineData("group-membership")]
    [InlineData("archived-group-membership")]
    [InlineData("cancelled-contest-submission")]
    [InlineData("ended-contest-participation")]
    [InlineData("multiple")]
    public async Task Student_with_protected_history_is_refused_on_every_endpoint_and_nothing_changes(string kind)
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        var studentClient = await api.Data.ClientForAsync(student);
        var problemId = await api.Data.CreateProblemAsync(trainer);
        var key = await Media.FileKeyAsync(studentClient);   // uploads alone never block; must survive a refusal unchanged

        async Task GroupAsync(bool archived)
        {
            var groupId = await api.Data.CreateGroupAsync(trainer, student);
            if (archived)
                await api.WithDbAsync(db => db.Groups.Where(g => g.Id == groupId)
                    .ExecuteUpdateAsync(g => g.SetProperty(x => x.IsArchived, true).SetProperty(x => x.ArchivedAt, DateTime.UtcNow)));
        }

        switch (kind)
        {
            case "contest-submission":
                await api.Data.AddContestSubmissionAsync(await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1)), student, "answer");
                break;
            case "graded-contest-submission":
                var graded = await api.Data.AddContestSubmissionAsync(await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-3), TimeSpan.FromHours(-2)), student, "answer", score: 9);
                await api.WithDbAsync(db => db.ProblemStudents.Where(p => p.Id == graded).ExecuteUpdateAsync(p => p.SetProperty(x => x.Feedback, "well done")));
                break;
            case "legacy-participation":
                var legacy = await api.Data.CreateContestAsync(trainer, TimeSpan.FromDays(-30), TimeSpan.FromDays(-29));
                Owned.Sql(api, $"INSERT INTO ContestStudents (ContestId, StudentId, ProblemSolved, Score, TimeToFinishTheContest) VALUES ({legacy.ContestId}, {student.StudentId}, 1, 50, 12.5)");
                break;
            case "bank-submission":
                await api.Data.AddBankSubmissionAsync(problemId, student, "published", published: true);
                break;
            case "bank-draft":
                await api.Data.AddBankSubmissionAsync(problemId, student, "draft", published: false);
                break;
            case "comment":
                await CommentIdAsync(await CommentAsync(studentClient, problemId, "a question"));
                break;
            case "reply":
                var parent = await CommentIdAsync(await CommentAsync(await api.Data.ClientForAsync(trainer), problemId, "hint"));
                await CommentIdAsync(await CommentAsync(studentClient, problemId, "thanks", parent));
                break;
            case "group-membership":
                await GroupAsync(archived: false);
                break;
            case "archived-group-membership":
                await GroupAsync(archived: true);
                break;
            case "cancelled-contest-submission":
                await api.Data.AddContestSubmissionAsync(await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-2), TimeSpan.FromHours(1), ContestStatus.Cancelled), student, "answer");
                break;
            case "ended-contest-participation":
                var ended = await api.Data.CreateContestAsync(trainer, TimeSpan.FromDays(-2), TimeSpan.FromDays(-1));
                Owned.Sql(api, $"INSERT INTO ContestStudents (ContestId, StudentId, ProblemSolved, Score, TimeToFinishTheContest) VALUES ({ended.ContestId}, {student.StudentId}, 0, 0, 0)");
                break;
            case "multiple":
                await GroupAsync(archived: false);
                await api.Data.AddBankSubmissionAsync(problemId, student, "draft", published: false);
                await CommentIdAsync(await CommentAsync(studentClient, problemId, "note"));
                break;
        }

        var before = await SnapshotAsync(student.UserId);
        await AssertRefusedAsync(await admin.DeleteAsync($"/User/{student.UserId}"), "/User");
        await AssertRefusedAsync(await admin.DeleteAsync($"/Student/{student.StudentId}"), "/Student");
        Assert.Equal(before, await SnapshotAsync(student.UserId));

        // Not deactivated, still signed in, upload still owned and usable.
        Assert.True(await api.WithDbAsync(db => db.Users.Where(u => u.Id == student.UserId).Select(u => u.IsActive).SingleAsync()));
        Assert.Equal(HttpStatusCode.OK, (await studentClient.GetAsync("/User/me")).StatusCode);
        Assert.Equal(student.UserId, (await Owned.UploadRowAsync(api, key)).OwnerUserId);
    }

    [Fact]
    public async Task Trainer_and_administrator_comments_also_protect_the_account_on_every_endpoint()
    {
        var adminUser = await api.Data.CreateUserAsync(Role.Admin);
        var admin = await api.Data.ClientForAsync(adminUser);
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var problemId = await api.Data.CreateProblemAsync(trainer);
        await CommentIdAsync(await CommentAsync(await api.Data.ClientForAsync(trainer), problemId, "explanation"));
        var otherAdmin = await api.Data.CreateUserAsync(Role.Admin);
        await CommentIdAsync(await CommentAsync(await api.Data.ClientForAsync(otherAdmin), problemId, "moderation note"));

        var trainerBefore = await SnapshotAsync(trainer.UserId);
        await AssertRefusedAsync(await admin.DeleteAsync($"/Trainer/{trainer.TrainerId}"), "/Trainer");
        await AssertRefusedAsync(await admin.DeleteAsync($"/User/{trainer.UserId}"), "/User trainer");
        Assert.Equal(trainerBefore, await SnapshotAsync(trainer.UserId));
        Assert.True(await api.WithDbAsync(db => db.Problems.AnyAsync(p => p.ID == problemId && p.TrainerID == trainer.TrainerId)));

        var adminBefore = await SnapshotAsync(otherAdmin.UserId);
        await AssertRefusedAsync(await admin.DeleteAsync($"/User/{otherAdmin.UserId}"), "/User admin");
        Assert.Equal(adminBefore, await SnapshotAsync(otherAdmin.UserId));
    }

    [Fact]
    public async Task Accounts_without_protected_history_are_deleted_through_each_endpoint_uploads_and_gallery_do_not_block()
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));

        var viaUser = await api.Data.CreateUserAsync(Role.Student);
        var key = await Media.FileKeyAsync(await api.Data.ClientForAsync(viaUser));
        var viaStudent = await api.Data.CreateUserAsync(Role.Student);
        // A trainer who owns groups, contests or problems is not deletable any more (owner
        // decision 2026-12-09, tested in Phase8DecisionTests); this one only has an upload.
        var viaTrainer = await api.Data.CreateUserAsync(Role.Trainer);
        var trainerKey = await Media.FileKeyAsync(await api.Data.ClientForAsync(viaTrainer));
        var galleryAdmin = await api.Data.CreateUserAsync(Role.Admin);
        var (galleryId, _) = await Owned.GalleryItemAsync(api, await api.Data.ClientForAsync(galleryAdmin), publish: true);

        Assert.Equal(HttpStatusCode.OK, (await admin.DeleteAsync($"/User/{viaUser.UserId}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.DeleteAsync($"/Student/{viaStudent.StudentId}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.DeleteAsync($"/Trainer/{viaTrainer.TrainerId}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.DeleteAsync($"/User/{galleryAdmin.UserId}")).StatusCode);

        foreach (var gone in new[] { viaUser, viaStudent, viaTrainer, galleryAdmin })
            Assert.False(await api.WithDbAsync(db => db.Users.AnyAsync(u => u.Id == gone.UserId)));
        var upload = await Owned.UploadRowAsync(api, key);
        Assert.Null(upload.OwnerUserId);
        Assert.Equal(viaUser.UserId, upload.UploadedByUserId);
        var trainerUpload = await Owned.UploadRowAsync(api, trainerKey);
        Assert.Null(trainerUpload.OwnerUserId);
        Assert.Equal(viaTrainer.UserId, trainerUpload.UploadedByUserId);
        var gallery = await Owned.GalleryRowAsync(api, galleryId);
        Assert.True(gallery.IsPublished);
        Assert.Equal(galleryAdmin.UserId, gallery.AddedByUserId);
    }

    [Fact]
    public async Task Unauthorized_self_and_last_administrator_deletions_are_refused_and_change_nothing()
    {
        var target = await api.Data.CreateUserAsync(Role.Student);
        var before = await SnapshotAsync(target.UserId);
        var trainer = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Trainer));
        var student = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));
        foreach (var (client, expected) in new[] { (trainer, HttpStatusCode.Forbidden), (student, HttpStatusCode.Forbidden), (api.Data.AnonymousClient(), HttpStatusCode.Unauthorized) })
        {
            Assert.Equal(expected, (await client.DeleteAsync($"/User/{target.UserId}")).StatusCode);
            Assert.Equal(expected, (await client.DeleteAsync($"/Student/{target.StudentId}")).StatusCode);
        }
        Assert.Equal(before, await SnapshotAsync(target.UserId));

        var adminUser = await api.Data.CreateUserAsync(Role.Admin);
        var admin = await api.Data.ClientForAsync(adminUser);
        Assert.Equal("CANNOT_DELETE_SELF", await (await admin.DeleteAsync($"/User/{adminUser.UserId}")).ErrorCodeAsync());
        Assert.True(await api.WithDbAsync(db => db.Users.AnyAsync(u => u.Id == adminUser.UserId)));
    }

    [Fact]
    public async Task Deactivation_remains_a_separate_explicit_operation_and_keeps_the_refusal()
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        await api.Data.CreateGroupAsync(trainer, student);

        await AssertRefusedAsync(await admin.DeleteAsync($"/User/{student.UserId}"), "before");
        Assert.True(await api.WithDbAsync(db => db.Users.Where(u => u.Id == student.UserId).Select(u => u.IsActive).SingleAsync()));

        var row = await api.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == student.UserId));
        var payload = new Dictionary<string, object?> { ["firstName"] = row.FirstName, ["lastName"] = row.LastName, ["email"] = row.Email, ["userName"] = row.UserName, ["phoneNumber"] = row.PhoneNumber, ["profileImageUrl"] = "", ["isActive"] = false };
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/User/{student.UserId}", payload)).StatusCode);
        var before = await SnapshotAsync(student.UserId);
        await AssertRefusedAsync(await admin.DeleteAsync($"/User/{student.UserId}"), "after deactivation");
        Assert.Equal(before, await SnapshotAsync(student.UserId));
        Assert.Equal(1, await api.WithDbAsync(db => db.GroupStudents.CountAsync(g => g.StudentId == student.StudentId)));
    }

    [Fact]
    public async Task Comment_creation_racing_the_deletion_is_either_kept_with_the_account_or_refused_never_erased()
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var problemId = await api.Data.CreateProblemAsync(trainer);
        for (var round = 0; round < 3; round++)
        {
            var student = await api.Data.CreateUserAsync(Role.Student);
            var client = await api.Data.ClientForAsync(student);
            var comment = CommentAsync(client, problemId, "racing");
            var delete = admin.DeleteAsync($"/User/{student.UserId}");
            await Task.WhenAll(comment, delete);

            Assert.True((int)(await comment).StatusCode < 500, $"comment {(int)(await comment).StatusCode}");
            Assert.True((int)(await delete).StatusCode < 500, $"delete {(int)(await delete).StatusCode}");
            var stored = await api.WithDbAsync(db => db.ProblemComments.CountAsync(c => c.UserId == student.UserId));
            var exists = await api.WithDbAsync(db => db.Users.AnyAsync(u => u.Id == student.UserId));
            if ((await comment).IsSuccessStatusCode)
            {
                Assert.True(exists);
                Assert.Equal(1, stored);
                Assert.Equal("ACCOUNT_HAS_HISTORY", await (await delete).ErrorCodeAsync());
            }
            else
            {
                Assert.Equal(HttpStatusCode.Unauthorized, (await comment).StatusCode);
                Assert.False(exists);
                Assert.Equal(0, stored);
            }
        }
    }

    [Fact]
    public async Task Group_membership_racing_the_deletion_is_either_kept_with_the_account_or_reported_missing()
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var trainerClient = await api.Data.ClientForAsync(trainer);
        for (var round = 0; round < 3; round++)
        {
            var groupId = await api.Data.CreateGroupAsync(trainer);
            var student = await api.Data.CreateUserAsync(Role.Student);
            var add = trainerClient.PostAsJsonAsync($"/Group/{groupId}/students", new { studentIds = new[] { student.StudentId } });
            var delete = admin.DeleteAsync($"/User/{student.UserId}");
            await Task.WhenAll(add, delete);

            Assert.True((int)(await add).StatusCode < 500, $"add {(int)(await add).StatusCode}");
            Assert.True((int)(await delete).StatusCode < 500, $"delete {(int)(await delete).StatusCode}");
            var member = await api.WithDbAsync(db => db.GroupStudents.CountAsync(g => g.GroupId == groupId && g.StudentId == student.StudentId));
            var exists = await api.WithDbAsync(db => db.Users.AnyAsync(u => u.Id == student.UserId));
            if (member == 1)
            {
                Assert.True(exists);
                Assert.Equal("ACCOUNT_HAS_HISTORY", await (await delete).ErrorCodeAsync());
            }
            else
            {
                Assert.False(exists);
                Assert.Equal(HttpStatusCode.OK, (await delete).StatusCode);
            }
        }
    }
}

/// <summary>
/// AWS-D6: with the production policy, direct uploads are unavailable whatever the provider
/// or configuration: no link is issued, no pending direct upload is completed, nothing is
/// stored; uploads through the application keep working.
/// </summary>
public class DirectUploadFailClosedTests
{
    private sealed class VerifiedS3Factory : PmoApiFactory
    {
        protected override IDictionary<string, string?> Overrides => new Dictionary<string, string?>
        {
            ["Media:Provider"] = "S3",
            ["Media:S3PrivatePrefixVerified"] = "true",
            ["AWS:AccessKey"] = "test-access",
            ["AWS:SecretKey"] = "test-secret",
            ["AWS:BucketName"] = "test-bucket",
            ["AWS:Region"] = "eu-north-1",
            // Plausible switches an operator might try: none of them exists or has any effect.
            ["Media:DirectUploadsEnabled"] = "true",
            ["Media:EnableDirectUploads"] = "true",
            ["Media:DirectUploadMinutes"] = "10",
        };
    }

    private static async Task<(VerifiedS3Factory Factory, TestData Data, HttpClient Admin, TestUser AdminUser)> StartAsync()
    {
        var factory = new VerifiedS3Factory();
        using (var scope = factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
        var data = new TestData(factory);
        var adminUser = await data.CreateUserAsync(Role.Admin);
        return (factory, data, await data.ClientForAsync(adminUser), adminUser);
    }

    [Fact]
    public async Task No_direct_upload_link_is_issued_and_nothing_is_recorded()
    {
        var (factory, _, admin, _) = await StartAsync();
        try
        {
            foreach (var (type, category) in new[] { ("image/png", MediaCategory.GalleryImage), ("video/mp4", MediaCategory.GalleryVideo) })
            {
                var response = await admin.PostAsJsonAsync("/Gallery/upload-url", new { fileName = "x", contentType = type, size = 100, category = (int)category });
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
                Assert.Equal("GALLERY_DIRECT_UPLOAD_DISABLED", await response.ErrorCodeAsync());
                var body = await response.Content.ReadAsStringAsync();
                Assert.DoesNotContain("https://", body);
                Assert.DoesNotContain("staging", body);
            }
            Assert.Empty(factory.S3.UploadLinks);
            using var scope = factory.Services.CreateScope();
            Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<AppDbContext>().Uploads.CountAsync());
        }
        finally
        {
            factory.Dispose();
            factory.Database.Drop();
        }
    }

    [Fact]
    public async Task A_pending_direct_upload_is_never_completed_and_its_staging_object_is_never_read()
    {
        var (factory, _, admin, adminUser) = await StartAsync();
        try
        {
            // A link issued before direct uploads were disabled, and an object uploaded through it.
            var id = Guid.NewGuid();
            var finalKey = $"private/media/gallery/2026/12/{id:N}.png";
            var stagingKey = $"private/media/staging/{id:N}.png";
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.Uploads.Add(new MediaUpload
                {
                    Id = id, OwnerUserId = adminUser.UserId, UploadedByUserId = adminUser.UserId, Provider = MediaProvider.S3,
                    StorageKey = finalKey, Purpose = MediaPurpose.Gallery, ContentType = "image/png", SizeBytes = 100,
                    CreatedAt = factory.Clock.UtcNow,
                });
                await db.SaveChangesAsync();
            }
            factory.S3.Objects[stagingKey] = (TestImages.Png(), "image/png");
            var reads = 0;
            factory.S3.AfterRead = _ => Interlocked.Increment(ref reads);

            var response = await admin.PostAsJsonAsync("/Gallery/upload-media",
                new { fileKey = id.ToString("N"), title = "t", category = (int)MediaCategory.GalleryImage, refType = "Event" });
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal("GALLERY_DIRECT_UPLOAD_DISABLED", await response.ErrorCodeAsync());
            Assert.Equal(0, reads);
            Assert.False(factory.S3.Objects.ContainsKey(finalKey));
            Assert.True(factory.S3.Objects.ContainsKey(stagingKey));           // retained, never deleted (AWS-D7)

            using var check = factory.Services.CreateScope();
            var context = check.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await context.Uploads.AsNoTracking().SingleAsync(u => u.Id == id);
            Assert.Null(row.VerifiedAt);
            Assert.Null(row.AttachedKind);
            Assert.Equal(0, await context.Gallery.CountAsync());
        }
        finally
        {
            factory.Dispose();
            factory.Database.Drop();
        }
    }

    [Fact]
    public async Task Retention_report_distinguishes_pending_expired_staging_and_finalized_objects_and_changes_nothing()
    {
        var (factory, _, admin, adminUser) = await StartAsync();
        try
        {
            var mediated = await Media.FileKeyAsync(admin, "/Gallery/upload");          // finalized, no staging object
            var pending = Guid.NewGuid();
            var expired = Guid.NewGuid();
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                foreach (var (id, age) in new[] { (pending, TimeSpan.FromMinutes(1)), (expired, TimeSpan.FromHours(2)) })
                    db.Uploads.Add(new MediaUpload
                    {
                        Id = id, OwnerUserId = adminUser.UserId, UploadedByUserId = adminUser.UserId, Provider = MediaProvider.S3,
                        StorageKey = $"private/media/gallery/2026/12/{id:N}.png", Purpose = MediaPurpose.Gallery,
                        ContentType = "image/png", SizeBytes = 100, CreatedAt = factory.Clock.UtcNow - age,
                    });
                await db.SaveChangesAsync();
            }
            factory.S3.Objects[$"private/media/staging/{expired:N}.png"] = (TestImages.Png(), "image/png");   // uploaded, never completed
            var objectsBefore = factory.S3.Objects.Keys.OrderBy(k => k).ToList();

            var report = await admin.GetAsync("/api/Media/reports/orphans?checkStorage=true");
            Assert.Equal(HttpStatusCode.OK, report.StatusCode);
            var body = await report.ReadJsonAsync();
            Assert.Equal(1, body.GetProperty("pendingDirectUploads").GetProperty("count").GetInt32());
            Assert.Equal(pending, body.GetProperty("pendingDirectUploads").GetProperty("uploadIds")[0].GetGuid());
            Assert.Equal(1, body.GetProperty("expiredUnverifiedUploads").GetProperty("count").GetInt32());
            Assert.Equal(expired, body.GetProperty("expiredUnverifiedUploads").GetProperty("uploadIds")[0].GetGuid());
            var objects = body.GetProperty("storageObjects");
            Assert.Equal(1, objects.GetProperty("finalizedExpected").GetInt32());
            Assert.Equal(2, objects.GetProperty("stagingExpected").GetInt32());
            Assert.Equal(1, objects.GetProperty("staging").GetProperty("present").GetInt32());
            Assert.Equal(1, objects.GetProperty("staging").GetProperty("absent").GetInt32());
            Assert.Contains("not an inventory", objects.GetProperty("description").GetString());
            var text = await report.Content.ReadAsStringAsync();
            Assert.DoesNotContain("private/media", text);                              // no storage keys or links
            Assert.DoesNotContain(FakeS3Service.BaseUrl, text);

            Assert.Equal(objectsBefore, factory.S3.Objects.Keys.OrderBy(k => k).ToList());   // report only, nothing deleted
            Assert.NotNull(mediated);
        }
        finally
        {
            factory.Dispose();
            factory.Database.Drop();
        }
    }

    [Fact]
    public async Task Uploads_through_the_application_keep_working_with_the_S3_provider()
    {
        var (factory, _, admin, _) = await StartAsync();
        try
        {
            var key = await Media.FileKeyAsync(admin, "/Gallery/upload");
            var added = await admin.PostAsJsonAsync("/Gallery/upload-media",
                new { fileKey = key, title = "t", category = (int)MediaCategory.GalleryImage, refType = "Event" });
            Assert.Equal(HttpStatusCode.OK, added.StatusCode);
            Assert.Empty(factory.S3.UploadLinks);
            Assert.Contains(factory.S3.Objects.Keys, k => k.StartsWith("private/media/gallery/") && k.Contains(key));
        }
        finally
        {
            factory.Dispose();
            factory.Database.Drop();
        }
    }
}

/// <summary>AWS-D6 with the default (local) provider: the same stable refusal.</summary>
[Collection(ApiCollection.Name)]
public class DirectUploadLocalProviderTests(ApiFixture api)
{
    [Fact]
    public async Task Direct_upload_is_unavailable_with_the_local_provider_too()
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var response = await admin.PostAsJsonAsync("/Gallery/upload-url",
            new { fileName = "a.png", contentType = "image/png", size = 100, category = (int)MediaCategory.GalleryImage });
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("GALLERY_DIRECT_UPLOAD_DISABLED", await response.ErrorCodeAsync());
    }
}
