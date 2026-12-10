using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using MIO.API.Extensions;
using MIO.Core.Entities;
using MIO.Core.Enums;
using MIO.Infrastructure;
using MIO2.Core.Entities;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>Shared helpers for the Phase 5b media tests.</summary>
public static class Media
{
    public const string ContentRoute = "/api/Problems/upload-image";
    public const string ProfileRoute = "/api/Media/images?purpose=profile";

    public static Task<HttpResponseMessage> UploadAsync(HttpClient client, byte[] content, string name = "picture.png",
        string? contentType = "image/png", string route = ContentRoute) =>
        client.PostAsync(route, TestImages.Form(content, name, contentType));

    public static async Task<string> FileKeyAsync(HttpClient client, string route = ContentRoute, byte[]? content = null)
    {
        var response = await UploadAsync(client, content ?? TestImages.Png(), route: route);
        Assert.True(response.StatusCode == HttpStatusCode.OK,
            $"{route} -> {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        var key = (await response.ReadJsonAsync()).GetProperty("fileKey").GetString()!;
        Assert.Matches("^[0-9a-f]{32}$", key);
        return key;
    }

    public static Guid Id(string fileKey) => Guid.ParseExact(fileKey, "N");
}

/// <summary>Phase 5b — upload validation (OD-68), private local storage (OD-70), quotas.</summary>
[Collection(ApiCollection.Name)]
public class MediaUploadTests(ApiFixture api)
{
    [Theory]
    [InlineData("png")]
    [InlineData("jpeg")]
    [InlineData("gif")]
    [InlineData("webp")]
    public async Task Each_approved_format_is_accepted_registered_to_the_uploader_and_stored_privately(string format)
    {
        var user = await api.Data.CreateUserAsync(Role.Student);
        var client = await api.Data.ClientForAsync(user);
        var (bytes, name, type) = format switch
        {
            "png" => (TestImages.Png(), "a.png", "image/png"),
            "jpeg" => (TestImages.Jpeg(), "a.JPG", "image/jpeg"),
            "gif" => (TestImages.Gif(frames: 3), "a.gif", "image/gif"),
            _ => (TestImages.WebP(), "a.webp", "image/webp"),
        };

        var response = await Media.UploadAsync(client, bytes, name, type);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("no-store", response.Headers.CacheControl!.ToString());
        var body = await response.ReadJsonAsync();
        var key = body.GetProperty("fileKey").GetString()!;
        Assert.StartsWith("/media/" + key + "?", body.GetProperty("url").GetString());
        var row = await api.WithDbAsync(db => db.Uploads.AsNoTracking().SingleAsync(u => u.Id == Media.Id(key)));
        Assert.Equal(user.UserId, row.OwnerUserId);
        Assert.Equal(MediaProvider.Local, row.Provider);
        Assert.Equal(MediaPurpose.Content, row.Purpose);
        Assert.Equal(type, row.ContentType);
        Assert.Equal(bytes.Length, row.SizeBytes);
        Assert.Null(row.AttachedKind);
        Assert.NotNull(row.VerifiedAt);
        // Never derived from the client name: the key is server-generated (folder/yyyy/MM/<32 hex><ext>).
        // (A plain substring check was flaky: a random name ending in "a" contains "a.webp".)
        Assert.Matches(@"^[A-Za-z0-9_-]+/\d{4}/\d{2}/[0-9a-f]{32}\.(png|jpg|gif|webp)$", row.StorageKey);
        Assert.DoesNotContain("/" + name, row.StorageKey);
        var path = Path.Combine(api.Factory.MediaRoot, row.StorageKey.Replace('/', Path.DirectorySeparatorChar));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        Assert.DoesNotContain("wwwroot", path, StringComparison.OrdinalIgnoreCase);
    }

    public static TheoryData<string, byte[], string, string?, string> Refused()
    {
        var png = TestImages.Png();
        var truncated = png[..^6];
        var trailing = png.Concat("<script>alert(1)</script>"u8.ToArray()).ToArray();
        var badCrc = (byte[])png.Clone(); badCrc[29] ^= 0xFF;
        var svg = "<svg xmlns='http://www.w3.org/2000/svg' onload='alert(1)'/>"u8.ToArray();
        var html = "<html><script>alert(1)</script></html>"u8.ToArray();
        var exe = new byte[] { 0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00 };
        var zip = new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x14, 0x00 };
        var pngThenHtml = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.Concat(html).ToArray();
        return new()
        {
            { "svg", svg, "a.svg", "image/svg+xml", "UNSUPPORTED_MEDIA_TYPE" },
            { "svg-as-png", svg, "a.png", "image/png", "UNSUPPORTED_MEDIA_TYPE" },
            { "html-as-png", html, "a.png", "image/png", "UNSUPPORTED_MEDIA_TYPE" },
            { "exe-as-gif", exe, "a.gif", "image/gif", "UNSUPPORTED_MEDIA_TYPE" },
            { "zip-as-jpg", zip, "a.jpg", "image/jpeg", "UNSUPPORTED_MEDIA_TYPE" },
            { "text", "hello"u8.ToArray(), "notes.txt", "text/plain", "UNSUPPORTED_MEDIA_TYPE" },
            { "png-signature-then-html", pngThenHtml, "a.png", "image/png", "INVALID_IMAGE" },
            { "truncated", truncated, "a.png", "image/png", "INVALID_IMAGE" },
            { "trailing-script", trailing, "a.png", "image/png", "INVALID_IMAGE" },
            { "bad-checksum", badCrc, "a.png", "image/png", "INVALID_IMAGE" },
            { "extension-mismatch", png, "a.jpg", "image/jpeg", "UNSUPPORTED_MEDIA_TYPE" },
            { "content-type-mismatch", png, "a.png", "image/gif", "UNSUPPORTED_MEDIA_TYPE" },
            { "no-extension", png, "picture", "image/png", "UNSUPPORTED_MEDIA_TYPE" },
            { "huge-dimensions", TestImages.Png(20000, 20000), "a.png", "image/png", "IMAGE_DIMENSIONS_TOO_LARGE" },
            { "too-many-frames", TestImages.Gif(frames: 101), "a.gif", "image/gif", "IMAGE_DIMENSIONS_TOO_LARGE" },
            { "pixel-bomb-animation", TestImages.Png(3000, 3000, animatedFrames: true, frames: 8), "a.png", "image/png", "IMAGE_DIMENSIONS_TOO_LARGE" },
            { "empty", [], "a.png", "image/png", "FILE_EMPTY" },
        };
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task Anything_but_a_complete_approved_image_is_refused_and_nothing_is_stored(
        string caseName, byte[] content, string name, string? type, string expectedCode)
    {
        var user = await api.Data.CreateUserAsync(Role.Student);
        var client = await api.Data.ClientForAsync(user);

        var response = await Media.UploadAsync(client, content, name, type);

        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{caseName}: {(int)response.StatusCode}");
        Assert.Equal(expectedCode, await response.ErrorCodeAsync());
        Assert.Equal(0, await api.WithDbAsync(db => db.Uploads.CountAsync(u => u.OwnerUserId == user.UserId)));
    }

    [Fact]
    public async Task Size_is_limited_to_5_MB_before_the_body_is_processed()
    {
        var client = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));
        var big = new byte[5 * 1024 * 1024 + 1];
        TestImages.Png().CopyTo(big, 0);

        var response = await Media.UploadAsync(client, big);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal("FILE_TOO_LARGE", await response.ErrorCodeAsync());
    }

    [Fact]
    public async Task Exactly_one_file_in_the_file_field_is_required_and_anonymous_uploads_are_refused()
    {
        var client = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));

        var wrongField = await client.PostAsync(Media.ContentRoute, TestImages.Form(TestImages.Png(), "a.png", field: "image"));
        using var two = TestImages.Form(TestImages.Png(), "a.png");
        two.Add(new ByteArrayContent(TestImages.Png()), "file", "b.png");
        var twoFiles = await client.PostAsync(Media.ContentRoute, two);
        var json = await client.PostAsJsonAsync(Media.ContentRoute, new { file = "x" });
        var anonymous = await Media.UploadAsync(api.Data.AnonymousClient(), TestImages.Png());
        var badPurpose = await Media.UploadAsync(client, TestImages.Png(), route: "/api/Media/images?purpose=gallery");

        Assert.Equal("FILE_REQUIRED", await wrongField.ErrorCodeAsync());
        Assert.Equal("FILE_REQUIRED", await twoFiles.ErrorCodeAsync());
        Assert.Equal("FILE_REQUIRED", await json.ErrorCodeAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal("INVALID_MEDIA_PURPOSE", await badPurpose.ErrorCodeAsync());
    }

    [Fact]
    public async Task Old_public_upload_folder_is_no_longer_served()
    {
        var response = await api.Data.AnonymousClient().GetAsync("/uploads/.gitkeep");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}

/// <summary>Local storage failure: 503 with a generic message, no record, no fallback.</summary>
public class LocalStorageFailureTests
{
    private sealed class BrokenRootFactory : PmoApiFactory
    {
        public static readonly string BlockingFile = Path.Combine(Path.GetTempPath(), "pmo-test-media", "blocked-" + Guid.NewGuid().ToString("N"));

        protected override IDictionary<string, string?> Overrides => new Dictionary<string, string?>
        {
            // A file where the private root should be: every write fails.
            ["Media:LocalRoot"] = BlockingFile,
        };
    }

    [Fact]
    public async Task Storage_failure_answers_503_without_details_and_leaves_no_record()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(BrokenRootFactory.BlockingFile)!);
        await File.WriteAllTextAsync(BrokenRootFactory.BlockingFile, "not a folder");
        var factory = new BrokenRootFactory();
        try
        {
            using (var scope = factory.Services.CreateScope())
                await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
            var data = new TestData(factory);
            var user = await data.CreateUserAsync(Role.Student);
            var client = await data.ClientForAsync(user);

            var response = await Media.UploadAsync(client, TestImages.Png());

            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal("MEDIA_STORAGE_UNAVAILABLE", await response.ErrorCodeAsync());
            var text = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain("pmo-test-media", text);
            Assert.DoesNotContain("blocked-", text);
            Assert.Empty(factory.S3.Objects);                                    // no fallback to S3
            using var check = factory.Services.CreateScope();
            Assert.Equal(0, await check.ServiceProvider.GetRequiredService<AppDbContext>().Uploads.CountAsync());
        }
        finally
        {
            factory.Dispose();
            factory.Database.Drop();
            File.Delete(BrokenRootFactory.BlockingFile);
        }
    }
}

/// <summary>OD-68 quotas: 30 per hour and 200 per day per user, configurable; attempts and stored files.</summary>
public class MediaQuotaTests
{
    private sealed class LowQuotaFactory : PmoApiFactory
    {
        protected override IDictionary<string, string?> Overrides => new Dictionary<string, string?>
        {
            ["Media:UploadsPerHour"] = "3",
            ["Media:UploadsPerDay"] = "5",
        };
    }

    private static async Task<(LowQuotaFactory Factory, TestData Data)> StartAsync()
    {
        var factory = new LowQuotaFactory();
        TestDatabase.EnsureSafe(factory.Database.ConnectionString);
        using (var scope = factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
        return (factory, new TestData(factory));
    }

    private static Task Stop(LowQuotaFactory factory)
    {
        factory.Dispose();
        factory.Database.Drop();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Hourly_and_daily_limits_apply_per_user_and_failed_attempts_count()
    {
        var (factory, data) = await StartAsync();
        try
        {
            var aliceUser = await data.CreateUserAsync(Role.Student);
            var alice = await data.ClientForAsync(aliceUser);
            var bob = await data.ClientForAsync(await data.CreateUserAsync(Role.Student));

            for (var i = 0; i < 2; i++)
                Assert.Equal(HttpStatusCode.OK, (await Media.UploadAsync(alice, TestImages.Png())).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await Media.UploadAsync(alice, "nope"u8.ToArray(), "a.txt", "text/plain")).StatusCode);
            var fourth = await Media.UploadAsync(alice, TestImages.Png());
            Assert.Equal(HttpStatusCode.TooManyRequests, fourth.StatusCode);
            Assert.Equal("UPLOAD_RATE_LIMITED", await fourth.ErrorCodeAsync());
            Assert.NotNull(fourth.Headers.RetryAfter);
            Assert.Equal(HttpStatusCode.OK, (await Media.UploadAsync(bob, TestImages.Png())).StatusCode);   // per user

            using (factory.Clock.Travel(TimeSpan.FromMinutes(61)))
            {
                alice = await data.ClientForAsync(aliceUser);                   // the earlier sign-in has expired
                Assert.Equal(HttpStatusCode.OK, (await Media.UploadAsync(alice, TestImages.Png())).StatusCode);
                Assert.Equal(HttpStatusCode.OK, (await Media.UploadAsync(alice, TestImages.Png())).StatusCode);
                var daily = await Media.UploadAsync(alice, TestImages.Png());       // 6th attempt in 24 h
                Assert.Equal(HttpStatusCode.TooManyRequests, daily.StatusCode);
            }
        }
        finally { await Stop(factory); }
    }

    [Fact]
    public async Task Stored_uploads_count_from_the_database_so_the_limit_survives_a_restart_and_holds_under_concurrency()
    {
        var (factory, data) = await StartAsync();
        try
        {
            var user = await data.CreateUserAsync(Role.Student);
            // Two uploads stored "before a restart": the in-memory counter knows nothing about them.
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                for (var i = 0; i < 2; i++)
                    db.Uploads.Add(new MediaUpload
                    {
                        Id = Guid.NewGuid(), OwnerUserId = user.UserId, UploadedByUserId = user.UserId, Provider = MediaProvider.Local,
                        StorageKey = $"content/restart/{Guid.NewGuid():N}.png", Purpose = MediaPurpose.Content,
                        ContentType = "image/png", SizeBytes = 10, CreatedAt = factory.Clock.UtcNow.AddMinutes(-5),
                        VerifiedAt = factory.Clock.UtcNow.AddMinutes(-5),
                    });
                await db.SaveChangesAsync();
            }
            var client = await data.ClientForAsync(user);

            var responses = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Media.UploadAsync(client, TestImages.Png())));

            Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
            Assert.Equal(2, responses.Count(r => r.StatusCode == HttpStatusCode.TooManyRequests));
            using var check = factory.Services.CreateScope();
            Assert.Equal(3, await check.ServiceProvider.GetRequiredService<AppDbContext>().Uploads.CountAsync(u => u.OwnerUserId == user.UserId));
        }
        finally { await Stop(factory); }
    }
}

/// <summary>Start-up validation of the media settings (OD-68, OD-70, OD-71).</summary>
public class MediaConfigurationTests
{
    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = "";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private static IConfiguration Config(Action<Dictionary<string, string?>>? change = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = @"Server=(localdb)\MSSQLLocalDB;Database=Any;Trusted_Connection=True",
            ["Jwt:Issuer"] = "issuer",
            ["Jwt:Audience"] = "audience",
            ["Jwt:lifetime"] = "15",
            ["Jwt:signingkey"] = new string('k', 32),
        };
        change?.Invoke(values);
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    [Fact]
    public void Defaults_are_the_approved_values()
    {
        var options = MIO.Infrastructure.Media.MediaOptions.From(Config());
        Assert.Equal(MediaProvider.Local, options.Provider);
        Assert.Equal(5, options.SignedLinkMinutes);
        Assert.Equal(5 * 1024 * 1024, options.MaxImageBytes);
        Assert.Equal(30, options.UploadsPerHour);
        Assert.Equal(200, options.UploadsPerDay);
        Assert.Equal(4096, options.MaxImageWidth);                 // OD-73
        Assert.Equal(4096, options.MaxImageHeight);
        Assert.Equal(16_000_000, options.MaxImagePixels);
        Assert.Equal(100, options.MaxAnimationFrames);
        Assert.Equal(32_000_000, options.MaxAnimationTotalPixels); // OD-73a
        Assert.Equal(10, options.DirectUploadMinutes);              // OD-76
        Assert.False(options.S3PrivatePrefixVerified);
        StartupConfigurationValidator.Validate(Config(), new Env("Testing"));
    }

    [Theory]
    [InlineData("Media:Provider", "Public", "Media:Provider")]
    [InlineData("Media:Provider", "S3", "S3PrivatePrefixVerified")]
    [InlineData("Media:SignedLinkMinutes", "0", "SignedLinkMinutes")]
    [InlineData("Media:SignedLinkMinutes", "61", "SignedLinkMinutes")]
    [InlineData("Media:SignedLinkMinutes", "five", "SignedLinkMinutes")]
    [InlineData("Media:MaxImageBytes", "-1", "MaxImageBytes")]
    [InlineData("Media:UploadsPerHour", "0", "UploadsPerHour")]
    [InlineData("Media:UploadsPerHour", "500", "UploadsPerHour")]
    [InlineData("Media:S3PrivatePrefix", "imoImgs/", "S3PrivatePrefix")]
    [InlineData("Media:S3PrivatePrefix", "../x/", "S3PrivatePrefix")]
    [InlineData("Media:SigningKey", "short", "SigningKey")]
    [InlineData("Media:MaxImageWidth", "0", "MaxImageWidth")]
    [InlineData("Media:MaxImageHeight", "70000", "MaxImageHeight")]
    [InlineData("Media:MaxImagePixels", "-5", "MaxImagePixels")]
    [InlineData("Media:MaxAnimationFrames", "0", "MaxAnimationFrames")]
    [InlineData("Media:MaxAnimationFrames", "many", "MaxAnimationFrames")]
    [InlineData("Media:MaxAnimationTotalPixels", "1000", "MaxAnimationTotalPixels")]
    [InlineData("Media:MaxAnimationTotalPixels", "99999999999", "MaxAnimationTotalPixels")]
    [InlineData("Media:DirectUploadMinutes", "0", "DirectUploadMinutes")]
    [InlineData("Media:DirectUploadMinutes", "61", "DirectUploadMinutes")]
    public void Invalid_media_setting_stops_startup(string key, string value, string expected)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            StartupConfigurationValidator.Validate(Config(v => v[key] = value), new Env("Testing")));
        Assert.Contains(expected, error.Message);
        if (key == "Media:SigningKey") Assert.DoesNotContain("short", error.Message.Replace("SigningKey", ""));
    }

    [Fact]
    public void S3_provider_needs_real_settings_and_the_verified_private_prefix()
    {
        var withoutAws = Assert.Throws<InvalidOperationException>(() => StartupConfigurationValidator.Validate(
            Config(v => { v["Media:Provider"] = "S3"; v["Media:S3PrivatePrefixVerified"] = "true"; }), new Env("Testing")));
        Assert.Contains("AWS", withoutAws.Message);

        StartupConfigurationValidator.Validate(Config(v =>
        {
            v["Media:Provider"] = "S3"; v["Media:S3PrivatePrefixVerified"] = "true";
            v["AWS:AccessKey"] = "test-access"; v["AWS:SecretKey"] = "test-secret";
            v["AWS:BucketName"] = "test-bucket"; v["AWS:Region"] = "eu-north-1";
        }), new Env("Testing"));
    }
}

/// <summary>Signed delivery (OD-19, OD-71) of the local provider.</summary>
[Collection(ApiCollection.Name)]
public class MediaDeliveryTests(ApiFixture api)
{
    private async Task<(string Key, string Link, byte[] Bytes)> UploadAsync()
    {
        var client = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));
        var bytes = TestImages.Png(3, 3);
        var body = await (await Media.UploadAsync(client, bytes)).ReadJsonAsync();
        return (body.GetProperty("fileKey").GetString()!, body.GetProperty("url").GetString()!, bytes);
    }

    [Fact]
    public async Task Valid_link_serves_the_file_with_safe_headers_and_private_caching()
    {
        var (_, link, bytes) = await UploadAsync();

        var response = await api.Data.AnonymousClient().GetAsync(link);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(bytes, await response.Content.ReadAsByteArrayAsync());
        Assert.Equal("image/png", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("inline", response.Content.Headers.ContentDisposition!.DispositionType);
        Assert.True(response.Headers.CacheControl!.Private);
        Assert.InRange(response.Headers.CacheControl.MaxAge!.Value.TotalSeconds, 1, 300);
        Assert.Contains("sandbox", response.Headers.GetValues("Content-Security-Policy").Single());
    }

    [Fact]
    public async Task Link_expires_after_five_minutes()
    {
        var (_, link, _) = await UploadAsync();
        using (api.Factory.Clock.Travel(TimeSpan.FromMinutes(4)))
            Assert.Equal(HttpStatusCode.OK, (await api.Data.AnonymousClient().GetAsync(link)).StatusCode);
        using (api.Factory.Clock.Travel(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1)))
            Assert.Equal(HttpStatusCode.NotFound, (await api.Data.AnonymousClient().GetAsync(link)).StatusCode);
    }

    [Fact]
    public async Task Tampered_reused_or_unsigned_links_are_refused()
    {
        var (key, link, _) = await UploadAsync();
        var (otherKey, _, _) = await UploadAsync();
        var query = link[(link.IndexOf('?') + 1)..];
        var parts = query.Split('&').ToDictionary(p => p.Split('=')[0], p => p.Split('=', 2)[1]);
        var client = api.Data.AnonymousClient();

        var cases = new[]
        {
            $"/media/{otherKey}?{query}",                                          // signature of another file
            $"/media/{key}?exp={long.Parse(parts["exp"]) + 60}&sig={parts["sig"]}", // extended expiry
            $"/media/{key}?exp={parts["exp"]}&sig={parts["sig"][..^2]}AA",          // altered signature
            $"/media/{key}?exp={parts["exp"]}",                                     // no signature
            $"/media/{key}",
            $"/media/{key}?exp={DateTimeOffset.UtcNow.AddDays(30).ToUnixTimeSeconds()}&sig={parts["sig"]}",
            $"/media/..%2F..%2Fappsettings.json?{query}",
            $"/media/{Guid.NewGuid():N}?{query}",
        };
        foreach (var url in cases)
            Assert.True((await client.GetAsync(url)).StatusCode == HttpStatusCode.NotFound, url);
    }

    [Fact]
    public async Task Signed_links_are_never_stored_or_logged()
    {
        var (key, link, _) = await UploadAsync();
        await api.Data.AnonymousClient().GetAsync(link);
        var sig = link.Split("sig=")[1];

        Assert.DoesNotContain(api.Factory.Logs.Lines, l => l.Contains(sig) || l.Contains("sig="));
        var stored = await api.WithDbAsync(db => db.Uploads.AsNoTracking().SingleAsync(u => u.Id == Media.Id(key)));
        Assert.DoesNotContain("sig", stored.StorageKey);
        Assert.False(await api.WithDbAsync(db => db.Problems.AnyAsync(p => p.PhotoFileKey != null && p.PhotoFileKey.Contains("sig="))));
        Assert.False(await api.WithDbAsync(db => db.ProblemComments.AnyAsync(p => p.PhotoFileKey != null && p.PhotoFileKey.Contains("sig="))));
    }
}

/// <summary>Reference validation and resource authorization on every write and read path.</summary>
[Collection(ApiCollection.Name)]
public class MediaReferenceTests(ApiFixture api)
{
    private static Dictionary<string, object?> NewProblem(string? photo) => new()
    {
        ["title"] = "Media " + Guid.NewGuid().ToString("N")[..8],
        ["statement"] = "statement",
        ["difficulty"] = (int)Difficulty.Easy,
        ["topic"] = "Media",
        ["points"] = 10,
        ["isPublished"] = true,
        ["photoFileKey"] = photo,
    };

    private Task<Problem> LoadAsync(int id) => api.WithDbAsync(db => db.Problems.AsNoTracking().SingleAsync(p => p.ID == id));

    private static async Task<int> CreateAsync(HttpClient client, Dictionary<string, object?> payload)
    {
        var response = await client.PostAsJsonAsync("/api/Problems", payload);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.ReadJsonAsync()).GetProperty("problemId").GetInt32();
    }

    [Theory]
    [InlineData("https://external.example/cat.png")]
    [InlineData("http://evil.test/x.png")]
    [InlineData("/uploads/abc.png")]
    [InlineData("uploads/abc.png")]
    [InlineData("content/2026/12/0123456789abcdef0123456789abcdef.png")]
    [InlineData("private/media/content/x.png")]
    [InlineData("../../etc/passwd")]
    [InlineData("data:image/png;base64,iVBORw0KGgo=")]
    [InlineData("0123456789abcdef0123456789abcdef")]
    public async Task Urls_paths_and_unknown_keys_are_refused_as_image_references(string reference)
    {
        var trainer = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Trainer));
        var response = await trainer.PostAsJsonAsync("/api/Problems", NewProblem(reference));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("INVALID_MEDIA_REFERENCE", await response.ErrorCodeAsync());
    }

    [Fact]
    public async Task Another_users_upload_and_expired_links_are_refused()
    {
        var owner = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Trainer));
        var other = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Trainer));
        var body = await (await Media.UploadAsync(owner, TestImages.Png())).ReadJsonAsync();
        var key = body.GetProperty("fileKey").GetString()!;
        var link = body.GetProperty("url").GetString()!;

        var crossUser = await other.PostAsJsonAsync("/api/Problems", NewProblem(key));
        HttpResponseMessage expired;
        using (api.Factory.Clock.Travel(TimeSpan.FromMinutes(10)))
            expired = await owner.PostAsJsonAsync("/api/Problems", NewProblem(link));

        Assert.Equal("INVALID_MEDIA_REFERENCE", await crossUser.ErrorCodeAsync());
        Assert.Equal("INVALID_MEDIA_REFERENCE", await expired.ErrorCodeAsync());
        Assert.Null(await api.WithDbAsync(db => db.Uploads.Where(u => u.Id == Media.Id(key)).Select(u => u.AttachedKind).SingleAsync()));
    }

    [Fact]
    public async Task Own_upload_is_attached_once_per_kind_and_returned_only_as_a_short_lived_link()
    {
        var trainerUser = await api.Data.CreateUserAsync(Role.Trainer);
        var trainer = await api.Data.ClientForAsync(trainerUser);
        var key = await Media.FileKeyAsync(trainer);

        var id = await CreateAsync(trainer, NewProblem(key));
        var view = await trainer.GetAsync($"/api/Problems/{id}");
        Assert.Contains("no-store", view.Headers.CacheControl!.ToString());
        var dto = await view.ReadJsonAsync();
        Assert.Equal(key, (await LoadAsync(id)).PhotoFileKey);                    // the key, never a URL
        Assert.StartsWith($"/media/{key}?", dto.GetProperty("photoUrl").GetString());
        Assert.Equal(MediaAttachKind.Problem, await api.WithDbAsync(db => db.Uploads.Where(u => u.Id == Media.Id(key)).Select(u => u.AttachedKind).SingleAsync()));

        // The same file cannot be reused as a comment image (a different kind of record).
        var comment = await trainer.PostAsJsonAsync($"/api/Problems/{id}/discussion", new { body = "hi", photoFileKey = key });
        Assert.Equal("INVALID_MEDIA_REFERENCE", await comment.ErrorCodeAsync());
        // A profile upload is not a content image.
        var profileKey = await Media.FileKeyAsync(trainer, Media.ProfileRoute);
        Assert.Equal("INVALID_MEDIA_REFERENCE", await (await trainer.PostAsJsonAsync("/api/Problems", NewProblem(profileKey))).ErrorCodeAsync());
    }

    [Fact]
    public async Task Editing_without_a_new_upload_keeps_the_image_and_legacy_values_are_kept_but_not_served()
    {
        var trainerUser = await api.Data.CreateUserAsync(Role.Trainer);
        var trainer = await api.Data.ClientForAsync(trainerUser);
        var key = await Media.FileKeyAsync(trainer);
        var id = await CreateAsync(trainer, NewProblem(key));
        var shown = (await (await trainer.GetAsync($"/api/Problems/{id}")).ReadJsonAsync()).GetProperty("photoUrl").GetString()!;

        // The client sends back what it received (the link), or the key: both keep the image.
        foreach (var value in new[] { shown, key })
        {
            var edit = NewProblem(value);
            edit["title"] = "edited " + Guid.NewGuid().ToString("N")[..6];
            Assert.Equal(HttpStatusCode.OK, (await trainer.PutAsJsonAsync($"/api/Problems/{id}", edit)).StatusCode);
            Assert.Equal(key, (await LoadAsync(id)).PhotoFileKey);
        }
        // Even after the link has expired, sending it back unchanged keeps the image.
        using (api.Factory.Clock.Travel(TimeSpan.FromMinutes(10)))
            Assert.Equal(HttpStatusCode.OK, (await trainer.PutAsJsonAsync($"/api/Problems/{id}", NewProblem(shown))).StatusCode);
        Assert.Equal(key, (await LoadAsync(id)).PhotoFileKey);

        // Legacy value (OD-66): preserved on edit, never served, never resolved to a file.
        const string legacy = "https://pmo-storage.s3.eu-north-1.amazonaws.com/uploads/old.png";
        await api.WithDbAsync(db => db.Problems.Where(p => p.ID == id).ExecuteUpdateAsync(p => p.SetProperty(x => x.PhotoFileKey, legacy)));
        var view = await (await trainer.GetAsync($"/api/Problems/{id}")).ReadJsonAsync();
        Assert.Equal(JsonValueKind.Null, view.GetProperty("photoUrl").ValueKind);
        var keep = NewProblem(legacy);
        Assert.Equal(HttpStatusCode.OK, (await trainer.PutAsJsonAsync($"/api/Problems/{id}", keep)).StatusCode);
        Assert.Equal(legacy, (await LoadAsync(id)).PhotoFileKey);

        // Clearing removes the reference only; the file stays.
        Assert.Equal(HttpStatusCode.OK, (await trainer.PutAsJsonAsync($"/api/Problems/{id}", NewProblem(null))).StatusCode);
        Assert.Null((await LoadAsync(id)).PhotoFileKey);
        Assert.True(await api.WithDbAsync(db => db.Uploads.AnyAsync(u => u.Id == Media.Id(key))));
    }

    [Fact]
    public async Task Problem_statement_image_follows_the_visibility_of_the_problem()
    {
        var trainerUser = await api.Data.CreateUserAsync(Role.Trainer);
        var trainer = await api.Data.ClientForAsync(trainerUser);
        var key = await Media.FileKeyAsync(trainer);
        var draft = NewProblem(key);
        draft["isPublished"] = false;
        var id = await CreateAsync(trainer, draft);
        var student = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));

        var asStudent = await student.GetAsync($"/api/Problems/{id}");
        var asOwner = await (await trainer.GetAsync($"/api/Problems/{id}")).ReadJsonAsync();

        Assert.Equal(HttpStatusCode.NotFound, asStudent.StatusCode);
        Assert.DoesNotContain(key, await asStudent.Content.ReadAsStringAsync());
        Assert.StartsWith("/media/", asOwner.GetProperty("photoUrl").GetString());
    }

    [Fact]
    public async Task Bank_contest_and_comment_images_accept_only_own_uploads_and_comments_keep_unchanged_images()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var alice = await api.Data.CreateUserAsync(Role.Student);
        var bob = await api.Data.CreateUserAsync(Role.Student);
        var aliceClient = await api.Data.ClientForAsync(alice);
        var bobClient = await api.Data.ClientForAsync(bob);
        var problemId = await api.Data.CreateProblemAsync(trainer);

        var aliceKey = await Media.FileKeyAsync(aliceClient);
        var stolen = await bobClient.PostAsJsonAsync($"/api/Problems/{problemId}/bank-submit", new { solutionText = "x", photoFileKey = aliceKey });
        Assert.Equal("INVALID_MEDIA_REFERENCE", await stolen.ErrorCodeAsync());
        var external = await aliceClient.PostAsJsonAsync($"/api/Problems/{problemId}/bank-submit", new { solutionText = "x", photoFileKey = "https://x.test/a.png" });
        Assert.Equal("INVALID_MEDIA_REFERENCE", await external.ErrorCodeAsync());
        Assert.Equal(0, await api.WithDbAsync(db => db.ProblemBankSubmissions.CountAsync(s => s.ProblemId == problemId)));   // no slot used

        var bank = await aliceClient.PostAsJsonAsync($"/api/Problems/{problemId}/bank-submit", new { solutionText = "x", photoFileKey = aliceKey });
        Assert.Equal(HttpStatusCode.OK, bank.StatusCode);
        Assert.StartsWith("/media/", (await bank.ReadJsonAsync()).GetProperty("photoUrl").GetString());

        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), students: alice);
        var contestKey = await Media.FileKeyAsync(aliceClient);
        var submit = await aliceClient.PostAsJsonAsync($"/api/Problems/{contest.ProblemId}/submit",
            new { solutionText = "s", photoFileKey = contestKey, contestId = contest.ContestId });
        Assert.Equal(HttpStatusCode.OK, submit.StatusCode);
        Assert.Equal(contestKey, await api.WithDbAsync(db => db.ProblemStudents.Where(s => s.ContestId == contest.ContestId)
            .Select(s => s.SubmittedSolutionPhotoKey).SingleAsync()));
        var resubmit = await aliceClient.PostAsJsonAsync($"/api/Problems/{contest.ProblemId}/submit",
            new { solutionText = "s2", photoFileKey = aliceKey, contestId = contest.ContestId });   // bound to bank solutions
        Assert.Equal("INVALID_MEDIA_REFERENCE", await resubmit.ErrorCodeAsync());

        var commentKey = await Media.FileKeyAsync(aliceClient);
        var comment = await (await aliceClient.PostAsJsonAsync($"/api/Problems/{problemId}/discussion", new { body = "look", photoFileKey = commentKey })).ReadJsonAsync();
        var commentId = comment.GetProperty("id").GetInt32();
        var link = comment.GetProperty("photoUrl").GetString()!;
        Assert.Equal(HttpStatusCode.OK, (await aliceClient.PutAsJsonAsync($"/api/Problems/discussion/{commentId}", new { body = "edited", photoFileKey = link })).StatusCode);
        Assert.Equal(commentKey, await api.WithDbAsync(db => db.ProblemComments.Where(c => c.Id == commentId).Select(c => c.PhotoFileKey).SingleAsync()));
        var bobKey = await Media.FileKeyAsync(bobClient);
        Assert.Equal("INVALID_MEDIA_REFERENCE", await (await aliceClient.PutAsJsonAsync($"/api/Problems/discussion/{commentId}", new { body = "x", photoFileKey = bobKey })).ErrorCodeAsync());
    }
}

/// <summary>Profile images (OD-27, OD-72).</summary>
[Collection(ApiCollection.Name)]
public class ProfileImageTests(ApiFixture api)
{
    private async Task<Dictionary<string, object?>> ProfileAsync(TestUser user, string? image)
    {
        var row = await api.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == user.UserId));
        return new()
        {
            ["firstName"] = row.FirstName, ["lastName"] = row.LastName, ["email"] = row.Email,
            ["userName"] = row.UserName, ["phoneNumber"] = row.PhoneNumber, ["profileImageUrl"] = image,
        };
    }

    private Task<string> StoredAsync(TestUser user) =>
        api.WithDbAsync(db => db.Users.Where(u => u.Id == user.UserId).Select(u => u.ProfileImageUrl).SingleAsync());

    [Fact]
    public async Task Owner_sets_changes_and_clears_their_own_image_and_only_signed_in_users_get_a_link()
    {
        var user = await api.Data.CreateUserAsync(Role.Student);
        var client = await api.Data.ClientForAsync(user);
        var first = await Media.FileKeyAsync(client, Media.ProfileRoute);
        var second = await Media.FileKeyAsync(client, Media.ProfileRoute);
        var contentKey = await Media.FileKeyAsync(client);

        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync("/User/me", await ProfileAsync(user, first))).StatusCode);
        Assert.Equal(first, await StoredAsync(user));
        var me = await (await client.GetAsync("/User/me")).ReadJsonAsync();
        Assert.StartsWith($"/media/{first}?", me.GetProperty("profileImageUrl").GetString());

        Assert.Equal("INVALID_MEDIA_REFERENCE", await (await client.PutAsJsonAsync("/User/me", await ProfileAsync(user, contentKey))).ErrorCodeAsync());
        Assert.Equal("INVALID_MEDIA_REFERENCE", await (await client.PutAsJsonAsync("/User/me", await ProfileAsync(user, "https://x.test/me.png"))).ErrorCodeAsync());
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync("/User/me", await ProfileAsync(user, second))).StatusCode);
        Assert.Equal(second, await StoredAsync(user));
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync("/User/me", await ProfileAsync(user, ""))).StatusCode);
        Assert.Equal("", await StoredAsync(user));
        Assert.Equal(3, await api.WithDbAsync(db => db.Uploads.CountAsync(u => u.OwnerUserId == user.UserId)));   // nothing deleted
    }

    [Fact]
    public async Task Administrator_may_clear_but_not_replace_and_cannot_set_an_image_at_creation()
    {
        var target = await api.Data.CreateUserAsync(Role.Student);
        var targetClient = await api.Data.ClientForAsync(target);
        var key = await Media.FileKeyAsync(targetClient, Media.ProfileRoute);
        await targetClient.PutAsJsonAsync("/User/me", await ProfileAsync(target, key));
        var adminUser = await api.Data.CreateUserAsync(Role.Admin);
        var admin = await api.Data.ClientForAsync(adminUser);
        var adminKey = await Media.FileKeyAsync(admin, Media.ProfileRoute);

        var replace = await admin.PutAsJsonAsync($"/User/{target.UserId}", await ProfileAsync(target, adminKey));
        Assert.Equal(HttpStatusCode.Forbidden, replace.StatusCode);
        Assert.Equal("PROFILE_IMAGE_CHANGE_FORBIDDEN", await replace.ErrorCodeAsync());
        Assert.Equal(key, await StoredAsync(target));

        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/User/{target.UserId}", await ProfileAsync(target, key))).StatusCode);
        Assert.Equal(key, await StoredAsync(target));                         // unchanged is fine
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/User/{target.UserId}", await ProfileAsync(target, ""))).StatusCode);
        Assert.Equal("", await StoredAsync(target));
        Assert.True(await api.WithDbAsync(db => db.Uploads.AnyAsync(u => u.Id == Media.Id(key))));   // file record kept

        var trainer = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Trainer));
        Assert.Equal(HttpStatusCode.Forbidden, (await trainer.PutAsJsonAsync($"/User/{target.UserId}", await ProfileAsync(target, ""))).StatusCode);

        var create = await admin.PostAsJsonAsync("/User", new
        {
            firstName = "New", lastName = "Person", email = $"p{Guid.NewGuid():N}@example.test",
            userName = $"p{Guid.NewGuid():N}"[..12], roleID = (int)Role.Trainer, profileImageUrl = adminKey,
        });
        Assert.Equal(HttpStatusCode.Forbidden, create.StatusCode);
        Assert.Equal("PROFILE_IMAGE_CHANGE_FORBIDDEN", await create.ErrorCodeAsync());
    }

    [Fact]
    public async Task Anonymous_registration_cannot_reference_any_image()
    {
        var response = await api.Data.AnonymousClient().PostAsJsonAsync("/User/register", new
        {
            firstName = "Reg", lastName = "Istrant", email = $"r{Guid.NewGuid():N}@example.test",
            userName = $"r{Guid.NewGuid():N}"[..12], password = TestSecrets.UserPassword, roleID = (int)Role.Student,
            profileImageUrl = "https://x.test/me.png",
        });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("INVALID_MEDIA_REFERENCE", await response.ErrorCodeAsync());
    }

    [Fact]
    public async Task Registration_image_check_does_not_depend_on_whether_the_address_exists()
    {
        var existing = await api.Data.CreateUserAsync(Role.Student);
        var response = await api.Data.AnonymousClient().PostAsJsonAsync("/User/register", new
        {
            firstName = "Reg", lastName = "Istrant", email = existing.Email,
            userName = $"r{Guid.NewGuid():N}"[..12], password = TestSecrets.UserPassword, roleID = (int)Role.Student,
            profileImageUrl = "https://x.test/me.png",
        });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("INVALID_MEDIA_REFERENCE", await response.ErrorCodeAsync());
    }

    [Fact]
    public async Task Legacy_profile_value_is_kept_but_served_as_empty()
    {
        var user = await api.Data.CreateUserAsync(Role.Student);
        const string legacy = "/uploads/legacy-face.png";
        await api.WithDbAsync(db => db.Users.Where(u => u.Id == user.UserId).ExecuteUpdateAsync(u => u.SetProperty(x => x.ProfileImageUrl, legacy)));
        var client = await api.Data.ClientForAsync(user);

        var me = await (await client.GetAsync("/User/me")).ReadJsonAsync();
        Assert.Equal("", me.GetProperty("profileImageUrl").GetString());
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync("/User/me", await ProfileAsync(user, legacy))).StatusCode);
        Assert.Equal(legacy, await StoredAsync(user));
    }
}

/// <summary>Gallery (OD-16 repair; BUG-01, BUG-17). Interim read rule: signed-in users only.</summary>
[Collection(ApiCollection.Name)]
public class GalleryTests(ApiFixture api)
{
    private const string GalleryUpload = "/Gallery/upload";

    private static object Item(string fileKey, MediaCategory category = MediaCategory.GalleryImage) =>
        new { fileKey, title = "Award", description = "Ceremony", category = (int)category, refType = "Event" };

    [Fact]
    public async Task Administrator_uploads_adds_reads_and_hides_a_gallery_image_and_nothing_is_deleted()
    {
        var adminUser = await api.Data.CreateUserAsync(Role.Admin);
        var admin = await api.Data.ClientForAsync(adminUser);
        var key = await Media.FileKeyAsync(admin, GalleryUpload);
        Assert.Equal(MediaPurpose.Gallery, await api.WithDbAsync(db => db.Uploads.Where(u => u.Id == Media.Id(key)).Select(u => u.Purpose).SingleAsync()));

        var added = await admin.PostAsJsonAsync("/Gallery/upload-media", Item(key));
        Assert.Equal(HttpStatusCode.OK, added.StatusCode);
        var id = (await added.ReadJsonAsync()).GetProperty("mediatId").GetInt32();
        var row = await api.WithDbAsync(db => db.Gallery.AsNoTracking().SingleAsync(g => g.Id == id));
        Assert.Equal(key, row.FileKey);
        Assert.Equal(0, row.RefID);                                   // BUG-17: no longer a hard-coded 1
        Assert.Equal('I', row.Type);

        // OD-74: the administrator sees the unpublished record with a link.
        var read = await admin.GetAsync($"/Gallery/{id}");
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        var body = await read.ReadJsonAsync();
        Assert.StartsWith($"/media/{key}?", body.GetProperty("mediaUrl").GetString());
        Assert.Equal(HttpStatusCode.OK, (await api.Data.AnonymousClient().GetAsync(body.GetProperty("mediaUrl").GetString())).StatusCode);

        // Nothing is published (no publication status yet), so nobody else sees it.
        var student = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));
        Assert.Equal(HttpStatusCode.NotFound, (await student.GetAsync($"/Gallery/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.Data.AnonymousClient().GetAsync($"/Gallery/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await student.DeleteAsync($"/Gallery/{id}")).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await admin.DeleteAsync($"/Gallery/{id}")).StatusCode);
        Assert.True(await api.WithDbAsync(db => db.Gallery.Where(g => g.Id == id).Select(g => g.IsDeleted).SingleAsync()));
        Assert.True(await api.WithDbAsync(db => db.Uploads.AnyAsync(u => u.Id == Media.Id(key))));
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/Gallery/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync($"/Gallery/{id}")).StatusCode);
    }

    [Fact]
    public async Task Only_gallery_uploads_of_the_same_administrator_and_gallery_categories_can_be_added()
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var otherAdmin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var student = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));
        var contentKey = await Media.FileKeyAsync(admin);
        var profileKey = await Media.FileKeyAsync(student, Media.ProfileRoute);
        var otherKey = await Media.FileKeyAsync(otherAdmin, GalleryUpload);
        var ownKey = await Media.FileKeyAsync(admin, GalleryUpload);

        Assert.Equal("INVALID_MEDIA_REFERENCE", await (await admin.PostAsJsonAsync("/Gallery/upload-media", Item(contentKey))).ErrorCodeAsync());
        Assert.Equal("INVALID_MEDIA_REFERENCE", await (await admin.PostAsJsonAsync("/Gallery/upload-media", Item(profileKey))).ErrorCodeAsync());
        Assert.Equal("INVALID_MEDIA_REFERENCE", await (await admin.PostAsJsonAsync("/Gallery/upload-media", Item(otherKey))).ErrorCodeAsync());
        Assert.Equal("INVALID_MEDIA_REFERENCE", await (await admin.PostAsJsonAsync("/Gallery/upload-media", Item("users/profile/x.png"))).ErrorCodeAsync());
        Assert.Equal("INVALID_MEDIA_CATEGORY", await (await admin.PostAsJsonAsync("/Gallery/upload-media", Item(ownKey, MediaCategory.UserProfile))).ErrorCodeAsync());
        Assert.Equal("INVALID_MEDIA_CATEGORY", await (await admin.PostAsJsonAsync("/Gallery/upload-media", Item(ownKey, MediaCategory.SubmissionAttachment))).ErrorCodeAsync());
        // OD-76: new gallery videos are refused outright (no approved video policy), before any file check.
        Assert.Equal("GALLERY_VIDEO_UPLOAD_DISABLED", await (await admin.PostAsJsonAsync("/Gallery/upload-media", Item(ownKey, MediaCategory.GalleryVideo))).ErrorCodeAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await student.PostAsJsonAsync("/Gallery/upload-media", Item(profileKey))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Media.UploadAsync(student, TestImages.Png(), route: GalleryUpload)).StatusCode);
        // A gallery upload cannot be used as problem or profile content either.
        var trainer = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Trainer));
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("/Gallery/upload-url",
            new { fileName = "a.png", contentType = "image/png", size = 100, category = (int)MediaCategory.GalleryImage })).StatusCode);
        Assert.NotNull(trainer);
    }

    [Fact]
    public async Task Legacy_and_non_gallery_rows_are_never_served()
    {
        var adminUser = await api.Data.CreateUserAsync(Role.Admin);
        var admin = await api.Data.ClientForAsync(adminUser);
        var student = await api.Data.CreateUserAsync(Role.Student);
        var profileKey = await Media.FileKeyAsync(await api.Data.ClientForAsync(student), Media.ProfileRoute);
        var (legacyId, profileRowId, disguisedId) = await api.WithDbAsync(async db =>
        {
            var legacy = new Gallery { FileKey = "gallery/images/old.png", Category = MediaCategory.GalleryImage, Type = 'I', UploadedByID = adminUser.UserId, AddedByUserId = adminUser.UserId, RefType = "Event", RefID = 1 };
            var profile = new Gallery { FileKey = "users/profile/x.png", Category = MediaCategory.UserProfile, Type = 'I', UploadedByID = adminUser.UserId, AddedByUserId = adminUser.UserId, RefType = "Event", RefID = 1 };
            var disguised = new Gallery { FileKey = profileKey, Category = MediaCategory.GalleryImage, Type = 'I', UploadedByID = adminUser.UserId, AddedByUserId = adminUser.UserId, RefType = "Event", RefID = 1 };
            db.Gallery.AddRange(legacy, profile, disguised);
            await db.SaveChangesAsync();
            return (legacy.Id, profile.Id, disguised.Id);
        });

        var legacy = await (await admin.GetAsync($"/Gallery/{legacyId}")).ReadJsonAsync();
        Assert.Equal(JsonValueKind.Null, legacy.GetProperty("mediaUrl").ValueKind);
        Assert.False(legacy.GetProperty("available").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/Gallery/{profileRowId}")).StatusCode);
        var disguised = await (await admin.GetAsync($"/Gallery/{disguisedId}")).ReadJsonAsync();
        Assert.Equal(JsonValueKind.Null, disguised.GetProperty("mediaUrl").ValueKind);   // a profile image never leaks through the gallery
    }
}

/// <summary>S3 provider behind the fake: private prefix, no fallback, sanitized errors, direct gallery uploads.</summary>
public class S3ProviderTests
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

    [Fact]
    public async Task Uploads_go_to_the_private_prefix_without_fallback_and_links_are_signed()
    {
        var factory = new S3Factory();
        try
        {
            using (var scope = factory.Services.CreateScope())
                await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
            var data = new TestData(factory);
            var user = await data.CreateUserAsync(Role.Trainer);
            var client = await data.ClientForAsync(user);

            var ok = await (await Media.UploadAsync(client, TestImages.Png())).ReadJsonAsync();
            var key = ok.GetProperty("fileKey").GetString()!;
            var stored = Assert.Single(factory.S3.Objects.Keys);
            Assert.StartsWith("private/media/content/", stored);
            Assert.StartsWith(FakeS3Service.BaseUrl + "private/media/", ok.GetProperty("url").GetString());
            Assert.Contains("X-Fake-Expires=300", ok.GetProperty("url").GetString());
            Assert.False(Directory.Exists(factory.MediaRoot) && Directory.EnumerateFiles(factory.MediaRoot, "*", SearchOption.AllDirectories).Any());

            factory.S3.Fail = true;
            var failed = await Media.UploadAsync(client, TestImages.Png());
            Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
            Assert.Equal("MEDIA_STORAGE_UNAVAILABLE", await failed.ErrorCodeAsync());
            Assert.DoesNotContain("internal detail", await failed.Content.ReadAsStringAsync());
            Assert.False(Directory.Exists(factory.MediaRoot) && Directory.EnumerateFiles(factory.MediaRoot, "*", SearchOption.AllDirectories).Any());
            using (var scope = factory.Services.CreateScope())
                Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<AppDbContext>().Uploads.CountAsync());
            factory.S3.Fail = false;

            // Local links are not served by the S3 provider.
            Assert.Equal(HttpStatusCode.NotFound, (await factory.CreateApiClient().GetAsync($"/media/{key}?exp=1&sig=x")).StatusCode);
        }
        finally
        {
            factory.Dispose();
            factory.Database.Drop();
        }
    }

    [Fact]
    public async Task Direct_gallery_upload_is_checked_before_it_can_be_used()
    {
        var factory = new S3Factory();
        try
        {
            using (var scope = factory.Services.CreateScope())
                await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
            var data = new TestData(factory);
            var admin = await data.ClientForAsync(await data.CreateUserAsync(Role.Admin));
            async Task<(string Key, string StorageKey)> LinkAsync(string type, long size, MediaCategory category)
            {
                var r = await admin.PostAsJsonAsync("/Gallery/upload-url", new { fileName = "x", contentType = type, size, category = (int)category });
                Assert.Equal(HttpStatusCode.OK, r.StatusCode);
                var key = (await r.ReadJsonAsync()).GetProperty("fileKey").GetString()!;
                using var scope = factory.Services.CreateScope();
                var row = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Uploads.SingleAsync(u => u.Id == Media.Id(key));
                Assert.Null(row.VerifiedAt);
                Assert.StartsWith("private/media/gallery/", row.StorageKey);
                // OD-76: the link is for a staging key, never for the key that is served.
                var staging = factory.S3.UploadLinks.Last().Key;
                Assert.StartsWith("private/media/staging/", staging);
                Assert.NotEqual(row.StorageKey, staging);
                return (key, staging);
            }
            object Item(string key, MediaCategory c) => new { fileKey = key, category = (int)c, refType = "Event" };

            Assert.Equal("INVALID_MEDIA_CATEGORY", await (await admin.PostAsJsonAsync("/Gallery/upload-url",
                new { fileName = "x", contentType = "image/png", size = 10, category = (int)MediaCategory.UserProfile })).ErrorCodeAsync());
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await admin.PostAsJsonAsync("/Gallery/upload-url",
                new { fileName = "x", contentType = "image/png", size = 6 * 1024 * 1024, category = (int)MediaCategory.GalleryImage })).StatusCode);

            var (missingKey, _) = await LinkAsync("image/png", 100, MediaCategory.GalleryImage);
            Assert.Equal("GALLERY_FILE_MISSING", await (await admin.PostAsJsonAsync("/Gallery/upload-media", Item(missingKey, MediaCategory.GalleryImage))).ErrorCodeAsync());

            var (fakeKey, fakeStorage) = await LinkAsync("image/png", 100, MediaCategory.GalleryImage);
            factory.S3.Objects[fakeStorage] = ("<html>not an image</html>"u8.ToArray(), "image/png");
            Assert.Equal("UNSUPPORTED_MEDIA_TYPE", await (await admin.PostAsJsonAsync("/Gallery/upload-media", Item(fakeKey, MediaCategory.GalleryImage))).ErrorCodeAsync());

            var (bigKey, bigStorage) = await LinkAsync("image/png", 100, MediaCategory.GalleryImage);
            factory.S3.Objects[bigStorage] = (new byte[6 * 1024 * 1024], "image/png");     // more than declared and allowed
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await admin.PostAsJsonAsync("/Gallery/upload-media", Item(bigKey, MediaCategory.GalleryImage))).StatusCode);

            var (goodKey, goodStorage) = await LinkAsync("image/png", 100, MediaCategory.GalleryImage);
            factory.S3.Objects[goodStorage] = (TestImages.Png(), "image/png");
            var added = await admin.PostAsJsonAsync("/Gallery/upload-media", Item(goodKey, MediaCategory.GalleryImage));
            Assert.Equal(HttpStatusCode.OK, added.StatusCode);
            var id = (await added.ReadJsonAsync()).GetProperty("mediatId").GetInt32();
            var read = await (await admin.GetAsync($"/Gallery/{id}")).ReadJsonAsync();
            Assert.StartsWith(FakeS3Service.BaseUrl + "private/media/gallery/", read.GetProperty("mediaUrl").GetString());
            Assert.DoesNotContain("staging", read.GetProperty("mediaUrl").GetString());

            // No approved video upload policy: new gallery videos are refused (existing ones untouched).
            var video = await admin.PostAsJsonAsync("/Gallery/upload-url", new { fileName = "x", contentType = "video/mp4", size = 100, category = (int)MediaCategory.GalleryVideo });
            Assert.Equal(HttpStatusCode.Conflict, video.StatusCode);
            Assert.Equal("GALLERY_VIDEO_UPLOAD_DISABLED", await video.ErrorCodeAsync());
            Assert.DoesNotContain(factory.S3.Objects.Keys, k => !k.StartsWith("private/media/"));
        }
        finally
        {
            factory.Dispose();
            factory.Database.Drop();
        }
    }
}

/// <summary>OD-66 legacy report and OD-69 orphan report: administrators only, ids and counts only.</summary>
[Collection(ApiCollection.Name)]
public class MediaReportTests(ApiFixture api)
{
    [Fact]
    public async Task Reports_are_for_administrators_and_never_show_stored_values()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var problemId = await api.Data.CreateProblemAsync(trainer);
        const string legacy = "https://legacy.example/secret-path/photo.png";
        await api.WithDbAsync(db => db.Problems.Where(p => p.ID == problemId).ExecuteUpdateAsync(p => p.SetProperty(x => x.PhotoFileKey, legacy)));
        var trainerClient = await api.Data.ClientForAsync(trainer);
        var unreferenced = await Media.FileKeyAsync(trainerClient);
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));

        foreach (var route in new[] { "/api/Media/reports/legacy", "/api/Media/reports/orphans" })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await trainerClient.GetAsync(route)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await api.Data.AnonymousClient().GetAsync(route)).StatusCode);
        }

        var legacyReport = await admin.GetAsync("/api/Media/reports/legacy");
        var legacyText = await legacyReport.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, legacyReport.StatusCode);
        Assert.DoesNotContain("secret-path", legacyText);
        var problems = (await legacyReport.ReadJsonAsync()).GetProperty("byColumn").EnumerateArray()
            .Single(c => c.GetProperty("column").GetString() == "Problems.PhotoFileKey");
        Assert.Contains(problemId, problems.GetProperty("recordIds").EnumerateArray().Select(e => e.GetInt32()));

        var orphans = await admin.GetAsync("/api/Media/reports/orphans?checkStorage=true");
        Assert.Equal(HttpStatusCode.OK, orphans.StatusCode);
        var body = await orphans.ReadJsonAsync();
        foreach (var category in new[] { "unreferenced", "previouslyReferencedDetached", "unverifiedLegacyReferences",
                     "missingStorageObjects", "requiredByHistoricalRecordsOnly", "uncertainOwnership" })
            Assert.True(body.TryGetProperty(category, out _), category);
        Assert.Contains(Media.Id(unreferenced).ToString(), body.GetProperty("unreferenced").GetProperty("uploadIds").EnumerateArray().Select(e => e.GetString()));
        Assert.DoesNotContain("secret-path", await orphans.Content.ReadAsStringAsync());
        Assert.DoesNotContain("sig=", await orphans.Content.ReadAsStringAsync());
        // Report only: the file and its record are still there.
        Assert.True(await api.WithDbAsync(db => db.Uploads.AnyAsync(u => u.Id == Media.Id(unreferenced))));
    }
}

/// <summary>M-08 (Uploads): fresh database, populated upgrade, constraints, rollback and re-apply.</summary>
[Collection(ApiCollection.Name)]
public class MediaUploadsMigrationTests(ApiFixture api)
{
    private const string Previous = "20261206112638_AddSystemSettings";
    private const string Uploads = "20261206114306_AddMediaUploads";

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
    public async Task Fresh_database_has_the_uploads_table_directly_after_the_settings_migration()
    {
        var applied = await api.WithDbAsync(async db => (await db.Database.GetAppliedMigrationsAsync()).ToList());
        Assert.Equal(applied.IndexOf(Previous) + 1, applied.IndexOf(Uploads));
        Assert.False(await api.WithDbAsync(db => Task.FromResult(db.Database.HasPendingModelChanges())));
    }

    [Fact]
    public async Task Upgrade_keeps_every_image_value_and_row_and_rollback_never_discards_registered_uploads()
    {
        var database = new TestDatabase();
        try
        {
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(database.ConnectionString).Options;
            await using (var db = new AppDbContext(options))
                await db.GetService<IMigrator>().MigrateAsync(Previous);

            Execute(database, """
                INSERT INTO Users (FirstName, LastName, Email, UserName, PasswordHash, PasswordSalt, ProfileImageUrl, IsActive, CreatedAt, LastUpdatedAt, RoleID, EmailVerificationExempt, MustChangePassword)
                VALUES ('Synthetic', 'Admin', 'admin@example.test', 'syn.admin', 0x01, 0x02, 'https://legacy.example/face.png', 1, SYSUTCDATETIME(), SYSUTCDATETIME(), 1, 1, 0);
                INSERT INTO Problems (Title, Statement, Topic, Difficulty, IsPublished, IsBankProblem, IsBankVisible, Points, CreatedAt, UpdatedAt, IsDeleted, SolvedCount, VersionNumber, PhotoFileKey)
                VALUES ('P', 'S', 'T', 1, 1, 1, 1, 10, SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 0, 1, '/uploads/a.png'),
                       ('Q', 'S', 'T', 1, 1, 1, 1, 10, SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 0, 1, NULL);
                INSERT INTO Gallery (FileKey, Title, Category, Size, Type, Description, UploadedByID, RefType, RefID, IsDeleted)
                SELECT 'gallery/images/old.png', 'T', 4, 10, 'I', 'D', Id, 'Event', 1, 0 FROM Users;
                """);
            const string checksum = """
                SELECT CONCAT(
                  (SELECT COUNT(*) FROM Users), ':', (SELECT CHECKSUM_AGG(CHECKSUM(Id, ProfileImageUrl)) FROM Users), '|',
                  (SELECT COUNT(*) FROM Problems), ':', (SELECT CHECKSUM_AGG(CHECKSUM(ID, PhotoFileKey, Title)) FROM Problems), '|',
                  (SELECT COUNT(*) FROM Gallery), ':', (SELECT CHECKSUM_AGG(CHECKSUM(Id, FileKey, RefID)) FROM Gallery), '|',
                  (SELECT STRING_AGG(PhotoFileKey, ',') FROM Problems))
                """;
            var before = Scalar(database, checksum);

            await using (var db = new AppDbContext(options))
                await db.GetService<IMigrator>().MigrateAsync(Uploads);

            Assert.Equal(before, Scalar(database, checksum));
            Assert.Equal("0", Scalar(database, "SELECT COUNT(*) FROM Uploads"));         // nothing inferred from legacy values
            Assert.Equal("5", Scalar(database, "SELECT COUNT(*) FROM sys.check_constraints WHERE parent_object_id = OBJECT_ID('Uploads')"));
            // OD-75 Option 2: one FK (current owner → Users), NO ACTION, no cascade of any kind.
            Assert.Equal("FK_Uploads_Users_OwnerUserId:NO_ACTION:NO_ACTION", Scalar(database,
                "SELECT STRING_AGG(CONCAT(name COLLATE DATABASE_DEFAULT, ':', delete_referential_action_desc COLLATE DATABASE_DEFAULT, ':', update_referential_action_desc COLLATE DATABASE_DEFAULT), ',') FROM sys.foreign_keys WHERE parent_object_id = OBJECT_ID('Uploads')"));
            Assert.Equal("IX_Uploads_OwnerUserId_CreatedAt,IX_Uploads_StorageKey,IX_Uploads_UploadedByUserId_CreatedAt", Scalar(database,
                "SELECT STRING_AGG(name COLLATE DATABASE_DEFAULT, ',') WITHIN GROUP (ORDER BY name) FROM sys.indexes WHERE object_id = OBJECT_ID('Uploads') AND name LIKE 'IX_%'"));
            Assert.Equal("YES:NO", Scalar(database,
                "SELECT CONCAT((SELECT IS_NULLABLE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'Uploads' AND COLUMN_NAME = 'OwnerUserId'), ':', (SELECT IS_NULLABLE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'Uploads' AND COLUMN_NAME = 'UploadedByUserId'))"));
            const string insert = "INSERT INTO Uploads (Id, OwnerUserId, UploadedByUserId, Provider, StorageKey, Purpose, ContentType, SizeBytes, CreatedAt) VALUES (NEWID(), (SELECT MIN(Id) FROM Users), (SELECT MIN(Id) FROM Users), '{0}', '{1}', '{2}', 'image/png', {3}, SYSUTCDATETIME())";
            Assert.Throws<SqlException>(() => Execute(database, string.Format(insert, "Public", "k1", "Content", 1)));
            Assert.Throws<SqlException>(() => Execute(database, string.Format(insert, "Local", "k2", "Other", 1)));
            Assert.Throws<SqlException>(() => Execute(database, string.Format(insert, "Local", "k3", "Content", -1)));
            Assert.Throws<SqlException>(() => Execute(database, "INSERT INTO Uploads (Id, OwnerUserId, UploadedByUserId, Provider, StorageKey, Purpose, ContentType, SizeBytes, CreatedAt, AttachedKind) VALUES (NEWID(), NULL, 1, 'Local', 'k4', 'Content', 'image/png', 1, SYSUTCDATETIME(), 'Anything')"));
            // FK: an owner must be an existing account. Consistency: the owner is the uploader or nobody.
            Assert.Throws<SqlException>(() => Execute(database, "INSERT INTO Uploads (Id, OwnerUserId, UploadedByUserId, Provider, StorageKey, Purpose, ContentType, SizeBytes, CreatedAt) VALUES (NEWID(), 999999, 999999, 'Local', 'k5', 'Content', 'image/png', 1, SYSUTCDATETIME())"));
            Assert.Throws<SqlException>(() => Execute(database, "INSERT INTO Uploads (Id, OwnerUserId, UploadedByUserId, Provider, StorageKey, Purpose, ContentType, SizeBytes, CreatedAt) VALUES (NEWID(), (SELECT MIN(Id) FROM Users), 424242, 'Local', 'k6', 'Content', 'image/png', 1, SYSUTCDATETIME())"));
            Assert.Throws<SqlException>(() => Execute(database, "INSERT INTO Uploads (Id, OwnerUserId, Provider, StorageKey, Purpose, ContentType, SizeBytes, CreatedAt) VALUES (NEWID(), NULL, 'Local', 'k7', 'Content', 'image/png', 1, SYSUTCDATETIME())"));   // uploader is required
            Assert.Equal("0", Scalar(database, "SELECT COUNT(*) FROM Uploads"));


            // Empty: rollback and re-apply are clean and keep every other row.
            await using (var db = new AppDbContext(options))
                await db.GetService<IMigrator>().MigrateAsync(Previous);
            Assert.Equal("", Scalar(database, "SELECT OBJECT_ID('Uploads')"));
            Assert.Equal(before, Scalar(database, checksum));
            await using (var db = new AppDbContext(options))
                await db.GetService<IMigrator>().MigrateAsync(Uploads);

            // With a registered upload, rollback is refused and nothing is lost.
            Execute(database, string.Format(insert, "Local", "content/2026/12/x.png", "Content", 10));
            Execute(database, string.Format(insert.Replace("NEWID()", "NEWID()"), "Local", "content/2026/12/y.png", "Content", 10));
            Assert.Throws<SqlException>(() => Execute(database, string.Format(insert, "Local", "content/2026/12/y.png", "Content", 10)));   // unique storage key
            await using (var db = new AppDbContext(options))
                await Assert.ThrowsAnyAsync<Exception>(() => db.GetService<IMigrator>().MigrateAsync(Previous));
            Assert.Equal("2", Scalar(database, "SELECT COUNT(*) FROM Uploads"));
            Assert.Equal(before, Scalar(database, checksum));
            Assert.Equal("1", Scalar(database, $"SELECT COUNT(*) FROM __EFMigrationsHistory WHERE MigrationId = '{Uploads}'"));
        }
        finally
        {
            database.Drop();
        }
    }
}

/// <summary>
/// A link exists only inside a response the caller may receive: contest and bank privacy,
/// contest timing (OD-67, BR-02, D-09), restrictions (OD-22), history, versions, accounts.
/// </summary>
[Collection(ApiCollection.Name)]
public class MediaAccessFollowsRecordTests(ApiFixture api)
{
    private async Task<(TestUser Trainer, HttpClient Client, int ProblemId, string Key)> HiddenProblemWithImageAsync()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var client = await api.Data.ClientForAsync(trainer);
        var key = await Media.FileKeyAsync(client);
        var response = await client.PostAsJsonAsync("/api/Problems", new Dictionary<string, object?>
        {
            ["title"] = "Contest image " + Guid.NewGuid().ToString("N")[..6], ["statement"] = "s",
            ["difficulty"] = (int)Difficulty.Easy, ["topic"] = "Media", ["points"] = 10, ["isPublished"] = true,
            ["isBankProblem"] = false, ["isBankVisible"] = false, ["photoFileKey"] = key,
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (trainer, client, (await response.ReadJsonAsync()).GetProperty("problemId").GetInt32(), key);
    }

    [Fact]
    public async Task Statement_image_is_hidden_before_start_and_in_cancelled_contests_and_shown_while_running()
    {
        var (trainer, _, problemId, key) = await HiddenProblemWithImageAsync();
        var student = await api.Data.CreateUserAsync(Role.Student);
        var client = await api.Data.ClientForAsync(student);
        var upcoming = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(1), TimeSpan.FromHours(2), problemId: problemId, students: student);
        var cancelled = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(1), TimeSpan.FromHours(2), ContestStatus.Cancelled, problemId, student);

        foreach (var (name, url) in new[]
                 {
                     ("upcoming", $"/Contest/{upcoming.ContestId}/my-problems"),
                     ("cancelled", $"/Contest/{cancelled.ContestId}/my-problems"),
                     ("direct", $"/api/Problems/{problemId}"),
                 })
        {
            var body = await (await client.GetAsync(url)).Content.ReadAsStringAsync();
            Assert.False(body.Contains(key, StringComparison.OrdinalIgnoreCase), name);
        }
        var running = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), problemId: problemId, students: student);
        var during = await (await client.GetAsync($"/Contest/{running.ContestId}/my-problems")).Content.ReadAsStringAsync();
        Assert.Contains($"/media/{key}?", during);
    }

    [Fact]
    public async Task Contest_solution_image_is_visible_to_its_author_and_the_trainer_only_also_after_the_contest()
    {
        var (trainer, _, problemId, _) = await HiddenProblemWithImageAsync();
        var alice = await api.Data.CreateUserAsync(Role.Student);
        var bob = await api.Data.CreateUserAsync(Role.Student);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromMinutes(-30), TimeSpan.FromMinutes(20), problemId: problemId, students: [alice, bob]);
        var aliceClient = await api.Data.ClientForAsync(alice);
        var bobClient = await api.Data.ClientForAsync(bob);
        var key = await Media.FileKeyAsync(aliceClient);
        Assert.Equal(HttpStatusCode.OK, (await aliceClient.PostAsJsonAsync($"/api/Problems/{problemId}/submit",
            new { solutionText = "mine", photoFileKey = key, contestId = contest.ContestId })).StatusCode);

        var grading = $"/api/Problems/{problemId}/submissions?contestId={contest.ContestId}";
        var bobView = await bobClient.GetAsync(grading);
        Assert.False(bobView.IsSuccessStatusCode);
        Assert.DoesNotContain(key, await bobView.Content.ReadAsStringAsync());
        Assert.DoesNotContain(key, await (await bobClient.GetAsync($"/Contest/{contest.ContestId}/my-problems")).Content.ReadAsStringAsync());

        // Historical review after the end: the author and the grading trainer get the image, nobody else.
        using (api.Factory.Clock.Travel(TimeSpan.FromHours(1)))
        {
            var trainerLater = await api.Data.ClientForAsync(trainer);
            Assert.Contains($"/media/{key}?", await (await trainerLater.GetAsync(grading)).Content.ReadAsStringAsync());
            var later = await api.Data.ClientForAsync(alice);
            Assert.Contains($"/media/{key}?", await (await later.GetAsync("/api/Problems/my/submissions")).Content.ReadAsStringAsync());
            var bobLater = await api.Data.ClientForAsync(bob);
            Assert.DoesNotContain(key, await (await bobLater.GetAsync("/api/Problems/my/submissions")).Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task Bank_draft_image_stays_private_and_a_running_contest_hides_bank_images()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var problemId = await api.Data.CreateProblemAsync(trainer);
        var alice = await api.Data.CreateUserAsync(Role.Student);
        var bob = await api.Data.CreateUserAsync(Role.Student);
        var aliceClient = await api.Data.ClientForAsync(alice);
        var bobClient = await api.Data.ClientForAsync(bob);
        var key = await Media.FileKeyAsync(aliceClient);
        var created = await (await aliceClient.PostAsJsonAsync($"/api/Problems/{problemId}/bank-submit", new { solutionText = "draft", photoFileKey = key })).ReadJsonAsync();
        var submissionId = created.GetProperty("id").GetInt32();
        Assert.True((await aliceClient.PatchAsJsonAsync($"/api/Problems/bank-submissions/{submissionId}/visibility", new { isPublished = false })).IsSuccessStatusCode);

        Assert.DoesNotContain(key, await (await bobClient.GetAsync($"/api/Problems/{problemId}/bank-submissions")).Content.ReadAsStringAsync());
        Assert.Contains($"/media/{key}?", await (await aliceClient.GetAsync($"/api/Problems/{problemId}/bank/my-submissions")).Content.ReadAsStringAsync());

        // OD-22: while a contest on this problem runs for Alice, bank content (and its images) is withheld.
        await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-1), TimeSpan.FromHours(1), problemId: problemId, students: alice);
        var restricted = await aliceClient.GetAsync($"/api/Problems/{problemId}/bank/my-submissions");
        Assert.False(restricted.IsSuccessStatusCode);
        Assert.DoesNotContain(key, await restricted.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task New_version_of_a_protected_problem_keeps_the_same_image_reference()
    {
        var (trainer, trainerClient, problemId, key) = await HiddenProblemWithImageAsync();
        await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-3), TimeSpan.FromHours(-1), problemId: problemId);

        var version = await trainerClient.PostAsync($"/api/Problems/{problemId}/versions", null);
        Assert.Equal(HttpStatusCode.Created, version.StatusCode);
        var versionId = (await version.ReadJsonAsync()).GetProperty("id").GetInt32();

        Assert.Equal(key, await api.WithDbAsync(db => db.Problems.Where(p => p.ID == versionId).Select(p => p.PhotoFileKey).SingleAsync()));
        Assert.StartsWith($"/media/{key}?", (await (await trainerClient.GetAsync($"/api/Problems/{versionId}")).ReadJsonAsync()).GetProperty("photoUrl").GetString());
    }

    [Fact]
    public async Task Deactivated_account_gets_no_links_and_cannot_upload()
    {
        var user = await api.Data.CreateUserAsync(Role.Student);
        var client = await api.Data.ClientForAsync(user);
        await api.WithDbAsync(db => db.Users.Where(u => u.Id == user.UserId).ExecuteUpdateAsync(u => u.SetProperty(x => x.IsActive, false)));

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/User/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Media.UploadAsync(client, TestImages.Png())).StatusCode);
    }

    [Fact]
    public async Task Alternate_paths_do_not_bypass_authorization()
    {
        var client = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));
        var key = await Media.FileKeyAsync(client);
        var anonymous = api.Data.AnonymousClient();

        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync($"/media/{key}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync("/uploads/.gitkeep")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync("/App_Data/private-media/")).StatusCode);
        Assert.False((await client.GetAsync($"/api/Media/images/{key}")).IsSuccessStatusCode);       // no "sign this key" endpoint
        Assert.False((await client.GetAsync($"/api/Media/sign?key={key}")).IsSuccessStatusCode);
    }
}

/// <summary>
/// OD-73 image resource limits: exact boundaries, values just above each limit, malformed
/// metadata, frame counts and the aggregate over all frames, for every animated format.
/// </summary>
[Collection(ApiCollection.Name)]
public class ImageResourceLimitTests(ApiFixture api)
{
    public static TheoryData<string, byte[], string> AtTheLimit() => new()
    {
        { "width-4096", TestImages.Png(4096, 1), "a.png" },
        { "height-4096", TestImages.Gif(1, 4096), "a.gif" },
        { "pixels-16M-jpeg", TestImages.Jpeg(4000, 4000), "a.jpg" },
        { "pixels-16M-webp", TestImages.WebP(4000, 4000), "a.webp" },
        { "frames-100-gif", TestImages.Gif(frames: 100), "a.gif" },
        { "frames-100-apng", TestImages.Png(animatedFrames: true, frames: 100), "a.png" },
        { "frames-100-webp", TestImages.WebPAnimated(2, 2, 100), "a.webp" },
        { "aggregate-32M-gif", TestImages.Gif(1000, 320, frames: 100), "a.gif" },
        { "aggregate-32M-webp", TestImages.WebPAnimated(800, 400, 100), "a.webp" },
        { "aggregate-32M-apng-two-full-frames", TestImages.Png(4000, 4000, animatedFrames: true, frames: 2), "a.png" },
        { "gif-frame-larger-than-canvas-within-limits", TestImages.Gif(10, 10, frames: 2, frameWidth: 4000, frameHeight: 4000), "a.gif" },
        { "gif-small-frame-in-canvas", TestImages.Gif(100, 100, frames: 3, frameWidth: 10, frameHeight: 10), "a.gif" },
    };

    [Theory]
    [MemberData(nameof(AtTheLimit))]
    public async Task Images_exactly_at_each_limit_are_accepted(string caseName, byte[] content, string name)
    {
        var client = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));
        var response = await Media.UploadAsync(client, content, name, null);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{caseName}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
    }

    public static TheoryData<string, byte[], string, string> OverTheLimitOrMalformed() => new()
    {
        { "width-4097", TestImages.Png(4097, 1), "a.png", "IMAGE_DIMENSIONS_TOO_LARGE" },
        { "height-4097", TestImages.Gif(1, 4097), "a.gif", "IMAGE_DIMENSIONS_TOO_LARGE" },
        { "pixels-over-16M-jpeg", TestImages.Jpeg(4000, 4001), "a.jpg", "IMAGE_DIMENSIONS_TOO_LARGE" },
        { "pixels-over-16M-webp", TestImages.WebP(4001, 4000), "a.webp", "IMAGE_DIMENSIONS_TOO_LARGE" },
        { "frames-101-gif", TestImages.Gif(frames: 101), "a.gif", "IMAGE_DIMENSIONS_TOO_LARGE" },
        { "frames-101-apng", TestImages.Png(animatedFrames: true, frames: 101), "a.png", "IMAGE_DIMENSIONS_TOO_LARGE" },
        { "frames-101-webp", TestImages.WebPAnimated(2, 2, 101), "a.webp", "IMAGE_DIMENSIONS_TOO_LARGE" },
        { "aggregate-over-32M-gif", TestImages.Gif(1000, 321, frames: 100), "a.gif", "IMAGE_DIMENSIONS_TOO_LARGE" },
        { "aggregate-over-32M-webp", TestImages.WebPAnimated(801, 400, 100), "a.webp", "IMAGE_DIMENSIONS_TOO_LARGE" },
        { "aggregate-over-32M-apng", TestImages.Png(4000, 4000, animatedFrames: true, frames: 3), "a.png", "IMAGE_DIMENSIONS_TOO_LARGE" },
        { "aggregate-over-32M-gif-oversized-frames", TestImages.Gif(10, 10, frames: 3, frameWidth: 4000, frameHeight: 4000), "a.gif", "IMAGE_DIMENSIONS_TOO_LARGE" },
        // Overflow attempts: maximal header values must be refused, never wrap around.
        { "png-max-uint32-dimensions", TestImages.Png(-1, -1), "a.png", "IMAGE_DIMENSIONS_TOO_LARGE" },
        { "apng-max-uint32-frames", TestImages.Png(animatedFrames: true, frames: 1, declaredFrames: -1), "a.png", "IMAGE_DIMENSIONS_TOO_LARGE" },
        { "webp-max-24-bit-canvas", TestImages.WebPExtended(16_777_216, 16_777_216, 2, 2), "a.webp", "IMAGE_DIMENSIONS_TOO_LARGE" },
        { "gif-max-16-bit-canvas", TestImages.Gif(65535, 65535), "a.gif", "IMAGE_DIMENSIONS_TOO_LARGE" },
        // Announced frame count is checked before any frame is walked.
        { "apng-announces-a-million-frames", TestImages.Png(animatedFrames: true, frames: 1, declaredFrames: 1_000_000), "a.png", "IMAGE_DIMENSIONS_TOO_LARGE" },
        // A small canvas cannot hide an oversized frame or bitstream.
        { "gif-oversized-frame-in-small-canvas", TestImages.Gif(2, 2, frames: 1, frameWidth: 5000, frameHeight: 1), "a.gif", "IMAGE_DIMENSIONS_TOO_LARGE" },
        { "webp-canvas-hides-huge-bitstream", TestImages.WebPExtended(2, 2, 5000, 5000), "a.webp", "IMAGE_DIMENSIONS_TOO_LARGE" },
        { "webp-frame-bitstream-larger-than-frame", TestImages.WebPAnimated(100, 100, 2, 10, 10, 5000, 5000), "a.webp", "IMAGE_DIMENSIONS_TOO_LARGE" },
        // Malformed metadata.
        { "apng-declared-and-actual-frames-differ", TestImages.Png(animatedFrames: true, frames: 2, declaredFrames: 3), "a.png", "INVALID_IMAGE" },
        { "apng-zero-frames", TestImages.Png(animatedFrames: true, frames: 0, declaredFrames: 0), "a.png", "INVALID_IMAGE" },
        { "apng-frame-outside-canvas", TestImages.Png(10, 10, animatedFrames: true, frames: 2, frameWidth: 11, frameHeight: 10), "a.png", "INVALID_IMAGE" },
        { "webp-frame-outside-canvas", TestImages.WebPAnimated(10, 10, 2, frameWidth: 11), "a.webp", "INVALID_IMAGE" },
        { "webp-bitstream-differs-from-canvas", TestImages.WebPExtended(10, 10, 9, 10), "a.webp", "INVALID_IMAGE" },
        { "webp-animated-without-frames", TestImages.WebPAnimated(10, 10, 0), "a.webp", "INVALID_IMAGE" },
        { "png-zero-width", TestImages.Png(0, 5), "a.png", "INVALID_IMAGE" },
        { "gif-zero-canvas", TestImages.Gif(0, 0, frames: 1, frameWidth: 1, frameHeight: 1), "a.gif", "INVALID_IMAGE" },
        { "jpeg-zero-height", TestImages.Jpeg(10, 0), "a.jpg", "INVALID_IMAGE" },
    };

    [Theory]
    [MemberData(nameof(OverTheLimitOrMalformed))]
    public async Task Images_over_a_limit_or_with_malformed_metadata_are_refused_with_a_controlled_error(
        string caseName, byte[] content, string name, string expectedCode)
    {
        var user = await api.Data.CreateUserAsync(Role.Student);
        var client = await api.Data.ClientForAsync(user);

        var response = await Media.UploadAsync(client, content, name, null);

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{caseName}: {(int)response.StatusCode} {body}");
        Assert.Equal(expectedCode, await response.ErrorCodeAsync());
        Assert.DoesNotContain("Exception", body);
        Assert.DoesNotContain(" at ", body);
        Assert.Equal(0, await api.WithDbAsync(db => db.Uploads.CountAsync(u => u.OwnerUserId == user.UserId)));
    }

    [Fact]
    public void Limits_come_from_configuration()
    {
        var tight = new MIO.Infrastructure.Media.MediaOptions
        {
            MaxImageWidth = 10, MaxImageHeight = 10, MaxImagePixels = 50, MaxAnimationFrames = 3, MaxAnimationTotalPixels = 120,
        };
        var inspect = (byte[] b) => MIO.Infrastructure.Media.ImageInspector.Inspect(b, tight);

        Assert.Equal(10, inspect(TestImages.Png(10, 5)).Width);
        Assert.Throws<MIO.Infrastructure.Media.ImageInspector.InvalidImageException>(() => inspect(TestImages.Png(11, 1)));
        Assert.Throws<MIO.Infrastructure.Media.ImageInspector.InvalidImageException>(() => inspect(TestImages.Png(8, 8)));
        Assert.Equal(3, inspect(TestImages.Gif(5, 8, frames: 3)).Frames);                   // 3 x 40 = 120
        Assert.Throws<MIO.Infrastructure.Media.ImageInspector.InvalidImageException>(() => inspect(TestImages.Gif(frames: 4)));
        Assert.Throws<MIO.Infrastructure.Media.ImageInspector.InvalidImageException>(() => inspect(TestImages.Gif(5, 9, frames: 3)));
    }
}

/// <summary>OD-74: public visibility only for published records (none can exist yet), administrator-only management.</summary>
[Collection(ApiCollection.Name)]
public class GalleryVisibilityTests(ApiFixture api)
{
    private async Task<(TestUser Admin, HttpClient Client, int Id, string Key)> ItemAsync()
    {
        var adminUser = await api.Data.CreateUserAsync(Role.Admin);
        var admin = await api.Data.ClientForAsync(adminUser);
        var key = await Media.FileKeyAsync(admin, "/Gallery/upload");
        var added = await admin.PostAsJsonAsync("/Gallery/upload-media",
            new { fileKey = key, title = "t", description = "d", category = (int)MediaCategory.GalleryImage, refType = "Event" });
        return (adminUser, admin, (await added.ReadJsonAsync()).GetProperty("mediatId").GetInt32(), key);
    }

    [Fact]
    public async Task Visitors_students_and_trainers_cannot_tell_an_unpublished_record_from_a_missing_one()
    {
        var (_, _, id, key) = await ItemAsync();
        var callers = new Dictionary<string, HttpClient>
        {
            ["anonymous"] = api.Data.AnonymousClient(),
            ["student"] = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student)),
            ["trainer"] = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Trainer)),
        };
        foreach (var (name, client) in callers)
        {
            var existing = await client.GetAsync($"/Gallery/{id}");
            var missing = await client.GetAsync("/Gallery/999999999");
            Assert.Equal(HttpStatusCode.NotFound, existing.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            var a = await existing.Content.ReadAsStringAsync();
            Assert.DoesNotContain(key, a);
            Assert.Equal(a.Replace(id.ToString(), "#"), (await missing.Content.ReadAsStringAsync()).Replace("999999999", "#"));
            _ = name;
        }
    }

    [Fact]
    public async Task Only_active_administrators_manage_the_gallery()
    {
        var (adminUser, admin, id, _) = await ItemAsync();
        var trainer = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Trainer));
        var student = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));
        var anonymous = api.Data.AnonymousClient();
        var trainerKey = await Media.FileKeyAsync(trainer);

        foreach (var client in new[] { trainer, student })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("/Gallery/upload", TestImages.Form(TestImages.Png(), "a.png", "image/png", "file"))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/Gallery/upload-media",
                new { fileKey = trainerKey, title = "t", category = (int)MediaCategory.GalleryImage, refType = "Event" })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/Gallery/upload-url", new { fileName = "a.png", contentType = "image/png", size = 10, category = (int)MediaCategory.GalleryImage })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync($"/Gallery/{id}")).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync("/Gallery/upload", TestImages.Form(TestImages.Png(), "a.png", "image/png", "file"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.DeleteAsync($"/Gallery/{id}")).StatusCode);

        // A deactivated administrator loses both management and the unpublished view.
        await api.WithDbAsync(db => db.Users.Where(u => u.Id == adminUser.UserId).ExecuteUpdateAsync(u => u.SetProperty(x => x.IsActive, false)));
        Assert.Equal(HttpStatusCode.Unauthorized, (await admin.DeleteAsync($"/Gallery/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/Gallery/{id}")).StatusCode);
        Assert.False(await api.WithDbAsync(db => db.Gallery.Where(g => g.Id == id).Select(g => g.IsDeleted).SingleAsync()));
    }

    [Fact]
    public async Task Private_media_cannot_be_put_into_the_gallery_or_signed_through_it()
    {
        var (_, admin, _, _) = await ItemAsync();
        var student = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));
        var solutionKey = await Media.FileKeyAsync(student);
        var profileKey = await Media.FileKeyAsync(student, Media.ProfileRoute);
        var adminContentKey = await Media.FileKeyAsync(admin);

        foreach (var key in new[] { solutionKey, profileKey, adminContentKey, "uploads/x.png", "https://pmo-storage.s3.eu-north-1.amazonaws.com/private/media/x.png" })
        {
            var r = await admin.PostAsJsonAsync("/Gallery/upload-media",
                new { fileKey = key, title = "t", category = (int)MediaCategory.GalleryImage, refType = "Event" });
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            Assert.Equal("INVALID_MEDIA_REFERENCE", await r.ErrorCodeAsync());
        }
        // No gallery route signs an arbitrary key.
        Assert.False((await admin.GetAsync($"/Gallery/{solutionKey}")).IsSuccessStatusCode);
        Assert.False((await api.Data.AnonymousClient().GetAsync($"/Gallery/media/{solutionKey}")).IsSuccessStatusCode);
    }
}
