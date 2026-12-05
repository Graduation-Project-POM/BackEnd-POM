using MIO.Core.Entities;
using MIO.Core.Enums;
using MIO.Infrastructure;
using MIO.Infrastructure.Services;

namespace MIO.API.Extensions;

/// <summary>
/// Data tasks that may run when the application starts. Each one is controlled by
/// configuration so that a start-up never writes to the database unless that is
/// intended:
///   StartupTasks:SeedAdmin              (default true)  create the built-in admin if it is missing.
///                                        Requires Seed:AdminPassword; there is no built-in password.
///   StartupTasks:ReportAccountInconsistencies (default true)
///                                        log how many accounts lack the profile their role needs.
///                                        Read-only: nothing is created or changed. Such accounts
///                                        cannot sign in until an administrator completes them.
/// </summary>
public static class StartupTasks
{
    public const string AdminUserName = "admin";
    public const int MinimumAdminPasswordLength = 8;

    public static void Run(
        IServiceProvider services,
        IConfiguration configuration,
        IHostEnvironment environment,
        ILogger logger)
    {
        if (configuration.GetValue("StartupTasks:SeedAdmin", true))
            SeedAdmin(services, configuration, logger);

        if (configuration.GetValue("StartupTasks:ReportAccountInconsistencies", true))
            ReportAccountInconsistencies(services, logger);
    }

    private static void SeedAdmin(IServiceProvider services, IConfiguration configuration, ILogger logger)
    {
        using var scope = services.CreateScope();
        try
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            // Seed the admin only if it does not already exist; an existing admin's
            // password is never reset here.
            if (db.Users.Any(u => u.UserName == AdminUserName))
                return;

            // The password must come from configuration (Seed:AdminPassword /
            // Seed__AdminPassword). Without it no admin is created.
            var adminPassword = configuration["Seed:AdminPassword"];
            if (string.IsNullOrWhiteSpace(adminPassword) || adminPassword.Length < MinimumAdminPasswordLength)
            {
                logger.LogWarning(
                    "No '{User}' account exists and Seed:AdminPassword is not configured (minimum {Min} characters); " +
                    "the admin account was not created.",
                    AdminUserName, MinimumAdminPasswordLength);
                return;
            }

            var now = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
            Security.CreatePasswordHash(adminPassword, out byte[] hash, out byte[] salt);

            db.Users.Add(new User
            {
                FirstName = "System",
                MiddleName = "",
                LastName = "Admin",
                Email = "admin@pmo.ps",
                UserName = AdminUserName,
                PasswordHash = hash,
                PasswordSalt = salt,
                PhoneNumber = null,
                Gender = Gender.Male,
                ProfileImageUrl = "",
                IsActive = true,
                // The bootstrap administrator is created from deployment configuration and
                // must be able to sign in before any e-mail can be sent or anyone exists to
                // help; it is exempt from verification (never recorded as verified).
                EmailVerificationExempt = true,
                CreatedAt = now,
                LastUpdatedAt = now,
                RoleID = Role.Admin
            });

            db.SaveChanges();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Admin seeding failed");
        }
    }

    private static void ReportAccountInconsistencies(IServiceProvider services, ILogger logger)
    {
        using var scope = services.CreateScope();
        try
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var studentsWithoutProfile = db.Users.Count(u => u.RoleID == Role.Student && !db.Students.Any(s => s.UserId == u.Id));
            var trainersWithoutProfile = db.Users.Count(u => u.RoleID == Role.Trainer && !db.Trainers.Any(t => t.UserId == u.Id));

            if (studentsWithoutProfile + trainersWithoutProfile > 0)
                logger.LogWarning(
                    "Incomplete accounts: {Students} student account(s) and {Trainers} trainer account(s) have no profile. " +
                    "They cannot sign in until an administrator completes them. Nothing was changed.",
                    studentsWithoutProfile, trainersWithoutProfile);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Account consistency report failed");
        }
    }
}
