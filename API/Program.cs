using Microsoft.Extensions.FileProviders;
using MIO.API.Extensions;
using MIO.API.Json;
using MIO.API.Middlewares;
using MIO.Infrastructure.Services;

// Internal maintenance (P6-D11): `dotnet run -- reconcile-counters ...` compares (and, only
// when explicitly asked on a disposable database, repairs) the stored counters, then exits.
// It runs before the web host exists: no startup task, seeding, HTTP endpoint or e-mail.
if (args.Length > 0 && args[0] == MIO.Infrastructure.Maintenance.CounterReconciliation.Command)
{
    Environment.ExitCode = await MIO.Infrastructure.Maintenance.CounterReconciliation.RunAsync(args[1..], Console.Out);
    return;
}

// First-administrator bootstrap (ARCH-06, 7-D7 B): `dotnet run -- seed-admin ...` creates the
// "admin" account once and exits. The application itself never creates accounts at start-up.
if (args.Length > 0 && args[0] == MIO.Infrastructure.Maintenance.AdminBootstrap.Command)
{
    Environment.ExitCode = await MIO.Infrastructure.Maintenance.AdminBootstrap.RunAsync(
        args[1..], Console.In, Console.Out, Environment.GetEnvironmentVariable);
    return;
}

// Administrator recovery (owner approval 2026-12-09): `dotnet run -- reset-admin-password ...`
// replaces the existing "admin" account's password (masked prompt, typed twice) and can correct
// its e-mail address, ending its sessions and links, then exits. It never creates an account.
if (args.Length > 0 && args[0] == MIO.Infrastructure.Maintenance.AdminRecovery.Command)
{
    Environment.ExitCode = await MIO.Infrastructure.Maintenance.AdminRecovery.RunAsync(
        args[1..], Console.In, Console.Out, Environment.GetEnvironmentVariable, MIO.Infrastructure.Maintenance.AdminRecovery.ReadMasked);
    return;
}

var builder = WebApplication.CreateBuilder(args);

// Delivery links carry their signature in the query string. Request-level hosting logs
// (which include the query) are kept at Warning and above so links never reach the logs.
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);

var webRootPath = Path.Combine(builder.Environment.ContentRootPath, "wwwroot");
Directory.CreateDirectory(Path.Combine(webRootPath, "uploads"));

builder.Services.AddControllers(options =>
        // Phase 5: stored image references leave only as short-lived links (or not at all).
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

// The frontend runs on another origin; without this it cannot read how long to
// wait after a 429 (rate limit) or 503 SERVER_BUSY answer.
const string RetryAfterHeader = "Retry-After";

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
                .WithExposedHeaders(RetryAfterHeader);
        }
        else
        {
            policy
                .SetIsOriginAllowed(origin =>
                    Uri.TryCreate(origin, UriKind.Absolute, out var uri) &&
                    (uri.Host == "localhost" || uri.Host == "127.0.0.1"))
                .AllowAnyHeader()
                .AllowAnyMethod()
                .WithExposedHeaders(RetryAfterHeader);
        }
    });
});

var app = builder.Build();

// Fail fast on missing or unsafe configuration (connection string, JWT settings,
// non-local database in Development/Testing) before anything touches the database.
StartupConfigurationValidator.Validate(app.Configuration, app.Environment);

// Read-only start-up checks (see StartupTasks). Start-up never writes to the database;
// the first administrator is created with the seed-admin command.
StartupTasks.Run(app.Services, app.Configuration, app.Environment, app.Logger);

// Opt-in demo data: `dotnet run -- --seed-demo` seeds and exits (local databases only
// unless --allow-remote is also passed). Normal startup never runs it.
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

// Behind a reverse proxy the client address comes from the X-Forwarded-For header.
// That header is believed only when the request arrives from a proxy listed in
// ReverseProxy:KnownProxies. Without that setting it is ignored entirely, so a client
// cannot pick its own address (and with it its own rate-limit bucket).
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

// OD-66: files under wwwroot/uploads (written by the old public upload) are kept but no
// longer served: they were never registered to an owner or checked.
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

// An account whose password was chosen by an administrator has to replace it first.
// Until then every endpoint except the ones below answers 403 PASSWORD_CHANGE_REQUIRED.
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

// Exposes the entry point to the integration test host (WebApplicationFactory<Program>).
public partial class Program { }
