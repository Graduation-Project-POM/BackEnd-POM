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
///   StartupTasks:BackfillRoleProfiles   (default true in Development, otherwise false)
///                                        create missing Student/Trainer profile rows.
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

        if (configuration.GetValue("StartupTasks:BackfillRoleProfiles", environment.IsDevelopment()))
            BackfillRoleProfiles(services, logger);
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

    private static void BackfillRoleProfiles(IServiceProvider services, ILogger logger)
    {
        using var scope = services.CreateScope();
        try
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var studentUserIds = db.Students.Select(s => s.UserId).ToHashSet();
            var trainerUserIds = db.Trainers.Select(tr => tr.UserId).ToHashSet();

            foreach (var u in db.Users.ToList())
            {
                if (u.RoleID == Role.Student && !studentUserIds.Contains(u.Id))
                {
                    db.Students.Add(new Student
                    {
                        UserId = u.Id,
                        GradeLevel = "",
                        City = "",
                        SchoolName = "",
                        NationalId = "",
                        IsAccepted = true
                    });
                }
                else if (u.RoleID == Role.Trainer && !trainerUserIds.Contains(u.Id))
                {
                    db.Trainers.Add(new Trainer { UserId = u.Id, Specialization = "" });
                }
            }

            db.SaveChanges();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Role profile backfill failed");
        }
    }
}
