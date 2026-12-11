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
using MIO.API.Extensions;
using MIO.Core.Entities;
using MIO.Core.Enums;
using MIO.Infrastructure;
using MIO.Infrastructure.Services;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>Shared helpers for the e-mailed-link workflows.</summary>
public abstract class AccountLinkTestBase
{
    protected const string InvalidLink = "INVALID_OR_EXPIRED_LINK";
    protected const string ChosenPassword = "Chosen-By-The-Owner-1!";
    protected const string VerifySubject = "Confirm your e-mail";
    protected const string ActivateSubject = "Activate your account";
    protected const string ResetSubject = "Reset your password";

    protected abstract PmoApiFactory Host { get; }
    protected abstract TestData Data { get; }

    protected HttpClient Anonymous => Host.CreateApiClient();

    protected static string NewName(string prefix) => prefix + Guid.NewGuid().ToString("N")[..12];

    protected static object RegistrationBody(string name, string? password = TestSecrets.UserPassword, int role = (int)Role.Student, string firstName = "Synthetic") => new
    {
        firstName, lastName = "Person", email = $"{name}@example.test", userName = name,
        profileImageUrl = "", password, roleID = role,
    };

    protected async Task<T> DbAsync<T>(Func<AppDbContext, Task<T>> query)
    {
        using var scope = Host.Services.CreateScope();
        return await query(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    protected Task<User> UserAsync(string userName) => DbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.UserName == userName));

    protected async Task<string> TokenFromMailAsync(string email, string subject, int expectedCount = 1)
    {
        var mail = await Host.Email.WaitForAsync(email, subject, expectedCount);
        Assert.True(mail != null, $"No '{subject}' e-mail arrived for the synthetic address.");
        return FakeEmailService.TokenIn(mail!);
    }

    /// <summary>A student who registered through the public form; returns the user name.</summary>
    protected async Task<string> RegisterAsync(string? name = null, string firstName = "Synthetic")
    {
        name ??= NewName("reg");
        var response = await Anonymous.PostAsJsonAsync("/User/register", RegistrationBody(name, firstName: firstName));
        Assert.True(response.IsSuccessStatusCode, $"register -> {(int)response.StatusCode}");
        return name;
    }

    protected Task<HttpResponseMessage> LoginAsync(string userName, string password = TestSecrets.UserPassword) =>
        Anonymous.PostAsJsonAsync("/Auth/auth", new { userName, password });

    protected Task<HttpResponseMessage> PostAsync(string route, object body) => Anonymous.PostAsJsonAsync(route, body);

    protected static async Task AssertInvalidLinkAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(InvalidLink, await response.ErrorCodeAsync());
        Assert.DoesNotContain("accessToken", await response.Content.ReadAsStringAsync());
    }

    protected HttpClient With(string accessToken)
    {
        var client = Host.CreateApiClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return client;
    }
}

/// <summary>D-15, OD-28: e-mail verification for new accounts; legacy accounts stay as they are.</summary>
[Collection(ApiCollection.Name)]
public class EmailVerificationTests(ApiFixture api) : AccountLinkTestBase
{
    protected override PmoApiFactory Host => api.Factory;
    protected override TestData Data => api.Data;

    [Fact]
    public async Task Student_registers_confirms_the_address_is_approved_and_only_then_signs_in()
    {
        var name = await RegisterAsync();
        var email = $"{name}@example.test";
        var admin = await Data.ClientForAsync(await Data.CreateUserAsync(Role.Admin));
        var studentId = await DbAsync(db => db.Students.Where(s => s.User.UserName == name).Select(s => s.Id).SingleAsync());

        // 1. Registered: not verified, not accepted, cannot sign in, cannot be approved.
        var user = await UserAsync(name);
        Assert.Null(user.EmailVerifiedAt);
        Assert.False(user.EmailVerificationExempt);
        Assert.Equal("INVALID_CREDENTIALS", await (await LoginAsync(name)).ErrorCodeAsync());
        var early = await admin.PatchAsync($"/Student/{studentId}/accept", null);
        Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);
        Assert.Equal("EMAIL_NOT_VERIFIED", await early.ErrorCodeAsync());
        Assert.False(await DbAsync(db => db.Students.Where(s => s.Id == studentId).Select(s => s.IsAccepted).SingleAsync()));
        var listed = (await (await admin.GetAsync("/User/approvals")).ReadJsonAsync()).EnumerateArray().Single(a => a.GetProperty("profileId").GetInt32() == studentId && a.GetProperty("role").GetString() == "Student");
        Assert.False(listed.GetProperty("emailVerified").GetBoolean());
        Assert.False(listed.GetProperty("canBeApproved").GetBoolean());

        // 2. Confirms the address: verified, still not accepted, still cannot sign in.
        var token = await TokenFromMailAsync(email, VerifySubject);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync("/Auth/verify-email", new { token })).StatusCode);
        Assert.NotNull((await UserAsync(name)).EmailVerifiedAt);
        Assert.False(await DbAsync(db => db.Students.Where(s => s.Id == studentId).Select(s => s.IsAccepted).SingleAsync()));
        Assert.Equal("ACCOUNT_PENDING", await (await LoginAsync(name)).ErrorCodeAsync());

        // 3. Approved: signs in.
        Assert.Equal(HttpStatusCode.OK, (await admin.PatchAsync($"/Student/{studentId}/accept", null)).StatusCode);
        var login = await LoginAsync(name);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.False((await login.ReadJsonAsync()).GetProperty("mustChangePassword").GetBoolean());

        // One verification message and one acceptance message; no real mail server involved.
        Assert.Equal(2, Host.Email.CountTo(email));
    }

    [Fact]
    public async Task Verification_link_works_once_and_other_kinds_of_token_are_not_accepted()
    {
        var name = await RegisterAsync();
        var token = await TokenFromMailAsync($"{name}@example.test", VerifySubject);

        // It is not a recovery or activation token, and trying does not use it up.
        await AssertInvalidLinkAsync(await PostAsync("/Auth/reset-password", new { token, newPassword = ChosenPassword }));
        await AssertInvalidLinkAsync(await PostAsync("/Auth/activate", new { token, newPassword = ChosenPassword }));
        foreach (var garbage in new[] { "", "nope", token + "x", token[..^2], new string('A', 500) })
            await AssertInvalidLinkAsync(await PostAsync("/Auth/verify-email", new { token = garbage }));
        Assert.Null((await UserAsync(name)).EmailVerifiedAt);
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(name, ChosenPassword)).StatusCode);

        var first = await PostAsync("/Auth/verify-email", new { token });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.False((await first.ReadJsonAsync()).GetProperty("alreadyConfirmed").GetBoolean());
        var verifiedAt = (await UserAsync(name)).EmailVerifiedAt;

        // Opened again: nothing changes, and the owner is told the address is already confirmed.
        var again = await PostAsync("/Auth/verify-email", new { token });
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.True((await again.ReadJsonAsync()).GetProperty("alreadyConfirmed").GetBoolean());
        Assert.Equal(verifiedAt, (await UserAsync(name)).EmailVerifiedAt);

        // Only a hash is stored.
        var stored = await DbAsync(db => db.UserTokens.Where(t => t.User.UserName == name).Select(t => t.TokenHash).ToListAsync());
        Assert.DoesNotContain(token, stored);
        Assert.Contains(AccountTokenService.Hash(token), stored);
    }

    [Fact]
    public async Task Simultaneous_use_of_one_verification_link_succeeds_exactly_once()
    {
        var name = await RegisterAsync();
        var token = await TokenFromMailAsync($"{name}@example.test", VerifySubject);

        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => PostAsync("/Auth/verify-email", new { token })));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        var already = new List<bool>();
        foreach (var r in responses)
            already.Add((await r.ReadJsonAsync()).GetProperty("alreadyConfirmed").GetBoolean());
        Assert.Single(already, a => !a);
        Assert.NotNull((await UserAsync(name)).EmailVerifiedAt);
        Assert.Equal(1, await DbAsync(db => db.UserTokens.CountAsync(t => t.User.UserName == name && t.UsedAt != null)));
    }

    [Theory]
    [InlineData(-60, true)]   // one minute before the 24 hours are over
    [InlineData(1, false)]    // one second after
    public async Task Verification_link_is_valid_for_24_hours(int secondsFromExpiry, bool accepted)
    {
        var name = await RegisterAsync();
        var token = await TokenFromMailAsync($"{name}@example.test", VerifySubject);

        using (Host.Clock.Travel(TimeSpan.FromHours(24) + TimeSpan.FromSeconds(secondsFromExpiry)))
        {
            var response = await PostAsync("/Auth/verify-email", new { token });
            if (accepted) Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            else await AssertInvalidLinkAsync(response);
        }
        Assert.Equal(accepted, (await UserAsync(name)).EmailVerifiedAt != null);
    }

    [Fact]
    public async Task Verification_neither_approves_nor_reactivates_an_account()
    {
        var name = await RegisterAsync();
        var token = await TokenFromMailAsync($"{name}@example.test", VerifySubject);
        await DbAsync(db => db.Users.Where(u => u.UserName == name).ExecuteUpdateAsync(u => u.SetProperty(x => x.IsActive, false)));

        Assert.Equal(HttpStatusCode.OK, (await PostAsync("/Auth/verify-email", new { token })).StatusCode);

        var user = await UserAsync(name);
        Assert.False(user.IsActive);
        Assert.False(await DbAsync(db => db.Students.Where(s => s.UserId == user.Id).Select(s => s.IsAccepted).SingleAsync()));
        Assert.Equal("ACCOUNT_INACTIVE", await (await LoginAsync(name)).ErrorCodeAsync());
    }

    [Fact]
    public async Task Link_proves_only_the_address_it_was_sent_to()
    {
        var name = await RegisterAsync();
        var token = await TokenFromMailAsync($"{name}@example.test", VerifySubject);
        // The address of the account is changed before the link is used.
        await DbAsync(db => db.Users.Where(u => u.UserName == name).ExecuteUpdateAsync(u => u.SetProperty(x => x.Email, $"other{name}@example.test")));

        await AssertInvalidLinkAsync(await PostAsync("/Auth/verify-email", new { token }));

        Assert.Null((await UserAsync(name)).EmailVerifiedAt);
    }

    [Fact]
    public async Task Legacy_accounts_keep_working_and_are_never_recorded_as_verified()
    {
        var legacy = await Data.CreateUserAsync(Role.Student, verified: false, exempt: true);
        var legacyPending = await Data.CreateUserAsync(Role.Student, accepted: false, verified: false, exempt: true);
        var legacyInactive = await Data.CreateUserAsync(Role.Trainer, active: false, verified: false, exempt: true);
        var incomplete = await Data.CreateUserAsync(Role.Student, withProfile: false, verified: false, exempt: true);

        var login = await LoginAsync(legacy.UserName);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var body = await login.ReadJsonAsync();
        Assert.Equal(HttpStatusCode.OK, (await Anonymous.PostAsJsonAsync("/Auth/refresh", new { refreshToken = body.GetProperty("refreshToken").GetString() })).StatusCode);
        var me = await (await With(body.GetProperty("accessToken").GetString()!).GetAsync("/User/me")).ReadJsonAsync();
        Assert.False(me.GetProperty("emailVerified").GetBoolean());
        Assert.True(me.GetProperty("emailVerificationExempt").GetBoolean());
        Assert.Null((await UserAsync(legacy.UserName)).EmailVerifiedAt);

        // The exemption replaces nothing else: pending stays pending, deactivated stays
        // deactivated, an incomplete account stays unusable.
        Assert.Equal("ACCOUNT_PENDING", await (await LoginAsync(legacyPending.UserName)).ErrorCodeAsync());
        Assert.Equal("ACCOUNT_INACTIVE", await (await LoginAsync(legacyInactive.UserName)).ErrorCodeAsync());
        Assert.Equal("ACCOUNT_INCOMPLETE", await (await LoginAsync(incomplete.UserName)).ErrorCodeAsync());

        // A pending legacy registration can be approved without verification.
        var admin = await Data.ClientForAsync(await Data.CreateUserAsync(Role.Admin));
        Assert.Equal(HttpStatusCode.OK, (await admin.PatchAsync($"/Student/{legacyPending.StudentId}/accept", null)).StatusCode);

        // No verification mail is sent to legacy accounts, even on request.
        Assert.Equal(HttpStatusCode.OK, (await PostAsync("/Auth/resend-verification", new { email = legacy.Email })).StatusCode);
        Assert.Null(await Host.Email.WaitForAsync(legacy.Email, VerifySubject, timeoutMs: 400));
    }

    [Fact]
    public async Task Asking_for_the_link_again_answers_the_same_for_everyone_and_replaces_the_old_link()
    {
        var name = await RegisterAsync();
        var email = $"{name}@example.test";
        var first = await TokenFromMailAsync(email, VerifySubject);
        var verified = await Data.CreateUserAsync(Role.Student);

        var answers = new List<string>();
        foreach (var address in new[] { email.ToUpperInvariant(), verified.Email, $"nobody{Guid.NewGuid():N}@example.test", "", "not-an-address" })
        {
            var response = await PostAsync("/Auth/resend-verification", new { email = address });
            answers.Add($"{(int)response.StatusCode}|{await response.Content.ReadAsStringAsync()}");
        }
        Assert.Single(answers.Distinct());
        Assert.StartsWith("200|", answers[0]);

        // Only the account that needs it got a message; the earlier link is cancelled.
        var second = await TokenFromMailAsync(email, VerifySubject, expectedCount: 2);
        Assert.NotEqual(first, second);
        Assert.Equal(0, Host.Email.Sent.Count(m => m.To == verified.Email && m.Subject.Contains(VerifySubject)));
        await AssertInvalidLinkAsync(await PostAsync("/Auth/verify-email", new { token = first }));
        Assert.Equal(HttpStatusCode.OK, (await PostAsync("/Auth/verify-email", new { token = second })).StatusCode);
        Assert.Equal(0, await DbAsync(db => db.UserTokens.CountAsync(t => t.User.UserName == name && t.UsedAt == null && t.RevokedAt == null)));

        // The cancelled first link, opened after the address was confirmed with the newer one.
        var late = await PostAsync("/Auth/verify-email", new { token = first });
        Assert.Equal(HttpStatusCode.OK, late.StatusCode);
        Assert.True((await late.ReadJsonAsync()).GetProperty("alreadyConfirmed").GetBoolean());
    }

    [Fact]
    public async Task Links_use_the_configured_address_and_encode_names()
    {
        var name = NewName("reg");
        var client = Anonymous;
        client.DefaultRequestHeaders.Host = "evil.example.invalid";
        client.DefaultRequestHeaders.Add("Origin", "https://evil.example.invalid");
        client.DefaultRequestHeaders.Add("X-Forwarded-Host", "evil.example.invalid");
        client.DefaultRequestHeaders.Add("Referer", "https://evil.example.invalid/register");
        var response = await client.PostAsJsonAsync("/User/register", RegistrationBody(name, firstName: "<img src=x onerror=alert(1)>"));
        Assert.True(response.IsSuccessStatusCode, $"register -> {(int)response.StatusCode}");
        Assert.DoesNotContain("token", await response.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);

        var mail = await Host.Email.WaitForAsync($"{name}@example.test", VerifySubject);

        Assert.NotNull(mail);
        Assert.Contains("href=\"https://app.tests.pmo.local/verify-email?token=", mail!.Body);
        Assert.DoesNotContain("evil.example.invalid", mail.Body);
        Assert.DoesNotContain("<img", mail.Body);
        Assert.Contains("&lt;img", mail.Body);
        Assert.DoesNotContain(TestSecrets.UserPassword, mail.Body);
    }

    // The test that stood here ("changing the address of a verified account requires
    // confirming the new one") pinned behaviour the owner did not approve (OD-57: the
    // current address must stay active). It was replaced by EmailChangeGuardTests.
}

/// <summary>OD-29: accounts created by an administrator are activated by their owner; no password is ever handed out.</summary>
[Collection(ApiCollection.Name)]
public class AccountActivationTests(ApiFixture api) : AccountLinkTestBase
{
    protected override PmoApiFactory Host => api.Factory;
    protected override TestData Data => api.Data;

    private async Task<(string Name, string Email, JsonElement Response, string Raw)> CreateByAdminAsync(Role role, string? password)
    {
        var admin = await Data.ClientForAsync(await Data.CreateUserAsync(Role.Admin));
        var name = NewName("adm");
        var response = await admin.PostAsJsonAsync("/User", RegistrationBody(name, password, (int)role));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (name, $"{name}@example.test", await response.ReadJsonAsync(), await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Account_created_without_a_password_is_activated_by_its_owner_and_no_password_is_ever_handed_out()
    {
        var (name, email, created, raw) = await CreateByAdminAsync(Role.Trainer, password: null);

        // Nothing password-like comes back to the administrator.
        Assert.False(created.TryGetProperty("generatedPassword", out _));
        Assert.DoesNotContain("assword", raw, StringComparison.Ordinal);
        Assert.True(created.GetProperty("activationEmailSent").GetBoolean());

        // Restricted: not verified, and no password anyone knows.
        var user = await UserAsync(name);
        Assert.Null(user.EmailVerifiedAt);
        Assert.False(user.EmailVerificationExempt);
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(name, TestSecrets.UserPassword)).StatusCode);

        // The e-mail carries a link and no password.
        var mail = await Host.Email.WaitForAsync(email, ActivateSubject);
        Assert.NotNull(mail);
        Assert.Contains("https://app.tests.pmo.local/activate-account?token=", mail!.Body);
        Assert.DoesNotContain("password is", mail.Body, StringComparison.OrdinalIgnoreCase);
        var token = FakeEmailService.TokenIn(mail);

        // A weak password is refused and does not use the link up.
        Assert.Equal("WEAK_PASSWORD", await (await PostAsync("/Auth/activate", new { token, newPassword = "short" })).ErrorCodeAsync());
        // Not a verification or recovery token.
        await AssertInvalidLinkAsync(await PostAsync("/Auth/verify-email", new { token }));
        await AssertInvalidLinkAsync(await PostAsync("/Auth/reset-password", new { token, newPassword = ChosenPassword }));

        var activated = await PostAsync("/Auth/activate", new { token, newPassword = ChosenPassword });
        Assert.Equal(HttpStatusCode.OK, activated.StatusCode);
        Assert.DoesNotContain("accessToken", await activated.Content.ReadAsStringAsync());   // activation does not sign in

        user = await UserAsync(name);
        Assert.NotNull(user.EmailVerifiedAt);
        Assert.False(user.MustChangePassword);
        Assert.DoesNotContain(ChosenPassword, System.Text.Encoding.UTF8.GetString(user.PasswordHash));

        var login = await LoginAsync(name, ChosenPassword);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.Equal("Trainer", (await login.ReadJsonAsync()).GetProperty("role").GetString());

        // Used once.
        await AssertInvalidLinkAsync(await PostAsync("/Auth/activate", new { token, newPassword = "Another-Passw0rd!!" }));
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(name, ChosenPassword)).StatusCode);
    }

    [Theory]
    [InlineData(-60, true)]
    [InlineData(1, false)]
    public async Task Activation_link_is_valid_for_72_hours(int secondsFromExpiry, bool accepted)
    {
        var (name, email, _, _) = await CreateByAdminAsync(Role.Student, password: null);
        var token = await TokenFromMailAsync(email, ActivateSubject);

        using (Host.Clock.Travel(TimeSpan.FromHours(72) + TimeSpan.FromSeconds(secondsFromExpiry)))
        {
            var response = await PostAsync("/Auth/activate", new { token, newPassword = ChosenPassword });
            if (accepted) Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            else await AssertInvalidLinkAsync(response);
        }
        Assert.Equal(accepted, (await UserAsync(name)).EmailVerifiedAt != null);
    }

    [Fact]
    public async Task Simultaneous_activation_attempts_set_exactly_one_password()
    {
        var (name, email, _, _) = await CreateByAdminAsync(Role.Trainer, password: null);
        var token = await TokenFromMailAsync(email, ActivateSubject);
        var passwords = Enumerable.Range(0, 5).Select(i => $"Candidate-Passw0rd-{i}!").ToArray();

        var responses = await Task.WhenAll(passwords.Select(p => PostAsync("/Auth/activate", new { token, newPassword = p })));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        var winner = passwords[Array.FindIndex(responses, r => r.StatusCode == HttpStatusCode.OK)];
        foreach (var password in passwords)
            Assert.Equal(password == winner ? HttpStatusCode.OK : HttpStatusCode.Unauthorized, (await LoginAsync(name, password)).StatusCode);
    }

    [Fact]
    public async Task Account_created_with_a_password_must_confirm_the_address_and_then_replace_that_password()
    {
        var (name, email, created, raw) = await CreateByAdminAsync(Role.Trainer, password: TestSecrets.UserPassword);
        Assert.False(created.TryGetProperty("generatedPassword", out _));
        Assert.DoesNotContain(TestSecrets.UserPassword, raw);
        Assert.True(created.GetProperty("verificationEmailSent").GetBoolean());

        // Creation by an administrator does not replace confirming the address.
        Assert.Equal("INVALID_CREDENTIALS", await (await LoginAsync(name)).ErrorCodeAsync());
        var mail = await Host.Email.WaitForAsync(email, VerifySubject);
        Assert.DoesNotContain(TestSecrets.UserPassword, mail!.Body);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync("/Auth/verify-email", new { token = FakeEmailService.TokenIn(mail) })).StatusCode);

        // Signed in, but restricted until the password is replaced.
        var login = await (await LoginAsync(name)).ReadJsonAsync();
        Assert.True(login.GetProperty("mustChangePassword").GetBoolean());
        var client = With(login.GetProperty("accessToken").GetString()!);
        foreach (var route in new[] { "/api/Problems", "/Group", "/Trainer/me", "/Auth/sessions" })
        {
            var refused = await client.GetAsync(route);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal("PASSWORD_CHANGE_REQUIRED", await refused.ErrorCodeAsync());
        }
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/User/me")).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync("/User/me/password",
            new { currentPassword = TestSecrets.UserPassword, newPassword = ChosenPassword })).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/Problems")).StatusCode);
        Assert.False((await (await LoginAsync(name, ChosenPassword)).ReadJsonAsync()).GetProperty("mustChangePassword").GetBoolean());
    }

    [Fact]
    public async Task Password_set_by_an_administrator_on_an_existing_account_must_be_replaced_too()
    {
        var admin = await Data.ClientForAsync(await Data.CreateUserAsync(Role.Admin));
        var user = await Data.CreateUserAsync(Role.Student);
        var row = await UserAsync(user.UserName);

        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/User/{user.UserId}", new
        {
            firstName = row.FirstName, lastName = row.LastName, email = row.Email, userName = row.UserName,
            phoneNumber = row.PhoneNumber, profileImageUrl = "", newPassword = "Set-By-The-Admin-1!",
        })).StatusCode);

        var login = await (await LoginAsync(user.UserName, "Set-By-The-Admin-1!")).ReadJsonAsync();
        Assert.True(login.GetProperty("mustChangePassword").GetBoolean());
        Assert.Equal("PASSWORD_CHANGE_REQUIRED",
            await (await With(login.GetProperty("accessToken").GetString()!).GetAsync("/Student/me")).ErrorCodeAsync());
    }

    [Fact]
    public async Task Administrator_can_send_a_new_activation_link_which_replaces_the_old_one()
    {
        var (name, email, created, _) = await CreateByAdminAsync(Role.Student, password: null);
        var userId = created.GetProperty("userId").GetInt32();
        var first = await TokenFromMailAsync(email, ActivateSubject);
        var admin = await Data.ClientForAsync(await Data.CreateUserAsync(Role.Admin));

        foreach (var role in new[] { Role.Trainer, Role.Student })
            Assert.Equal(HttpStatusCode.Forbidden,
                (await (await Data.ClientForAsync(await Data.CreateUserAsync(role))).PostAsync($"/User/{userId}/send-activation", null)).StatusCode);

        var resend = await admin.PostAsync($"/User/{userId}/send-activation", null);
        Assert.Equal(HttpStatusCode.OK, resend.StatusCode);
        Assert.DoesNotContain("token", await resend.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        var second = await TokenFromMailAsync(email, ActivateSubject, expectedCount: 2);

        await AssertInvalidLinkAsync(await PostAsync("/Auth/activate", new { token = first, newPassword = ChosenPassword }));
        Assert.Equal(HttpStatusCode.OK, (await PostAsync("/Auth/activate", new { token = second, newPassword = ChosenPassword })).StatusCode);

        // Nothing to send once the account is activated; unknown ids are not found.
        Assert.Equal("ALREADY_ACTIVATED", await (await admin.PostAsync($"/User/{userId}/send-activation", null)).ErrorCodeAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsync($"/User/{int.MaxValue}/send-activation", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(name, ChosenPassword)).StatusCode);
    }

    [Fact]
    public async Task No_activation_link_is_sent_to_a_deactivated_account()
    {
        var (name, email, created, _) = await CreateByAdminAsync(Role.Student, password: null);
        var userId = created.GetProperty("userId").GetInt32();
        await TokenFromMailAsync(email, ActivateSubject);
        var admin = await Data.ClientForAsync(await Data.CreateUserAsync(Role.Admin));

        var row = await UserAsync(name);
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/User/{userId}", new
        {
            firstName = row.FirstName, lastName = row.LastName, email = row.Email, userName = row.UserName,
            phoneNumber = row.PhoneNumber, profileImageUrl = "", isActive = false,
        })).StatusCode);

        var refused = await admin.PostAsync($"/User/{userId}/send-activation", null);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("ACCOUNT_INACTIVE", await refused.ErrorCodeAsync());

        // The anonymous resend stays neutral and sends nothing either.
        Assert.Equal(HttpStatusCode.OK, (await PostAsync("/Auth/resend-verification", new { email })).StatusCode);
        await Task.Delay(500);
        Assert.Equal(1, Host.Email.CountTo(email));
    }

    [Fact]
    public async Task Anonymous_resend_for_an_account_awaiting_activation_sends_an_activation_link()
    {
        var (_, email, _, _) = await CreateByAdminAsync(Role.Student, password: null);
        await TokenFromMailAsync(email, ActivateSubject);

        Assert.Equal(HttpStatusCode.OK, (await PostAsync("/Auth/resend-verification", new { email })).StatusCode);

        var token = await TokenFromMailAsync(email, ActivateSubject, expectedCount: 2);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync("/Auth/activate", new { token, newPassword = ChosenPassword })).StatusCode);
    }

    [Fact]
    public async Task Account_with_link_tokens_can_still_be_deleted_by_an_administrator()
    {
        var (name, email, created, _) = await CreateByAdminAsync(Role.Student, password: null);
        await TokenFromMailAsync(email, ActivateSubject);
        var admin = await Data.ClientForAsync(await Data.CreateUserAsync(Role.Admin));

        Assert.True((await admin.DeleteAsync($"/User/{created.GetProperty("userId").GetInt32()}")).IsSuccessStatusCode);

        Assert.False(await DbAsync(db => db.Users.AnyAsync(u => u.UserName == name)));
    }
}

/// <summary>BR-15: password recovery through a single-use link.</summary>
[Collection(ApiCollection.Name)]
public class PasswordRecoveryTests(ApiFixture api) : AccountLinkTestBase
{
    protected override PmoApiFactory Host => api.Factory;
    protected override TestData Data => api.Data;

    private async Task<string> RequestLinkAsync(TestUser user, int expectedCount = 1)
    {
        Assert.Equal(HttpStatusCode.OK, (await PostAsync("/Auth/forgot-password", new { email = user.Email })).StatusCode);
        return await TokenFromMailAsync(user.Email, ResetSubject, expectedCount);
    }

    [Fact]
    public async Task Recovery_request_answers_the_same_whether_or_not_the_account_exists()
    {
        var active = await Data.CreateUserAsync(Role.Student);
        var deactivated = await Data.CreateUserAsync(Role.Student, active: false);
        var pending = await Data.CreateUserAsync(Role.Student, accepted: false);
        var nobody = $"nobody{Guid.NewGuid():N}@example.test";

        var answers = new List<string>();
        foreach (var email in new[] { active.Email, "  " + active.Email.ToUpperInvariant() + " ", deactivated.Email, pending.Email, nobody, "", "not-an-address" })
        {
            var response = await PostAsync("/Auth/forgot-password", new { email });
            var text = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain("token", text, StringComparison.OrdinalIgnoreCase);
            answers.Add($"{(int)response.StatusCode}|{text}|{response.Headers.RetryAfter}");
        }

        Assert.Single(answers.Distinct());
        Assert.StartsWith("200|", answers[0]);

        // Mail goes only to accounts that exist and are active; never to a deactivated one.
        Assert.NotNull(await Host.Email.WaitForAsync(active.Email, ResetSubject, expectedCount: 2));
        Assert.NotNull(await Host.Email.WaitForAsync(pending.Email, ResetSubject));
        Assert.Null(await Host.Email.WaitForAsync(deactivated.Email, ResetSubject, timeoutMs: 400));
        Assert.Equal(0, Host.Email.Sent.Count(m => m.To == nobody));
    }

    [Fact]
    public async Task Valid_link_sets_a_new_password_ends_every_session_and_does_not_sign_in()
    {
        var user = await Data.CreateUserAsync(Role.Trainer);
        var devices = new[] { await (await LoginAsync(user.UserName)).ReadJsonAsync(), await (await LoginAsync(user.UserName)).ReadJsonAsync() };
        var token = await RequestLinkAsync(user);

        // A weak password is refused and does not use the link up.
        Assert.Equal("WEAK_PASSWORD", await (await PostAsync("/Auth/reset-password", new { token, newPassword = "1234567" })).ErrorCodeAsync());
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(user.UserName)).StatusCode);

        var reset = await PostAsync("/Auth/reset-password", new { token, newPassword = ChosenPassword });

        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        var text = await reset.Content.ReadAsStringAsync();
        Assert.DoesNotContain("accessToken", text);
        Assert.DoesNotContain("refreshToken", text);
        Assert.DoesNotContain(ChosenPassword, text);

        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(user.UserName)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(user.UserName, ChosenPassword)).StatusCode);
        foreach (var device in devices)
        {
            var old = await With(device.GetProperty("accessToken").GetString()!).GetAsync("/User/me");
            Assert.Equal("SESSION_ENDED", await old.ErrorCodeAsync());
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await Anonymous.PostAsJsonAsync("/Auth/refresh", new { refreshToken = device.GetProperty("refreshToken").GetString() })).StatusCode);
        }

        // Used once; not usable for anything else either.
        await AssertInvalidLinkAsync(await PostAsync("/Auth/reset-password", new { token, newPassword = "Yet-Another-Passw0rd!" }));
        await AssertInvalidLinkAsync(await PostAsync("/Auth/verify-email", new { token }));
        await AssertInvalidLinkAsync(await PostAsync("/Auth/activate", new { token, newPassword = "Yet-Another-Passw0rd!" }));
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(user.UserName, ChosenPassword)).StatusCode);

        var row = await UserAsync(user.UserName);
        Assert.DoesNotContain(ChosenPassword, System.Text.Encoding.UTF8.GetString(row.PasswordHash));
        Assert.DoesNotContain(token, await DbAsync(db => db.UserTokens.Where(t => t.UserId == user.UserId).Select(t => t.TokenHash).ToListAsync()));
    }

    [Theory]
    [InlineData(-60, true)]
    [InlineData(1, false)]
    public async Task Recovery_link_is_valid_for_30_minutes(int secondsFromExpiry, bool accepted)
    {
        var user = await Data.CreateUserAsync(Role.Student);
        var token = await RequestLinkAsync(user);

        using (Host.Clock.Travel(TimeSpan.FromMinutes(30) + TimeSpan.FromSeconds(secondsFromExpiry)))
        {
            var response = await PostAsync("/Auth/reset-password", new { token, newPassword = ChosenPassword });
            if (accepted) Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            else await AssertInvalidLinkAsync(response);
        }
        Assert.Equal(accepted ? HttpStatusCode.OK : HttpStatusCode.Unauthorized, (await LoginAsync(user.UserName, ChosenPassword)).StatusCode);
    }

    [Fact]
    public async Task Simultaneous_use_of_one_recovery_link_sets_exactly_one_password()
    {
        var user = await Data.CreateUserAsync(Role.Student);
        var token = await RequestLinkAsync(user);
        var passwords = Enumerable.Range(0, 5).Select(i => $"Recovered-Passw0rd-{i}!").ToArray();

        var responses = await Task.WhenAll(passwords.Select(p => PostAsync("/Auth/reset-password", new { token, newPassword = p })));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        var winner = passwords[Array.FindIndex(responses, r => r.StatusCode == HttpStatusCode.OK)];
        foreach (var password in passwords)
            Assert.Equal(password == winner ? HttpStatusCode.OK : HttpStatusCode.Unauthorized, (await LoginAsync(user.UserName, password)).StatusCode);
    }

    [Fact]
    public async Task New_request_cancels_the_previous_link_and_invalid_links_change_nothing()
    {
        var user = await Data.CreateUserAsync(Role.Student);
        var first = await RequestLinkAsync(user);
        var second = await RequestLinkAsync(user, expectedCount: 2);

        foreach (var bad in new[] { first, "", "nope", second + "x" })
            await AssertInvalidLinkAsync(await PostAsync("/Auth/reset-password", new { token = bad, newPassword = ChosenPassword }));
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(user.UserName)).StatusCode);
        Assert.Equal(1, await DbAsync(db => db.UserTokens.CountAsync(t => t.UserId == user.UserId && t.UsedAt == null && t.RevokedAt == null)));

        Assert.Equal(HttpStatusCode.OK, (await PostAsync("/Auth/reset-password", new { token = second, newPassword = ChosenPassword })).StatusCode);
    }

    [Fact]
    public async Task Recovery_is_no_way_around_approval_verification_or_deactivation()
    {
        // Pending: the password changes, the account is still pending.
        var pending = await Data.CreateUserAsync(Role.Student, accepted: false);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync("/Auth/reset-password", new { token = await RequestLinkAsync(pending), newPassword = ChosenPassword })).StatusCode);
        Assert.Equal("ACCOUNT_PENDING", await (await LoginAsync(pending.UserName, ChosenPassword)).ErrorCodeAsync());
        Assert.False(await DbAsync(db => db.Students.Where(s => s.Id == pending.StudentId).Select(s => s.IsAccepted).SingleAsync()));

        // Not verified: receiving the recovery mail is not recorded as verification.
        var unverified = await Data.CreateUserAsync(Role.Trainer, verified: false);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync("/Auth/reset-password", new { token = await RequestLinkAsync(unverified), newPassword = ChosenPassword })).StatusCode);
        Assert.Null((await UserAsync(unverified.UserName)).EmailVerifiedAt);
        Assert.Equal("INVALID_CREDENTIALS", await (await LoginAsync(unverified.UserName, ChosenPassword)).ErrorCodeAsync());

        // Deactivated after the link was sent: the link is dead and the password unchanged.
        var user = await Data.CreateUserAsync(Role.Student);
        var token = await RequestLinkAsync(user);
        await DbAsync(db => db.Users.Where(u => u.Id == user.UserId).ExecuteUpdateAsync(u => u.SetProperty(x => x.IsActive, false)));
        await AssertInvalidLinkAsync(await PostAsync("/Auth/reset-password", new { token, newPassword = ChosenPassword }));
        await DbAsync(db => db.Users.Where(u => u.Id == user.UserId).ExecuteUpdateAsync(u => u.SetProperty(x => x.IsActive, true)));
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(user.UserName)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(user.UserName, ChosenPassword)).StatusCode);
    }

    [Fact]
    public async Task Changing_the_password_while_signed_in_still_works_and_keeps_the_current_device()
    {
        // The difference to recovery, on purpose: a change proves the current password and
        // keeps this device signed in; a reset proves only the mailbox and ends everything.
        var user = await Data.CreateUserAsync(Role.Student);
        var login = await (await LoginAsync(user.UserName)).ReadJsonAsync();
        var client = With(login.GetProperty("accessToken").GetString()!);

        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync("/User/me/password",
            new { currentPassword = TestSecrets.UserPassword, newPassword = ChosenPassword })).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/User/me")).StatusCode);
    }

    [Fact]
    public async Task Changing_the_password_while_signed_in_cancels_an_unused_recovery_link()
    {
        var user = await Data.CreateUserAsync(Role.Student);
        var token = await RequestLinkAsync(user);
        var client = With((await (await LoginAsync(user.UserName)).ReadJsonAsync()).GetProperty("accessToken").GetString()!);

        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync("/User/me/password",
            new { currentPassword = TestSecrets.UserPassword, newPassword = ChosenPassword })).StatusCode);

        await AssertInvalidLinkAsync(await PostAsync("/Auth/reset-password", new { token, newPassword = "Yet-Another-Passw0rd!" }));
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(user.UserName, ChosenPassword)).StatusCode);
    }

    [Fact]
    public async Task Password_set_by_an_administrator_cancels_an_unused_recovery_link()
    {
        var admin = await Data.ClientForAsync(await Data.CreateUserAsync(Role.Admin));
        var user = await Data.CreateUserAsync(Role.Student);
        var token = await RequestLinkAsync(user);
        var row = await UserAsync(user.UserName);

        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/User/{user.UserId}", new
        {
            firstName = row.FirstName, lastName = row.LastName, email = row.Email, userName = row.UserName,
            phoneNumber = row.PhoneNumber, profileImageUrl = "", newPassword = "Set-By-The-Admin-1!",
        })).StatusCode);

        await AssertInvalidLinkAsync(await PostAsync("/Auth/reset-password", new { token, newPassword = ChosenPassword }));
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(user.UserName, "Set-By-The-Admin-1!")).StatusCode);
    }

    [Fact]
    public async Task Activating_an_account_cancels_a_recovery_link_asked_for_before()
    {
        var admin = await Data.ClientForAsync(await Data.CreateUserAsync(Role.Admin));
        var name = NewName("act");
        var email = $"{name}@example.test";
        Assert.True((await admin.PostAsJsonAsync("/User", RegistrationBody(name, password: null, role: (int)Role.Trainer))).IsSuccessStatusCode);
        var activation = await TokenFromMailAsync(email, ActivateSubject);

        // "Forgot password" before activating: a recovery link is sent too.
        Assert.Equal(HttpStatusCode.OK, (await PostAsync("/Auth/forgot-password", new { email })).StatusCode);
        var recovery = await TokenFromMailAsync(email, ResetSubject);

        Assert.Equal(HttpStatusCode.OK, (await PostAsync("/Auth/activate", new { token = activation, newPassword = ChosenPassword })).StatusCode);

        await AssertInvalidLinkAsync(await PostAsync("/Auth/reset-password", new { token = recovery, newPassword = "Yet-Another-Passw0rd!" }));
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(name, ChosenPassword)).StatusCode);
    }
}

/// <summary>
/// What the page of an e-mailed link shows when it opens: the button or form only while the
/// link can be used; otherwise just a message. Looking never uses a link up.
/// </summary>
[Collection(ApiCollection.Name)]
public class LinkStatusTests(ApiFixture api) : AccountLinkTestBase
{
    protected override PmoApiFactory Host => api.Factory;
    protected override TestData Data => api.Data;

    private async Task<string> StatusAsync(string? token, string? kind)
    {
        var response = await PostAsync("/Auth/link-status", new { token, kind });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.ReadJsonAsync()).GetProperty("state").GetString()!;
    }

    [Fact]
    public async Task Verification_link_is_valid_until_used_and_then_reports_the_address_as_confirmed()
    {
        var name = await RegisterAsync();
        var token = await TokenFromMailAsync($"{name}@example.test", VerifySubject);

        // Looking (as often as anyone likes) uses nothing up.
        Assert.Equal("valid", await StatusAsync(token, "verify"));
        Assert.Equal("valid", await StatusAsync(token, "verify"));
        Assert.Null((await UserAsync(name)).EmailVerifiedAt);

        Assert.Equal(HttpStatusCode.OK, (await PostAsync("/Auth/verify-email", new { token })).StatusCode);
        Assert.Equal("done", await StatusAsync(token, "verify"));

        // Another kind of page, or a broken token, is never valid.
        Assert.Equal("invalid", await StatusAsync(token, "activate"));
        Assert.Equal("invalid", await StatusAsync(token, "reset"));
        foreach (var (bad, kind) in new (string?, string?)[] { (null, "verify"), ("", "verify"), ("nope", "verify"), (token + "x", "verify"), (new string('A', 500), "verify"), (token, null), (token, "other") })
            Assert.Equal("invalid", await StatusAsync(bad, kind));
    }

    [Fact]
    public async Task Replaced_verification_link_is_invalid_until_the_newer_one_is_used()
    {
        var name = await RegisterAsync();
        var email = $"{name}@example.test";
        var first = await TokenFromMailAsync(email, VerifySubject);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync("/Auth/resend-verification", new { email })).StatusCode);
        var second = await TokenFromMailAsync(email, VerifySubject, expectedCount: 2);

        Assert.Equal("invalid", await StatusAsync(first, "verify"));
        Assert.Equal("valid", await StatusAsync(second, "verify"));

        Assert.Equal(HttpStatusCode.OK, (await PostAsync("/Auth/verify-email", new { token = second })).StatusCode);
        Assert.Equal("done", await StatusAsync(first, "verify"));
    }

    [Fact]
    public async Task Activation_link_shows_the_form_once_and_afterwards_only_says_the_account_is_activated()
    {
        var admin = await Data.ClientForAsync(await Data.CreateUserAsync(Role.Admin));
        var name = NewName("lst");
        var email = $"{name}@example.test";
        Assert.True((await admin.PostAsJsonAsync("/User", RegistrationBody(name, password: null, role: (int)Role.Trainer))).IsSuccessStatusCode);
        var token = await TokenFromMailAsync(email, ActivateSubject);

        Assert.Equal("valid", await StatusAsync(token, "activate"));
        Assert.Equal(HttpStatusCode.OK, (await PostAsync("/Auth/activate", new { token, newPassword = ChosenPassword })).StatusCode);
        Assert.Equal("done", await StatusAsync(token, "activate"));
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(name, ChosenPassword)).StatusCode);
    }

    [Fact]
    public async Task Used_or_expired_recovery_link_is_invalid()
    {
        var user = await Data.CreateUserAsync(Role.Student);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync("/Auth/forgot-password", new { email = user.Email })).StatusCode);
        var token = await TokenFromMailAsync(user.Email, ResetSubject);

        Assert.Equal("valid", await StatusAsync(token, "reset"));
        Assert.Equal(HttpStatusCode.OK, (await PostAsync("/Auth/reset-password", new { token, newPassword = ChosenPassword })).StatusCode);
        Assert.Equal("invalid", await StatusAsync(token, "reset"));

        Assert.Equal(HttpStatusCode.OK, (await PostAsync("/Auth/forgot-password", new { email = user.Email })).StatusCode);
        var expired = await TokenFromMailAsync(user.Email, ResetSubject, expectedCount: 2);
        using (Host.Clock.Travel(TimeSpan.FromMinutes(31)))
            Assert.Equal("invalid", await StatusAsync(expired, "reset"));
    }
}

/// <summary>Limits and configuration of the link workflows, each on its own host.</summary>
[Collection(ApiCollection.Name)]
public class AccountLinkLimitAndConfigurationTests(ApiFixture api)
{
    private const string ResetSubject = "Reset your password";

    [Fact]
    public async Task Three_link_requests_per_hour_for_any_address_existing_or_not()
    {
        Assert.NotNull(api);
        await using var host = await LimitedHost.StartAsync(("AccountLinks:RequestsPerHour", "3"));
        var user = await host.Data.CreateUserAsync(Role.Student);
        var ghost = $"ghost{Guid.NewGuid():N}@example.test";
        var client = host.Api.CreateApiClient();

        foreach (var route in new[] { "/Auth/forgot-password", "/Auth/resend-verification" })
        {
            var transcripts = new Dictionary<string, List<string>>();
            foreach (var email in new[] { user.Email, ghost })
            {
                var seen = transcripts[email] = [];
                for (var i = 0; i < 5; i++)
                {
                    // Letter case and spaces do not open a new allowance.
                    var typed = i % 2 == 0 ? email : "  " + email.ToUpperInvariant() + " ";
                    var response = await client.PostAsJsonAsync(route, new { email = typed });
                    seen.Add($"{(int)response.StatusCode}:{await response.ErrorCodeAsync()}:{(response.Headers.RetryAfter?.Delta > TimeSpan.Zero ? "retry-after" : "-")}");
                }
            }
            Assert.Equal(transcripts[user.Email], transcripts[ghost]);
            Assert.Equal(["200::-", "200::-", "200::-", "429:RATE_LIMITED:retry-after", "429:RATE_LIMITED:retry-after"], transcripts[ghost]);
        }

        // Never more than one usable recovery link at a time, however often it was requested.
        Assert.NotNull(await host.Api.Email.WaitForAsync(user.Email, ResetSubject, expectedCount: 3));
        using (var scope = host.Api.Services.CreateScope())
            Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<AppDbContext>().UserTokens
                .CountAsync(t => t.UserId == user.UserId && t.Purpose == UserTokenPurpose.PasswordReset && t.UsedAt == null && t.RevokedAt == null));

        // After the hour the allowance is back.
        using (host.Api.Clock.Travel(TimeSpan.FromMinutes(61)))
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/Auth/forgot-password", new { email = user.Email })).StatusCode);
    }

    [Fact]
    public async Task Activation_resend_by_an_administrator_is_limited_per_account()
    {
        await using var host = await LimitedHost.StartAsync(("AccountLinks:RequestsPerHour", "3"));
        var admin = await host.Data.ClientForAsync(await host.Data.CreateUserAsync(Role.Admin));
        var target = await host.Data.CreateUserAsync(Role.Student, verified: false);
        var other = await host.Data.CreateUserAsync(Role.Student, verified: false);

        for (var i = 0; i < 3; i++)
            Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync($"/User/{target.UserId}/send-activation", null)).StatusCode);

        var limited = await admin.PostAsync($"/User/{target.UserId}/send-activation", null);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.True(limited.Headers.RetryAfter?.Delta > TimeSpan.Zero);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync($"/User/{other.UserId}/send-activation", null)).StatusCode);
    }

    [Fact]
    public async Task Link_lifetimes_follow_the_configuration()
    {
        await using var host = await LimitedHost.StartAsync(("AccountLinks:RecoveryMinutes", "5"), ("AccountLinks:VerificationHours", "1"));
        var user = await host.Data.CreateUserAsync(Role.Student);
        var client = host.Api.CreateApiClient();
        await client.PostAsJsonAsync("/Auth/forgot-password", new { email = user.Email });
        var token = FakeEmailService.TokenIn((await host.Api.Email.WaitForAsync(user.Email, ResetSubject))!);

        using (var scope = host.Api.Services.CreateScope())
        {
            var row = await scope.ServiceProvider.GetRequiredService<AppDbContext>().UserTokens.SingleAsync(t => t.UserId == user.UserId);
            Assert.InRange((row.ExpiresAt - row.CreatedAt).TotalMinutes, 4.99, 5.01);
        }
        using (host.Api.Clock.Travel(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1)))
            Assert.Equal("INVALID_OR_EXPIRED_LINK",
                await (await client.PostAsJsonAsync("/Auth/reset-password", new { token, newPassword = "Chosen-By-The-Owner-1!" })).ErrorCodeAsync());
    }

    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = "";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(
            values.GroupBy(v => v.Key).ToDictionary(g => g.Key, g => g.Last().Value)).Build();   // the last value wins

    [Fact]
    public void Defaults_are_24_hours_72_hours_30_minutes_and_3_requests()
    {
        var settings = new AccountLinkSettings(Config(), new Env("Development"));

        Assert.Equal(TimeSpan.FromHours(24), settings.VerificationLifetime);
        Assert.Equal(TimeSpan.FromHours(72), settings.ActivationLifetime);
        Assert.Equal(TimeSpan.FromMinutes(30), settings.RecoveryLifetime);
        Assert.Equal(3, settings.RequestsPerHour);
        Assert.Equal(AccountLinkSettings.DevelopmentFrontendUrl, settings.FrontendBaseUrl);
    }

    [Theory]
    [InlineData("AccountLinks:VerificationHours", "0")]
    [InlineData("AccountLinks:ActivationHours", "-5")]
    [InlineData("AccountLinks:RecoveryMinutes", "soon")]
    [InlineData("AccountLinks:RequestsPerHour", "2.5")]
    [InlineData("Frontend:BaseUrl", "not a url")]
    [InlineData("Frontend:BaseUrl", "javascript:alert(1)")]
    [InlineData("Frontend:BaseUrl", "http://app.example.test")]   // not https outside local development
    public void Invalid_link_settings_are_reported_at_startup_by_name(string key, string value)
    {
        var problems = AccountLinkSettings.Problems(
            Config(("Frontend:BaseUrl", "https://app.example.test"), (key, value)), new Env("Production")).ToList();

        Assert.Single(problems);
        Assert.Contains(key, problems[0]);
        Assert.DoesNotContain(value, problems[0]);
    }

    [Fact]
    public void Frontend_address_is_required_outside_local_development_and_valid_settings_pass()
    {
        Assert.Single(AccountLinkSettings.Problems(Config(), new Env("Production")));
        Assert.Empty(AccountLinkSettings.Problems(Config(), new Env("Development")));
        Assert.Empty(AccountLinkSettings.Problems(
            Config(("Frontend:BaseUrl", "https://app.example.test"), ("AccountLinks:RecoveryMinutes", "15")), new Env("Production")));
        Assert.Throws<InvalidOperationException>(() => new AccountLinkSettings(Config(), new Env("Production")).FrontendBaseUrl);
    }
}

/// <summary>SEC-18: the time a sign-in takes must not tell whether the name exists.</summary>
[Collection(ApiCollection.Name)]
public class SignInTimingTests(ApiFixture api, Xunit.Abstractions.ITestOutputHelper output)
{
    [Fact]
    public async Task Unknown_name_and_wrong_password_take_comparable_time()
    {
        var user = await api.Data.CreateUserAsync(Role.Student);
        async Task<double> MedianAsync(Func<string> userName)
        {
            var samples = new List<double>();
            for (var i = 0; i < 9; i++)
            {
                var watch = Stopwatch.StartNew();
                var response = await api.Data.LoginRawAsync(userName(), "definitely-not-the-password");
                watch.Stop();
                Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
                samples.Add(watch.Elapsed.TotalMilliseconds);
            }
            samples.Sort();
            return samples[samples.Count / 2];
        }

        await MedianAsync(() => user.UserName);   // warm-up (first hash, first query plans)
        await MedianAsync(() => "ghost" + Guid.NewGuid().ToString("N")[..10]);

        var known = await MedianAsync(() => user.UserName);
        var unknown = await MedianAsync(() => "ghost" + Guid.NewGuid().ToString("N")[..10]);

        // Before the fix an unknown name skipped the password hash entirely and answered
        // many times faster. Both paths now run one hash; the medians must be of the same
        // order. The bounds are wide on purpose: this runs on a shared machine, in-process,
        // and cannot show small differences (see PHASE_4_COMPLETION_REPORT, timing section).
        var ratio = unknown / known;
        output.WriteLine($"TIMING median known-name {known:0.0} ms; unknown-name {unknown:0.0} ms; ratio {ratio:0.00} (9 samples each)");
        Assert.True(ratio is > 0.5 and < 2.0, $"median known {known:0.0} ms, unknown {unknown:0.0} ms, ratio {ratio:0.00}");
        Assert.True(unknown > 5, $"an unknown name answered in {unknown:0.0} ms — the password hash seems to be skipped");
    }
}

/// <summary>OD-50: a profile left over from an earlier role grants nothing.</summary>
[Collection(ApiCollection.Name)]
public class ObsoleteProfileTests(ApiFixture api)
{
    [Fact]
    public async Task Profile_left_from_a_previous_role_gives_no_access_and_no_eligibility()
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var user = await api.Data.CreateUserAsync(Role.Student);
        var row = await api.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == user.UserId));
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/User/{user.UserId}", new
        {
            firstName = row.FirstName, lastName = row.LastName, email = row.Email, userName = row.UserName,
            phoneNumber = row.PhoneNumber, profileImageUrl = "", roleID = (int)Role.Trainer,
        })).StatusCode);

        // The old student row is still there (nothing is deleted) and still "accepted" …
        Assert.True(await api.WithDbAsync(db => db.Students.AnyAsync(s => s.Id == user.StudentId && s.IsAccepted)));
        var client = await api.Data.ClientForAsync(user);

        // … but it opens no student endpoint,
        var problemId = await api.Data.CreateProblemAsync(trainer);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/Student/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"/api/Problems/{problemId}/bank-submit", new { solutionText = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/Group/my")).StatusCode);

        // it cannot be put into a group or used to take part in a contest,
        var groupId = await api.Data.CreateGroupAsync(trainer);
        var add = await (await api.Data.ClientForAsync(trainer)).PostAsJsonAsync($"/Group/{groupId}/students", new { studentIds = new[] { user.StudentId } });
        Assert.Equal(0, await api.WithDbAsync(db => db.GroupStudents.CountAsync(gs => gs.GroupId == groupId)));
        Assert.False(add.IsSuccessStatusCode && (await add.Content.ReadAsStringAsync()).Contains("1 students added"));

        // and trainers do not find it in the student directory.
        Assert.Equal(HttpStatusCode.NotFound, (await (await api.Data.ClientForAsync(trainer)).GetAsync($"/Student/{user.StudentId}")).StatusCode);
    }
}

/// <summary>M-05 and M-06 on a populated database.</summary>
[Collection(ApiCollection.Name)]
public class AccountStateMigrationTests(ApiFixture api)
{
    private const string Sessions = "20261205155211_AddUserSessions";
    private const string AccountState = "20261205163952_AddAccountVerificationState";
    private const string Tokens = "20261205164018_AddUserTokens";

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

    [Fact]
    public async Task Migrations_are_applied_in_the_planned_order()
    {
        var applied = await api.WithDbAsync(async db => (await db.Database.GetAppliedMigrationsAsync()).ToList());
        Assert.Equal(applied.IndexOf(Sessions) + 1, applied.IndexOf(AccountState));
        Assert.Equal(applied.IndexOf(AccountState) + 1, applied.IndexOf(Tokens));
    }

    [Fact]
    public async Task Existing_accounts_become_exempt_not_verified_and_keep_every_other_state()
    {
        var database = new TestDatabase();
        try
        {
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(database.ConnectionString).Options;
            await using (var db = new AppDbContext(options))
                await db.GetService<IMigrator>().MigrateAsync(Sessions);

            // Accounts in every state that exists before the migration.
            Execute(database, """
                INSERT INTO Users (FirstName, LastName, Email, UserName, PasswordHash, PasswordSalt, ProfileImageUrl, IsActive, CreatedAt, LastUpdatedAt, RoleID)
                VALUES ('Synthetic', 'Admin',    'a@example.test', 'syn.admin',    0x01, 0x02, '', 1, SYSUTCDATETIME(), SYSUTCDATETIME(), 1),
                       ('Synthetic', 'Accepted', 'b@example.test', 'syn.accepted', 0x01, 0x02, '', 1, SYSUTCDATETIME(), SYSUTCDATETIME(), 3),
                       ('Synthetic', 'Pending',  'c@example.test', 'syn.pending',  0x01, 0x02, '', 1, SYSUTCDATETIME(), SYSUTCDATETIME(), 3),
                       ('Synthetic', 'Inactive', 'd@example.test', 'syn.inactive', 0x01, 0x02, '', 0, SYSUTCDATETIME(), SYSUTCDATETIME(), 3),
                       ('Synthetic', 'NoProfile','e@example.test', 'syn.noprofile',0x01, 0x02, '', 1, SYSUTCDATETIME(), SYSUTCDATETIME(), 2);
                INSERT INTO Students (UserId, GradeLevel, City, SchoolName, NationalId, IsAccepted, ProblemSolved, Score, TotalPoints, JoinYear)
                SELECT Id, '10', 'Testville', 'Synthetic School', '900000001', CASE UserName WHEN 'syn.pending' THEN 0 ELSE 1 END, 0, 0, 0, '2026-01-01'
                FROM Users WHERE RoleID = 3;
                """);
            const string states = """
                SELECT STRING_AGG(CONCAT(u.UserName, ':', u.IsActive, ':', u.RoleID, ':', ISNULL(CAST(s.IsAccepted AS varchar(5)), '-'), ':', u.Email), '|') WITHIN GROUP (ORDER BY u.Id)
                FROM Users u LEFT JOIN Students s ON s.UserId = u.Id
                """;
            var before = Scalar(database, states);

            await using (var db = new AppDbContext(options))
                await db.GetService<IMigrator>().MigrateAsync(AccountState);

            // Every existing account: exempt, not verified, no forced change — and otherwise untouched.
            Assert.Equal("5", Scalar(database, "SELECT COUNT(*) FROM Users WHERE EmailVerificationExempt = 1 AND EmailVerifiedAt IS NULL AND MustChangePassword = 0"));
            Assert.Equal("5", Scalar(database, "SELECT COUNT(*) FROM Users"));
            Assert.Equal(before, Scalar(database, states));

            // An account created afterwards is not exempt.
            Execute(database, """
                INSERT INTO Users (FirstName, LastName, Email, UserName, PasswordHash, PasswordSalt, ProfileImageUrl, IsActive, CreatedAt, LastUpdatedAt, RoleID)
                VALUES ('Synthetic', 'New', 'n@example.test', 'syn.new', 0x01, 0x02, '', 1, SYSUTCDATETIME(), SYSUTCDATETIME(), 3);
                """);
            Assert.Equal("False", Scalar(database, "SELECT EmailVerificationExempt FROM Users WHERE UserName = 'syn.new'"));
            Execute(database, "DELETE FROM Users WHERE UserName = 'syn.new'");

            // Rollback removes only the three columns.
            await using (var db = new AppDbContext(options))
                await db.GetService<IMigrator>().MigrateAsync(Sessions);
            Assert.Equal("0", Scalar(database, "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('Users') AND name IN ('EmailVerifiedAt', 'EmailVerificationExempt', 'MustChangePassword')"));
            Assert.Equal(before, Scalar(database, states));

            // Re-apply, then the token table.
            await using (var db = new AppDbContext(options))
                await db.GetService<IMigrator>().MigrateAsync(Tokens);
            Assert.Equal(before, Scalar(database, states));
            Assert.Equal("5", Scalar(database, "SELECT COUNT(*) FROM Users WHERE EmailVerificationExempt = 1 AND EmailVerifiedAt IS NULL"));
            Assert.Equal("0", Scalar(database, "SELECT COUNT(*) FROM UserTokens"));
            Assert.Equal("NO_ACTION", Scalar(database, "SELECT delete_referential_action_desc FROM sys.foreign_keys WHERE name = 'FK_UserTokens_Users_UserId'"));
            Assert.Equal("1", Scalar(database, "SELECT COUNT(*) FROM sys.indexes WHERE name = 'IX_UserTokens_TokenHash' AND is_unique = 1"));
            Assert.Equal("1", Scalar(database, "SELECT COUNT(*) FROM sys.check_constraints WHERE name = 'CK_UserTokens_Purpose'"));

            // The table's own rules.
            const string insertToken = "INSERT INTO UserTokens (UserId, Purpose, TokenHash, Email, CreatedAt, ExpiresAt) SELECT Id, '{0}', '{1}', Email, SYSUTCDATETIME(), DATEADD(hour, 1, SYSUTCDATETIME()) FROM Users WHERE UserName = 'syn.accepted'";
            Execute(database, string.Format(insertToken, "PasswordReset", "hash-1"));
            Assert.Contains("IX_UserTokens_TokenHash", Assert.Throws<SqlException>(() => Execute(database, string.Format(insertToken, "EmailVerification", "hash-1"))).Message);
            Assert.Contains("CK_UserTokens_Purpose", Assert.Throws<SqlException>(() => Execute(database, string.Format(insertToken, "SomethingElse", "hash-2"))).Message);
            Assert.Contains("FK_UserTokens_Users_UserId", Assert.Throws<SqlException>(() => Execute(database, "DELETE FROM Users WHERE UserName = 'syn.accepted'")).Message);

            // Rolling the token table back leaves the accounts and their state alone.
            await using (var db = new AppDbContext(options))
                await db.GetService<IMigrator>().MigrateAsync(AccountState);
            Assert.Equal("0", Scalar(database, "SELECT COUNT(*) FROM sys.tables WHERE name = 'UserTokens'"));
            Assert.Equal(before, Scalar(database, states));
        }
        finally
        {
            database.Drop();
        }
    }
}
