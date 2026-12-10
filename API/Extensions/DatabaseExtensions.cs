using Microsoft.EntityFrameworkCore;
using MIO.Infrastructure;

namespace MIO.API.Extensions;

public static class DatabaseExtensions
{
    public static IServiceCollection AddDatabase(
        this IServiceCollection services,
        IHostEnvironment environment)
    {
        // The connection string is resolved when the context is created, not when
        // services are registered, so the final configuration is always the one used
        // and the local-only guard runs before any connection can be opened.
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
