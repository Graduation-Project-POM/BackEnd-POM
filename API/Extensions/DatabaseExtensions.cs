using Microsoft.EntityFrameworkCore;
using MIO.Infrastructure;

namespace MIO.API.Extensions;

public static class DatabaseExtensions
{
    public static IServiceCollection AddDatabase(
        this IServiceCollection services,
        IHostEnvironment environment)
    {
        services.AddDbContext<AppDbContext>((serviceProvider, options) =>
        {
            var connectionString = serviceProvider
                .GetRequiredService<IConfiguration>()
                .GetConnectionString("DefaultConnection");

            LocalDatabaseGuard.EnsureAllowed(connectionString, environment.EnvironmentName);

            options.UseSqlServer(connectionString);
        });

        return services;
    }
}
