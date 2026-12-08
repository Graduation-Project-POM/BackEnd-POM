using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using MIO.Core.Entities;
using MIO.Core.Enums;
using MIO.Infrastructure;
using MIO.Infrastructure.Seeding;
using MIO2.Core.Entities;
using MIO2.Tests.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace MIO2.Tests;

/// <summary>OD-59: registration does not tell whether an e-mail address or phone number is in use.</summary>
[Collection(ApiCollection.Name)]
public class RegistrationEnumerationTests(ApiFixture api)
{
    private const string NoticeSubject = "Registration attempt";
    private const string VerifySubject = "Confirm your e-mail";

    private static string NewName() => "reg" + Guid.NewGuid().ToString("N")[..12];
    private static string NewPhone() => "+97059" + Random.Shared.NextInt64(1_000_000, 9_999_999);

    private static object Body(string userName, string email, string? phone = null) => new
    {
        firstName = "Synthetic", lastName = "Applicant", email, userName, phoneNumber = phone,
        profileImageUrl = "", password = "A-synthetic-Passw0rd", roleID = (int)Role.Student,
    };

    private Task<HttpResponseMessage> RegisterAsync(object body) => api.Data.AnonymousClient().PostAsJsonAsync("/User/register", body);

    private Task<int> UserCountAsync() => api.WithDbAsync(db => db.Users.CountAsync());

    private static async Task<string> SignatureAsync(HttpResponseMessage response) =>
        $"{(int)response.StatusCode}|{await response.Content.ReadAsStringAsync()}|{string.Join(",", response.Headers.Select(h => h.Key).Where(k => k is not "Date").OrderBy(k => k))}";

    [Fact]
    public async Task New_address_taken_address_and_taken_phone_get_the_same_answer()
    {
        var existing = await api.Data.CreateUserAsync(Role.Student);
        var existingPhone = await api.WithDbAsync(db => db.Users.Where(u => u.Id == existing.UserId).Select(u => u.PhoneNumber!).SingleAsync());
        var before = await UserCountAsync();
        var freshName = NewName();

        var created = await RegisterAsync(Body(freshName, $"{freshName}@example.test", NewPhone()));
        var emailTaken = await RegisterAsync(Body(NewName(), existing.Email));
        var emailTakenOtherCase = await RegisterAsync(Body(NewName(), existing.Email.ToUpperInvariant()));
        var phoneTaken = await RegisterAsync(Body(NewName(), $"{NewName()}@example.test", existingPhone));
        var bothTaken = await RegisterAsync(Body(NewName(), existing.Email, existingPhone));

        var signatures = new List<string>();
        foreach (var response in new[] { created, emailTaken, emailTakenOtherCase, phoneTaken, bothTaken })
            signatures.Add(await SignatureAsync(response));
        Assert.Single(signatures.Distinct());
        Assert.StartsWith("200|", signatures[0]);
        // The answer carries no id and names nobody.
        Assert.DoesNotContain("userId", signatures[0]);
        Assert.DoesNotContain(existing.UserName, signatures[0]);

        // Exactly one account was created; the existing one is exactly as it was.
        Assert.Equal(before + 1, await UserCountAsync());
        Assert.True(await api.WithDbAsync(db => db.Users.AnyAsync(u => u.UserName == freshName)));
        var owner = await api.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == existing.UserId));
        Assert.Equal((existing.Email, existing.UserName, existingPhone, true), (owner.Email, owner.UserName, owner.PhoneNumber, owner.IsActive));
        Assert.Equal(HttpStatusCode.OK, (await api.Data.LoginRawAsync(existing.UserName, TestSecrets.UserPassword)).StatusCode);

        // The new applicant got a confirmation link; the existing owner got a notice — at
        // their own registered address, with nothing taken from the request.
        Assert.NotNull(await api.Factory.Email.WaitForAsync($"{freshName}@example.test", VerifySubject));
        var notice = await api.Factory.Email.WaitForAsync(existing.Email, NoticeSubject);
        Assert.NotNull(notice);
        Assert.DoesNotContain("Applicant", notice!.Body);
        Assert.DoesNotContain("token=", notice.Body);
        Assert.DoesNotContain(existingPhone, notice.Body);
        Assert.Equal(0, api.Factory.Email.Sent.Count(m => m.Subject.Contains(VerifySubject) && m.To == existing.Email));
    }

    [Fact]
    public async Task Taken_username_is_reported_explicitly_and_says_nothing_about_the_other_fields()
    {
        var existing = await api.Data.CreateUserAsync(Role.Student);
        var other = await api.Data.CreateUserAsync(Role.Student);
        var otherPhone = await api.WithDbAsync(db => db.Users.Where(u => u.Id == other.UserId).Select(u => u.PhoneNumber!).SingleAsync());
        var before = await UserCountAsync();

        // Same taken username, with: a free address; a taken address; a taken phone number.
        var signatures = new List<string>();
        foreach (var body in new[]
                 {
                     Body(existing.UserName, $"{NewName()}@example.test"),
                     Body(existing.UserName.ToUpperInvariant(), other.Email),
                     Body(existing.UserName, $"{NewName()}@example.test", otherPhone),
                 })
        {
            var response = await RegisterAsync(body);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal("USERNAME_EXISTS", await response.ErrorCodeAsync());
            signatures.Add(await SignatureAsync(response));
        }

        Assert.Single(signatures.Distinct());
        Assert.Equal(before, await UserCountAsync());
        // The username check comes first, so no notice went to the owner of the address or phone.
        Assert.Null(await api.Factory.Email.WaitForAsync(other.Email, NoticeSubject, timeoutMs: 400));
    }

    [Fact]
    public async Task Simultaneous_registrations_for_one_address_create_one_account_and_all_get_the_same_answer()
    {
        // Several rounds with many parallel requests: a request that loses the race at any
        // point (first check, second check, or the unique index) must answer like the winner.
        // An earlier version could answer "409 EMAIL_EXISTS" from the second check.
        for (var round = 0; round < 6; round++)
        {
            var email = $"{NewName()}@example.test";
            var before = await UserCountAsync();

            var responses = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => RegisterAsync(Body(NewName(), email))));

            var signatures = new List<string>();
            foreach (var response in responses) signatures.Add(await SignatureAsync(response));
            Assert.Single(signatures.Distinct());
            Assert.StartsWith("200|", signatures[0]);
            Assert.Equal(before + 1, await UserCountAsync());
            Assert.Equal(1, await api.WithDbAsync(db => db.Users.CountAsync(u => u.Email == email)));
        }
    }

    // The test that stood here ("repeated attempts cannot flood the owner": three notices
    // per hour) was replaced when the limit became one notice per account per 24 hours
    // (OD-65): see OwnerNoticeLimitTests.

    private static async Task<T> DbAsync<T>(LimitedHost host, Func<AppDbContext, Task<T>> query)
    {
        using var scope = host.Api.Services.CreateScope();
        return await query(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    [Fact]
    public async Task Approved_registration_limits_still_apply()
    {
        await using var host = await LimitedHost.StartAsync(("RateLimiting:Registration:PerEmailLimit", "2"));
        var owner = await host.Data.CreateUserAsync(Role.Student);
        var client = host.Api.CreateApiClient();

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/User/register", Body(NewName(), owner.Email))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/User/register", Body(NewName(), owner.Email.ToUpperInvariant()))).StatusCode);
        var third = await client.PostAsJsonAsync("/User/register", Body(NewName(), owner.Email));
        Assert.Equal(HttpStatusCode.TooManyRequests, third.StatusCode);
        Assert.True(third.Headers.RetryAfter?.Delta > TimeSpan.Zero);

        // The limit behaves the same for an address nobody has registered.
        var ghost = $"{NewName()}@example.test";
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 3; i++) statuses.Add((await client.PostAsJsonAsync("/User/register", Body(NewName(), ghost))).StatusCode);
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.TooManyRequests], statuses);
    }
}

/// <summary>OD-57 (interim): an address in use is never replaced directly.</summary>
[Collection(ApiCollection.Name)]
public class EmailChangeGuardTests(ApiFixture api)
{
    private async Task<Dictionary<string, object?>> EditAsync(TestUser user, string email)
    {
        var row = await api.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == user.UserId));
        return new() { ["firstName"] = row.FirstName, ["lastName"] = row.LastName, ["email"] = email, ["userName"] = row.UserName, ["phoneNumber"] = row.PhoneNumber, ["profileImageUrl"] = "" };
    }

    [Theory]
    [InlineData(true, false)]   // verified
    [InlineData(false, true)]   // legacy, exempt
    public async Task Address_of_an_account_in_use_stays_as_it_is_until_the_confirmation_workflow_exists(bool verified, bool exempt)
    {
        var user = await api.Data.CreateUserAsync(Role.Trainer, verified: verified, exempt: exempt);
        var self = await api.Data.ClientForAsync(user);
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var before = await api.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == user.UserId));
        var newEmail = $"moved{Guid.NewGuid():N}@example.test";

        foreach (var attempt in new[]
                 {
                     await self.PutAsJsonAsync("/User/me", await EditAsync(user, newEmail)),
                     await admin.PutAsJsonAsync($"/User/{user.UserId}", await EditAsync(user, newEmail)),
                 })
        {
            Assert.Equal(HttpStatusCode.Conflict, attempt.StatusCode);
            Assert.Equal("EMAIL_CHANGE_UNAVAILABLE", await attempt.ErrorCodeAsync());
        }

        // Address, verification state and access are untouched; nothing was sent anywhere.
        var after = await api.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == user.UserId));
        Assert.Equal((before.Email, before.EmailVerifiedAt, before.EmailVerificationExempt), (after.Email, after.EmailVerifiedAt, after.EmailVerificationExempt));
        Assert.Equal(HttpStatusCode.OK, (await self.GetAsync("/User/me")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await api.Data.LoginRawAsync(user.UserName, TestSecrets.UserPassword)).StatusCode);
        Assert.Equal(0, api.Factory.Email.Sent.Count(m => m.To == newEmail));

        // Other profile fields, and re-sending the same address in another spelling, still work.
        var sameAddress = await EditAsync(user, "  " + user.Email.ToUpperInvariant() + " ");
        sameAddress["lastName"] = "Renamed";
        Assert.True((await self.PutAsJsonAsync("/User/me", sameAddress)).IsSuccessStatusCode);
        Assert.Equal("Renamed", await api.WithDbAsync(db => db.Users.Where(u => u.Id == user.UserId).Select(u => u.LastName).SingleAsync()));
    }

    [Fact]
    public async Task Administrator_can_correct_the_address_of_an_account_that_never_proved_it()
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var name = "adm" + Guid.NewGuid().ToString("N")[..12];
        var created = await (await admin.PostAsJsonAsync("/User", new
        {
            firstName = "Synthetic", lastName = "Person", email = $"typo{name}@example.test", userName = name, profileImageUrl = "", roleID = (int)Role.Trainer,
        })).ReadJsonAsync();
        var userId = created.GetProperty("userId").GetInt32();
        var wrongLink = FakeEmailService.TokenIn((await api.Factory.Email.WaitForAsync($"typo{name}@example.test", "Activate your account"))!);
        var corrected = $"{name}@example.test";
        var user = new TestUser(userId, name, $"typo{name}@example.test", Role.Trainer, null, null);

        Assert.True((await admin.PutAsJsonAsync($"/User/{userId}", await EditAsync(user, corrected))).IsSuccessStatusCode);

        // The link sent to the mistyped address is dead; a new activation link went to the corrected one.
        Assert.Equal("INVALID_OR_EXPIRED_LINK",
            await (await api.Data.AnonymousClient().PostAsJsonAsync("/Auth/activate", new { token = wrongLink, newPassword = "Chosen-By-The-Owner-1!" })).ErrorCodeAsync());
        var newLink = FakeEmailService.TokenIn((await api.Factory.Email.WaitForAsync(corrected, "Activate your account"))!);
        Assert.Equal(HttpStatusCode.OK,
            (await api.Data.AnonymousClient().PostAsJsonAsync("/Auth/activate", new { token = newLink, newPassword = "Chosen-By-The-Owner-1!" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await api.Data.LoginRawAsync(name, "Chosen-By-The-Owner-1!")).StatusCode);
    }
}

/// <summary>OD-58: who can be exempt from e-mail verification.</summary>
[Collection(ApiCollection.Name)]
public class VerificationExemptionTests(ApiFixture api)
{
    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = "";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    [Fact]
    public async Task Exemption_cannot_be_requested_through_any_request()
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var name = "ex" + Guid.NewGuid().ToString("N")[..12];
        object Sneaky(string userName) => new
        {
            firstName = "Synthetic", lastName = "Person", email = $"{userName}@example.test", userName, profileImageUrl = "",
            password = "A-synthetic-Passw0rd", roleID = (int)Role.Student,
            emailVerificationExempt = true, emailVerifiedAt = "2020-01-01T00:00:00Z",
            emailVerified = true, mustChangePassword = false, isAccepted = true,
        };

        // Public registration.
        Assert.True((await api.Data.AnonymousClient().PostAsJsonAsync("/User/register", Sneaky(name))).IsSuccessStatusCode);
        // Creation by an administrator.
        var adminMade = "ex" + Guid.NewGuid().ToString("N")[..12];
        Assert.True((await admin.PostAsJsonAsync("/User", Sneaky(adminMade))).IsSuccessStatusCode);

        foreach (var userName in new[] { name, adminMade })
        {
            var row = await api.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.UserName == userName));
            Assert.False(row.EmailVerificationExempt);
            Assert.Null(row.EmailVerifiedAt);
            Assert.Equal("INVALID_CREDENTIALS", await (await api.Data.LoginRawAsync(userName, "A-synthetic-Passw0rd")).ErrorCodeAsync());
        }
        Assert.True(await api.WithDbAsync(db => db.Users.Where(u => u.UserName == adminMade).Select(u => u.MustChangePassword).SingleAsync()));

        // Admin edit, own profile edit and a role change do not grant it either.
        var unverified = await api.Data.CreateUserAsync(Role.Student, verified: false);
        var row2 = await api.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == unverified.UserId));
        Assert.True((await admin.PutAsJsonAsync($"/User/{unverified.UserId}", new
        {
            firstName = row2.FirstName, lastName = row2.LastName, email = row2.Email, userName = row2.UserName, phoneNumber = row2.PhoneNumber,
            profileImageUrl = "", roleID = (int)Role.Trainer, emailVerificationExempt = true, emailVerifiedAt = "2020-01-01T00:00:00Z",
        })).IsSuccessStatusCode);
        var after = await api.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == unverified.UserId));
        Assert.Equal((Role.Trainer, false, (DateTime?)null), (after.RoleID, after.EmailVerificationExempt, after.EmailVerifiedAt));
    }

    [Fact]
    public async Task Bootstrap_administrator_is_exempt_but_never_recorded_as_verified()
    {
        // The bootstrap command itself is covered by Phase7SeedAdminCliTests; here: the resulting state
        // (ARCH-06: the administrator is created by the seed-admin command, not at start-up).
        var bootstrapName = MIO.Infrastructure.Maintenance.AdminBootstrap.AdminUserName;
        var bootstrap = await api.WithDbAsync(db => db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.UserName == bootstrapName));
        if (bootstrap == null)
        {
            var database = api.Factory.Database;
            var code = await MIO.Infrastructure.Maintenance.AdminBootstrap.RunAsync(
                ["--connection-env", "PMO_TEST_CONNECTION", "--confirm-target", database.Name, "--password-env", "PMO_TEST_PASSWORD"],
                new StringReader(""), TextWriter.Null,
                name => name switch { "PMO_TEST_CONNECTION" => database.ConnectionString, "PMO_TEST_PASSWORD" => TestSecrets.UserPassword, _ => null });
            Assert.Equal(MIO.Infrastructure.Maintenance.AdminBootstrap.ExitOk, code);
            bootstrap = await api.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.UserName == bootstrapName));
        }

        Assert.True(bootstrap.EmailVerificationExempt);
        Assert.Null(bootstrap.EmailVerifiedAt);
        Assert.Equal(Role.Admin, bootstrap.RoleID);
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public async Task Demo_accounts_cannot_be_seeded_outside_development_and_testing(string environmentName)
    {
        var before = await api.WithDbAsync(db => db.Users.CountAsync());
        // The refusal comes before anything else is resolved or touched.
        var services = new ServiceCollection()
            .AddSingleton<IHostEnvironment>(new Env(environmentName))
            .BuildServiceProvider();

        foreach (var allowRemote in new[] { false, true })
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => DemoDataSeeder.RunAsync(services, allowRemote, NullLogger.Instance));
            Assert.Contains("Development or Testing", error.Message);
        }
        Assert.Equal(before, await api.WithDbAsync(db => db.Users.CountAsync()));
    }
}

/// <summary>OD-53: the platform never loses its last administrator who can sign in.</summary>
[Collection(ApiCollection.Name)]
public class LastAdministratorTests(ApiFixture api)
{
    /// <summary>A separate host, so the number of administrators is under the test's control.</summary>
    private static Task<LimitedHost> NewHostAsync() => LimitedHost.StartAsync();

    private static async Task<Dictionary<string, object?>> EditAsync(LimitedHost host, TestUser user)
    {
        using var scope = host.Api.Services.CreateScope();
        var row = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Users.AsNoTracking().SingleAsync(u => u.Id == user.UserId);
        return new() { ["firstName"] = row.FirstName, ["lastName"] = row.LastName, ["email"] = row.Email, ["userName"] = row.UserName, ["phoneNumber"] = row.PhoneNumber, ["profileImageUrl"] = "" };
    }

    private static async Task<int> EffectiveAdminsAsync(LimitedHost host)
    {
        using var scope = host.Api.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Users
            .CountAsync(u => u.RoleID == Role.Admin && u.IsActive && (u.EmailVerifiedAt != null || u.EmailVerificationExempt));
    }

    [Fact]
    public async Task Administrator_can_demote_deactivate_or_delete_another_while_one_remains()
    {
        Assert.NotNull(api);
        await using var host = await NewHostAsync();
        var acting = await host.Data.CreateUserAsync(Role.Admin);
        var client = await host.Data.ClientForAsync(acting);

        var demoted = await host.Data.CreateUserAsync(Role.Admin);
        var payload = await EditAsync(host, demoted);
        payload["roleID"] = (int)Role.Trainer;
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"/User/{demoted.UserId}", payload)).StatusCode);

        var deactivated = await host.Data.CreateUserAsync(Role.Admin);
        payload = await EditAsync(host, deactivated);
        payload["isActive"] = false;
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"/User/{deactivated.UserId}", payload)).StatusCode);

        var deleted = await host.Data.CreateUserAsync(Role.Admin);
        Assert.True((await client.DeleteAsync($"/User/{deleted.UserId}")).IsSuccessStatusCode);

        Assert.Equal(1, await EffectiveAdminsAsync(host));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/User")).StatusCode);
    }

    [Fact]
    public async Task Last_effective_administrator_cannot_be_demoted_deactivated_or_deleted()
    {
        await using var host = await NewHostAsync();
        // The only administrator who can really sign in …
        var last = await host.Data.CreateUserAsync(Role.Admin);
        // … next to "administrators" who cannot: deactivated, and never verified.
        var inactive = await host.Data.CreateUserAsync(Role.Admin, active: false);
        var unverified = await host.Data.CreateUserAsync(Role.Admin, verified: false);
        // A second effective administrator, who is about to be deactivated by "last".
        var acting = await host.Data.CreateUserAsync(Role.Admin);

        Assert.Equal(2, await EffectiveAdminsAsync(host));

        // "last" removes the only other effective administrator — allowed, because "last" remains.
        var lastClient = await host.Data.ClientForAsync(last);
        var payload = await EditAsync(host, acting);
        payload["isActive"] = false;
        Assert.Equal(HttpStatusCode.OK, (await lastClient.PutAsJsonAsync($"/User/{acting.UserId}", payload)).StatusCode);
        Assert.Equal(1, await EffectiveAdminsAsync(host));

        // Self-change stays refused as before.
        var self = await EditAsync(host, last);
        self["roleID"] = (int)Role.Trainer;
        Assert.Equal("CANNOT_CHANGE_OWN_ACCESS", await (await lastClient.PutAsJsonAsync($"/User/{last.UserId}", self)).ErrorCodeAsync());
        self = await EditAsync(host, last);
        self["isActive"] = false;
        Assert.Equal("CANNOT_CHANGE_OWN_ACCESS", await (await lastClient.PutAsJsonAsync($"/User/{last.UserId}", self)).ErrorCodeAsync());
        Assert.Equal("CANNOT_DELETE_SELF", await (await lastClient.DeleteAsync($"/User/{last.UserId}")).ErrorCodeAsync());

        // Administrators who cannot sign in do not count: removing them is always possible …
        Assert.True((await lastClient.DeleteAsync($"/User/{inactive.UserId}")).IsSuccessStatusCode);
        payload = await EditAsync(host, unverified);
        payload["roleID"] = (int)Role.Trainer;
        Assert.Equal(HttpStatusCode.OK, (await lastClient.PutAsJsonAsync($"/User/{unverified.UserId}", payload)).StatusCode);
        Assert.Equal(1, await EffectiveAdminsAsync(host));
        Assert.Equal(HttpStatusCode.OK, (await lastClient.GetAsync("/User")).StatusCode);
    }

    [Fact]
    public async Task Removing_the_last_other_effective_administrator_is_refused_when_the_actor_does_not_count()
    {
        // The rule itself, without relying on "the actor always remains": an administrator whose
        // own account is not effective any more (address no longer verified) holds a still-valid
        // token and tries to remove the only effective administrator.
        await using var host = await NewHostAsync();
        var last = await host.Data.CreateUserAsync(Role.Admin);
        var hollow = await host.Data.CreateUserAsync(Role.Admin);
        var client = await host.Data.ClientForAsync(hollow);
        using (var scope = host.Api.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Users.Where(u => u.Id == hollow.UserId)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.EmailVerifiedAt, (DateTime?)null));

        var demote = await EditAsync(host, last);
        demote["roleID"] = (int)Role.Trainer;
        var deactivate = await EditAsync(host, last);
        deactivate["isActive"] = false;

        foreach (var attempt in new[]
                 {
                     await client.PutAsJsonAsync($"/User/{last.UserId}", demote),
                     await client.PutAsJsonAsync($"/User/{last.UserId}", deactivate),
                     await client.DeleteAsync($"/User/{last.UserId}"),
                 })
        {
            Assert.Equal(HttpStatusCode.Conflict, attempt.StatusCode);
            Assert.Equal("LAST_ADMIN", await attempt.ErrorCodeAsync());
        }
        Assert.Equal(1, await EffectiveAdminsAsync(host));
        Assert.Equal(HttpStatusCode.OK, (await host.LoginAsync(last.UserName, TestSecrets.UserPassword)).StatusCode);
    }

    [Theory]
    [InlineData("demote")]
    [InlineData("deactivate")]
    [InlineData("delete")]
    public async Task Two_administrators_removing_each_other_at_the_same_moment_leave_one(string operation)
    {
        for (var round = 0; round < 3; round++)
        {
            await using var host = await NewHostAsync();
            var first = await host.Data.CreateUserAsync(Role.Admin);
            var second = await host.Data.CreateUserAsync(Role.Admin);
            var firstClient = await host.Data.ClientForAsync(first);
            var secondClient = await host.Data.ClientForAsync(second);

            async Task<HttpResponseMessage> RemoveAsync(HttpClient actor, TestUser target)
            {
                if (operation == "delete") return await actor.DeleteAsync($"/User/{target.UserId}");
                var payload = await EditAsync(host, target);
                if (operation == "demote") payload["roleID"] = (int)Role.Trainer; else payload["isActive"] = false;
                return await actor.PutAsJsonAsync($"/User/{target.UserId}", payload);
            }

            var responses = await Task.WhenAll(RemoveAsync(firstClient, second), RemoveAsync(secondClient, first));

            Assert.Equal(1, await EffectiveAdminsAsync(host));
            Assert.Single(responses, r => r.IsSuccessStatusCode);
            var refused = responses.Single(r => !r.IsSuccessStatusCode);
            Assert.True(refused.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized, $"{(int)refused.StatusCode}");
        }
    }

    [Fact]
    public async Task Nobody_but_an_administrator_can_change_or_remove_administrators_or_become_one()
    {
        var target = await api.Data.CreateUserAsync(Role.Admin);
        var row = await api.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == target.UserId));
        var demote = new { firstName = row.FirstName, lastName = row.LastName, email = row.Email, userName = row.UserName, phoneNumber = row.PhoneNumber, profileImageUrl = "", roleID = (int)Role.Student };

        foreach (var role in new[] { Role.Trainer, Role.Student })
        {
            var user = await api.Data.CreateUserAsync(role);
            var client = await api.Data.ClientForAsync(user);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"/User/{target.UserId}", demote)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync($"/User/{target.UserId}")).StatusCode);

            // Nor promote themselves, through their own profile or the admin endpoint.
            var own = await api.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == user.UserId));
            var promote = new { firstName = own.FirstName, lastName = own.LastName, email = own.Email, userName = own.UserName, phoneNumber = own.PhoneNumber, profileImageUrl = "", roleID = (int)Role.Admin };
            await client.PutAsJsonAsync("/User/me", promote);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"/User/{user.UserId}", promote)).StatusCode);
            Assert.Equal(role, await api.WithDbAsync(db => db.Users.Where(u => u.Id == user.UserId).Select(u => u.RoleID).SingleAsync()));
        }
        Assert.Equal(Role.Admin, await api.WithDbAsync(db => db.Users.Where(u => u.Id == target.UserId).Select(u => u.RoleID).SingleAsync()));
    }
}

/// <summary>OD-50, OD-52: profiles count only while the account has that role; comments never block.</summary>
[Collection(ApiCollection.Name)]
public class RoleProfileConsistencyTests(ApiFixture api)
{
    private async Task<HttpResponseMessage> ChangeRoleAsync(HttpClient admin, TestUser user, Role role)
    {
        var row = await api.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == user.UserId));
        return await admin.PutAsJsonAsync($"/User/{user.UserId}", new
        {
            firstName = row.FirstName, lastName = row.LastName, email = row.Email, userName = row.UserName, phoneNumber = row.PhoneNumber,
            profileImageUrl = "", roleID = (int)role,
        });
    }

    private Task<int> AddCommentAsync(int problemId, TestUser author) => api.WithDbAsync(async db =>
    {
        var comment = new ProblemComment { ProblemId = problemId, UserId = author.UserId, Body = "kept comment", CreatedAt = api.Factory.Clock.UtcNow };
        db.ProblemComments.Add(comment);
        await db.SaveChangesAsync();
        return comment.Id;
    });

    [Fact]
    public async Task Comments_alone_do_not_block_a_role_change_and_are_kept_as_they_are()
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var owner = await api.Data.CreateUserAsync(Role.Trainer);
        var problemId = await api.Data.CreateProblemAsync(owner);
        var user = await api.Data.CreateUserAsync(Role.Student);
        var commentId = await AddCommentAsync(problemId, user);
        var before = await api.WithDbAsync(db => db.ProblemComments.AsNoTracking().SingleAsync(c => c.Id == commentId));

        Assert.Equal(HttpStatusCode.OK, (await ChangeRoleAsync(admin, user, Role.Trainer)).StatusCode);

        var after = await api.WithDbAsync(db => db.ProblemComments.AsNoTracking().SingleAsync(c => c.Id == commentId));
        Assert.Equal((before.UserId, before.Body, before.CreatedAt, before.ProblemId), (after.UserId, after.Body, after.CreatedAt, after.ProblemId));

        // Being a trainer now gives no moderation right on a problem they do not manage:
        // they can remove their own comment, not someone else's.
        var other = await AddCommentAsync(problemId, await api.Data.CreateUserAsync(Role.Student));
        var client = await api.Data.ClientForAsync(user);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync($"/api/Problems/discussion/{other}")).StatusCode);
        var seen = (await (await client.GetAsync($"/api/Problems/{problemId}/discussion")).ReadJsonAsync()).EnumerateArray().Single(c => c.GetProperty("id").GetInt32() == commentId);
        Assert.True(seen.GetProperty("isMine").GetBoolean());
    }

    [Theory]
    [InlineData("contest-submission")]
    [InlineData("bank-submission")]
    [InlineData("group-membership")]
    [InlineData("legacy-enrollment")]
    public async Task Comments_together_with_another_dependency_still_block(string dependency)
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var user = await api.Data.CreateUserAsync(Role.Student);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-3), TimeSpan.FromHours(-1));
        var commentId = await AddCommentAsync(contest.ProblemId, user);
        switch (dependency)
        {
            case "contest-submission": await api.Data.AddContestSubmissionAsync(contest, user, "x", score: 1); break;
            case "bank-submission": await api.Data.AddBankSubmissionAsync(contest.ProblemId, user, "x"); break;
            case "group-membership": await api.Data.CreateGroupAsync(trainer, user); break;
            case "legacy-enrollment":
                await api.WithDbAsync(async db =>
                {
                    db.ContestStudents.Add(new ContestStudent { ContestId = contest.ContestId, StudentId = user.StudentId!.Value });
                    await db.SaveChangesAsync();
                });
                break;
        }

        var response = await ChangeRoleAsync(admin, user, Role.Trainer);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("ROLE_CHANGE_BLOCKED", await response.ErrorCodeAsync());
        Assert.Equal(Role.Student, await api.WithDbAsync(db => db.Users.Where(u => u.Id == user.UserId).Select(u => u.RoleID).SingleAsync()));
        Assert.True(await api.WithDbAsync(db => db.ProblemComments.AnyAsync(c => c.Id == commentId)));
    }

    [Fact]
    public async Task Profile_of_a_former_role_is_kept_but_is_not_listed_assigned_or_counted()
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var formerStudent = await api.Data.CreateUserAsync(Role.Student);
        var formerTrainer = await api.Data.CreateUserAsync(Role.Trainer);
        var topStudent = await api.Data.CreateUserAsync(Role.Student);
        // The former student row keeps a high score from the past (set directly; no submissions).
        await api.WithDbAsync(db => db.Students.Where(s => s.Id == formerStudent.StudentId).ExecuteUpdateAsync(u => u.SetProperty(s => s.TotalPoints, 1_000_000)));
        await api.WithDbAsync(db => db.Students.Where(s => s.Id == topStudent.StudentId).ExecuteUpdateAsync(u => u.SetProperty(s => s.TotalPoints, 999_999)));

        Assert.Equal(HttpStatusCode.OK, (await ChangeRoleAsync(admin, formerStudent, Role.Trainer)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ChangeRoleAsync(admin, formerTrainer, Role.Student)).StatusCode);

        // Both old rows still exist.
        Assert.True(await api.WithDbAsync(db => db.Students.AnyAsync(s => s.Id == formerStudent.StudentId)));
        Assert.True(await api.WithDbAsync(db => db.Trainers.AnyAsync(t => t.Id == formerTrainer.TrainerId)));

        static bool Has(JsonElement list, int id) => list.EnumerateArray().Any(x => x.GetProperty("id").GetInt32() == id);

        // Not in the student lists of an administrator, not in the approvals, not in the trainer list.
        Assert.False(Has(await (await admin.GetAsync("/Student")).ReadJsonAsync(), formerStudent.StudentId!.Value));
        Assert.False(Has(await (await admin.GetAsync("/Student/accepted")).ReadJsonAsync(), formerStudent.StudentId!.Value));
        Assert.False(Has(await (await admin.GetAsync("/Trainer")).ReadJsonAsync(), formerTrainer.TrainerId!.Value));
        Assert.DoesNotContain((await (await admin.GetAsync("/User/approvals")).ReadJsonAsync()).EnumerateArray(),
            a => a.GetProperty("userId").GetInt32() == formerStudent.UserId && a.GetProperty("role").GetString() == "Student");
        // The accounts appear under their current role.
        Assert.Contains((await (await admin.GetAsync("/Trainer")).ReadJsonAsync()).EnumerateArray(), t => t.GetProperty("basicUser").GetProperty("id").GetInt32() == formerStudent.UserId);
        Assert.Contains((await (await admin.GetAsync("/Student")).ReadJsonAsync()).EnumerateArray(), s => s.GetProperty("basicUser").GetProperty("id").GetInt32() == formerTrainer.UserId);

        // The old trainer profile cannot be given a group, at creation or by reassignment.
        var create = await admin.PostAsJsonAsync("/Group", new { name = "g" + Guid.NewGuid().ToString("N")[..8], trainerId = formerTrainer.TrainerId });
        Assert.Equal(HttpStatusCode.NotFound, create.StatusCode);
        var groupId = await api.Data.CreateGroupAsync(await api.Data.CreateUserAsync(Role.Trainer));
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PutAsJsonAsync($"/Group/{groupId}", new { name = "renamed", trainerId = formerTrainer.TrainerId })).StatusCode);
        Assert.NotEqual(formerTrainer.TrainerId, await api.WithDbAsync(db => db.Groups.Where(g => g.Id == groupId).Select(g => g.TrainerId).SingleAsync()));

        // The old student row does not push real students down the ranking.
        var top = await (await admin.GetAsync($"/Student/{topStudent.StudentId}")).ReadJsonAsync();
        Assert.Equal(1, top.GetProperty("rank").GetInt32());

        // Neither account can use an endpoint of its former role.
        Assert.Equal(HttpStatusCode.Forbidden, (await (await api.Data.ClientForAsync(formerStudent)).GetAsync("/Student/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await (await api.Data.ClientForAsync(formerTrainer)).GetAsync("/Trainer/me")).StatusCode);
    }

    [Fact]
    public async Task Ordinary_administrator_edit_never_changes_the_approval_state()
    {
        // Regression: the "re-used profile is accepted" rule once ran on every edit and
        // silently approved pending registrations.
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var pending = await api.Data.CreateUserAsync(Role.Student, accepted: false);
        var row = await api.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == pending.UserId));

        foreach (var payload in new object[]
                 {
                     new { firstName = "Renamed", lastName = row.LastName, email = row.Email, userName = row.UserName, phoneNumber = row.PhoneNumber, profileImageUrl = "" },
                     new { firstName = "Renamed", lastName = row.LastName, email = row.Email, userName = row.UserName, phoneNumber = row.PhoneNumber, profileImageUrl = "", roleID = (int)Role.Student, isActive = true },
                     new { firstName = "Renamed", lastName = row.LastName, email = row.Email, userName = row.UserName, phoneNumber = row.PhoneNumber, profileImageUrl = "", newPassword = "Assigned-By-Admin-1!" },
                 })
            Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/User/{pending.UserId}", payload)).StatusCode);

        Assert.False(await api.WithDbAsync(db => db.Students.Where(s => s.Id == pending.StudentId).Select(s => s.IsAccepted).SingleAsync()));
        Assert.Equal("ACCOUNT_PENDING", await (await api.Data.LoginRawAsync(pending.UserName, "Assigned-By-Admin-1!")).ErrorCodeAsync());
    }

    [Fact]
    public async Task Changing_back_reuses_the_old_profile_as_an_accepted_one()
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var user = await api.Data.CreateUserAsync(Role.Student);
        Assert.Equal(HttpStatusCode.OK, (await ChangeRoleAsync(admin, user, Role.Trainer)).StatusCode);
        // While the account is a trainer, its old student row is marked "not accepted" directly in the data.
        await api.WithDbAsync(db => db.Students.Where(s => s.Id == user.StudentId).ExecuteUpdateAsync(u => u.SetProperty(s => s.IsAccepted, false)));

        Assert.Equal(HttpStatusCode.OK, (await ChangeRoleAsync(admin, user, Role.Student)).StatusCode);

        // One student row, the same one, accepted by the administrator's action; the account works.
        Assert.Equal([user.StudentId!.Value], await api.WithDbAsync(db => db.Students.Where(s => s.UserId == user.UserId).Select(s => s.Id).ToArrayAsync()));
        Assert.True(await api.WithDbAsync(db => db.Students.Where(s => s.Id == user.StudentId).Select(s => s.IsAccepted).SingleAsync()));
        Assert.Equal(HttpStatusCode.OK, (await (await api.Data.ClientForAsync(user)).GetAsync("/Student/me")).StatusCode);
    }
}

/// <summary>OD-54: a trainer's e-mail address and phone number go to administrators and to that trainer only.</summary>
[Collection(ApiCollection.Name)]
public class TrainerContactPrivacyTests(ApiFixture api)
{
    [Fact]
    public async Task Other_trainers_and_students_never_receive_a_trainers_contact_details()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var colleague = await api.Data.CreateUserAsync(Role.Trainer);
        var student = await api.Data.CreateUserAsync(Role.Student);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-3), TimeSpan.FromHours(-1), students: student);
        var phone = await api.WithDbAsync(db => db.Users.Where(u => u.Id == trainer.UserId).Select(u => u.PhoneNumber!).SingleAsync());

        var routesByCaller = new (TestUser Caller, string[] Routes)[]
        {
            (colleague, [$"/Trainer/{trainer.TrainerId}", "/Group", "/Group?includeArchived=true", "/Contest", "/Student/accepted", $"/api/Problems/{contest.ProblemId}"]),
            (student, [$"/Trainer/{trainer.TrainerId}", "/Group/my", $"/Group/{contest.GroupId}/contests", $"/Contest/{contest.ContestId}", $"/Contest/{contest.ContestId}/my-problems", $"/Contest/{contest.ContestId}/leaderboard"]),
        };
        foreach (var (caller, routes) in routesByCaller)
        {
            var client = await api.Data.ClientForAsync(caller);
            foreach (var route in routes)
            {
                var response = await client.GetAsync(route);
                var text = await response.Content.ReadAsStringAsync();
                Assert.DoesNotContain(trainer.Email, text);
                Assert.DoesNotContain(phone, text);
            }
        }

        // Basic information is still there for both.
        foreach (var caller in new[] { colleague, student })
        {
            var profile = await (await (await api.Data.ClientForAsync(caller)).GetAsync($"/Trainer/{trainer.TrainerId}")).ReadJsonAsync();
            Assert.Equal(trainer.UserName, profile.GetProperty("basicUser").GetProperty("userName").GetString());
            Assert.Equal("Testing", profile.GetProperty("specialization").GetString());
            Assert.Equal(JsonValueKind.Null, profile.GetProperty("basicUser").GetProperty("email").ValueKind);
            Assert.Equal(JsonValueKind.Null, profile.GetProperty("basicUser").GetProperty("phoneNumber").ValueKind);
        }

        // The trainer and an administrator keep full access.
        foreach (var caller in new[] { trainer, await api.Data.CreateUserAsync(Role.Admin) })
        {
            var client = await api.Data.ClientForAsync(caller);
            var profile = await (await client.GetAsync($"/Trainer/{trainer.TrainerId}")).ReadJsonAsync();
            Assert.Equal(trainer.Email, profile.GetProperty("basicUser").GetProperty("email").GetString());
            Assert.Equal(phone, profile.GetProperty("basicUser").GetProperty("phoneNumber").GetString());
            Assert.Equal(trainer.Email, (await (await client.GetAsync($"/Group/{contest.GroupId}")).ReadJsonAsync()).GetProperty("trainerEmail").GetString());
        }
        Assert.Equal(trainer.Email, (await (await (await api.Data.ClientForAsync(trainer)).GetAsync("/Trainer/me")).ReadJsonAsync()).GetProperty("basicUser").GetProperty("email").GetString());
    }
}

/// <summary>OD-60, OD-61, OD-62: confirmations of behaviour that was already in place.</summary>
[Collection(ApiCollection.Name)]
public class ConfirmedDecisionTests(ApiFixture api)
{
    [Fact]
    public async Task There_is_no_way_to_un_archive_a_group()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);
        var contest = await api.Data.CreateContestAsync(trainer, TimeSpan.FromHours(-3), TimeSpan.FromHours(-1));
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync($"/Group/{contest.GroupId}/archive", null)).StatusCode);

        foreach (var route in new[] { "unarchive", "restore", "activate", "archive/undo" })
        {
            var status = (await admin.PostAsync($"/Group/{contest.GroupId}/{route}", null)).StatusCode;
            Assert.True(status is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed, $"{route} -> {(int)status}");
        }
        Assert.True((await admin.DeleteAsync($"/Group/{contest.GroupId}/archive")).StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed);
        // An ordinary edit cannot clear the flag either.
        await admin.PutAsJsonAsync($"/Group/{contest.GroupId}", new { name = "renamed", isArchived = false, archivedAt = (DateTime?)null });

        Assert.True(await api.WithDbAsync(db => db.Groups.Where(g => g.Id == contest.GroupId).Select(g => g.IsArchived).SingleAsync()));
    }

    [Fact]
    public async Task Password_set_by_an_administrator_ends_all_sessions_and_restricts_the_account_until_it_is_replaced()
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var user = await api.Data.CreateUserAsync(Role.Trainer);
        var before = await api.Data.LoginAsync(user);
        var row = await api.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == user.UserId));
        const string assigned = "Assigned-By-Admin-1!";

        var response = await admin.PutAsJsonAsync($"/User/{user.UserId}", new
        {
            firstName = row.FirstName, lastName = row.LastName, email = row.Email, userName = row.UserName, phoneNumber = row.PhoneNumber,
            profileImageUrl = "", newPassword = assigned,
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain(assigned, await response.Content.ReadAsStringAsync());

        // Old sessions are gone, on protected endpoints and for renewal.
        var old = api.Data.AnonymousClient();
        old.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", before.GetProperty("accessToken").GetString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await old.GetAsync("/User/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await api.Data.AnonymousClient().PostAsJsonAsync("/Auth/refresh", new { refreshToken = before.GetProperty("refreshToken").GetString() })).StatusCode);

        // New sign-in: restricted. Renewing the token does not lift the restriction.
        var login = await (await api.Data.LoginRawAsync(user.UserName, assigned)).ReadJsonAsync();
        Assert.True(login.GetProperty("mustChangePassword").GetBoolean());
        var renewed = await (await api.Data.AnonymousClient().PostAsJsonAsync("/Auth/refresh", new { refreshToken = login.GetProperty("refreshToken").GetString() })).ReadJsonAsync();
        var client = api.Data.AnonymousClient();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", renewed.GetProperty("accessToken").GetString());
        foreach (var (method, route) in new[] { (HttpMethod.Get, "/api/Problems"), (HttpMethod.Get, "/Trainer/me"), (HttpMethod.Put, "/User/me"), (HttpMethod.Get, "/Auth/sessions"), (HttpMethod.Post, "/Group") })
        {
            var refused = await client.SendAsync(new HttpRequestMessage(method, route) { Content = JsonContent.Create(new { }) });
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal("PASSWORD_CHANGE_REQUIRED", await refused.ErrorCodeAsync());
        }

        // A wrong current password does not clear it; a successful change does.
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync("/User/me/password", new { currentPassword = "wrong", newPassword = "Chosen-By-The-Owner-1!" })).StatusCode);
        Assert.True(await api.WithDbAsync(db => db.Users.Where(u => u.Id == user.UserId).Select(u => u.MustChangePassword).SingleAsync()));
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync("/User/me/password", new { currentPassword = assigned, newPassword = "Chosen-By-The-Owner-1!" })).StatusCode);
        Assert.False(await api.WithDbAsync(db => db.Users.Where(u => u.Id == user.UserId).Select(u => u.MustChangePassword).SingleAsync()));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/Problems")).StatusCode);
    }

    [Theory]
    [InlineData("verified")]
    [InlineData("unverified")]
    [InlineData("exempt")]
    [InlineData("pending")]
    public async Task Password_recovery_changes_the_password_and_nothing_else_about_the_account(string state)
    {
        var user = state switch
        {
            "verified" => await api.Data.CreateUserAsync(Role.Student),
            "unverified" => await api.Data.CreateUserAsync(Role.Student, verified: false),
            "exempt" => await api.Data.CreateUserAsync(Role.Student, verified: false, exempt: true),
            _ => await api.Data.CreateUserAsync(Role.Student, accepted: false),
        };
        var before = await api.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == user.UserId));
        var acceptedBefore = await api.WithDbAsync(db => db.Students.Where(s => s.Id == user.StudentId).Select(s => s.IsAccepted).SingleAsync());
        var anonymous = api.Data.AnonymousClient();

        Assert.Equal(HttpStatusCode.OK, (await anonymous.PostAsJsonAsync("/Auth/forgot-password", new { email = user.Email })).StatusCode);
        var token = FakeEmailService.TokenIn((await api.Factory.Email.WaitForAsync(user.Email, "Reset your password"))!);
        var reset = await anonymous.PostAsJsonAsync("/Auth/reset-password", new { token, newPassword = "Recovered-Passw0rd-1!" });
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        Assert.DoesNotContain("accessToken", await reset.Content.ReadAsStringAsync());

        var after = await api.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == user.UserId));
        Assert.Equal((before.EmailVerifiedAt, before.EmailVerificationExempt, before.IsActive, before.RoleID, before.Email),
            (after.EmailVerifiedAt, after.EmailVerificationExempt, after.IsActive, after.RoleID, after.Email));
        Assert.Equal(acceptedBefore, await api.WithDbAsync(db => db.Students.Where(s => s.Id == user.StudentId).Select(s => s.IsAccepted).SingleAsync()));

        var login = await api.Data.LoginRawAsync(user.UserName, "Recovered-Passw0rd-1!");
        var expected = state switch { "unverified" => "INVALID_CREDENTIALS", "pending" => "ACCOUNT_PENDING", _ => null };
        if (expected == null) Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        else Assert.Equal(expected, await login.ErrorCodeAsync());
    }

    [Fact]
    public async Task Deactivated_account_gets_no_recovery_link_and_stays_deactivated()
    {
        // "Rejected" registrations are deleted accounts, for which recovery finds nothing.
        var user = await api.Data.CreateUserAsync(Role.Student, active: false);

        Assert.Equal(HttpStatusCode.OK, (await api.Data.AnonymousClient().PostAsJsonAsync("/Auth/forgot-password", new { email = user.Email })).StatusCode);

        Assert.Null(await api.Factory.Email.WaitForAsync(user.Email, "Reset your password", timeoutMs: 400));
        Assert.Equal(0, await api.WithDbAsync(db => db.UserTokens.CountAsync(t => t.UserId == user.UserId)));
        Assert.False(await api.WithDbAsync(db => db.Users.Where(u => u.Id == user.UserId).Select(u => u.IsActive).SingleAsync()));
    }
}

/// <summary>Nothing secret is written to the application log, on success or on failure.</summary>
[Collection(ApiCollection.Name)]
public class SensitiveLogTests(ApiFixture api)
{
    [Fact]
    public async Task Passwords_and_tokens_never_appear_in_the_log()
    {
        Assert.NotNull(api);
        // Everything is logged at the most detailed level, including the database commands.
        await using var host = await LimitedHost.StartAsync(
            ("Logging:LogLevel:Default", "Trace"), ("Logging:LogLevel:Microsoft", "Trace"),
            ("Logging:LogLevel:Microsoft.EntityFrameworkCore", "Trace"), ("Logging:LogLevel:Microsoft.AspNetCore", "Trace"));
        var secrets = new List<string>();
        var anonymous = host.Api.CreateApiClient();
        const string registered = "Registered-Secret-Passw0rd-11";
        const string chosen = "Chosen-Secret-Passw0rd-22";
        const string recovered = "Recovered-Secret-Passw0rd-33";
        const string wrong = "Wrong-Secret-Passw0rd-44";
        secrets.AddRange([registered, chosen, recovered, wrong, TestSecrets.UserPassword, TestSecrets.SigningKey]);

        // Sign-in (success and failure), renewal, reuse, forged tokens, sign-out.
        var user = await host.Data.CreateUserAsync(Role.Student);
        var login = await (await host.LoginAsync(user.UserName, TestSecrets.UserPassword)).ReadJsonAsync();
        var access = login.GetProperty("accessToken").GetString()!;
        var refresh = login.GetProperty("refreshToken").GetString()!;
        secrets.AddRange([access, refresh]);
        await host.LoginAsync(user.UserName, wrong);
        await host.LoginAsync("ghost" + Guid.NewGuid().ToString("N")[..8], wrong);
        var renewed = await (await anonymous.PostAsJsonAsync("/Auth/refresh", new { refreshToken = refresh })).ReadJsonAsync();
        secrets.AddRange([renewed.GetProperty("accessToken").GetString()!, renewed.GetProperty("refreshToken").GetString()!]);
        await anonymous.PostAsJsonAsync("/Auth/refresh", new { refreshToken = refresh });                 // reuse → security event
        await anonymous.PostAsJsonAsync("/Auth/refresh", new { refreshToken = refresh + "tampered" });
        var authed = host.Api.CreateApiClient();
        authed.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", access);
        await authed.GetAsync("/User/me");                                                                  // ended session
        authed.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", access + "x");
        await authed.GetAsync("/User/me");                                                                  // invalid signature

        // Registration, verification, activation, recovery — valid, invalid and malformed.
        var name = "log" + Guid.NewGuid().ToString("N")[..10];
        await anonymous.PostAsJsonAsync("/User/register", new { firstName = "Synthetic", lastName = "Person", email = $"{name}@example.test", userName = name, profileImageUrl = "", password = registered, roleID = 3 });
        await anonymous.PostAsJsonAsync("/User/register", new { firstName = "Synthetic", lastName = "Person", email = $"{name}@example.test", userName = name + "2", profileImageUrl = "", password = registered, roleID = 3 });
        var verify = FakeEmailService.TokenIn((await host.Api.Email.WaitForAsync($"{name}@example.test", "Confirm your e-mail"))!);
        secrets.Add(verify);
        await anonymous.PostAsJsonAsync("/Auth/reset-password", new { token = verify, newPassword = chosen });   // wrong purpose
        await anonymous.PostAsJsonAsync("/Auth/verify-email", new { token = verify });
        await anonymous.PostAsJsonAsync("/Auth/verify-email", new { token = verify });                           // consumed

        var admin = await host.Data.ClientForAsync(await host.Data.CreateUserAsync(Role.Admin));
        var made = "log" + Guid.NewGuid().ToString("N")[..10];
        await admin.PostAsJsonAsync("/User", new { firstName = "Synthetic", lastName = "Person", email = $"{made}@example.test", userName = made, profileImageUrl = "", roleID = 2 });
        var activation = FakeEmailService.TokenIn((await host.Api.Email.WaitForAsync($"{made}@example.test", "Activate your account"))!);
        secrets.Add(activation);
        await anonymous.PostAsJsonAsync("/Auth/activate", new { token = activation, newPassword = "short" });
        await anonymous.PostAsJsonAsync("/Auth/activate", new { token = activation, newPassword = chosen });

        await anonymous.PostAsJsonAsync("/Auth/forgot-password", new { email = user.Email });
        var recovery = FakeEmailService.TokenIn((await host.Api.Email.WaitForAsync(user.Email, "Reset your password"))!);
        secrets.Add(recovery);
        await anonymous.PostAsJsonAsync("/Auth/reset-password", new { token = recovery, newPassword = recovered });
        await anonymous.PostAsJsonAsync("/Auth/reset-password", new { token = recovery, newPassword = recovered });

        // E-mail change: request and confirmation.
        var mover = await host.Data.CreateUserAsync(Role.Student);
        var moverClient = await host.Data.ClientForAsync(mover);
        var movedTo = $"moved{Guid.NewGuid():N}@example.test";
        await moverClient.PostAsJsonAsync("/User/me/email-change", new { newEmail = movedTo, currentPassword = wrong });
        await moverClient.PostAsJsonAsync("/User/me/email-change", new { newEmail = movedTo, currentPassword = TestSecrets.UserPassword });
        var change = FakeEmailService.TokenIn((await host.Api.Email.WaitForAsync(movedTo, "Confirm your new e-mail"))!);
        secrets.Add(change);
        await anonymous.PostAsJsonAsync("/Auth/verify-email", new { token = change });                           // wrong purpose
        await anonymous.PostAsJsonAsync("/Auth/confirm-email-change", new { token = change });
        await anonymous.PostAsJsonAsync("/Auth/confirm-email-change", new { token = change });                   // consumed

        // Password change, with a wrong and a right current password; a mail failure; a malformed body.
        var client = await host.Data.ClientForAsync(await host.Data.CreateUserAsync(Role.Trainer));
        await client.PutAsJsonAsync("/User/me/password", new { currentPassword = wrong, newPassword = chosen });
        await client.PutAsJsonAsync("/User/me/password", new { currentPassword = TestSecrets.UserPassword, newPassword = chosen });
        host.Api.Email.FailuresToSimulate = 1;
        await anonymous.PostAsJsonAsync("/Auth/forgot-password", new { email = (await host.Data.CreateUserAsync(Role.Student)).Email });
        await anonymous.PostAsync("/Auth/auth", new StringContent("{ \"userName\": \"x\", \"password\": \"" + wrong + "\", ", System.Text.Encoding.UTF8, "application/json"));
        await Task.Delay(300);

        var log = string.Join("\n", host.Api.Logs.Lines);
        Assert.True(host.Api.Logs.Lines.Count > 200, "the capture did not see the application's log output");
        Assert.Contains("Refresh token reuse detected", log);          // the security event itself is logged …
        foreach (var secret in secrets.Distinct())
            Assert.False(log.Contains(secret, StringComparison.Ordinal), "a secret value was written to the log");   // … without any secret
        // Hashes of link tokens and refresh tokens are not logged either, nor any connection password.
        using (var scope = host.Api.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            foreach (var hash in await db.UserTokens.Select(t => t.TokenHash).ToListAsync())
                Assert.False(log.Contains(hash, StringComparison.Ordinal), "a token hash was written to the log");
            foreach (var hash in await db.UserSessions.Select(s => s.RefreshTokenHash).ToListAsync())
                Assert.False(log.Contains(hash, StringComparison.Ordinal), "a refresh-token hash was written to the log");
        }
        Assert.DoesNotContain("Password=", log, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Pwd=", log, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>SEC-18: a larger timing sample for known and unknown names.</summary>
[Collection(ApiCollection.Name)]
public class SignInTimingDistributionTests(ApiFixture api, ITestOutputHelper output)
{
    [Fact]
    public async Task Known_and_unknown_names_have_overlapping_time_distributions()
    {
        const int samples = 60;
        var user = await api.Data.CreateUserAsync(Role.Student);
        async Task<double> OnceAsync(string userName)
        {
            var watch = Stopwatch.StartNew();
            var response = await api.Data.LoginRawAsync(userName, "definitely-not-the-password");
            watch.Stop();
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            return watch.Elapsed.TotalMilliseconds;
        }

        for (var i = 0; i < 10; i++)     // warm-up, discarded
        {
            await OnceAsync(user.UserName);
            await OnceAsync("ghost" + Guid.NewGuid().ToString("N")[..10]);
        }

        // Interleaved, in alternating order, so drift and background load hit both alike.
        var known = new List<double>();
        var unknown = new List<double>();
        for (var i = 0; i < samples; i++)
        {
            if (i % 2 == 0) { known.Add(await OnceAsync(user.UserName)); unknown.Add(await OnceAsync("ghost" + Guid.NewGuid().ToString("N")[..10])); }
            else { unknown.Add(await OnceAsync("ghost" + Guid.NewGuid().ToString("N")[..10])); known.Add(await OnceAsync(user.UserName)); }
        }

        static (double P10, double Median, double P90, double Mean, double StdDev) Summary(List<double> values)
        {
            var sorted = values.OrderBy(v => v).ToList();
            var mean = sorted.Average();
            return (sorted[sorted.Count / 10], sorted[sorted.Count / 2], sorted[sorted.Count * 9 / 10], mean,
                Math.Sqrt(sorted.Sum(v => (v - mean) * (v - mean)) / (sorted.Count - 1)));
        }
        var k = Summary(known);
        var u = Summary(unknown);
        output.WriteLine($"TIMING-DIST n={samples} each (ms)  known:   p10 {k.P10:0.0}  median {k.Median:0.0}  p90 {k.P90:0.0}  mean {k.Mean:0.0}  sd {k.StdDev:0.0}");
        output.WriteLine($"TIMING-DIST n={samples} each (ms)  unknown: p10 {u.P10:0.0}  median {u.Median:0.0}  p90 {u.P90:0.0}  mean {u.Mean:0.0}  sd {u.StdDev:0.0}");
        output.WriteLine($"TIMING-DIST difference of medians {u.Median - k.Median:+0.0;-0.0} ms; of means {u.Mean - k.Mean:+0.0;-0.0} ms");

        // The medians are close, and each median lies inside the other's 10–90 % range.
        Assert.InRange(u.Median / k.Median, 0.75, 1.33);
        Assert.InRange(u.Median, k.P10 * 0.9, k.P90 * 1.1);
        Assert.InRange(k.Median, u.P10 * 0.9, u.P90 * 1.1);
    }
}
