using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using MIO.Core.Interfaces;
using MIO.Infrastructure;
using MIO2.Core.Interfaces;

namespace MIO2.Tests.Infrastructure;

/// <summary>
/// Hosts the real application in memory in the "Testing" environment with:
/// its own throwaway LocalDB database, a controllable clock, and fake email and
/// storage services. It never reads user-secrets and never uses a configured
/// connection string from the repository.
/// </summary>
public class PmoApiFactory : WebApplicationFactory<Program>
{
    public TestDatabase Database { get; } = new();
    public TestClock Clock { get; } = new();
    public FakeEmailService Email { get; } = new();
    public FakeS3Service S3 { get; } = new();
    public CapturingLoggerProvider Logs { get; } = new();

    /// <summary>Private media root of this host: a fresh temporary folder, removed on dispose.</summary>
    public string MediaRoot { get; } = Path.Combine(Path.GetTempPath(), "pmo-test-media", Guid.NewGuid().ToString("N"));

    /// <summary>Extra or overriding settings for a specific test host.</summary>
    protected virtual IDictionary<string, string?> Overrides => new Dictionary<string, string?>();

    /// <summary>Extra test-only service replacements for a specialised host.</summary>
    protected virtual void ConfigureExtraServices(IServiceCollection services) { }

    public IReadOnlyDictionary<string, string?> Settings
    {
        get
        {
            var settings = new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = Database.ConnectionString,
                ["Jwt:Issuer"] = "https://tests.pmo.local",
                ["Jwt:Audience"] = "https://tests.pmo.local/api",
                ["Jwt:lifetime"] = "15",
                ["Jwt:signingkey"] = TestSecrets.SigningKey,
                ["Email:SenderEmail"] = "no-reply@tests.pmo.local",
                ["Email:SenderPassword"] = "",
                ["Email:SenderName"] = "PMO Tests",
                ["Email:SmtpHost"] = "localhost",
                ["Email:Port"] = "1",
                ["Frontend:BaseUrl"] = "https://app.tests.pmo.local",
                ["AccountLinks:RequestsPerHour"] = "100000",
                ["AWS:AccessKey"] = "dummy",
                ["AWS:SecretKey"] = "dummy",
                ["Media:LocalRoot"] = MediaRoot,
                ["StartupTasks:SeedAdmin"] = "false",
                ["StartupTasks:BackfillRoleProfiles"] = "false",
                // The shared test host signs in thousands of times from one "address"; the
                // limits themselves are tested on separate hosts with low values.
                ["RateLimiting:Auth:PermitLimit"] = "100000",
                ["RateLimiting:Refresh:PermitLimit"] = "100000",
                ["RateLimiting:Registration:PermitLimit"] = "100000",
                ["RateLimiting:Registration:PerEmailLimit"] = "100000",
                ["RateLimiting:Login:FailuresPerAccount"] = "100000",
                ["RateLimiting:Login:FailuresPerAddress"] = "100000",
                ["RateLimiting:Login:AttemptsPerAccount"] = "100000",
                ["Logging:LogLevel:Default"] = "Warning",
                ["Logging:LogLevel:Microsoft.EntityFrameworkCore"] = "Warning",
            };
            foreach (var pair in Overrides) settings[pair.Key] = pair.Value;
            return settings;
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(LocalDatabaseGuard.TestingEnvironment);

        var settings = Settings;
        foreach (var pair in settings)
            builder.UseSetting(pair.Key, pair.Value);
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(settings));

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(Clock);

            services.RemoveAll<IEmailService>();
            services.AddSingleton<IEmailService>(Email);

            services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(Logs);

            services.RemoveAll<IS3Service>();
            services.AddSingleton<IS3Service>(S3);

            ConfigureExtraServices(services);
        });
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        // Catch dependency-injection mistakes when the host is built.
        builder.UseDefaultServiceProvider(options =>
        {
            options.ValidateOnBuild = true;
            options.ValidateScopes = true;
        });
        return base.CreateHost(builder);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        // Only the folder this host created for its own test files.
        if (disposing && MediaRoot.Contains("pmo-test-media") && Directory.Exists(MediaRoot))
            Directory.Delete(MediaRoot, recursive: true);
    }

    public HttpClient CreateApiClient() =>
        CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false,
        });
}

public static class TestSecrets
{
    /// <summary>Random per test run; never a real key.</summary>
    public static readonly string SigningKey =
        Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(48));

    /// <summary>Password shared by all synthetic test users.</summary>
    public const string UserPassword = "Synthetic-Test-Passw0rd!";
}
