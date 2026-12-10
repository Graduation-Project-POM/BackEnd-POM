using MIO.Core.Enums;
using MIO.Infrastructure;

namespace MIO.API.Extensions;

/// <summary>
/// Checks that may run when the application starts. Start-up never writes to the database
/// (ARCH-06): the first administrator is created explicitly with the seed-admin command
/// (<see cref="MIO.Infrastructure.Maintenance.AdminBootstrap"/>).
///   StartupTasks:ReportAccountInconsistencies (default true)
///                                        log how many accounts lack the profile their role needs.
///                                        Read-only: nothing is created or changed. Such accounts
///                                        cannot sign in until an administrator completes them.
/// The former settings StartupTasks:SeedAdmin and Seed:AdminPassword have no effect any more;
/// when either is still configured, a warning says so.
/// </summary>
public static class StartupTasks
{
    public static void Run(
        IServiceProvider services,
        IConfiguration configuration,
        IHostEnvironment environment,
        ILogger logger)
    {
        if (configuration.GetValue("StartupTasks:SeedAdmin", false) || !string.IsNullOrEmpty(configuration["Seed:AdminPassword"]))
            logger.LogWarning(
                "StartupTasks:SeedAdmin and Seed:AdminPassword are no longer used; start-up never creates accounts. " +
                "Create the first administrator with the '{Command}' command.",
                MIO.Infrastructure.Maintenance.AdminBootstrap.Command);

        if (configuration.GetValue("StartupTasks:ReportAccountInconsistencies", true))
            ReportAccountInconsistencies(services, logger);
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
