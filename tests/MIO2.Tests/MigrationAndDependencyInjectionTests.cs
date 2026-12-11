using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using MIO.API.Extensions;
using MIO.Core.Enums;
using MIO.API.Controllers;
using MIO.Infrastructure.Maintenance;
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

        // No fixed count: adding a migration must not break this test. What matters is that
        // every migration in the project applies to an empty database and none is left pending.
        Assert.NotEmpty(all);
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
    public void Every_controller_can_be_created()
    {
        using var scope = api.Factory.Services.CreateScope();
        var controllers = ControllerTypes().ToList();

        Assert.True(controllers.Count >= 8, $"Only {controllers.Count} controllers found.");
        foreach (var controller in controllers)
            Assert.NotNull(ActivatorUtilities.CreateInstance(scope.ServiceProvider, controller));
    }

    /// <summary>BUG-01 (fixed in Phase 5, OD-16 repair): the gallery service is registered.</summary>
    [Fact]
    public void BUG01_fixed_gallery_controller_and_service_can_be_created()
    {
        using var scope = api.Factory.Services.CreateScope();
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<MIO.Core.Interfaces.IGalleryService>());
        Assert.NotNull(ActivatorUtilities.CreateInstance(scope.ServiceProvider, typeof(GalleryController)));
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
    public async Task Startup_never_creates_an_administrator_even_with_the_former_seed_settings()
    {
        // ARCH-06 (7-D7 B): start-up writes nothing. The first administrator is created only by the
        // seed-admin command (Phase7SeedAdminCliTests covers: no fallback password, short password
        // refused, creation and sign-in, never reset or duplicated).
        var admins = await api.WithDbAsync(db => db.Users.CountAsync(u => u.UserName == AdminBootstrap.AdminUserName));
        var users = await api.WithDbAsync(db => db.Users.CountAsync());

        Run(Config(("StartupTasks:SeedAdmin", "true")));
        Run(Config(("StartupTasks:SeedAdmin", "true"), ("Seed:AdminPassword", "short")));
        Run(Config(("StartupTasks:SeedAdmin", "false"), ("Seed:AdminPassword", TestSecrets.UserPassword)));
        Run(Config(("StartupTasks:SeedAdmin", "true"), ("Seed:AdminPassword", TestSecrets.UserPassword)));
        Run(Config());

        Assert.Equal(admins, await api.WithDbAsync(db => db.Users.CountAsync(u => u.UserName == AdminBootstrap.AdminUserName)));
        Assert.Equal(users, await api.WithDbAsync(db => db.Users.CountAsync()));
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
