using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using MIO.API.Extensions;
using MIO.Core.Enums;
using MIO2.API.Controllers;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

[Collection(ApiCollection.Name)]
public class MigrationTests(ApiFixture api)
{
    [Fact]
    public async Task Every_migration_applies_to_an_empty_database()
    {
        var (all, applied, pending) = await api.WithDbAsync(async db => (
            db.Database.GetMigrations().ToList(),
            (await db.Database.GetAppliedMigrationsAsync()).ToList(),
            (await db.Database.GetPendingMigrationsAsync()).ToList()));

        Assert.Equal(55, all.Count); // 54 up to M-10, plus M-07 (Phase 5, approved)
        Assert.Equal(all, applied);
        Assert.Empty(pending);
    }

    [Fact]
    public async Task Model_matches_the_latest_migration_snapshot()
    {
        var hasPendingChanges = await api.WithDbAsync(db => Task.FromResult(db.Database.HasPendingModelChanges()));
        Assert.False(hasPendingChanges);
    }
}

[Collection(ApiCollection.Name)]
public class DependencyInjectionTests(ApiFixture api)
{
    private static IEnumerable<Type> ControllerTypes() =>
        typeof(Program).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && typeof(ControllerBase).IsAssignableFrom(t));

    [Fact]
    public void Every_controller_except_the_known_broken_one_can_be_created()
    {
        using var scope = api.Factory.Services.CreateScope();
        var controllers = ControllerTypes().Where(t => t != typeof(GalleryController)).ToList();

        Assert.True(controllers.Count >= 8, $"Only {controllers.Count} controllers found.");
        foreach (var controller in controllers)
            Assert.NotNull(ActivatorUtilities.CreateInstance(scope.ServiceProvider, controller));
    }

    [Fact]
    [Trait(KnownDefect.Trait, "BUG-01")]
    public void KnownDefect_BUG01_gallery_controller_cannot_be_created_because_its_service_is_not_registered()
    {
        using var scope = api.Factory.Services.CreateScope();
        var error = Assert.Throws<InvalidOperationException>(() =>
            ActivatorUtilities.CreateInstance(scope.ServiceProvider, typeof(GalleryController)));
        Assert.Contains("IGalleryService", error.Message);
    }
}

[Collection(ApiCollection.Name)]
public class StartupTaskTests(ApiFixture api)
{
    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(v => v.Key, v => v.Value))
            .Build();

    private void Run(IConfiguration configuration) =>
        StartupTasks.Run(
            api.Factory.Services, configuration,
            api.Factory.Services.GetRequiredService<IHostEnvironment>(), NullLogger.Instance);

    [Fact]
    public async Task Admin_is_seeded_only_when_a_password_is_configured_and_never_with_a_built_in_one()
    {
        // The shared test host starts with seeding disabled, so no admin exists yet.
        Assert.False(await api.WithDbAsync(db => db.Users.AnyAsync(u => u.UserName == StartupTasks.AdminUserName)));

        // Enabled but without a password: nothing is created (there is no fallback password).
        Run(Config(("StartupTasks:SeedAdmin", "true")));
        Assert.False(await api.WithDbAsync(db => db.Users.AnyAsync(u => u.UserName == StartupTasks.AdminUserName)));

        // A password that is too short is refused as well.
        Run(Config(("StartupTasks:SeedAdmin", "true"), ("Seed:AdminPassword", "short")));
        Assert.False(await api.WithDbAsync(db => db.Users.AnyAsync(u => u.UserName == StartupTasks.AdminUserName)));

        // Disabled: nothing is created even with a password.
        Run(Config(("StartupTasks:SeedAdmin", "false"), ("Seed:AdminPassword", TestSecrets.UserPassword)));
        Assert.False(await api.WithDbAsync(db => db.Users.AnyAsync(u => u.UserName == StartupTasks.AdminUserName)));

        // Enabled with a configured password: the admin is created and can sign in with it.
        Run(Config(("StartupTasks:SeedAdmin", "true"), ("Seed:AdminPassword", TestSecrets.UserPassword)));
        var admin = await api.WithDbAsync(db => db.Users.SingleAsync(u => u.UserName == StartupTasks.AdminUserName));
        Assert.Equal(Role.Admin, admin.RoleID);

        var login = await api.Data.LoginRawAsync(StartupTasks.AdminUserName, TestSecrets.UserPassword);
        Assert.Equal(System.Net.HttpStatusCode.OK, login.StatusCode);

        // The password that used to be hard-coded in Program.cs does not work.
        var oldFallback = await api.Data.LoginRawAsync(StartupTasks.AdminUserName, "Admin" + "1234");
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, oldFallback.StatusCode);

        // Running again never resets or duplicates the admin.
        Run(Config(("StartupTasks:SeedAdmin", "true"), ("Seed:AdminPassword", "A-different-Passw0rd!")));
        Assert.Equal(1, await api.WithDbAsync(db => db.Users.CountAsync(u => u.UserName == StartupTasks.AdminUserName)));
        Assert.Equal(System.Net.HttpStatusCode.OK,
            (await api.Data.LoginRawAsync(StartupTasks.AdminUserName, TestSecrets.UserPassword)).StatusCode);
    }

    [Fact]
    public async Task Startup_never_creates_a_profile_for_an_incomplete_account()
    {
        // Until Phase 4 a start-up task created an accepted profile for such accounts.
        // Now start-up only reports them; an administrator has to complete them.
        var student = await api.Data.CreateUserAsync(Role.Student, withProfile: false);
        var trainer = await api.Data.CreateUserAsync(Role.Trainer, withProfile: false);

        Run(Config(("StartupTasks:SeedAdmin", "false")));
        Run(Config(("StartupTasks:SeedAdmin", "false"), ("StartupTasks:BackfillRoleProfiles", "true")));
        Run(Config(("StartupTasks:SeedAdmin", "false"), ("StartupTasks:ReportAccountInconsistencies", "true")));

        Assert.False(await api.WithDbAsync(db => db.Students.AnyAsync(s => s.UserId == student.UserId)));
        Assert.False(await api.WithDbAsync(db => db.Trainers.AnyAsync(t => t.UserId == trainer.UserId)));
    }
}
