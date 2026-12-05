using System.Threading.RateLimiting;

public static class RateLimiterExtensions
{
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
                        ((int)retryAfter.TotalSeconds).ToString();

                await context.HttpContext.Response.WriteAsJsonAsync(new
                {
                    status = StatusCodes.Status429TooManyRequests,
                    code = "RATE_LIMITED",
                    message = "Too many login attempts. Please try again in a minute."
                }, token);
            };

            options.AddPolicy("AuthLimiter", httpContext =>
            {
                var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

                // Defaults: 5 requests per 60 seconds. Overridable through configuration
                // (RateLimiting:Auth:PermitLimit / RateLimiting:Auth:WindowSeconds).
                var configuration = httpContext.RequestServices.GetRequiredService<IConfiguration>();
                var permitLimit = Math.Max(1, configuration.GetValue("RateLimiting:Auth:PermitLimit", 5));
                var windowSeconds = Math.Max(1, configuration.GetValue("RateLimiting:Auth:WindowSeconds", 60));

                return RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: ip,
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