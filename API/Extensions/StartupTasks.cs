using MIO.Core.Enums;
using MIO.Infrastructure;

namespace MIO.API.Extensions;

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
