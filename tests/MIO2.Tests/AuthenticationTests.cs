using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using MIO.Core.Enums;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

[Collection(ApiCollection.Name)]
public class AuthenticationTests(ApiFixture api)
{
    [Fact]
    public async Task Login_returns_tokens_and_identity()
    {
        var trainer = await api.Data.CreateUserAsync(Role.Trainer);

        var login = await api.Data.LoginAsync(trainer);

        Assert.False(string.IsNullOrEmpty(login.GetProperty("accessToken").GetString()));
        Assert.False(string.IsNullOrEmpty(login.GetProperty("refreshToken").GetString()));
        Assert.Equal(trainer.UserId, login.GetProperty("userId").GetInt32());
        Assert.Equal("Trainer", login.GetProperty("role").GetString());
        Assert.Equal(trainer.TrainerId, login.GetProperty("trainerId").GetInt32());
    }

    [Fact]
    public async Task Wrong_password_and_unknown_user_get_the_same_answer()
    {
        var user = await api.Data.CreateUserAsync(Role.Student);

        var wrongPassword = await api.Data.LoginRawAsync(user.UserName, "not-the-password");
        var unknownUser = await api.Data.LoginRawAsync("nobody-" + Guid.NewGuid().ToString("N"), "whatever-123");

        Assert.Equal(HttpStatusCode.Unauthorized, wrongPassword.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unknownUser.StatusCode);
        Assert.Equal("INVALID_CREDENTIALS", await wrongPassword.ErrorCodeAsync());
        Assert.Equal("INVALID_CREDENTIALS", await unknownUser.ErrorCodeAsync());
    }

    [Fact]
    public async Task Missing_credentials_are_a_bad_request()
    {
        var response = await api.Data.AnonymousClient().PostAsJsonAsync("/Auth/auth", new { userName = "", password = "" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Pending_student_cannot_log_in()
    {
        var pending = await api.Data.CreateUserAsync(Role.Student, accepted: false);

        var response = await api.Data.LoginRawAsync(pending.UserName, TestSecrets.UserPassword);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("ACCOUNT_PENDING", await response.ErrorCodeAsync());
    }

    [Fact]
    public async Task Deactivated_user_cannot_log_in()
    {
        var inactive = await api.Data.CreateUserAsync(Role.Student, active: false);

        var response = await api.Data.LoginRawAsync(inactive.UserName, TestSecrets.UserPassword);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("ACCOUNT_INACTIVE", await response.ErrorCodeAsync());
    }

    [Fact]
    public async Task Deactivation_takes_effect_on_the_next_request_with_an_existing_token()
    {
        var user = await api.Data.CreateUserAsync(Role.Student);
        var client = await api.Data.ClientForAsync(user);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/User/me")).StatusCode);

        await api.WithDbAsync(db => db.Users.Where(u => u.Id == user.UserId)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.IsActive, false)));

        var response = await client.GetAsync("/User/me");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("ACCOUNT_INACTIVE", await response.ErrorCodeAsync());
    }

    [Fact]
    public async Task Access_token_is_accepted_before_and_rejected_after_its_15_minute_lifetime()
    {
        var user = await api.Data.CreateUserAsync(Role.Student);
        var client = await api.Data.ClientForAsync(user);

        using (api.Factory.Clock.Travel(TimeSpan.FromMinutes(14)))
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/User/me")).StatusCode);

        using (api.Factory.Clock.Travel(TimeSpan.FromMinutes(16)))
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/User/me")).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/User/me")).StatusCode);
    }

    [Fact]
    public async Task Malformed_tokens_are_rejected()
    {
        var client = api.Data.AnonymousClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "not.a.token");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/User/me")).StatusCode);
    }

    [Fact]
    public async Task Refresh_rotates_the_refresh_token_and_the_old_one_stops_working()
    {
        var user = await api.Data.CreateUserAsync(Role.Student);
        var login = await api.Data.LoginAsync(user);
        var firstRefreshToken = login.GetProperty("refreshToken").GetString();
        var client = api.Data.AnonymousClient();

        var refreshed = await client.PostAsJsonAsync("/Auth/refresh", new { refreshToken = firstRefreshToken });
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        var body = await refreshed.ReadJsonAsync();
        var secondRefreshToken = body.GetProperty("refreshToken").GetString();
        Assert.NotEqual(firstRefreshToken, secondRefreshToken);

        // The new access token works.
        var authed = api.Data.AnonymousClient();
        authed.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", body.GetProperty("accessToken").GetString());
        Assert.Equal(HttpStatusCode.OK, (await authed.GetAsync("/User/me")).StatusCode);

        // The rotated-out token is refused.
        var reuse = await client.PostAsJsonAsync("/Auth/refresh", new { refreshToken = firstRefreshToken });
        Assert.Equal(HttpStatusCode.Unauthorized, reuse.StatusCode);
    }

    [Fact]
    public async Task Refresh_token_expires_after_seven_days_without_use()
    {
        var user = await api.Data.CreateUserAsync(Role.Student);
        var refreshToken = (await api.Data.LoginAsync(user)).GetProperty("refreshToken").GetString();
        var client = api.Data.AnonymousClient();

        using (api.Factory.Clock.Travel(TimeSpan.FromDays(7) + TimeSpan.FromMinutes(1)))
        {
            var response = await client.PostAsJsonAsync("/Auth/refresh", new { refreshToken });
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
    }

    [Fact]
    public async Task Logout_revokes_the_refresh_token()
    {
        var user = await api.Data.CreateUserAsync(Role.Student);
        var login = await api.Data.LoginAsync(user);
        var refreshToken = login.GetProperty("refreshToken").GetString();
        var client = api.Data.AnonymousClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", login.GetProperty("accessToken").GetString());

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/Auth/logout", new { refreshToken })).StatusCode);

        var afterLogout = await api.Data.AnonymousClient().PostAsJsonAsync("/Auth/refresh", new { refreshToken });
        Assert.Equal(HttpStatusCode.Unauthorized, afterLogout.StatusCode);
    }

    [Fact]
    [Trait(KnownDefect.Trait, "SEC-10")]
    public async Task KnownDefect_SEC10_a_second_login_invalidates_the_first_device_session()
    {
        var user = await api.Data.CreateUserAsync(Role.Student);
        var firstDevice = (await api.Data.LoginAsync(user)).GetProperty("refreshToken").GetString();
        await api.Data.LoginAsync(user); // second device

        var response = await api.Data.AnonymousClient().PostAsJsonAsync("/Auth/refresh", new { refreshToken = firstDevice });

        // Required behaviour (D-18): 200 — sessions are independent. Current behaviour: 401.
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}

/// <summary>Login throttling, on its own host so the limit can be set low.</summary>
public class RateLimitTests
{
    private sealed class LowLimitFactory : PmoApiFactory
    {
        protected override IDictionary<string, string?> Overrides => new Dictionary<string, string?>
        {
            ["RateLimiting:Auth:PermitLimit"] = "2",
            ["RateLimiting:Auth:WindowSeconds"] = "600",
        };
    }

    [Fact]
    public async Task Login_attempts_over_the_limit_are_rejected_with_429()
    {
        using var factory = new LowLimitFactory();
        var client = factory.CreateApiClient();

        // Empty credentials are rejected before any database access, but still count.
        var first = await client.PostAsJsonAsync("/Auth/auth", new { userName = "", password = "" });
        var second = await client.PostAsJsonAsync("/Auth/auth", new { userName = "", password = "" });
        var third = await client.PostAsJsonAsync("/Auth/auth", new { userName = "", password = "" });

        Assert.Equal(HttpStatusCode.BadRequest, first.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, second.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, third.StatusCode);
        Assert.Equal("RATE_LIMITED", await third.ErrorCodeAsync());
    }
}
