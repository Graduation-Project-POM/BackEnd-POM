using System.Threading.RateLimiting;

namespace MIO.API.Extensions;

public static class RateLimiterExtensions
{
    public const string AuthPolicy = "AuthLimiter";
    public const string RegistrationPolicy = "RegistrationLimiter";
    public const string RefreshPolicy = "RefreshLimiter";

    public static IServiceCollection AddApiRateLimiter(this IServiceCollection services)
    {
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

            options.OnRejected = async (context, token) =>
            {
                context.HttpContext.Response.ContentType = "application/json";

                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                    context.HttpContext.Response.Headers.RetryAfter =
                        Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();

                await context.HttpContext.Response.WriteAsJsonAsync(new
                {
                    status = StatusCodes.Status429TooManyRequests,
                    code = "RATE_LIMITED",
                    message = "Too many attempts. Please try again later."
                }, token);
            };

            options.AddPolicy(RegistrationPolicy, httpContext =>
            {
                var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                var configuration = httpContext.RequestServices.GetRequiredService<IConfiguration>();
                var permitLimit = Math.Max(1, configuration.GetValue("RateLimiting:Registration:PermitLimit", 30));
                var windowSeconds = Math.Max(1, configuration.GetValue("RateLimiting:Registration:WindowSeconds", 3600));

                return RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: "register:" + ip,
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = permitLimit,
                        Window = TimeSpan.FromSeconds(windowSeconds),
                        QueueLimit = 0
                    });
            });

            options.AddPolicy(AuthPolicy, httpContext =>
            {
                var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

                var configuration = httpContext.RequestServices.GetRequiredService<IConfiguration>();
                var permitLimit = Math.Max(1, configuration.GetValue("RateLimiting:Auth:PermitLimit", 300));
                var windowSeconds = Math.Max(1, configuration.GetValue("RateLimiting:Auth:WindowSeconds", 60));

                return RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: "login:" + ip,
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = permitLimit,
                        Window = TimeSpan.FromSeconds(windowSeconds),
                        QueueLimit = 0
                    });
            });

            options.AddPolicy(RefreshPolicy, httpContext =>
            {
                var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                var configuration = httpContext.RequestServices.GetRequiredService<IConfiguration>();
                var permitLimit = Math.Max(1, configuration.GetValue("RateLimiting:Refresh:PermitLimit", 600));
                var windowSeconds = Math.Max(1, configuration.GetValue("RateLimiting:Refresh:WindowSeconds", 60));

                return RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: "refresh:" + ip,
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = permitLimit,
                        Window = TimeSpan.FromSeconds(windowSeconds),
                        QueueLimit = 0
                    });
            });
        });

        return services;
    }
}