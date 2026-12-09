using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MIO.Core.Enums;
using MIO.Core.Settings;
using MIO.Infrastructure;
using MIO.Infrastructure.Services;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>SEC-15 (first part): a signed-in user changes their own password.</summary>
[Collection(ApiCollection.Name)]
public class PasswordChangeTests(ApiFixture api)
{
    private const string NewPassword = "Another-Synthetic-Passw0rd!";

    private HttpClient With(string accessToken)
    {
        var client = api.Data.AnonymousClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return client;
    }

    private async Task<(string Access, string Refresh)> SignInAsync(TestUser user, string password = TestSecrets.UserPassword)
    {
        var response = await api.Data.LoginRawAsync(user.UserName, password);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.ReadJsonAsync();
        return (body.GetProperty("accessToken").GetString()!, body.GetProperty("refreshToken").GetString()!);
    }

    [Fact]
    public async Task Correct_current_password_changes_it_and_signs_out_every_other_device()
    {
        var user = await api.Data.CreateUserAsync(Role.Student);
        var here = await SignInAsync(user);
        var elsewhere = await SignInAsync(user);
        var emailsBefore = api.Factory.Email.Sent.Count;
        var hashBefore = await api.WithDbAsync(db => db.Users.Where(u => u.Id == user.UserId).Select(u => u.PasswordHash).SingleAsync());

        var response = await With(here.Access).PutAsJsonAsync("/User/me/password",
            new { currentPassword = TestSecrets.UserPassword, newPassword = NewPassword });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(NewPassword, text);
        Assert.DoesNotContain(TestSecrets.UserPassword, text);

        // Stored only as a new hash.
        var row = await api.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == user.UserId));
        Assert.NotEqual(hashBefore, row.PasswordHash);
        Assert.DoesNotContain(NewPassword, System.Text.Encoding.UTF8.GetString(row.PasswordHash));

        // Old password is dead, new one works.
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.Data.LoginRawAsync(user.UserName, TestSecrets.UserPassword)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await api.Data.LoginRawAsync(user.UserName, NewPassword)).StatusCode);

        // The device that made the change stays signed in; the other one is out at once.
        Assert.Equal(HttpStatusCode.OK, (await With(here.Access).GetAsync("/User/me")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await api.Data.AnonymousClient().PostAsJsonAsync("/Auth/refresh", new { refreshToken = here.Refresh })).StatusCode);
        var other = await With(elsewhere.Access).GetAsync("/User/me");
        Assert.Equal(HttpStatusCode.Unauthorized, other.StatusCode);
        Assert.Equal("SESSION_ENDED", await other.ErrorCodeAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.Data.AnonymousClient().PostAsJsonAsync("/Auth/refresh", new { refreshToken = elsewhere.Refresh })).StatusCode);

        Assert.Equal(emailsBefore, api.Factory.Email.Sent.Count);
    }

    [Fact]
    public async Task Wrong_current_password_or_an_unacceptable_new_one_changes_nothing()
    {
        var user = await api.Data.CreateUserAsync(Role.Trainer);
        var here = await SignInAsync(user);
        var elsewhere = await SignInAsync(user);
        var client = With(here.Access);

        var wrong = await client.PutAsJsonAsync("/User/me/password", new { currentPassword = "not-the-password", newPassword = NewPassword });
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.Equal("INVALID_CREDENTIALS", await wrong.ErrorCodeAsync());

        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.PutAsJsonAsync("/User/me/password", new { currentPassword = TestSecrets.UserPassword, newPassword = "short" })).StatusCode);
        Assert.Equal("PASSWORD_UNCHANGED", await (await client.PutAsJsonAsync("/User/me/password",
            new { currentPassword = TestSecrets.UserPassword, newPassword = TestSecrets.UserPassword })).ErrorCodeAsync());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync("/User/me/password", new { newPassword = NewPassword })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await api.Data.AnonymousClient().PutAsJsonAsync("/User/me/password", new { currentPassword = TestSecrets.UserPassword, newPassword = NewPassword })).StatusCode);

        // Password and both sessions are as before.
        Assert.Equal(HttpStatusCode.OK, (await api.Data.LoginRawAsync(user.UserName, TestSecrets.UserPassword)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.Data.LoginRawAsync(user.UserName, NewPassword)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await With(elsewhere.Access).GetAsync("/User/me")).StatusCode);
    }
}

/// <summary>BUG-15, SEC-17: the acceptance e-mail.</summary>
[Collection(ApiCollection.Name)]
public class ApprovalEmailTests(ApiFixture api)
{
    private Task<bool> IsAcceptedAsync(TestUser student) =>
        api.WithDbAsync(db => db.Students.Where(s => s.Id == student.StudentId).Select(s => s.IsAccepted).SingleAsync());

    [Fact]
    public async Task Accepting_produces_one_email_and_accepting_again_produces_none()
    {
        var student = await api.Data.CreateUserAsync(Role.Student, accepted: false);
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));

        var first = await admin.PatchAsync($"/Student/{student.StudentId}/accept", null);
        var second = await admin.PatchAsync($"/Student/{student.StudentId}/accept", null);

        Assert.True(first.IsSuccessStatusCode);
        Assert.True(second.IsSuccessStatusCode);
        Assert.True(await IsAcceptedAsync(student));
        // Delivered from the e-mail outbox after the answer (approved 2026-12-09): wait for it, then make sure no second one follows.
        Assert.NotNull(await api.Factory.Email.WaitForAsync(student.Email, "Accepted in PMO"));
        await Task.Delay(500);
        Assert.Equal(1, api.Factory.Email.CountTo(student.Email));
    }

    [Fact]
    public async Task Simultaneous_accept_requests_leave_one_consistent_state_and_one_email()
    {
        var student = await api.Data.CreateUserAsync(Role.Student, accepted: false);
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));

        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => admin.PatchAsync($"/Student/{student.StudentId}/accept", null)));

        Assert.All(responses, r => Assert.True(r.IsSuccessStatusCode, $"accept -> {(int)r.StatusCode}"));
        Assert.True(await IsAcceptedAsync(student));
        Assert.NotNull(await api.Factory.Email.WaitForAsync(student.Email, "Accepted in PMO"));
        await Task.Delay(500);
        Assert.Equal(1, api.Factory.Email.CountTo(student.Email));
        Assert.Equal(HttpStatusCode.OK, (await api.Data.LoginRawAsync(student.UserName, TestSecrets.UserPassword)).StatusCode);
    }

    [Fact]
    public async Task Mail_failure_does_not_undo_the_acceptance_and_a_retry_changes_nothing()
    {
        var student = await api.Data.CreateUserAsync(Role.Student, accepted: false);
        var other = await api.Data.CreateUserAsync(Role.Student, accepted: false);
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));

        api.Factory.Email.FailuresToSimulate = 1;
        var response = await admin.PatchAsync($"/Student/{student.StudentId}/accept", null);

        Assert.True(response.IsSuccessStatusCode, $"accept -> {(int)response.StatusCode}");
        Assert.True(await IsAcceptedAsync(student));
        Assert.Equal(0, api.Factory.Email.CountTo(student.Email));
        // Nobody else was affected by the failure or by the retry.
        Assert.False(await IsAcceptedAsync(other));

        // A retry is not a new transition: still accepted, and still no second attempt to mail.
        Assert.True((await admin.PatchAsync($"/Student/{student.StudentId}/accept", null)).IsSuccessStatusCode);
        Assert.True(await IsAcceptedAsync(student));
        Assert.Equal(0, api.Factory.Email.CountTo(student.Email));
    }

    [Fact]
    public async Task Only_an_admin_can_accept()
    {
        var student = await api.Data.CreateUserAsync(Role.Student, accepted: false);
        foreach (var role in new[] { Role.Trainer, Role.Student })
        {
            var client = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(role));
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PatchAsync($"/Student/{student.StudentId}/accept", null)).StatusCode);
        }
        Assert.False(await IsAcceptedAsync(student));
        Assert.Equal(0, api.Factory.Email.CountTo(student.Email));
    }

    [Fact]
    public void Name_in_the_acceptance_email_is_html_encoded()
    {
        var service = new EmailService(NullLogger<EmailService>.Instance, new EmailSettings());

        var body = service.AcceptedInMIOBody("<script>alert('x')</script><img src=x onerror=1> & \"Co\"");

        Assert.DoesNotContain("<script>", body);
        Assert.DoesNotContain("<img", body);
        Assert.Contains("&lt;script&gt;", body);
        Assert.Contains("&amp;", body);
        Assert.Contains("&quot;Co&quot;", body);
    }
}

/// <summary>A separate host with its own low limits and its own disposable database.</summary>
public sealed class LimitedHost : IAsyncDisposable
{
    private sealed class Factory(IDictionary<string, string?> overrides) : PmoApiFactory
    {
        protected override IDictionary<string, string?> Overrides => overrides;
    }

    public PmoApiFactory Api { get; }
    public TestData Data { get; }

    private LimitedHost(PmoApiFactory api)
    {
        Api = api;
        Data = new TestData(api);
    }

    public static async Task<LimitedHost> StartAsync(params (string Key, string Value)[] settings)
    {
        var factory = new Factory(settings.ToDictionary(s => s.Key, s => (string?)s.Value));
        TestDatabase.EnsureSafe(factory.Database.ConnectionString);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            TestDatabase.EnsureSafe(db.Database.GetConnectionString()!);
            await db.Database.MigrateAsync();
        }
        return new LimitedHost(factory);
    }

    public Task<HttpResponseMessage> LoginAsync(string userName, string password, string? forwardedFor = null)
    {
        var client = Api.CreateApiClient();
        if (forwardedFor != null) client.DefaultRequestHeaders.Add("X-Forwarded-For", forwardedFor);
        return client.PostAsJsonAsync("/Auth/auth", new { userName, password });
    }

    public ValueTask DisposeAsync()
    {
        Api.Dispose();
        Api.Database.Drop();
        return ValueTask.CompletedTask;
    }
}

/// <summary>OD-36: layered, configurable limits for sign-in and registration.</summary>
[Collection(ApiCollection.Name)]
public class LoginAndRegistrationLimitTests(ApiFixture api)
{
    private const string Wrong = "definitely-not-the-password";

    private static async Task AssertLimitedAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal("RATE_LIMITED", await response.ErrorCodeAsync());
        Assert.True(response.Headers.RetryAfter?.Delta > TimeSpan.Zero, "Retry-After header");
        Assert.DoesNotContain("accessToken", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Account_is_paused_after_too_many_wrong_passwords_whatever_the_spelling_and_recovers_by_itself()
    {
        Assert.NotNull(api);
        await using var host = await LimitedHost.StartAsync(("RateLimiting:Login:FailuresPerAccount", "3"));
        var victim = await host.Data.CreateUserAsync(Role.Student);
        var neighbour = await host.Data.CreateUserAsync(Role.Student);

        // Letter case and surrounding spaces do not open a fresh allowance.
        foreach (var spelling in new[] { victim.UserName, victim.UserName.ToUpperInvariant(), "  " + victim.UserName + " " })
        {
            var attempt = await host.LoginAsync(spelling, Wrong);
            Assert.Equal(HttpStatusCode.Unauthorized, attempt.StatusCode);
            Assert.Equal("INVALID_CREDENTIALS", await attempt.ErrorCodeAsync());
        }

        // Paused now — even the correct password is not checked.
        await AssertLimitedAsync(await host.LoginAsync(victim.UserName, TestSecrets.UserPassword));
        await AssertLimitedAsync(await host.LoginAsync(victim.UserName.ToUpperInvariant(), Wrong));

        // Someone else on the same network signs in normally.
        Assert.Equal(HttpStatusCode.OK, (await host.LoginAsync(neighbour.UserName, TestSecrets.UserPassword)).StatusCode);

        // The pause ends by itself after the window; nothing is locked permanently.
        using (host.Api.Clock.Travel(TimeSpan.FromMinutes(15) + TimeSpan.FromSeconds(5)))
            Assert.Equal(HttpStatusCode.OK, (await host.LoginAsync(victim.UserName, TestSecrets.UserPassword)).StatusCode);
    }

    [Fact]
    public async Task Names_that_do_not_exist_are_limited_exactly_like_real_ones()
    {
        await using var host = await LimitedHost.StartAsync(("RateLimiting:Login:FailuresPerAccount", "3"));
        var real = await host.Data.CreateUserAsync(Role.Student);
        var ghost = "ghost" + Guid.NewGuid().ToString("N")[..10];

        var transcripts = new Dictionary<string, List<string>>();
        foreach (var name in new[] { real.UserName, ghost })
        {
            var seen = transcripts[name] = [];
            for (var i = 0; i < 5; i++)
            {
                var response = await host.LoginAsync(name, Wrong);
                seen.Add($"{(int)response.StatusCode}:{await response.ErrorCodeAsync()}");
            }
        }

        Assert.Equal(transcripts[real.UserName], transcripts[ghost]);
        Assert.Equal(["401:INVALID_CREDENTIALS", "401:INVALID_CREDENTIALS", "401:INVALID_CREDENTIALS", "429:RATE_LIMITED", "429:RATE_LIMITED"], transcripts[ghost]);
    }

    [Fact]
    public async Task Correct_password_clears_that_accounts_failures()
    {
        await using var host = await LimitedHost.StartAsync(("RateLimiting:Login:FailuresPerAccount", "3"));
        var user = await host.Data.CreateUserAsync(Role.Student);

        for (var round = 0; round < 3; round++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await host.LoginAsync(user.UserName, Wrong)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await host.LoginAsync(user.UserName, Wrong)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await host.LoginAsync(user.UserName, TestSecrets.UserPassword)).StatusCode);
        }
    }

    [Fact]
    public async Task Failures_from_one_address_are_limited_across_accounts_and_forwarding_headers_do_not_help()
    {
        await using var host = await LimitedHost.StartAsync(
            ("RateLimiting:Login:FailuresPerAddress", "4"), ("RateLimiting:Login:FailuresPerAccount", "1000"));
        var users = new List<TestUser>();
        for (var i = 0; i < 4; i++) users.Add(await host.Data.CreateUserAsync(Role.Student));
        var signedIn = await (await host.LoginAsync(users[3].UserName, TestSecrets.UserPassword)).ReadJsonAsync();

        // Three wrong guesses on different accounts, each pretending to come from elsewhere.
        for (var i = 0; i < 3; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await host.LoginAsync(users[i].UserName, Wrong, forwardedFor: $"203.0.113.{i + 1}")).StatusCode);

        // A valid sign-in from the same address neither is blocked nor wipes the count.
        Assert.Equal(HttpStatusCode.OK, (await host.LoginAsync(users[3].UserName, TestSecrets.UserPassword)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.LoginAsync(users[0].UserName, Wrong, forwardedFor: "198.51.100.7")).StatusCode);

        // Fifth failure is not even evaluated, for any account and any claimed address.
        await AssertLimitedAsync(await host.LoginAsync(users[1].UserName, Wrong, forwardedFor: "198.51.100.99"));
        await AssertLimitedAsync(await host.LoginAsync(users[2].UserName, TestSecrets.UserPassword));

        // People who are already signed in keep renewing: renewal has its own budget.
        var refresh = await host.Api.CreateApiClient().PostAsJsonAsync("/Auth/refresh", new { refreshToken = signedIn.GetProperty("refreshToken").GetString() });
        Assert.Equal(HttpStatusCode.OK, refresh.StatusCode);
    }

    [Fact]
    public async Task Repeated_sign_ins_with_a_correct_password_are_bounded_per_account()
    {
        await using var host = await LimitedHost.StartAsync(("RateLimiting:Login:AttemptsPerAccount", "3"));
        var user = await host.Data.CreateUserAsync(Role.Student);
        var other = await host.Data.CreateUserAsync(Role.Student);

        for (var i = 0; i < 3; i++)
            Assert.Equal(HttpStatusCode.OK, (await host.LoginAsync(user.UserName, TestSecrets.UserPassword)).StatusCode);

        await AssertLimitedAsync(await host.LoginAsync(user.UserName, TestSecrets.UserPassword));
        Assert.Equal(HttpStatusCode.OK, (await host.LoginAsync(other.UserName, TestSecrets.UserPassword)).StatusCode);
    }

    [Fact]
    public async Task Registration_is_limited_per_email_address_regardless_of_letter_case()
    {
        await using var host = await LimitedHost.StartAsync(("RateLimiting:Registration:PerEmailLimit", "2"));
        var client = host.Api.CreateApiClient();
        var local = "applicant" + Guid.NewGuid().ToString("N")[..8];
        object Body(string email) => new
        {
            firstName = "Synthetic", lastName = "Applicant", email, profileImageUrl = "",
            userName = "u" + Guid.NewGuid().ToString("N")[..12], password = "A-synthetic-Passw0rd", roleID = (int)Role.Student,
        };

        var first = await client.PostAsJsonAsync("/User/register", Body($"{local}@example.test"));
        var second = await client.PostAsJsonAsync("/User/register", Body($"{local.ToUpperInvariant()}@EXAMPLE.test"));
        var third = await client.PostAsJsonAsync("/User/register", Body($"{local}@Example.Test"));

        Assert.True(first.IsSuccessStatusCode, $"first -> {(int)first.StatusCode}");
        // The second attempt is for an address that now has an account: generic answer (OD-59).
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        await AssertLimitedAsync(third);

        // Another applicant on the same network is not affected.
        Assert.True((await client.PostAsJsonAsync("/User/register", Body($"other{local}@example.test"))).IsSuccessStatusCode);
        Assert.Equal(2, await CountUsersAsync(host));
    }

    private static async Task<int> CountUsersAsync(LimitedHost host)
    {
        using var scope = host.Api.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Users.CountAsync();
    }

    [Fact]
    public async Task Guessing_the_current_password_while_signed_in_is_limited_too()
    {
        await using var host = await LimitedHost.StartAsync(("RateLimiting:Login:FailuresPerAccount", "3"));
        var user = await host.Data.CreateUserAsync(Role.Student);
        var client = await host.Data.ClientForAsync(user);
        object Attempt(string current) => new { currentPassword = current, newPassword = "Another-Synthetic-Passw0rd!" };

        for (var i = 0; i < 3; i++)
            Assert.Equal("INVALID_CREDENTIALS", await (await client.PutAsJsonAsync("/User/me/password", Attempt(Wrong))).ErrorCodeAsync());

        await AssertLimitedAsync(await client.PutAsJsonAsync("/User/me/password", Attempt(TestSecrets.UserPassword)));
        Assert.Equal(HttpStatusCode.OK, (await host.LoginAsync(user.UserName, TestSecrets.UserPassword)).StatusCode);
    }

    [Fact]
    public void Approved_defaults_apply_when_nothing_is_configured()
    {
        var clock = new TestClock();
        var throttle = new AccountThrottle(new AttemptLimiter(clock), new ConfigurationBuilder().Build(), NullLogger<AccountThrottle>.Instance);

        // 10 wrong passwords per account in 15 minutes.
        for (var i = 0; i < 10; i++)
        {
            throttle.EnsurePasswordCheckAllowed("account", $"address-{i}", countAttempt: false);
            throttle.RecordFailedPassword("account", $"address-{i}");
        }
        var limited = Assert.Throws<AppException>(() => throttle.EnsurePasswordCheckAllowed("account", "address-x", countAttempt: false));
        Assert.Equal(429, limited.StatusCode);
        Assert.InRange(limited.RetryAfterSeconds ?? 0, 1, 15 * 60);

        // 50 wrong passwords per address in 15 minutes.
        for (var i = 0; i < 50; i++)
        {
            throttle.EnsurePasswordCheckAllowed($"someone-{i}", "school", countAttempt: false);
            throttle.RecordFailedPassword($"someone-{i}", "school");
        }
        Assert.Throws<AppException>(() => throttle.EnsurePasswordCheckAllowed("newcomer", "school", countAttempt: false));

        // 3 registrations per e-mail address per hour.
        for (var i = 0; i < 3; i++) throttle.EnsureRegistrationAllowedForEmail(" Person@Example.test ");
        Assert.Throws<AppException>(() => throttle.EnsureRegistrationAllowedForEmail("person@example.TEST"));
        throttle.EnsureRegistrationAllowedForEmail("someone.else@example.test");

        // Everything recovers when its window has passed.
        using (clock.Travel(TimeSpan.FromMinutes(61)))
        {
            throttle.EnsurePasswordCheckAllowed("account", "school", countAttempt: false);
            throttle.EnsureRegistrationAllowedForEmail("person@example.test");
        }
    }

    [Fact]
    public void Sliding_window_counts_exactly_and_reports_the_wait()
    {
        var clock = new TestClock();
        var limiter = new AttemptLimiter(clock);
        var window = TimeSpan.FromMinutes(10);

        Assert.True(limiter.TryConsume("k", 2, window, out _));
        using (clock.Travel(TimeSpan.FromMinutes(4)))
        {
            Assert.True(limiter.TryConsume("k", 2, window, out _));
            Assert.False(limiter.TryConsume("k", 2, window, out var wait));
            Assert.InRange(wait.TotalMinutes, 5.9, 6.01);       // until the first event leaves the window
            Assert.True(limiter.TryConsume("other", 2, window, out _));
        }
        using (clock.Travel(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1)))
        {
            Assert.True(limiter.TryConsume("k", 2, window, out _)); // first event expired, second still counts
            Assert.False(limiter.TryConsume("k", 2, window, out _));
        }
    }
}
