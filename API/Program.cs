using Microsoft.Extensions.FileProviders;
using MIO.API.Extensions;
using MIO.API.Json;
using MIO.API.Middlewares;
using MIO.Infrastructure.Services;

if (args.Length > 0 && args[0] == MIO.Infrastructure.Maintenance.CounterReconciliation.Command)
{
    Environment.ExitCode = await MIO.Infrastructure.Maintenance.CounterReconciliation.RunAsync(args[1..], Console.Out);
    return;
}

if (args.Length > 0 && args[0] == MIO.Infrastructure.Maintenance.AdminBootstrap.Command)
{
    Environment.ExitCode = await MIO.Infrastructure.Maintenance.AdminBootstrap.RunAsync(
        args[1..], Console.In, Console.Out, Environment.GetEnvironmentVariable);
    return;
}

if (args.Length > 0 && args[0] == MIO.Infrastructure.Maintenance.AdminRecovery.Command)
{
    Environment.ExitCode = await MIO.Infrastructure.Maintenance.AdminRecovery.RunAsync(
        args[1..], Console.In, Console.Out, Environment.GetEnvironmentVariable, MIO.Infrastructure.Maintenance.AdminRecovery.ReadMasked);
    return;
}

var builder = WebApplication.CreateBuilder(args);

builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);

var webRootPath = Path.Combine(builder.Environment.ContentRootPath, "wwwroot");
Directory.CreateDirectory(Path.Combine(webRootPath, "uploads"));

builder.Services.AddControllers(options =>
        options.Filters.AddService<MIO.API.Media.MediaLinkResultFilter>())
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.Converters.Add(new UtcDateTimeConverter());
        options.JsonSerializerOptions.Converters.Add(new NullableUtcDateTimeConverter());
    });
builder.Services.AddEndpointsApiExplorer();

builder.Services.AddDatabase(builder.Environment);

builder.Services.AddScoped<EmailService>();

builder.Services.AddApplicationServices(builder.Configuration);

builder.Services.AddJwtAuthentication();

builder.Services.AddCustomAuthorization();

builder.Services.AddSwaggerDocumentation();

builder.Services.AddApiRateLimiter();

const string RetryAfterHeader = "Retry-After";
// Lets the browser read the file name of a download; exposes no other header and changes no origin rule.
const string FileNameHeader = "Content-Disposition";

builder.Services.AddCors(options =>
{
    var corsOrigins = builder.Configuration
        .GetSection("Cors:AllowedOrigins").Get<string[]>();

    options.AddPolicy("AllowFrontend", policy =>
    {
        if (corsOrigins is { Length: > 0 })
        {
            policy
                .WithOrigins(corsOrigins)
                .AllowAnyHeader()
                .AllowAnyMethod()
                .WithExposedHeaders(RetryAfterHeader, FileNameHeader);
        }
        else
        {
            policy
                .SetIsOriginAllowed(origin =>
                    Uri.TryCreate(origin, UriKind.Absolute, out var uri) &&
                    (uri.Host == "localhost" || uri.Host == "127.0.0.1"))
                .AllowAnyHeader()
                .AllowAnyMethod()
                .WithExposedHeaders(RetryAfterHeader, FileNameHeader);
        }
    });
});

var app = builder.Build();

StartupConfigurationValidator.Validate(app.Configuration, app.Environment);

StartupTasks.Run(app.Services, app.Configuration, app.Environment, app.Logger);

if (args.Contains("--seed-demo"))
{
    await MIO.Infrastructure.Seeding.DemoDataSeeder.RunAsync(app.Services, args.Contains("--allow-remote"), app.Logger);
    return;
}

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

var knownProxies = app.Configuration.GetSection("ReverseProxy:KnownProxies").Get<string[]>() ?? [];
if (knownProxies.Length > 0)
{
    var forwarded = new ForwardedHeadersOptions
    {
        ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor |
                           Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto,
        ForwardLimit = 1,
    };
    forwarded.KnownNetworks.Clear();
    forwarded.KnownProxies.Clear();
    foreach (var proxy in knownProxies)
        forwarded.KnownProxies.Add(System.Net.IPAddress.Parse(proxy));
    app.UseForwardedHeaders(forwarded);
}

app.UseMiddleware<ExceptionMiddleWare>();

app.UseHttpsRedirection();

app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/uploads", StringComparison.OrdinalIgnoreCase))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }
    await next();
});

app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(webRootPath),
    RequestPath = "",
});

app.UseCors("AllowFrontend");

app.UseRateLimiter();

app.UseAuthentication();

app.Use(async (context, next) =>
{
    if (context.Items.ContainsKey(AuthenticationExtensions.PasswordChangeRequiredItem))
    {
        var path = context.Request.Path.Value ?? string.Empty;
        var allowed =
            path.Equals("/User/me/password", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/User/me", StringComparison.OrdinalIgnoreCase) && HttpMethods.IsGet(context.Request.Method) ||
            path.Equals("/Auth/logout", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/Auth/logout-all", StringComparison.OrdinalIgnoreCase);
        if (!allowed)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new
            {
                status = StatusCodes.Status403Forbidden,
                code = "PASSWORD_CHANGE_REQUIRED",
                message = "Please choose a new password before you continue."
            });
            return;
        }
    }
    await next();
});

app.UseAuthorization();

app.MapControllers();

app.Run();

public partial class Program { }
