using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MIO.Core.Entities;
using MIO.Core.Enums;
using MIO.Infrastructure;
using MIO.Infrastructure.Services;
using MIO2.Tests.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace MIO2.Tests;

/// <summary>OD-57: the e-mail address changes only after the new one is confirmed; then every session ends.</summary>
[Collection(ApiCollection.Name)]
public class EmailChangeTests(ApiFixture api)
{
    private const string ConfirmSubject = "Confirm your new e-mail";
    private const string NoticeSubject = "change of your e-mail address was requested";
    private const string InvalidLink = "INVALID_OR_EXPIRED_LINK";

    private sealed record Device(string Access, string Refresh);

    private static string NewAddress() => $"moved{Guid.NewGuid():N}@example.test";

    private HttpClient With(string access)
    {
        var client = api.Data.AnonymousClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", access);
        return client;
    }

    private async Task<Device> SignInAsync(TestUser user)
    {
        var body = await api.Data.LoginAsync(user);
        return new Device(body.GetProperty("accessToken").GetString()!, body.GetProperty("refreshToken").GetString()!);
    }

    private Task<User> RowAsync(TestUser user) => api.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == user.UserId));

    private Task<HttpResponseMessage> RequestAsync(Device device, string newEmail, string password = TestSecrets.UserPassword) =>
        With(device.Access).PostAsJsonAsync("/User/me/email-change", new { newEmail, currentPassword = password });

    private Task<HttpResponseMessage> ConfirmAsync(string token) =>
        api.Data.AnonymousClient().PostAsJsonAsync("/Auth/confirm-email-change", new { token });

    private async Task<string> LinkTokenAsync(string newEmail, int expectedCount = 1)
    {
        var mail = await api.Factory.Email.WaitForAsync(newEmail, ConfirmSubject, expectedCount);
        Assert.True(mail != null, "no confirmation e-mail arrived at the new address");
        return FakeEmailService.TokenIn(mail!);
    }

    private async Task AssertSignedInAsync(Device device)
    {
        Assert.Equal(HttpStatusCode.OK, (await With(device.Access).GetAsync("/User/me")).StatusCode);
    }

    [Fact]
    public async Task Address_changes_only_after_confirmation_and_then_every_session_of_the_account_ends()
    {
        var user = await api.Data.CreateUserAsync(Role.Trainer);
        var bystander = await api.Data.CreateUserAsync(Role.Student);
        var phone = await SignInAsync(user);
        var laptop = await SignInAsync(user);
        var other = await SignInAsync(bystander);
        var before = await RowAsync(user);
        var newEmail = NewAddress();

        // The request needs the current password and a usable address.
        Assert.Equal("INVALID_CREDENTIALS", await (await RequestAsync(phone, newEmail, "not-the-password")).ErrorCodeAsync());
        foreach (var bad in new[] { "", "not-an-address", "two words@example.test", new string('a', 300) + "@example.test" })
            Assert.Equal("INVALID_EMAIL", await (await RequestAsync(phone, bad)).ErrorCodeAsync());
        Assert.Equal("EMAIL_UNCHANGED", await (await RequestAsync(phone, "  " + user.Email.ToUpperInvariant() + " ")).ErrorCodeAsync());
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await api.Data.AnonymousClient().PostAsJsonAsync("/User/me/email-change", new { newEmail, currentPassword = TestSecrets.UserPassword })).StatusCode);
        Assert.Equal(0, await api.WithDbAsync(db => db.UserTokens.CountAsync(t => t.UserId == user.UserId)));

        // ── Request ──
        var request = await RequestAsync(phone, "  " + newEmail + " ");
        Assert.Equal(HttpStatusCode.OK, request.StatusCode);
        var requestText = await request.Content.ReadAsStringAsync();
        Assert.DoesNotContain("token", requestText, StringComparison.OrdinalIgnoreCase);

        // Nothing about the account has changed: address, verification, sessions, sign-in.
        var pending = await RowAsync(user);
        Assert.Equal((before.Email, before.EmailVerifiedAt, before.EmailVerificationExempt), (pending.Email, pending.EmailVerifiedAt, pending.EmailVerificationExempt));
        await AssertSignedInAsync(phone);
        await AssertSignedInAsync(laptop);
        Assert.Equal(HttpStatusCode.OK, (await api.Data.LoginRawAsync(user.UserName, TestSecrets.UserPassword)).StatusCode);

        // A link went to the new address, a notice to the current one.
        var token = await LinkTokenAsync(newEmail);
        var notice = await api.Factory.Email.WaitForAsync(user.Email, NoticeSubject);
        Assert.NotNull(notice);
        Assert.Contains(newEmail, notice!.Body);
        Assert.DoesNotContain("token=", notice.Body);
        var stored = await api.WithDbAsync(db => db.UserTokens.AsNoTracking().SingleAsync(t => t.UserId == user.UserId));
        Assert.Equal((UserTokenPurpose.EmailChange, newEmail), (stored.Purpose, stored.Email));
        Assert.NotEqual(token, stored.TokenHash);
        Assert.InRange((stored.ExpiresAt - stored.CreatedAt).TotalHours, 23.99, 24.01);

        // The link is of its own kind: it does nothing at the other link endpoints, and is not used up there.
        foreach (var (route, body) in new (string, object)[]
                 {
                     ("/Auth/verify-email", new { token }),
                     ("/Auth/activate", new { token, newPassword = "Chosen-By-The-Owner-1!" }),
                     ("/Auth/reset-password", new { token, newPassword = "Chosen-By-The-Owner-1!" }),
                 })
            Assert.Equal(InvalidLink, await (await api.Data.AnonymousClient().PostAsJsonAsync(route, body)).ErrorCodeAsync());
        Assert.Equal(before.Email, (await RowAsync(user)).Email);

        // ── Confirm ──
        var confirm = await ConfirmAsync(token);
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        var confirmText = await confirm.Content.ReadAsStringAsync();
        Assert.DoesNotContain("accessToken", confirmText);
        Assert.DoesNotContain("refreshToken", confirmText);

        var after = await RowAsync(user);
        Assert.Equal(newEmail, after.Email);
        Assert.NotNull(after.EmailVerifiedAt);
        Assert.Equal((before.RoleID, before.IsActive, before.UserName, before.EmailVerificationExempt, before.MustChangePassword),
            (after.RoleID, after.IsActive, after.UserName, after.EmailVerificationExempt, after.MustChangePassword));
        Assert.True(await api.WithDbAsync(db => db.Trainers.AnyAsync(t => t.Id == user.TrainerId && t.IsAccepted)));

        // Every device of the account is out — access token and refresh token — and nobody was signed in.
        foreach (var device in new[] { phone, laptop })
        {
            var old = await With(device.Access).GetAsync("/User/me");
            Assert.Equal(HttpStatusCode.Unauthorized, old.StatusCode);
            Assert.Equal("SESSION_ENDED", await old.ErrorCodeAsync());
            Assert.Equal(HttpStatusCode.Unauthorized, (await api.Data.AnonymousClient().PostAsJsonAsync("/Auth/refresh", new { refreshToken = device.Refresh })).StatusCode);
        }
        Assert.Equal(0, await api.WithDbAsync(db => db.UserSessions.CountAsync(s => s.UserId == user.UserId && s.RevokedAt == null)));
        Assert.True(await api.WithDbAsync(db => db.UserSessions.Where(s => s.UserId == user.UserId).AllAsync(s => s.RevokedReason == "EmailChanged" || s.RevokedAt != null)));
        Assert.True(await api.WithDbAsync(db => db.UserSessions.AnyAsync(s => s.UserId == user.UserId && s.RevokedReason == "EmailChanged")));
        // Session rows are kept, and another user's session is untouched.
        Assert.True(await api.WithDbAsync(db => db.UserSessions.CountAsync(s => s.UserId == user.UserId)) >= 3);
        await AssertSignedInAsync(other);
        Assert.Equal(bystander.Email, (await RowAsync(bystander)).Email);

        // The user signs in again, with the same name and password.
        Assert.Equal(HttpStatusCode.OK, (await api.Data.LoginRawAsync(user.UserName, TestSecrets.UserPassword)).StatusCode);

        // Used once.
        Assert.Equal(InvalidLink, await (await ConfirmAsync(token)).ErrorCodeAsync());
        Assert.Equal(newEmail, (await RowAsync(user)).Email);
    }

    [Fact]
    public async Task Address_of_another_account_is_answered_like_a_usable_one_and_changes_nothing()
    {
        var user = await api.Data.CreateUserAsync(Role.Student);
        var taken = await api.Data.CreateUserAsync(Role.Student);
        var device = await SignInAsync(user);

        var usable = await RequestAsync(device, NewAddress());
        var duplicate = await RequestAsync(device, taken.Email.ToUpperInvariant());

        Assert.Equal(HttpStatusCode.OK, duplicate.StatusCode);
        Assert.Equal(await usable.Content.ReadAsStringAsync(), await duplicate.Content.ReadAsStringAsync());
        // No link for the taken address, and nothing at all to its real owner.
        Assert.Equal(0, await api.WithDbAsync(db => db.UserTokens.CountAsync(t => t.UserId == user.UserId && t.Email == taken.Email)));
        Assert.Null(await api.Factory.Email.WaitForAsync(taken.Email, ConfirmSubject, timeoutMs: 400));
        Assert.Equal(user.Email, (await RowAsync(user)).Email);
    }

    [Fact]
    public async Task Uniqueness_is_checked_again_at_confirmation_and_a_failed_confirmation_changes_nothing()
    {
        var user = await api.Data.CreateUserAsync(Role.Student);
        var other = await api.Data.CreateUserAsync(Role.Student);
        var device = await SignInAsync(user);
        var newEmail = NewAddress();
        Assert.Equal(HttpStatusCode.OK, (await RequestAsync(device, newEmail)).StatusCode);
        var token = await LinkTokenAsync(newEmail);
        // Meanwhile another account ends up with that address.
        await api.WithDbAsync(db => db.Users.Where(u => u.Id == other.UserId).ExecuteUpdateAsync(u => u.SetProperty(x => x.Email, newEmail)));

        Assert.Equal(InvalidLink, await (await ConfirmAsync(token)).ErrorCodeAsync());

        var row = await RowAsync(user);
        Assert.Equal(user.Email, row.Email);
        Assert.NotNull(row.EmailVerifiedAt);
        Assert.Equal(1, await api.WithDbAsync(db => db.Users.CountAsync(u => u.Email == newEmail)));
        // A failed confirmation ends no session.
        await AssertSignedInAsync(device);
        Assert.Equal(HttpStatusCode.OK, (await api.Data.AnonymousClient().PostAsJsonAsync("/Auth/refresh", new { refreshToken = device.Refresh })).StatusCode);
    }

    [Theory]
    [InlineData(-60, true)]
    [InlineData(1, false)]
    public async Task Confirmation_link_is_valid_for_24_hours_and_an_expired_one_leaves_the_address_and_sessions_alone(int secondsFromExpiry, bool accepted)
    {
        var user = await api.Data.CreateUserAsync(Role.Student);
        var newEmail = NewAddress();
        Assert.Equal(HttpStatusCode.OK, (await RequestAsync(await SignInAsync(user), newEmail)).StatusCode);
        var token = await LinkTokenAsync(newEmail);

        using (api.Factory.Clock.Travel(TimeSpan.FromHours(24) + TimeSpan.FromSeconds(secondsFromExpiry)))
        {
            var response = await ConfirmAsync(token);
            if (accepted) Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            else Assert.Equal(InvalidLink, await response.ErrorCodeAsync());
        }

        Assert.Equal(accepted ? newEmail : user.Email, (await RowAsync(user)).Email);
        Assert.Equal(accepted, await api.WithDbAsync(db => db.UserSessions.AnyAsync(s => s.UserId == user.UserId && s.RevokedReason == "EmailChanged")));
    }

    [Fact]
    public async Task Newer_request_cancels_the_older_one()
    {
        var user = await api.Data.CreateUserAsync(Role.Student);
        var device = await SignInAsync(user);
        var first = NewAddress();
        var second = NewAddress();
        Assert.Equal(HttpStatusCode.OK, (await RequestAsync(device, first)).StatusCode);
        var firstToken = await LinkTokenAsync(first);
        Assert.Equal(HttpStatusCode.OK, (await RequestAsync(device, second)).StatusCode);
        var secondToken = await LinkTokenAsync(second);

        // The older link is dead and cannot bring the first address back.
        Assert.Equal(InvalidLink, await (await ConfirmAsync(firstToken)).ErrorCodeAsync());
        Assert.Equal(user.Email, (await RowAsync(user)).Email);
        Assert.Equal(1, await api.WithDbAsync(db => db.UserTokens.CountAsync(t => t.UserId == user.UserId && t.UsedAt == null && t.RevokedAt == null)));

        Assert.Equal(HttpStatusCode.OK, (await ConfirmAsync(secondToken)).StatusCode);
        Assert.Equal(second, (await RowAsync(user)).Email);
        Assert.Equal(InvalidLink, await (await ConfirmAsync(firstToken)).ErrorCodeAsync());
        Assert.Equal(second, (await RowAsync(user)).Email);
    }

    [Fact]
    public async Task Simultaneous_confirmations_apply_the_change_exactly_once()
    {
        var user = await api.Data.CreateUserAsync(Role.Student);
        var newEmail = NewAddress();
        Assert.Equal(HttpStatusCode.OK, (await RequestAsync(await SignInAsync(user), newEmail)).StatusCode);
        var token = await LinkTokenAsync(newEmail);

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => ConfirmAsync(token)));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Equal(7, responses.Count(r => r.StatusCode == HttpStatusCode.BadRequest));
        Assert.Equal(newEmail, (await RowAsync(user)).Email);
        Assert.Equal(1, await api.WithDbAsync(db => db.UserTokens.CountAsync(t => t.UserId == user.UserId && t.UsedAt != null)));
    }

    [Fact]
    public async Task Confirmation_cancels_pending_recovery_links_and_cannot_be_used_on_a_deactivated_account()
    {
        var anonymous = api.Data.AnonymousClient();

        // A recovery link requested before the change is dead afterwards.
        var user = await api.Data.CreateUserAsync(Role.Student);
        var newEmail = NewAddress();
        await anonymous.PostAsJsonAsync("/Auth/forgot-password", new { email = user.Email });
        var recovery = FakeEmailService.TokenIn((await api.Factory.Email.WaitForAsync(user.Email, "Reset your password"))!);
        Assert.Equal(HttpStatusCode.OK, (await RequestAsync(await SignInAsync(user), newEmail)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ConfirmAsync(await LinkTokenAsync(newEmail))).StatusCode);
        Assert.Equal(InvalidLink, await (await anonymous.PostAsJsonAsync("/Auth/reset-password", new { token = recovery, newPassword = "Recovered-Passw0rd-1!" })).ErrorCodeAsync());
        Assert.Equal(HttpStatusCode.OK, (await api.Data.LoginRawAsync(user.UserName, TestSecrets.UserPassword)).StatusCode);

        // Deactivated after asking: the link is dead, the address stays, the account stays deactivated.
        var gone = await api.Data.CreateUserAsync(Role.Student);
        var goneEmail = NewAddress();
        Assert.Equal(HttpStatusCode.OK, (await RequestAsync(await SignInAsync(gone), goneEmail)).StatusCode);
        var goneToken = await LinkTokenAsync(goneEmail);
        await api.WithDbAsync(db => db.Users.Where(u => u.Id == gone.UserId).ExecuteUpdateAsync(u => u.SetProperty(x => x.IsActive, false)));
        Assert.Equal(InvalidLink, await (await ConfirmAsync(goneToken)).ErrorCodeAsync());
        var row = await RowAsync(gone);
        Assert.Equal((gone.Email, false), (row.Email, row.IsActive));
    }

    [Fact]
    public async Task Administrator_can_start_the_change_for_an_account_in_use_but_the_owner_still_has_to_confirm()
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var legacy = await api.Data.CreateUserAsync(Role.Student, verified: false, exempt: true);
        var device = await SignInAsync(legacy);
        var newEmail = NewAddress();

        // Nobody but an administrator can use the administrative request.
        foreach (var role in new[] { Role.Trainer, Role.Student })
            Assert.Equal(HttpStatusCode.Forbidden,
                (await (await api.Data.ClientForAsync(await api.Data.CreateUserAsync(role))).PostAsJsonAsync($"/User/{legacy.UserId}/email-change", new { newEmail })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync($"/User/{int.MaxValue}/email-change", new { newEmail })).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync($"/User/{legacy.UserId}/email-change", new { newEmail })).StatusCode);

        // Still the old address and the same access until the owner confirms.
        Assert.Equal(legacy.Email, (await RowAsync(legacy)).Email);
        await AssertSignedInAsync(device);

        Assert.Equal(HttpStatusCode.OK, (await ConfirmAsync(await LinkTokenAsync(newEmail))).StatusCode);
        var row = await RowAsync(legacy);
        Assert.Equal(newEmail, row.Email);
        Assert.NotNull(row.EmailVerifiedAt);          // this address really was proven
        Assert.True(row.EmailVerificationExempt);     // the legacy marker itself is left as it was
        Assert.Equal(HttpStatusCode.Unauthorized, (await With(device.Access).GetAsync("/User/me")).StatusCode);

        // An account that never confirmed its address is not handled by this workflow …
        var unverified = await api.Data.CreateUserAsync(Role.Student, verified: false);
        Assert.Equal("EMAIL_CHANGE_UNAVAILABLE", await (await admin.PostAsJsonAsync($"/User/{unverified.UserId}/email-change", new { newEmail = NewAddress() })).ErrorCodeAsync());
        // … and a deactivated one gets the same answer as any other, but no link.
        var inactive = await api.Data.CreateUserAsync(Role.Student, active: false);
        var inactiveTarget = NewAddress();
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync($"/User/{inactive.UserId}/email-change", new { newEmail = inactiveTarget })).StatusCode);
        Assert.Equal(0, await api.WithDbAsync(db => db.UserTokens.CountAsync(t => t.UserId == inactive.UserId)));
    }

    [Fact]
    public async Task Requests_are_limited_per_account()
    {
        Assert.NotNull(api);
        await using var host = await LimitedHost.StartAsync(("AccountLinks:RequestsPerHour", "3"));
        var user = await host.Data.CreateUserAsync(Role.Student);
        var client = await host.Data.ClientForAsync(user);

        for (var i = 0; i < 3; i++)
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/User/me/email-change", new { newEmail = NewAddress(), currentPassword = TestSecrets.UserPassword })).StatusCode);

        var limited = await client.PostAsJsonAsync("/User/me/email-change", new { newEmail = NewAddress(), currentPassword = TestSecrets.UserPassword });
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.True(limited.Headers.RetryAfter?.Delta > TimeSpan.Zero);
        using var scope = host.Api.Services.CreateScope();
        Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<AppDbContext>().UserTokens.CountAsync(t => t.UserId == user.UserId && t.UsedAt == null && t.RevokedAt == null));
    }
}

/// <summary>OD-63: signing in cannot be used to find out whether a registration created an account.</summary>
[Collection(ApiCollection.Name)]
public class SignInProbeTests(ApiFixture api, ITestOutputHelper output)
{
    private const string Password = "A-synthetic-Passw0rd";

    private static string NewName() => "probe" + Guid.NewGuid().ToString("N")[..10];

    private static object Registration(string userName, string email, string? phone = null) => new
    {
        firstName = "Synthetic", lastName = "Applicant", email, userName, phoneNumber = phone,
        profileImageUrl = "", password = Password, roleID = (int)Role.Student,
    };

    private static async Task<string> SignatureAsync(HttpResponseMessage response) =>
        $"{(int)response.StatusCode}|{await response.Content.ReadAsStringAsync()}|{string.Join(",", response.Headers.Select(h => h.Key).Where(k => k is not "Date").OrderBy(k => k))}";

    [Fact]
    public async Task Sign_in_after_registering_answers_the_same_whether_or_not_an_account_was_created()
    {
        var existing = await api.Data.CreateUserAsync(Role.Student);
        var existingPhone = await api.WithDbAsync(db => db.Users.Where(u => u.Id == existing.UserId).Select(u => u.PhoneNumber!).SingleAsync());
        var anonymous = api.Data.AnonymousClient();
        var (created, emailTaken, phoneTaken) = (NewName(), NewName(), NewName());

        Assert.Equal(HttpStatusCode.OK, (await anonymous.PostAsJsonAsync("/User/register", Registration(created, $"{created}@example.test"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.PostAsJsonAsync("/User/register", Registration(emailTaken, existing.Email))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.PostAsJsonAsync("/User/register", Registration(phoneTaken, $"{phoneTaken}@example.test", existingPhone))).StatusCode);
        Assert.True(await api.WithDbAsync(db => db.Users.AnyAsync(u => u.UserName == created)));
        Assert.False(await api.WithDbAsync(db => db.Users.AnyAsync(u => u.UserName == emailTaken || u.UserName == phoneTaken)));

        // The probe: sign in with the name and password just chosen.
        var signatures = new Dictionary<string, string>
        {
            ["account was created (address free)"] = await SignatureAsync(await api.Data.LoginRawAsync(created, Password)),
            ["no account (address taken)"] = await SignatureAsync(await api.Data.LoginRawAsync(emailTaken, Password)),
            ["no account (phone taken)"] = await SignatureAsync(await api.Data.LoginRawAsync(phoneTaken, Password)),
            ["created account, wrong password"] = await SignatureAsync(await api.Data.LoginRawAsync(created, "another-password")),
            ["name that was never used"] = await SignatureAsync(await api.Data.LoginRawAsync(NewName(), Password)),
        };

        Assert.Single(signatures.Values.Distinct());
        var answer = signatures.Values.First();
        Assert.StartsWith("401|", answer);
        Assert.Contains("INVALID_CREDENTIALS", answer);
        Assert.Contains("Unable to sign in", answer);
        Assert.DoesNotContain("UNVERIFIED", answer);
        Assert.DoesNotContain("accessToken", answer);
    }

    [Fact]
    public async Task Accounts_awaiting_verification_or_activation_are_indistinguishable_from_wrong_credentials_also_in_the_limits()
    {
        Assert.NotNull(api);
        await using var host = await LimitedHost.StartAsync(("RateLimiting:Login:FailuresPerAccount", "3"));
        var unverified = await host.Data.CreateUserAsync(Role.Student, verified: false);
        var ghost = NewName();

        // Same answers and the same pause after the same number of attempts — with the
        // CORRECT password for the unverified account.
        var transcripts = new Dictionary<string, List<string>>();
        foreach (var (name, password) in new[] { (unverified.UserName, TestSecrets.UserPassword), (ghost, TestSecrets.UserPassword) })
        {
            var seen = transcripts[name] = [];
            for (var i = 0; i < 5; i++)
            {
                var response = await host.LoginAsync(name, password);
                seen.Add($"{(int)response.StatusCode}:{await response.ErrorCodeAsync()}");
            }
        }
        Assert.Equal(transcripts[ghost], transcripts[unverified.UserName]);
        Assert.Equal(["401:INVALID_CREDENTIALS", "401:INVALID_CREDENTIALS", "401:INVALID_CREDENTIALS", "429:RATE_LIMITED", "429:RATE_LIMITED"], transcripts[ghost]);

        // An account created by an administrator and still waiting for its activation is the same.
        var admin = await host.Data.ClientForAsync(await host.Data.CreateUserAsync(Role.Admin));
        var made = NewName();
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/User", new { firstName = "Synthetic", lastName = "Person", email = $"{made}@example.test", userName = made, profileImageUrl = "", roleID = (int)Role.Trainer })).StatusCode);
        Assert.Equal("INVALID_CREDENTIALS", await (await host.LoginAsync(made, TestSecrets.UserPassword)).ErrorCodeAsync());
    }

    [Fact]
    public async Task Verified_and_legacy_accounts_sign_in_as_before_and_no_unverified_account_gets_in()
    {
        var verified = await api.Data.CreateUserAsync(Role.Student);
        var legacy = await api.Data.CreateUserAsync(Role.Trainer, verified: false, exempt: true);
        var pending = await api.Data.CreateUserAsync(Role.Student, accepted: false);
        var inactive = await api.Data.CreateUserAsync(Role.Student, active: false);
        var unverified = await api.Data.CreateUserAsync(Role.Trainer, verified: false);

        Assert.Equal(HttpStatusCode.OK, (await api.Data.LoginRawAsync(verified.UserName, TestSecrets.UserPassword)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await api.Data.LoginRawAsync(legacy.UserName, TestSecrets.UserPassword)).StatusCode);
        // States that an account can only reach after its owner proved the address stay explicit.
        Assert.Equal("ACCOUNT_PENDING", await (await api.Data.LoginRawAsync(pending.UserName, TestSecrets.UserPassword)).ErrorCodeAsync());
        Assert.Equal("ACCOUNT_INACTIVE", await (await api.Data.LoginRawAsync(inactive.UserName, TestSecrets.UserPassword)).ErrorCodeAsync());

        var refused = await api.Data.LoginRawAsync(unverified.UserName, TestSecrets.UserPassword);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.DoesNotContain("accessToken", await refused.Content.ReadAsStringAsync());
        Assert.Equal(0, await api.WithDbAsync(db => db.UserSessions.CountAsync(s => s.UserId == unverified.UserId)));

        // The way forward for an honest user is the resend, which answers the same for everyone.
        var anonymous = api.Data.AnonymousClient();
        var answers = new List<string>();
        foreach (var email in new[] { unverified.Email, verified.Email, legacy.Email, $"{NewName()}@example.test" })
        {
            var response = await anonymous.PostAsJsonAsync("/Auth/resend-verification", new { email });
            answers.Add($"{(int)response.StatusCode}|{await response.Content.ReadAsStringAsync()}");
        }
        Assert.Single(answers.Distinct());
        Assert.NotNull(await api.Factory.Email.WaitForAsync(unverified.Email, "Confirm your e-mail"));
    }

    [Fact]
    public async Task Unverified_account_with_the_right_password_takes_as_long_as_an_unknown_name()
    {
        const int samples = 30;
        var unverified = await api.Data.CreateUserAsync(Role.Student, verified: false);
        async Task<double> OnceAsync(string name)
        {
            var watch = Stopwatch.StartNew();
            var response = await api.Data.LoginRawAsync(name, TestSecrets.UserPassword);
            watch.Stop();
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            return watch.Elapsed.TotalMilliseconds;
        }
        for (var i = 0; i < 6; i++) { await OnceAsync(unverified.UserName); await OnceAsync(NewName()); }

        var created = new List<double>();
        var unknown = new List<double>();
        for (var i = 0; i < samples; i++)
        {
            if (i % 2 == 0) { created.Add(await OnceAsync(unverified.UserName)); unknown.Add(await OnceAsync(NewName())); }
            else { unknown.Add(await OnceAsync(NewName())); created.Add(await OnceAsync(unverified.UserName)); }
        }
        static (double P10, double Median, double P90) Summary(List<double> v)
        {
            var s = v.OrderBy(x => x).ToList();
            return (s[s.Count / 10], s[s.Count / 2], s[s.Count * 9 / 10]);
        }
        var c = Summary(created);
        var u = Summary(unknown);
        output.WriteLine($"TIMING-PROBE n={samples} each (ms)  unverified account: p10 {c.P10:0.0} median {c.Median:0.0} p90 {c.P90:0.0};  unknown name: p10 {u.P10:0.0} median {u.Median:0.0} p90 {u.P90:0.0};  difference of medians {c.Median - u.Median:+0.0;-0.0}");

        Assert.InRange(c.Median / u.Median, 0.75, 1.33);
    }
}

/// <summary>OD-64: an administrator corrects the address of an account that never confirmed it.</summary>
[Collection(ApiCollection.Name)]
public class AdminEmailCorrectionTests(ApiFixture api)
{
    private async Task<Dictionary<string, object?>> EditAsync(int userId, string email)
    {
        var row = await api.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == userId));
        return new() { ["firstName"] = row.FirstName, ["lastName"] = row.LastName, ["email"] = email, ["userName"] = row.UserName, ["phoneNumber"] = row.PhoneNumber, ["profileImageUrl"] = "" };
    }

    private static string NewAddress() => $"fixed{Guid.NewGuid():N}@example.test";

    [Fact]
    public async Task Correction_moves_the_link_to_the_new_address_and_verifies_nothing()
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var anonymous = api.Data.AnonymousClient();
        // A registered student who mistyped the address: awaiting verification, pending approval.
        var name = "typo" + Guid.NewGuid().ToString("N")[..10];
        var wrong = $"{name}@example.test";
        Assert.Equal(HttpStatusCode.OK, (await anonymous.PostAsJsonAsync("/User/register", new
        {
            firstName = "Synthetic", lastName = "Person", email = wrong, userName = name, profileImageUrl = "", password = "A-synthetic-Passw0rd", roleID = (int)Role.Student,
        })).StatusCode);
        var userId = await api.WithDbAsync(db => db.Users.Where(u => u.UserName == name).Select(u => u.Id).SingleAsync());
        var oldVerify = FakeEmailService.TokenIn((await api.Factory.Email.WaitForAsync(wrong, "Confirm your e-mail"))!);
        await anonymous.PostAsJsonAsync("/Auth/forgot-password", new { email = wrong });
        var oldRecovery = FakeEmailService.TokenIn((await api.Factory.Email.WaitForAsync(wrong, "Reset your password"))!);
        var corrected = NewAddress();

        // Only an administrator.
        foreach (var role in new[] { Role.Trainer, Role.Student })
            Assert.Equal(HttpStatusCode.Forbidden,
                (await (await api.Data.ClientForAsync(await api.Data.CreateUserAsync(role))).PutAsJsonAsync($"/User/{userId}", await EditAsync(userId, corrected))).StatusCode);

        // Not to an address that belongs to someone else.
        var taken = await api.Data.CreateUserAsync(Role.Student);
        var duplicate = await admin.PutAsJsonAsync($"/User/{userId}", await EditAsync(userId, taken.Email));
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal(wrong, await api.WithDbAsync(db => db.Users.Where(u => u.Id == userId).Select(u => u.Email).SingleAsync()));

        Assert.True((await admin.PutAsJsonAsync($"/User/{userId}", await EditAsync(userId, "  " + corrected + " "))).IsSuccessStatusCode);

        var row = await api.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == userId));
        Assert.Equal(corrected, row.Email);
        Assert.Null(row.EmailVerifiedAt);                       // the corrected address is not verified by this
        Assert.False(row.EmailVerificationExempt);
        Assert.Equal((Role.Student, true), (row.RoleID, row.IsActive));
        Assert.False(await api.WithDbAsync(db => db.Students.Where(s => s.UserId == userId).Select(s => s.IsAccepted).SingleAsync()));   // still pending approval

        // Every link sent to the old address is dead — verification and recovery.
        Assert.Equal("INVALID_OR_EXPIRED_LINK", await (await anonymous.PostAsJsonAsync("/Auth/verify-email", new { token = oldVerify })).ErrorCodeAsync());
        Assert.Equal("INVALID_OR_EXPIRED_LINK", await (await anonymous.PostAsJsonAsync("/Auth/reset-password", new { token = oldRecovery, newPassword = "Recovered-Passw0rd-1!" })).ErrorCodeAsync());
        Assert.Null((await api.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == userId))).EmailVerifiedAt);

        // Still no access, and still not approvable, until the owner confirms the corrected address.
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.Data.LoginRawAsync(name, "A-synthetic-Passw0rd")).StatusCode);
        var studentId = await api.WithDbAsync(db => db.Students.Where(s => s.UserId == userId).Select(s => s.Id).SingleAsync());
        Assert.Equal("EMAIL_NOT_VERIFIED", await (await admin.PatchAsync($"/Student/{studentId}/accept", null)).ErrorCodeAsync());

        var newVerify = FakeEmailService.TokenIn((await api.Factory.Email.WaitForAsync(corrected, "Confirm your e-mail"))!);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.PostAsJsonAsync("/Auth/verify-email", new { token = newVerify })).StatusCode);
        Assert.Equal("ACCOUNT_PENDING", await (await api.Data.LoginRawAsync(name, "A-synthetic-Passw0rd")).ErrorCodeAsync());
    }

    [Fact]
    public async Task Correcting_a_deactivated_unverified_account_neither_reactivates_it_nor_sends_a_link()
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var user = await api.Data.CreateUserAsync(Role.Student, active: false, verified: false);
        var corrected = NewAddress();

        Assert.True((await admin.PutAsJsonAsync($"/User/{user.UserId}", await EditAsync(user.UserId, corrected))).IsSuccessStatusCode);

        var row = await api.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == user.UserId));
        Assert.Equal((corrected, false, (DateTime?)null), (row.Email, row.IsActive, row.EmailVerifiedAt));
        Assert.Null(await api.Factory.Email.WaitForAsync(corrected, "Confirm your e-mail", timeoutMs: 400));
        Assert.Equal(0, await api.WithDbAsync(db => db.UserTokens.CountAsync(t => t.UserId == user.UserId && t.UsedAt == null && t.RevokedAt == null)));
    }

    [Fact]
    public async Task Correction_racing_with_the_owners_verification_never_leaves_an_unproven_address_marked_verified()
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var anonymous = api.Data.AnonymousClient();
        var outcomes = new HashSet<string>();

        for (var round = 0; round < 8; round++)
        {
            var name = "race" + Guid.NewGuid().ToString("N")[..10];
            var original = $"{name}@example.test";
            await anonymous.PostAsJsonAsync("/User/register", new
            {
                firstName = "Synthetic", lastName = "Person", email = original, userName = name, profileImageUrl = "", password = "A-synthetic-Passw0rd", roleID = (int)Role.Student,
            });
            var userId = await api.WithDbAsync(db => db.Users.Where(u => u.UserName == name).Select(u => u.Id).SingleAsync());
            var token = FakeEmailService.TokenIn((await api.Factory.Email.WaitForAsync(original, "Confirm your e-mail"))!);
            var corrected = NewAddress();
            var edit = await EditAsync(userId, corrected);

            var results = await Task.WhenAll(
                anonymous.PostAsJsonAsync("/Auth/verify-email", new { token }),
                admin.PutAsJsonAsync($"/User/{userId}", edit));

            var row = await api.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == userId));
            var verified = row.EmailVerifiedAt != null;
            Assert.True(results.All(r => (int)r.StatusCode < 500), "a server error in the race");
            // Either the owner proved the ORIGINAL address (and the correction was refused),
            // or the address was corrected and nothing is verified. Never "corrected and verified".
            if (verified)
            {
                Assert.Equal(original, row.Email);
                Assert.False(results[1].IsSuccessStatusCode);
                outcomes.Add("verified-original");
            }
            else
            {
                Assert.Equal(corrected, row.Email);
                Assert.False(results[0].IsSuccessStatusCode);
                outcomes.Add("corrected-unverified");
            }
        }
        Assert.NotEmpty(outcomes);
    }
}

/// <summary>OD-65: the owner of an existing account hears about registration attempts at most once per day.</summary>
[Collection(ApiCollection.Name)]
public class OwnerNoticeLimitTests(ApiFixture api)
{
    private const string NoticeSubject = "Registration attempt";

    private static string NewName() => "dup" + Guid.NewGuid().ToString("N")[..10];

    private static object Body(string email, string? phone = null) => new
    {
        firstName = "Synthetic", lastName = "Applicant", email, userName = NewName(), phoneNumber = phone,
        profileImageUrl = "", password = "A-synthetic-Passw0rd", roleID = (int)Role.Student,
    };

    private static int Notices(LimitedHost host, TestUser owner) =>
        host.Api.Email.Sent.Count(m => m.To == owner.Email && m.Subject.Contains(NoticeSubject));

    private static async Task<string> PhoneOfAsync(LimitedHost host, TestUser user)
    {
        using var scope = host.Api.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Users.Where(u => u.Id == user.UserId).Select(u => u.PhoneNumber!).SingleAsync();
    }

    [Fact]
    public async Task One_notice_per_account_per_24_hours_whether_the_attempt_uses_the_address_or_the_phone()
    {
        Assert.NotNull(api);
        await using var host = await LimitedHost.StartAsync();
        var owner = await host.Data.CreateUserAsync(Role.Student);
        var ownerPhone = await PhoneOfAsync(host, owner);
        var client = host.Api.CreateApiClient();
        var answers = new HashSet<string>();
        async Task AttemptAsync(object body)
        {
            var response = await client.PostAsJsonAsync("/User/register", body);
            answers.Add($"{(int)response.StatusCode}|{await response.Content.ReadAsStringAsync()}");
        }

        await AttemptAsync(Body(owner.Email));
        Assert.NotNull(await host.Api.Email.WaitForAsync(owner.Email, NoticeSubject));

        // More attempts, through the address, the phone number and both: no second notice.
        for (var i = 0; i < 4; i++)
        {
            await AttemptAsync(Body(owner.Email.ToUpperInvariant()));
            await AttemptAsync(Body($"{NewName()}@example.test", ownerPhone));
            await AttemptAsync(Body(owner.Email, ownerPhone));
        }
        await Task.Delay(300);
        Assert.Equal(1, Notices(host, owner));

        // One minute before the 24 hours are over: still none.
        using (host.Api.Clock.Travel(TimeSpan.FromHours(24) - TimeSpan.FromMinutes(1)))
        {
            await AttemptAsync(Body($"{NewName()}@example.test", ownerPhone));
            await Task.Delay(300);
            Assert.Equal(1, Notices(host, owner));
        }
        // One second after: the next attempt produces the second notice — and only one.
        using (host.Api.Clock.Travel(TimeSpan.FromHours(24) + TimeSpan.FromSeconds(1)))
        {
            await AttemptAsync(Body(owner.Email));
            await AttemptAsync(Body(owner.Email));
            Assert.NotNull(await host.Api.Email.WaitForAsync(owner.Email, NoticeSubject, expectedCount: 2));
            await Task.Delay(300);
            Assert.Equal(2, Notices(host, owner));
        }

        // Whether a notice went out never shows in the answer.
        Assert.Single(answers);
        // Notices go to the registered address of the existing account only.
        Assert.All(host.Api.Email.Sent.Where(m => m.Subject.Contains(NoticeSubject)), m => Assert.Equal(owner.Email, m.To));
    }

    [Fact]
    public async Task Simultaneous_attempts_produce_one_notice()
    {
        await using var host = await LimitedHost.StartAsync(("RateLimiting:Registration:PerEmailLimit", "100000"));
        var owner = await host.Data.CreateUserAsync(Role.Student);
        var ownerPhone = await PhoneOfAsync(host, owner);

        var responses = await Task.WhenAll(Enumerable.Range(0, 12).Select(i =>
            host.Api.CreateApiClient().PostAsJsonAsync("/User/register", i % 2 == 0 ? Body(owner.Email) : Body($"{NewName()}@example.test", ownerPhone))));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.NotNull(await host.Api.Email.WaitForAsync(owner.Email, NoticeSubject));
        await Task.Delay(400);
        Assert.Equal(1, Notices(host, owner));
    }

    [Fact]
    public async Task Interval_is_configurable_and_independent_of_the_limit_for_requested_links()
    {
        await using var host = await LimitedHost.StartAsync(("AccountLinks:RegistrationNoticeHours", "1"), ("AccountLinks:RequestsPerHour", "3"));
        var owner = await host.Data.CreateUserAsync(Role.Student);
        var client = host.Api.CreateApiClient();

        await client.PostAsJsonAsync("/User/register", Body(owner.Email));
        await client.PostAsJsonAsync("/User/register", Body(owner.Email));
        Assert.NotNull(await host.Api.Email.WaitForAsync(owner.Email, NoticeSubject));
        await Task.Delay(300);
        Assert.Equal(1, Notices(host, owner));

        // The owner's own link requests are not used up by notices: three recovery links still go out.
        for (var i = 0; i < 3; i++)
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/Auth/forgot-password", new { email = owner.Email })).StatusCode);
        // All three were honoured: three links were issued. Each cancels the previous one, and a
        // cancelled link is never delivered (approved 2026-12-09), so at least the newest arrives.
        using (var scope = host.Api.Services.CreateScope())
            Assert.Equal(3, await scope.ServiceProvider.GetRequiredService<AppDbContext>().UserTokens
                .CountAsync(t => t.UserId == owner.UserId && t.Purpose == UserTokenPurpose.PasswordReset));
        Assert.NotNull(await host.Api.Email.WaitForAsync(owner.Email, "Reset your password"));

        using (host.Api.Clock.Travel(TimeSpan.FromMinutes(61)))
        {
            await client.PostAsJsonAsync("/User/register", Body($"{NewName()}@example.test", await PhoneOfAsync(host, owner)));
            Assert.NotNull(await host.Api.Email.WaitForAsync(owner.Email, NoticeSubject, expectedCount: 2));
        }
    }

    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = "";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("daily")]
    public void Invalid_interval_is_reported_at_startup_and_the_default_is_24_hours(string value)
    {
        IConfiguration Config(string? v) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Frontend:BaseUrl"] = "https://app.example.test", ["AccountLinks:RegistrationNoticeHours"] = v,
        }).Build();

        var problems = AccountLinkSettings.Problems(Config(value), new Env("Production")).ToList();
        Assert.Single(problems);
        Assert.Contains("AccountLinks:RegistrationNoticeHours", problems[0]);

        Assert.Empty(AccountLinkSettings.Problems(Config(null), new Env("Production")));
        Assert.Equal(TimeSpan.FromHours(24), new AccountLinkSettings(Config(null), new Env("Production")).RegistrationNoticeInterval);
        Assert.Equal(TimeSpan.FromHours(6), new AccountLinkSettings(Config("6"), new Env("Production")).RegistrationNoticeInterval);
    }
}

/// <summary>M-10: the token-purpose constraint, on a populated database.</summary>
[Collection(ApiCollection.Name)]
public class EmailChangePurposeMigrationTests(ApiFixture api)
{
    private const string Previous = "20261205170559_AddGroupArchive";
    private const string Purpose = "20261205185201_AllowEmailChangeTokenPurpose";

    private static void Execute(TestDatabase database, string sql)
    {
        using var connection = new SqlConnection(database.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static string Scalar(TestDatabase database, string sql)
    {
        using var connection = new SqlConnection(database.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar()) ?? "<null>";
    }

    private static string InsertToken(string purpose, string hash) =>
        $"INSERT INTO UserTokens (UserId, Purpose, TokenHash, Email, CreatedAt, ExpiresAt) SELECT Id, '{purpose}', '{hash}', Email, SYSUTCDATETIME(), DATEADD(hour, 1, SYSUTCDATETIME()) FROM Users WHERE UserName = 'syn.owner'";

    [Fact]
    public async Task Purpose_migration_is_the_latest_and_the_model_matches()
    {
        var applied = await api.WithDbAsync(async db => (await db.Database.GetAppliedMigrationsAsync()).ToList());
        // M-10 directly follows M-09 and is the last migration of Phase 4; the Phase 5
        // migrations (approved M-07, M-08) come after it and nothing was inserted before it.
        Assert.Equal(54, applied.IndexOf(Purpose) + 1);
        Assert.Equal(applied.IndexOf(Previous) + 1, applied.IndexOf(Purpose));
        Assert.All(applied.Skip(54), m => Assert.True(string.CompareOrdinal(m, Purpose) > 0));
        Assert.False(await api.WithDbAsync(db => Task.FromResult(db.Database.HasPendingModelChanges())));
    }

    [Fact]
    public async Task Existing_tokens_are_kept_EmailChange_becomes_valid_and_rollback_refuses_rather_than_deletes()
    {
        var database = new TestDatabase();
        try
        {
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(database.ConnectionString).Options;
            await using (var db = new AppDbContext(options))
                await db.GetService<IMigrator>().MigrateAsync(Previous);

            // A populated database from before the migration: tokens of every existing purpose, in every state.
            Execute(database, """
                INSERT INTO Users (FirstName, LastName, Email, UserName, PasswordHash, PasswordSalt, ProfileImageUrl, IsActive, CreatedAt, LastUpdatedAt, RoleID, EmailVerificationExempt, MustChangePassword)
                VALUES ('Synthetic', 'Owner', 'owner@example.test', 'syn.owner', 0x01, 0x02, '', 1, SYSUTCDATETIME(), SYSUTCDATETIME(), 3, 0, 0);
                """);
            Execute(database, InsertToken("EmailVerification", "hash-verify"));
            Execute(database, InsertToken("AccountActivation", "hash-activate"));
            Execute(database, InsertToken("PasswordReset", "hash-reset"));
            Execute(database, "UPDATE UserTokens SET UsedAt = SYSUTCDATETIME() WHERE TokenHash = 'hash-verify'; UPDATE UserTokens SET RevokedAt = SYSUTCDATETIME() WHERE TokenHash = 'hash-activate';");
            const string tokens = "SELECT STRING_AGG(CONCAT(Id, ':', UserId, ':', Purpose, ':', TokenHash, ':', Email, ':', CONVERT(varchar(33), CreatedAt, 126), ':', CONVERT(varchar(33), ExpiresAt, 126), ':', CONVERT(varchar(33), UsedAt, 126), ':', CONVERT(varchar(33), RevokedAt, 126)), '|') WITHIN GROUP (ORDER BY Id) FROM UserTokens";
            const string definition = "SELECT definition FROM sys.check_constraints WHERE name = 'CK_UserTokens_Purpose'";
            const string objectId = "SELECT OBJECT_ID('UserTokens')";
            var before = Scalar(database, tokens);
            var tableBefore = Scalar(database, objectId);
            Assert.DoesNotContain("EmailChange", Scalar(database, definition));
            Assert.Contains("CK_UserTokens_Purpose", Assert.Throws<SqlException>(() => Execute(database, InsertToken("EmailChange", "hash-early"))).Message);

            // ── Apply ──
            await using (var db = new AppDbContext(options))
            {
                await db.Database.MigrateAsync();
                Assert.Empty(await db.Database.GetPendingMigrationsAsync());
                Assert.False(db.Database.HasPendingModelChanges());
            }
            Assert.Equal(before, Scalar(database, tokens));               // every row, hash, time and state as before
            Assert.Equal(tableBefore, Scalar(database, objectId));       // the table itself was not re-created
            var after = Scalar(database, definition);
            foreach (var purpose in new[] { "EmailVerification", "AccountActivation", "PasswordReset", "EmailChange" })
                Assert.Contains(purpose, after);
            Assert.Equal("1", Scalar(database, "SELECT COUNT(*) FROM sys.foreign_keys WHERE name = 'FK_UserTokens_Users_UserId'"));
            Assert.Equal("1", Scalar(database, "SELECT COUNT(*) FROM sys.indexes WHERE name = 'IX_UserTokens_TokenHash' AND is_unique = 1"));
            // Unsupported purposes are still rejected.
            Assert.Contains("CK_UserTokens_Purpose", Assert.Throws<SqlException>(() => Execute(database, InsertToken("SomethingElse", "hash-other"))).Message);

            // ── Rollback and re-apply while no EmailChange token exists: clean both ways ──
            await using (var db = new AppDbContext(options))
                await db.GetService<IMigrator>().MigrateAsync(Previous);
            Assert.DoesNotContain("EmailChange", Scalar(database, definition));
            Assert.Equal(before, Scalar(database, tokens));
            await using (var db = new AppDbContext(options))
                await db.Database.MigrateAsync();
            Assert.Equal(before, Scalar(database, tokens));

            // ── Once EmailChange tokens exist, rollback is refused; nothing is deleted to make it pass ──
            Execute(database, InsertToken("EmailChange", "hash-change"));
            var withChange = Scalar(database, tokens);
            await using (var db = new AppDbContext(options))
            {
                var error = await Assert.ThrowsAnyAsync<Exception>(() => db.GetService<IMigrator>().MigrateAsync(Previous));
                Assert.Contains("CK_UserTokens_Purpose", error.ToString());
            }
            Assert.Equal(withChange, Scalar(database, tokens));                                   // all four tokens still there
            Assert.Contains("EmailChange", Scalar(database, definition));                         // the new rule still in force
            Assert.Equal("1", Scalar(database, $"SELECT COUNT(*) FROM __EFMigrationsHistory WHERE MigrationId = '{Purpose}'"));
        }
        finally
        {
            database.Drop();
        }
    }
}
