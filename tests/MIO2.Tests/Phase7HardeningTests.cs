using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MIO.Core.Enums;
using MIO.Infrastructure.Services;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>
/// Phase 7C/D: PERF-04 (every password hash is bounded by the hashing gate) and the request
/// contract of fields that are required only implicitly (regression introduced by 7B ARCH-10,
/// fixed in 7C/D: an omitted value is rejected with 400 again).
/// </summary>
[Collection(ApiCollection.Name)]
public class Phase7HardeningTests(ApiFixture api)
{
    // ── Implicitly required request fields ───────────────────────────────────────────

    private static async Task<HashSet<string>> ValidationErrorFieldsAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("errors").EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Sign_in_without_user_name_or_password_is_rejected_by_validation()
    {
        var fields = await ValidationErrorFieldsAsync(await api.Data.AnonymousClient().PostAsJsonAsync("/Auth/auth", new { }));
        Assert.Contains("UserName", fields);
        Assert.Contains("Password", fields);
    }

    [Fact]
    public async Task Creating_a_user_without_profile_image_url_is_rejected_and_creates_nothing()
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var before = await api.WithDbAsync(db => db.Users.CountAsync());

        var omitted = await admin.PostAsJsonAsync("/User", new
        {
            firstName = "Synthetic", lastName = "Person", email = $"{Guid.NewGuid():N}@example.test", roleID = 2,
        });
        Assert.Contains("ProfileImageUrl", await ValidationErrorFieldsAsync(omitted));
        Assert.Equal(before, await api.WithDbAsync(db => db.Users.CountAsync()));

        // An empty value stays accepted, as before.
        var empty = await admin.PostAsJsonAsync("/User", new
        {
            firstName = "Synthetic", lastName = "Person", email = $"{Guid.NewGuid():N}@example.test", profileImageUrl = "", roleID = 2,
        });
        Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
    }

    [Fact]
    public async Task Updating_own_account_without_profile_image_url_is_rejected_by_validation()
    {
        var student = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Student));
        Assert.Contains("ProfileImageUrl", await ValidationErrorFieldsAsync(await student.PutAsJsonAsync("/User/me", new
        {
            firstName = "Synthetic", lastName = "Person", userName = $"u{Guid.NewGuid():N}"[..20], email = $"{Guid.NewGuid():N}@example.test",
        })));
    }

    // ── PERF-04: hashing bound ───────────────────────────────────────────────────────

    [Fact]
    public async Task Direct_hash_calls_outside_the_gate_never_exceed_the_bound()
    {
        // Twice as many callers as slots, none of them using PasswordHashGate.RunAsync: the bound
        // must hold for every path that reaches Security (admin create, admin set-password, seeding).
        var callers = Enumerable.Range(0, PasswordHashGate.Limit * 2).Select(i => Task.Run(() =>
        {
            Security.CreatePasswordHash($"Synthetic-Passw0rd-{i}", out var hash, out var salt);
            Assert.True(Security.VerifyPasswordHash($"Synthetic-Passw0rd-{i}", hash, salt));
        }));
        await Task.WhenAll(callers);

        Assert.InRange(PasswordHashGate.PeakConcurrentHashes, 1, PasswordHashGate.Limit);
    }

    [Fact]
    public async Task Concurrent_administrator_account_creation_with_passwords_stays_within_the_bound()
    {
        var admin = await api.Data.ClientForAsync(await api.Data.CreateUserAsync(Role.Admin));
        var requests = Enumerable.Range(0, PasswordHashGate.Limit * 2).Select(_ => admin.PostAsJsonAsync("/User", new
        {
            firstName = "Synthetic", lastName = "Person", userName = $"u{Guid.NewGuid():N}"[..20], email = $"{Guid.NewGuid():N}@example.test",
            profileImageUrl = "", password = "A-synthetic-Passw0rd", roleID = 2,
        })).ToList();
        await Task.WhenAll(requests);

        foreach (var request in requests)
            Assert.Equal(HttpStatusCode.OK, (await request).StatusCode);
        Assert.InRange(PasswordHashGate.PeakConcurrentHashes, 1, PasswordHashGate.Limit);
    }

    [Fact]
    public async Task Unknown_user_sign_in_uses_the_gated_decoy_and_answers_401()
    {
        var response = await api.Data.AnonymousClient().PostAsJsonAsync("/Auth/auth", new
        {
            userName = $"nobody{Guid.NewGuid():N}", password = "A-synthetic-Passw0rd",
        });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.InRange(PasswordHashGate.PeakConcurrentHashes, 1, PasswordHashGate.Limit);
    }
}
