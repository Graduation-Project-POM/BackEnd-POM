using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.IdentityModel.Tokens;
using MIO.Core.Entities;
using MIO.Core.Enums;
using MIO.Infrastructure;
using MIO.Infrastructure.Services;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>D-17, D-18, OD-34: independent device sessions, rotation, reuse detection, revocation.</summary>
[Collection(ApiCollection.Name)]
public class DeviceSessionTests(ApiFixture api)
{
    private sealed record Device(string AccessToken, string RefreshToken, Guid SessionId);

    private async Task<Device> SignInAsync(TestUser user, string? userAgent = null)
    {
        var client = api.Data.AnonymousClient();
        if (userAgent != null) client.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        var response = await client.PostAsJsonAsync("/Auth/auth", new { userName = user.UserName, password = TestSecrets.UserPassword });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return ToDevice(await response.ReadJsonAsync());
    }

    private static Device ToDevice(JsonElement body)
    {
        var access = body.GetProperty("accessToken").GetString()!;
        var sid = new JwtSecurityTokenHandler().ReadJwtToken(access).Claims.Single(c => c.Type == "sid").Value;
        return new Device(access, body.GetProperty("refreshToken").GetString()!, Guid.ParseExact(sid, "N"));
    }

    private HttpClient With(string accessToken)
    {
        var client = api.Data.AnonymousClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return client;
    }

    private Task<HttpResponseMessage> RefreshAsync(string refreshToken) =>
        api.Data.AnonymousClient().PostAsJsonAsync("/Auth/refresh", new { refreshToken });

    private Task<UserSession> SessionAsync(Guid id) =>
        api.WithDbAsync(db => db.UserSessions.AsNoTracking().SingleAsync(s => s.Id == id));

    private async Task AssertOpenAsync(Device device) =>
        Assert.Equal(HttpStatusCode.OK, (await With(device.AccessToken).GetAsync("/User/me")).StatusCode);

    private async Task AssertEndedAsync(Device device)
    {
        var response = await With(device.AccessToken).GetAsync("/User/me");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("SESSION_ENDED", await response.ErrorCodeAsync());
    }

    [Fact]
    public async Task Signing_in_on_a_second_device_keeps_the_first_session()
    {
        var user = await api.Data.CreateUserAsync(Role.Student);

        var phone = await SignInAsync(user);
        var laptop = await SignInAsync(user);

        Assert.NotEqual(phone.SessionId, laptop.SessionId);
        Assert.NotEqual(phone.RefreshToken, laptop.RefreshToken);
        await AssertOpenAsync(phone);
        await AssertOpenAsync(laptop);
        // Each device renews with its own credential (this was the SEC-10 defect).
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(phone.RefreshToken)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(laptop.RefreshToken)).StatusCode);
        Assert.Equal(2, await api.WithDbAsync(db => db.UserSessions.CountAsync(s => s.UserId == user.UserId && s.RevokedAt == null)));
    }

    [Fact]
    public async Task Access_token_lives_15_minutes_and_names_its_session_and_only_a_hash_of_the_refresh_token_is_stored()
    {
        var user = await api.Data.CreateUserAsync(Role.Trainer);
        var device = await SignInAsync(user);

        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(device.AccessToken);
        Assert.InRange((jwt.ValidTo - api.Factory.Clock.UtcNow).TotalMinutes, 14.5, 15.01);

        var session = await SessionAsync(device.SessionId);
        Assert.Equal(user.UserId, session.UserId);
        Assert.NotEqual(device.RefreshToken, session.RefreshTokenHash);
        Assert.Equal(Security.HashRefreshToken(device.RefreshToken), session.RefreshTokenHash);
        Assert.DoesNotContain(session.RefreshTokenHash, device.RefreshToken);
        Assert.InRange((session.ExpiresAt - api.Factory.Clock.UtcNow).TotalDays, 6.99, 7.01);

        using (api.Factory.Clock.Travel(TimeSpan.FromMinutes(15) + TimeSpan.FromSeconds(5)))
            Assert.Equal(HttpStatusCode.Unauthorized, (await With(device.AccessToken).GetAsync("/User/me")).StatusCode);
    }

    [Fact]
    public async Task Session_slides_seven_days_on_each_renewal_and_is_not_extended_by_rejected_requests()
    {
        var user = await api.Data.CreateUserAsync(Role.Student);
        var device = await SignInAsync(user);
        string current = device.RefreshToken;

        // Day 6: renew. The session now runs until day 13.
        using (api.Factory.Clock.Travel(TimeSpan.FromDays(6)))
        {
            var renewed = await RefreshAsync(current);
            Assert.Equal(HttpStatusCode.OK, renewed.StatusCode);
            current = (await renewed.ReadJsonAsync()).GetProperty("refreshToken").GetString()!;
        }
        var expiryAfterRenewal = (await SessionAsync(device.SessionId)).ExpiresAt;

        // Day 12: a forged token and a protected request with an expired access token
        // are rejected and move nothing.
        using (api.Factory.Clock.Travel(TimeSpan.FromDays(12)))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(current[..^3] + "abc")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await With(device.AccessToken).GetAsync("/User/me")).StatusCode);
            Assert.Equal(expiryAfterRenewal, (await SessionAsync(device.SessionId)).ExpiresAt);

            // Still inside the window opened on day 6.
            var renewed = await RefreshAsync(current);
            Assert.Equal(HttpStatusCode.OK, renewed.StatusCode);
            current = (await renewed.ReadJsonAsync()).GetProperty("refreshToken").GetString()!;
        }

        // Day 19 + 1 minute: seven days after the last renewal the session is over.
        using (api.Factory.Clock.Travel(TimeSpan.FromDays(19) + TimeSpan.FromMinutes(1)))
        {
            var expired = await RefreshAsync(current);
            Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);
            Assert.Equal("SESSION_EXPIRED", await expired.ErrorCodeAsync());
        }
    }

    [Fact]
    public async Task Signing_out_ends_only_that_session_at_once()
    {
        var user = await api.Data.CreateUserAsync(Role.Student);
        var phone = await SignInAsync(user);
        var laptop = await SignInAsync(user);

        Assert.Equal(HttpStatusCode.OK,
            (await With(phone.AccessToken).PostAsJsonAsync("/Auth/logout", new { refreshToken = phone.RefreshToken })).StatusCode);

        // The phone's still-unexpired access token is refused on the very next request.
        await AssertEndedAsync(phone);
        var renewal = await RefreshAsync(phone.RefreshToken);
        Assert.Equal(HttpStatusCode.Unauthorized, renewal.StatusCode);
        Assert.Equal("SESSION_REVOKED", await renewal.ErrorCodeAsync());
        Assert.Equal("Logout", (await SessionAsync(phone.SessionId)).RevokedReason);

        await AssertOpenAsync(laptop);
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(laptop.RefreshToken)).StatusCode);
    }

    [Fact]
    public async Task Signing_out_needs_no_refresh_token_in_the_body()
    {
        // Found by the manual smoke test on PMO_Dev: an empty body was answered with 400.
        var user = await api.Data.CreateUserAsync(Role.Student);
        var first = await SignInAsync(user);
        var second = await SignInAsync(user);
        var third = await SignInAsync(user);

        Assert.Equal(HttpStatusCode.OK, (await With(first.AccessToken).PostAsJsonAsync("/Auth/logout", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await With(second.AccessToken).PostAsJsonAsync("/Auth/logout", new { refreshToken = (string?)null })).StatusCode);

        await AssertEndedAsync(first);
        await AssertEndedAsync(second);
        await AssertOpenAsync(third);
    }

    [Fact]
    public async Task Signing_out_with_another_sessions_refresh_token_is_refused_and_ends_nothing()
    {
        var user = await api.Data.CreateUserAsync(Role.Student);
        var phone = await SignInAsync(user);
        var laptop = await SignInAsync(user);

        var response = await With(phone.AccessToken).PostAsJsonAsync("/Auth/logout", new { refreshToken = laptop.RefreshToken });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        await AssertOpenAsync(phone);
        await AssertOpenAsync(laptop);
    }

    [Fact]
    public async Task Signing_out_everywhere_ends_every_session_of_that_user_only()
    {
        var user = await api.Data.CreateUserAsync(Role.Student);
        var someoneElse = await SignInAsync(await api.Data.CreateUserAsync(Role.Student));
        var devices = new[] { await SignInAsync(user), await SignInAsync(user), await SignInAsync(user) };

        var response = await With(devices[0].AccessToken).PostAsync("/Auth/logout-all", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, (await response.ReadJsonAsync()).GetProperty("sessionsEnded").GetInt32());
        foreach (var device in devices)
        {
            await AssertEndedAsync(device);
            Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(device.RefreshToken)).StatusCode);
        }
        await AssertOpenAsync(someoneElse);
        // Signing in again works.
        await AssertOpenAsync(await SignInAsync(user));
    }

    [Fact]
    public async Task Reusing_a_replaced_refresh_token_ends_that_session_only()
    {
        var user = await api.Data.CreateUserAsync(Role.Student);
        var stolenFrom = await SignInAsync(user);
        var other = await SignInAsync(user);

        // The token is renewed twice; the first two tokens are now replaced.
        var second = ToRefresh(await (await RefreshAsync(stolenFrom.RefreshToken)).ReadJsonAsync());
        var third = ToRefresh(await (await RefreshAsync(second.Refresh)).ReadJsonAsync());
        await AssertOpenAsync(stolenFrom with { AccessToken = third.Access });

        // The oldest one is presented again.
        var reuse = await RefreshAsync(stolenFrom.RefreshToken);

        Assert.Equal(HttpStatusCode.Unauthorized, reuse.StatusCode);
        Assert.Equal("REFRESH_TOKEN_REUSED", await reuse.ErrorCodeAsync());
        Assert.DoesNotContain("accessToken", await reuse.Content.ReadAsStringAsync());
        var session = await SessionAsync(stolenFrom.SessionId);
        Assert.NotNull(session.RevokedAt);
        Assert.Equal("ReuseDetected", session.RevokedReason);

        // Whoever holds the newest token of that session is out as well …
        Assert.Equal("SESSION_REVOKED", await (await RefreshAsync(third.Refresh)).ErrorCodeAsync());
        await AssertEndedAsync(stolenFrom with { AccessToken = third.Access });

        // … and the user's other device is untouched.
        await AssertOpenAsync(other);
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(other.RefreshToken)).StatusCode);
        Assert.Null((await SessionAsync(other.SessionId)).RevokedAt);
    }

    private static (string Access, string Refresh) ToRefresh(JsonElement body) =>
        (body.GetProperty("accessToken").GetString()!, body.GetProperty("refreshToken").GetString()!);

    [Fact]
    public async Task Same_refresh_token_sent_simultaneously_yields_at_most_one_renewal_and_never_two_live_tokens()
    {
        var user = await api.Data.CreateUserAsync(Role.Student);
        var device = await SignInAsync(user);
        var other = await SignInAsync(user);

        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => RefreshAsync(device.RefreshToken)));

        var succeeded = responses.Where(r => r.StatusCode == HttpStatusCode.OK).ToList();
        Assert.Single(succeeded);
        Assert.All(responses.Except(succeeded), r => Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode));

        // The duplicates are indistinguishable from a stolen token being replayed, so the
        // session is ended: the single new token cannot be used either.
        var winner = ToRefresh(await succeeded[0].ReadJsonAsync());
        Assert.NotNull((await SessionAsync(device.SessionId)).RevokedAt);
        Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(winner.Refresh)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await With(winner.Access).GetAsync("/User/me")).StatusCode);

        // Only that session: the other device and a new sign-in work.
        await AssertOpenAsync(other);
        await AssertOpenAsync(await SignInAsync(user));
    }

    [Fact]
    public async Task Forged_or_altered_refresh_tokens_are_rejected_without_ending_the_session()
    {
        var user = await api.Data.CreateUserAsync(Role.Student);
        var device = await SignInAsync(user);
        var victim = await SignInAsync(await api.Data.CreateUserAsync(Role.Student));
        var parts = device.RefreshToken.Split('.');

        var forgeries = new[]
        {
            "",
            "not-a-token",
            Convert.ToBase64String(Guid.NewGuid().ToByteArray()),
            string.Join('.', parts[0], parts[1], "2", parts[3], parts[4]),                       // generation changed
            string.Join('.', parts[0], victim.SessionId.ToString("N"), parts[2], parts[3], parts[4]), // aimed at another session
            string.Join('.', parts[0], parts[1], parts[2], "AAAA" + parts[3][4..], parts[4]),     // secret changed
            string.Join('.', parts[0], parts[1], parts[2], parts[3], new string('A', parts[4].Length)),
            device.RefreshToken + "x",
        };

        foreach (var forged in forgeries)
        {
            var response = await RefreshAsync(forged);
            Assert.True(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest, $"'{forged.Length}' chars -> {(int)response.StatusCode}");
            Assert.DoesNotContain("accessToken", await response.Content.ReadAsStringAsync());
        }

        // Nobody can end someone's session with a token they made up.
        Assert.Null((await SessionAsync(device.SessionId)).RevokedAt);
        Assert.Null((await SessionAsync(victim.SessionId)).RevokedAt);
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(device.RefreshToken)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(victim.RefreshToken)).StatusCode);
    }

    [Fact]
    public async Task User_lists_and_ends_only_their_own_sessions()
    {
        var user = await api.Data.CreateUserAsync(Role.Student);
        var phone = await SignInAsync(user, "Mozilla/5.0 (Linux; Android 14) AppleWebKit/537.36 Chrome/120.0 Mobile Safari/537.36");
        var laptop = await SignInAsync(user, "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:121.0) Gecko/20100101 Firefox/121.0");
        var stranger = await SignInAsync(await api.Data.CreateUserAsync(Role.Trainer));

        var response = await With(laptop.AccessToken).GetAsync("/Auth/sessions");
        var text = await response.Content.ReadAsStringAsync();
        var list = await response.ReadJsonAsync();

        Assert.Equal(2, list.GetArrayLength());
        var mine = list.EnumerateArray().ToDictionary(s => s.GetProperty("id").GetGuid());
        Assert.True(mine[laptop.SessionId].GetProperty("isCurrent").GetBoolean());
        Assert.False(mine[phone.SessionId].GetProperty("isCurrent").GetBoolean());
        Assert.Equal("Firefox on Windows", mine[laptop.SessionId].GetProperty("deviceLabel").GetString());
        Assert.Equal("Chrome on Android", mine[phone.SessionId].GetProperty("deviceLabel").GetString());
        // No token, no hash, no raw user agent, no address.
        Assert.DoesNotContain("oken", text);
        Assert.DoesNotContain("Mozilla", text);
        Assert.DoesNotContain((await SessionAsync(laptop.SessionId)).RefreshTokenHash, text);

        // Someone else's session id does not exist for this user.
        Assert.Equal(HttpStatusCode.NotFound, (await With(laptop.AccessToken).DeleteAsync($"/Auth/sessions/{stranger.SessionId}")).StatusCode);
        await AssertOpenAsync(stranger);

        // Ending the phone from the laptop.
        Assert.Equal(HttpStatusCode.NoContent, (await With(laptop.AccessToken).DeleteAsync($"/Auth/sessions/{phone.SessionId}")).StatusCode);
        await AssertEndedAsync(phone);
        Assert.Equal("RevokedByUser", (await SessionAsync(phone.SessionId)).RevokedReason);
        await AssertOpenAsync(laptop);
        Assert.Equal(1, (await (await With(laptop.AccessToken).GetAsync("/Auth/sessions")).ReadJsonAsync()).GetArrayLength());

        Assert.Equal(HttpStatusCode.Unauthorized, (await api.Data.AnonymousClient().GetAsync("/Auth/sessions")).StatusCode);
    }

    [Fact]
    public async Task Deactivation_and_role_change_end_all_sessions_and_record_why()
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        async Task<Dictionary<string, object?>> EditAsync(TestUser u)
        {
            var row = await api.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(x => x.Id == u.UserId));
            return new() { ["firstName"] = row.FirstName, ["lastName"] = row.LastName, ["email"] = row.Email, ["userName"] = row.UserName, ["phoneNumber"] = row.PhoneNumber, ["profileImageUrl"] = "" };
        }

        var deactivated = await api.Data.CreateUserAsync(Role.Student);
        var devices = new[] { await SignInAsync(deactivated), await SignInAsync(deactivated) };
        var payload = await EditAsync(deactivated);
        payload["isActive"] = false;
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/User/{deactivated.UserId}", payload)).StatusCode);
        foreach (var device in devices)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await With(device.AccessToken).GetAsync("/User/me")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(device.RefreshToken)).StatusCode);
            Assert.Equal("Deactivated", (await SessionAsync(device.SessionId)).RevokedReason);
        }
        // Re-activating the account does not bring the old sessions back.
        payload["isActive"] = true;
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/User/{deactivated.UserId}", payload)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(devices[0].RefreshToken)).StatusCode);

        var promoted = await api.Data.CreateUserAsync(Role.Student);
        var before = await SignInAsync(promoted);
        payload = await EditAsync(promoted);
        payload["roleID"] = (int)Role.Trainer;
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/User/{promoted.UserId}", payload)).StatusCode);
        await AssertEndedAsync(before);
        Assert.Equal("RoleChanged", (await SessionAsync(before.SessionId)).RevokedReason);

        var reset = await api.Data.CreateUserAsync(Role.Student);
        var old = await SignInAsync(reset);
        payload = await EditAsync(reset);
        payload["newPassword"] = "A-new-synthetic-Passw0rd";
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/User/{reset.UserId}", payload)).StatusCode);
        await AssertEndedAsync(old);
        Assert.Equal("PasswordChanged", (await SessionAsync(old.SessionId)).RevokedReason);
    }

    [Fact]
    public async Task Refresh_token_from_before_device_sessions_is_exchanged_exactly_once()
    {
        var user = await api.Data.CreateUserAsync(Role.Student);
        var legacy = Convert.ToBase64String(Guid.NewGuid().ToByteArray().Concat(Guid.NewGuid().ToByteArray()).ToArray());
        await api.WithDbAsync(db => db.Users.Where(u => u.Id == user.UserId).ExecuteUpdateAsync(u => u
            .SetProperty(x => x.RefreshTokenHash, Security.HashRefreshToken(legacy))
            .SetProperty(x => x.RefreshTokenExpiresAt, api.Factory.Clock.UtcNow.AddDays(3))));

        var responses = await Task.WhenAll(RefreshAsync(legacy), RefreshAsync(legacy), RefreshAsync(legacy));

        var ok = responses.Where(r => r.StatusCode == HttpStatusCode.OK).ToList();
        Assert.Single(ok);
        var upgraded = ToDevice(await ok[0].ReadJsonAsync());
        Assert.StartsWith("v2.", upgraded.RefreshToken);
        await AssertOpenAsync(upgraded);
        Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(legacy)).StatusCode);
        Assert.Null(await api.WithDbAsync(db => db.Users.Where(u => u.Id == user.UserId).Select(u => u.RefreshTokenHash).SingleAsync()));
        Assert.Equal(1, await api.WithDbAsync(db => db.UserSessions.CountAsync(s => s.UserId == user.UserId)));

        // An expired or revoked legacy token is not exchanged.
        var expired = await api.Data.CreateUserAsync(Role.Student);
        var expiredToken = Convert.ToBase64String(Guid.NewGuid().ToByteArray());
        await api.WithDbAsync(db => db.Users.Where(u => u.Id == expired.UserId).ExecuteUpdateAsync(u => u
            .SetProperty(x => x.RefreshTokenHash, Security.HashRefreshToken(expiredToken))
            .SetProperty(x => x.RefreshTokenExpiresAt, api.Factory.Clock.UtcNow.AddMinutes(-1))));
        Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(expiredToken)).StatusCode);
        Assert.Equal(0, await api.WithDbAsync(db => db.UserSessions.CountAsync(s => s.UserId == expired.UserId)));
    }

    [Fact]
    public async Task Correctly_signed_access_token_without_an_open_session_is_refused()
    {
        var user = await api.Data.CreateUserAsync(Role.Admin);
        string Token(params Claim[] extra)
        {
            var claims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, user.UserId.ToString()), new(ClaimTypes.Name, user.UserName), new(ClaimTypes.Role, "Admin"),
            };
            claims.AddRange(extra);
            return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
                api.Factory.Settings["Jwt:Issuer"], api.Factory.Settings["Jwt:Audience"], claims,
                expires: api.Factory.Clock.UtcNow.AddMinutes(10),
                signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestSecrets.SigningKey)), SecurityAlgorithms.HmacSha256)));
        }
        var otherUsersSession = await SignInAsync(await api.Data.CreateUserAsync(Role.Student));

        foreach (var token in new[]
                 {
                     Token(),                                                           // issued before device sessions
                     Token(new Claim("sid", Guid.NewGuid().ToString("N"))),            // unknown session
                     Token(new Claim("sid", otherUsersSession.SessionId.ToString("N"))), // somebody else's session
                     Token(new Claim("sid", "garbage")),
                 })
        {
            var response = await With(token).GetAsync("/User");
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal("SESSION_ENDED", await response.ErrorCodeAsync());
        }
    }

    [Fact]
    public async Task Deleting_an_account_removes_its_sessions()
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var user = await api.Data.CreateUserAsync(Role.Student);
        var device = await SignInAsync(user);

        Assert.True((await admin.DeleteAsync($"/User/{user.UserId}")).IsSuccessStatusCode);

        Assert.Equal(0, await api.WithDbAsync(db => db.UserSessions.CountAsync(s => s.Id == device.SessionId)));
        Assert.Equal(HttpStatusCode.Unauthorized, (await With(device.AccessToken).GetAsync("/User/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(device.RefreshToken)).StatusCode);
    }
}

/// <summary>M-04: the device-session migration on a populated database.</summary>
[Collection(ApiCollection.Name)]
public class UserSessionsMigrationTests(ApiFixture api)
{
    private const string Previous = "20261205144308_AddProblemVersionLineage";
    private const string Sessions = "20261205155211_AddUserSessions";

    [Fact]
    public async Task Session_migration_follows_the_lineage_migration_and_adds_only_its_table()
    {
        var applied = await api.WithDbAsync(async db => (await db.Database.GetAppliedMigrationsAsync()).ToList());
        Assert.Equal(applied.IndexOf(Previous) + 1, applied.IndexOf(Sessions));
        Assert.False(await api.WithDbAsync(db => Task.FromResult(db.Database.HasPendingModelChanges())));
    }

    [Fact]
    public async Task Migration_keeps_accounts_and_their_legacy_tokens_and_can_be_rolled_back_and_reapplied()
    {
        var database = new TestDatabase();
        try
        {
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(database.ConnectionString).Options;
            await using (var db = new AppDbContext(options))
            {
                await db.GetService<IMigrator>().MigrateAsync(Previous);
            }

            // A populated database from before the migration: accounts with legacy refresh tokens.
            Execute(database, """
                INSERT INTO Users (FirstName, LastName, Email, UserName, PasswordHash, PasswordSalt, ProfileImageUrl, IsActive, CreatedAt, LastUpdatedAt, RoleID, RefreshTokenHash, RefreshTokenExpiresAt)
                VALUES ('Synthetic', 'One', 'one@example.test', 'synthetic.one', 0x01, 0x02, '', 1, SYSUTCDATETIME(), SYSUTCDATETIME(), 3, 'legacy-hash-1', DATEADD(day, 3, SYSUTCDATETIME())),
                       ('Synthetic', 'Two', 'two@example.test', 'synthetic.two', 0x01, 0x02, '', 0, SYSUTCDATETIME(), SYSUTCDATETIME(), 2, NULL, NULL);
                INSERT INTO Students (UserId, GradeLevel, City, SchoolName, NationalId, IsAccepted, ProblemSolved, Score, TotalPoints, JoinYear)
                SELECT Id, '10', 'Testville', 'Synthetic School', '900000001', 0, 0, 0, 0, '2026-01-01' FROM Users WHERE UserName = 'synthetic.one';
                """);
            const string accounts = """
                SELECT STRING_AGG(CONCAT(u.Id, ':', u.UserName, ':', u.Email, ':', u.IsActive, ':', u.RoleID, ':', u.RefreshTokenHash, ':', s.IsAccepted), '|') WITHIN GROUP (ORDER BY u.Id)
                FROM Users u LEFT JOIN Students s ON s.UserId = u.Id
                """;
            const string tableExists = "SELECT COUNT(*) FROM sys.tables WHERE name = 'UserSessions'";
            var before = Scalar(database, accounts);
            Assert.Equal("0", Scalar(database, tableExists));

            await using (var db = new AppDbContext(options))
                await db.Database.MigrateAsync();

            Assert.Equal(before, Scalar(database, accounts));
            Assert.Equal("1", Scalar(database, tableExists));
            Assert.Equal("0", Scalar(database, "SELECT COUNT(*) FROM UserSessions"));
            Assert.Equal("NO", Scalar(database, "SELECT IS_NULLABLE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'UserSessions' AND COLUMN_NAME = 'RefreshTokenHash'"));
            Assert.Equal("CASCADE", Scalar(database, "SELECT delete_referential_action_desc FROM sys.foreign_keys WHERE name = 'FK_UserSessions_Users_UserId'"));
            Assert.Equal("1", Scalar(database, "SELECT COUNT(*) FROM sys.indexes WHERE name = 'IX_UserSessions_RefreshTokenHash' AND is_unique = 1"));

            // Sessions exist, then the migration is rolled back: only its table goes.
            Execute(database, """
                INSERT INTO UserSessions (Id, UserId, RefreshTokenHash, Generation, CreatedAt, LastUsedAt, ExpiresAt)
                SELECT NEWID(), Id, CONCAT('hash-', Id), 1, SYSUTCDATETIME(), SYSUTCDATETIME(), DATEADD(day, 7, SYSUTCDATETIME()) FROM Users;
                """);
            await using (var db = new AppDbContext(options))
                await db.GetService<IMigrator>().MigrateAsync(Previous);
            Assert.Equal("0", Scalar(database, tableExists));
            Assert.Equal(before, Scalar(database, accounts));

            await using (var db = new AppDbContext(options))
            {
                await db.Database.MigrateAsync();
                Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            }
            Assert.Equal(before, Scalar(database, accounts));
        }
        finally
        {
            database.Drop();
        }
    }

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
}
