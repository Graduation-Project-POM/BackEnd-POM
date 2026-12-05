using System.Threading.RateLimiting;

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

            // Public sign-up: each request creates an account and runs an expensive password
            // hash. Default: 30 requests per hour per client address (OD-36). Overridable through
            // RateLimiting:Registration:PermitLimit / RateLimiting:Registration:WindowSeconds.
            // A second, independent limit per e-mail address is applied in AccountThrottle.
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

                // Sign-in requests of any kind from one address: a flood ceiling only, set
                // high enough for a whole school signing in from one network (default 300
                // per minute). Guessing is stopped by the failure limits in AccountThrottle,
                // which count wrong passwords per account and per address.
                // Overridable through RateLimiting:Auth:PermitLimit / RateLimiting:Auth:WindowSeconds.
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

            // Token renewal has its own budget, so wrong passwords on a shared network can
            // never stop signed-in people from renewing (default 600 per minute per address).
            // Overridable through RateLimiting:Refresh:PermitLimit / RateLimiting:Refresh:WindowSeconds.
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

    public static IApplicationBuilder UseRateLimiterWithMessage(this IApplicationBuilder app)
    {
        app.UseRateLimiter();

        app.Use(async (context, next) =>
        {
            await next();

            if (context.Response.StatusCode == StatusCodes.Status429TooManyRequests)
                await context.Response.WriteAsync("Too many login attempts. Please try again later.");
        });

        return app;
    }
}