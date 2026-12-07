using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MIO.Core.Entities;
using MIO.Core.Enums;
using MIO.Core.Settings;
using MIO.Infrastructure;
using MIO.Infrastructure.Media;
using MIO2.Core.Entities;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>
/// P5-Fix §6 — cheap refusals before the body is read, and the authoritative quota and account
/// checks at the end, under concurrency. Each test has its own disposable database.
/// </summary>
public class CorrectiveUploadOrderTests
{
    private sealed class LowQuotaFactory : PmoApiFactory
    {
        protected override IDictionary<string, string?> Overrides => new Dictionary<string, string?>
        {
            ["Media:UploadsPerHour"] = "3",
            ["Media:UploadsPerDay"] = "5",
        };
    }

    private const int Repetitions = 25;

    private static async Task<(LowQuotaFactory Factory, TestData Data)> StartAsync()
    {
        var factory = new LowQuotaFactory();
        TestDatabase.EnsureSafe(factory.Database.ConnectionString);
        using (var scope = factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
        return (factory, new TestData(factory));
    }

    private static void Stop(LowQuotaFactory factory)
    {
        factory.Dispose();
        factory.Database.Drop();
    }

    private static async Task<T> Db<T>(PmoApiFactory factory, Func<AppDbContext, Task<T>> action)
    {
        using var scope = factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private static int Files(PmoApiFactory factory) =>
        Directory.Exists(factory.MediaRoot) ? Directory.EnumerateFiles(factory.MediaRoot, "*", SearchOption.AllDirectories).Count() : 0;

    private static Task SeedStoredAsync(PmoApiFactory factory, int userId, int count) => Db(factory, async db =>
    {
        for (var i = 0; i < count; i++)
            db.Uploads.Add(new MediaUpload
            {
                Id = Guid.NewGuid(), OwnerUserId = userId, UploadedByUserId = userId, Provider = MediaProvider.Local,
                StorageKey = $"content/seeded/{Guid.NewGuid():N}.png", Purpose = MediaPurpose.Content,
                ContentType = "image/png", SizeBytes = 10, CreatedAt = factory.Clock.UtcNow.AddMinutes(-5),
                VerifiedAt = factory.Clock.UtcNow.AddMinutes(-5),
            });
        return await db.SaveChangesAsync();
    });

    private static async Task<HttpResponseMessage> SetActiveAsync(PmoApiFactory factory, HttpClient admin, int userId, bool active)
    {
        var row = await Db(factory, db => db.Users.AsNoTracking().SingleAsync(u => u.Id == userId));
        return await admin.PutAsJsonAsync($"/User/{userId}", new Dictionary<string, object?>
        {
            ["firstName"] = row.FirstName, ["lastName"] = row.LastName, ["email"] = row.Email, ["userName"] = row.UserName,
            ["phoneNumber"] = row.PhoneNumber, ["profileImageUrl"] = row.ProfileImageUrl, ["isActive"] = active,
        });
    }

    /// <summary>
    /// Declared length over 5 MB plus the 64 KB multipart allowance: refused before anything else.
    /// (A file just over 5 MB fits the allowance; it is read with a hard cap and refused then, and
    /// that read counts as an attempt.)
    /// </summary>
    private static byte[] Oversized()
    {
        var big = new byte[6 * 1024 * 1024];
        TestImages.Png().CopyTo(big, 0);
        return big;
    }

    [Fact]
    public async Task An_exhausted_stored_quota_is_refused_before_the_body_is_inspected_and_nothing_is_stored()
    {
        var (factory, data) = await StartAsync();
        try
        {
            var user = await data.CreateUserAsync(Role.Student);
            await SeedStoredAsync(factory, user.UserId, 3);                 // stored quota full; the in-memory limiter knows nothing
            var client = await data.ClientForAsync(user);
            var files = Files(factory);

            foreach (var route in new[] { Media.ContentRoute, Media.ProfileRoute, "/api/Media/images?purpose=content" })
            {
                var garbage = await Media.UploadAsync(client, "definitely not an image"u8.ToArray(), "a.png", "image/png", route);
                Assert.Equal(HttpStatusCode.TooManyRequests, garbage.StatusCode);              // before: 400 INVALID_IMAGE
                Assert.Equal("UPLOAD_RATE_LIMITED", await garbage.ErrorCodeAsync());
            }
            var adminUser = await data.CreateUserAsync(Role.Admin);
            var admin = await data.ClientForAsync(adminUser);
            await SeedStoredAsync(factory, adminUser.UserId, 3);
            var gallery = await Media.UploadAsync(admin, "nope"u8.ToArray(), "a.png", "image/png", "/Gallery/upload");
            Assert.Equal(HttpStatusCode.TooManyRequests, gallery.StatusCode);

            Assert.Equal(3, await Db(factory, db => db.Uploads.CountAsync(u => u.OwnerUserId == user.UserId)));
            Assert.Equal(files, Files(factory));
        }
        finally { Stop(factory); }
    }

    [Fact]
    public async Task Requests_refused_by_size_role_or_authentication_do_not_use_up_upload_attempts()
    {
        var (factory, data) = await StartAsync();
        try
        {
            var user = await data.CreateUserAsync(Role.Student);
            var client = await data.ClientForAsync(user);
            for (var i = 0; i < 4; i++)
            {
                var big = await Media.UploadAsync(client, Oversized());
                Assert.Equal(HttpStatusCode.RequestEntityTooLarge, big.StatusCode);
                Assert.Equal("FILE_TOO_LARGE", await big.ErrorCodeAsync());
                Assert.Equal(HttpStatusCode.Forbidden, (await Media.UploadAsync(client, TestImages.Png(), route: "/Gallery/upload")).StatusCode);
            }
            Assert.Equal(HttpStatusCode.Unauthorized, (await Media.UploadAsync(data.AnonymousClient(), TestImages.Png())).StatusCode);

            for (var i = 0; i < 3; i++)                                                            // the whole hourly allowance is left
                Assert.Equal(HttpStatusCode.OK, (await Media.UploadAsync(client, TestImages.Png())).StatusCode);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await Media.UploadAsync(client, TestImages.Png())).StatusCode);
        }
        finally { Stop(factory); }
    }

    [Fact]
    public async Task A_deactivated_account_is_refused_before_its_body_is_read()
    {
        var (factory, data) = await StartAsync();
        try
        {
            var user = await data.CreateUserAsync(Role.Student);
            var client = await data.ClientForAsync(user);
            var admin = await data.ClientForAsync(await data.CreateUserAsync(Role.Admin));
            Assert.True((await SetActiveAsync(factory, admin, user.UserId, false)).IsSuccessStatusCode);
            var files = Files(factory);

            var response = await Media.UploadAsync(client, "garbage"u8.ToArray(), "a.png", "image/png");

            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal(files, Files(factory));
            Assert.Equal(0, await Db(factory, db => db.Uploads.CountAsync(u => u.OwnerUserId == user.UserId)));
        }
        finally { Stop(factory); }
    }

    [Fact]
    public async Task Simultaneous_uploads_against_the_last_quota_slot_store_exactly_one_file_and_one_row()
    {
        var (factory, data) = await StartAsync();
        try
        {
            for (var run = 0; run < Repetitions; run++)
            {
                var user = await data.CreateUserAsync(Role.Student);
                await SeedStoredAsync(factory, user.UserId, 2);                     // one slot left of 3 per hour
                var client = await data.ClientForAsync(user);
                var (files, rows) = (Files(factory), await Db(factory, db => db.Uploads.CountAsync()));

                var responses = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Task.Run(() => Media.UploadAsync(client, TestImages.Png()))));

                Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
                Assert.Equal(2, responses.Count(r => r.StatusCode == HttpStatusCode.TooManyRequests));
                Assert.Equal(3, await Db(factory, db => db.Uploads.CountAsync(u => u.OwnerUserId == user.UserId)));
                Assert.Equal(files + 1, Files(factory));                                     // no file for a refused request
                Assert.Equal(rows + 1, await Db(factory, db => db.Uploads.CountAsync()));
            }
        }
        finally { Stop(factory); }
    }

    [Fact]
    public async Task Deactivation_racing_an_upload_either_lets_it_finish_first_or_refuses_it_with_nothing_stored()
    {
        var (factory, data) = await StartAsync();
        try
        {
            var admin = await data.ClientForAsync(await data.CreateUserAsync(Role.Admin));
            var outcomes = new Dictionary<HttpStatusCode, int>();
            for (var run = 0; run < Repetitions; run++)
            {
                var user = await data.CreateUserAsync(Role.Student);
                var client = await data.ClientForAsync(user);
                var (files, rows) = (Files(factory), await Db(factory, db => db.Uploads.CountAsync()));

                var upload = Task.Run(() => Media.UploadAsync(client, TestImages.Png()));
                var deactivate = Task.Run(() => SetActiveAsync(factory, admin, user.UserId, false));
                var (u, d) = (await upload, await deactivate);

                Assert.True(d.IsSuccessStatusCode, $"deactivation answered {(int)d.StatusCode}");
                Assert.True(u.StatusCode is HttpStatusCode.OK or HttpStatusCode.Unauthorized, $"upload answered {(int)u.StatusCode}");
                outcomes[u.StatusCode] = outcomes.GetValueOrDefault(u.StatusCode) + 1;
                var stored = u.StatusCode == HttpStatusCode.OK ? 1 : 0;
                Assert.Equal(rows + stored, await Db(factory, db => db.Uploads.CountAsync()));
                Assert.Equal(files + stored, Files(factory));
                Assert.False(await Db(factory, db => db.Users.Where(x => x.Id == user.UserId).Select(x => x.IsActive).SingleAsync()));
                // After the deactivation has committed, no further upload gets through.
                Assert.Equal(HttpStatusCode.Unauthorized, (await Media.UploadAsync(client, TestImages.Png())).StatusCode);
            }
            Assert.Equal(Repetitions, outcomes.Values.Sum());
        }
        finally { Stop(factory); }
    }

    [Fact]
    public async Task A_deactivation_waits_for_an_upload_that_has_passed_its_final_account_check()
    {
        var (factory, data) = await StartAsync();
        try
        {
            var admin = await data.ClientForAsync(await data.CreateUserAsync(Role.Admin));
            var user = await data.CreateUserAsync(Role.Student);

            Task<HttpResponseMessage> deactivation;
            using (var scope = factory.Services.CreateScope())
            {
                // The upload's final step, held open: the account check inside its transaction.
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var media = scope.ServiceProvider.GetRequiredService<MediaService>();
                await using var transaction = await db.Database.BeginTransactionAsync();
                await media.EnsureActiveOwnerAsync(user.UserId);

                deactivation = Task.Run(() => SetActiveAsync(factory, admin, user.UserId, false));
                Assert.NotSame(deactivation, await Task.WhenAny(deactivation, Task.Delay(TimeSpan.FromSeconds(2))));   // blocked

                await transaction.CommitAsync();                                                  // the "upload" commits
            }
            Assert.True((await deactivation).IsSuccessStatusCode);                               // then the deactivation proceeds

            using var after = factory.Services.CreateScope();
            var error = await Assert.ThrowsAsync<AppException>(() => after.ServiceProvider.GetRequiredService<MediaService>().EnsureActiveOwnerAsync(user.UserId));
            Assert.Equal("SESSION_REVOKED", error.ErrorCode);
        }
        finally { Stop(factory); }
    }

    [Fact]
    public async Task Account_deletion_racing_an_upload_never_leaves_a_file_without_a_record_or_a_server_error()
    {
        var (factory, data) = await StartAsync();
        try
        {
            var admin = await data.ClientForAsync(await data.CreateUserAsync(Role.Admin));
            for (var run = 0; run < Repetitions; run++)
            {
                var user = await data.CreateUserAsync(Role.Student);
                var client = await data.ClientForAsync(user);
                var (files, rows) = (Files(factory), await Db(factory, db => db.Uploads.CountAsync()));

                var upload = Task.Run(() => Media.UploadAsync(client, TestImages.Png()));
                var delete = Task.Run(() => admin.DeleteAsync($"/User/{user.UserId}"));
                var (u, d) = (await upload, await delete);

                Assert.True(d.IsSuccessStatusCode, $"deletion answered {(int)d.StatusCode}");
                Assert.True(u.StatusCode is HttpStatusCode.OK or HttpStatusCode.Unauthorized, $"upload answered {(int)u.StatusCode}");
                var stored = u.StatusCode == HttpStatusCode.OK ? 1 : 0;
                Assert.Equal(rows + stored, await Db(factory, db => db.Uploads.CountAsync()));    // kept as an unowned record (report-only policy)
                Assert.Equal(files + stored, Files(factory));
                Assert.False(await Db(factory, db => db.Users.AnyAsync(x => x.Id == user.UserId)));
                Assert.Equal(0, await Db(factory, db => db.Uploads.CountAsync(x => x.OwnerUserId == user.UserId)));
            }
        }
        finally { Stop(factory); }
    }

    [Fact]
    public async Task A_real_jpeg_with_a_malformed_inter_scan_segment_is_refused_and_nothing_is_stored()
    {
        var (factory, data) = await StartAsync();
        try
        {
            var user = await data.CreateUserAsync(Role.Student);
            var client = await data.ClientForAsync(user);
            var image = CorrectiveJpegAndOrientationTests.Fixture("progressive.jpg");
            var (sos, _) = CorrectiveJpegAndOrientationTests.Positions(image);
            var files = Files(factory);

            var reserved = await Media.UploadAsync(client, CorrectiveJpegAndOrientationTests.Splice(image, sos[2], MetadataImages.Segment(0x50, MetadataImages.SecretBytes)), "a.jpg", "image/jpeg");
            var broken = await Media.UploadAsync(client, CorrectiveJpegAndOrientationTests.Splice(image, sos[2], [0xFF, 0xE1, 0x00, 0x01]), "a.jpg", "image/jpeg");

            foreach (var response in new[] { reserved, broken })
            {
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.Equal("INVALID_IMAGE", await response.ErrorCodeAsync());
            }
            Assert.Equal(files, Files(factory));
            Assert.Equal(0, await Db(factory, db => db.Uploads.CountAsync(u => u.OwnerUserId == user.UserId)));

            // And the same real image with metadata between its scans is stored clean.
            var planted = CorrectiveJpegAndOrientationTests.Splice(image, sos[4], MetadataImages.ExifSegment(MetadataImages.Tiff(null)), MetadataImages.Comment);
            var ok = await Media.UploadAsync(client, planted, "a.jpg", "image/jpeg");
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            var row = await Db(factory, db => db.Uploads.AsNoTracking().SingleAsync(u => u.OwnerUserId == user.UserId));
            var stored = await File.ReadAllBytesAsync(Path.Combine(factory.MediaRoot, row.StorageKey.Replace('/', Path.DirectorySeparatorChar)));
            Assert.False(MetadataImages.Contains(stored, MetadataImages.Secret));
            Assert.Equal(CorrectiveJpegAndOrientationTests.Scans(image), CorrectiveJpegAndOrientationTests.Scans(stored));
        }
        finally { Stop(factory); }
    }
}
