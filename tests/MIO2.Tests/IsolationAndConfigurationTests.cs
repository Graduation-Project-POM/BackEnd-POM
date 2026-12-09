using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MIO.API.Extensions;
using MIO.Infrastructure;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>The guard that keeps development and tests on a local database.</summary>
public class LocalDatabaseGuardTests
{
    [Theory]
    [InlineData(@"(localdb)\MSSQLLocalDB")]
    [InlineData("localhost")]
    [InlineData("LOCALHOST,1433")]
    [InlineData("tcp:localhost,1433")]
    [InlineData("127.0.0.1")]
    [InlineData(".")]
    [InlineData(@".\SQLEXPRESS")]
    [InlineData("(local)")]
    public void Local_servers_are_recognised(string dataSource) =>
        Assert.True(LocalDatabaseGuard.IsLocalServer(dataSource));

    [Theory]
    [InlineData("db.example.invalid")]
    [InlineData("sql.hosting.example.invalid,1433")]
    [InlineData("10.20.30.40")]
    [InlineData("tcp:remote.example.invalid")]
    [InlineData("localhost.example.invalid")]
    [InlineData("")]
    [InlineData(null)]
    public void Remote_or_missing_servers_are_not_local(string? dataSource) =>
        Assert.False(LocalDatabaseGuard.IsLocalServer(dataSource));

    private const string Remote = "Server=db.example.invalid;Database=Any;Trusted_Connection=True";
    private const string Local = @"Server=(localdb)\MSSQLLocalDB;Database=Any;Trusted_Connection=True";

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    public void Remote_database_is_refused_in_development_and_testing(string environment)
    {
        var error = Assert.Throws<InvalidOperationException>(() => LocalDatabaseGuard.EnsureAllowed(Remote, environment));
        Assert.Contains("db.example.invalid", error.Message);
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    public void Unreadable_connection_string_is_refused_in_development_and_testing(string environment) =>
        Assert.Throws<InvalidOperationException>(() => LocalDatabaseGuard.EnsureAllowed("this is not a connection string", environment));

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    [InlineData("Production")]
    public void Local_database_is_allowed_everywhere(string environment) =>
        LocalDatabaseGuard.EnsureAllowed(Local, environment);

    [Fact]
    public void Guard_does_not_apply_to_production() =>
        LocalDatabaseGuard.EnsureAllowed(Remote, "Production");
}

public class StartupConfigurationValidatorTests
{
    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = "";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private static IConfiguration Config(Action<Dictionary<string, string?>>? change = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = @"Server=(localdb)\MSSQLLocalDB;Database=Any;Trusted_Connection=True",
            ["Jwt:Issuer"] = "issuer",
            ["Jwt:Audience"] = "audience",
            ["Jwt:lifetime"] = "15",
            ["Jwt:signingkey"] = new string('k', 32),
        };
        change?.Invoke(values);
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    [Fact]
    public void Complete_configuration_is_accepted() =>
        StartupConfigurationValidator.Validate(Config(), new Env("Testing"));

    [Theory]
    [InlineData("ConnectionStrings:DefaultConnection", "", "ConnectionStrings:DefaultConnection")]
    [InlineData("Jwt:signingkey", "", "Jwt:signingkey")]
    [InlineData("Jwt:signingkey", "too-short", "Jwt:signingkey")]
    [InlineData("Jwt:Issuer", "", "Jwt:Issuer")]
    [InlineData("Jwt:Audience", "", "Jwt:Audience")]
    [InlineData("Jwt:lifetime", "0", "Jwt:lifetime")]
    public void Missing_or_unsafe_setting_stops_startup_and_names_the_setting(string key, string value, string expectedInMessage)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            StartupConfigurationValidator.Validate(Config(v => v[key] = value), new Env("Production")));
        Assert.Contains(expectedInMessage, error.Message);
    }

    [Fact]
    public void Error_message_never_contains_the_signing_key_value()
    {
        const string shortKey = "short-secret-value";
        var error = Assert.Throws<InvalidOperationException>(() =>
            StartupConfigurationValidator.Validate(Config(v => v["Jwt:signingkey"] = shortKey), new Env("Production")));
        Assert.DoesNotContain(shortKey, error.Message);
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    public void Remote_database_stops_startup_in_development_and_testing(string environment)
    {
        var config = Config(v => v["ConnectionStrings:DefaultConnection"] = "Server=db.example.invalid;Database=Any;Trusted_Connection=True");
        var error = Assert.Throws<InvalidOperationException>(() => StartupConfigurationValidator.Validate(config, new Env(environment)));
        Assert.Contains("non-local", error.Message);
    }

    [Fact]
    public void Remote_database_is_accepted_in_production() =>
        StartupConfigurationValidator.Validate(
            Config(v =>
            {
                v["ConnectionStrings:DefaultConnection"] = "Server=db.example.invalid;Database=Any;Trusted_Connection=True";
                // Outside local development the address used in e-mailed links is required.
                v["Frontend:BaseUrl"] = "https://app.example.invalid";
                // … and so are a real e-mail provider and the allowed browser origins (2026-12-09).
                v["Email:Provider"] = "Brevo";
                v["Email:SenderEmail"] = "no-reply@example.test";
                v["Email:Brevo:ApiKey"] = "synthetic-test-value";
                v["Cors:AllowedOrigins:0"] = "https://app.example.invalid";
            }),
            new Env("Production"));
}

/// <summary>The real application refuses to start with unsafe configuration.</summary>
public class StartupRefusalTests
{
    private sealed class RemoteDatabaseFactory : PmoApiFactory
    {
        protected override IDictionary<string, string?> Overrides => new Dictionary<string, string?>
        {
            // Never contacted: the application must refuse before opening any connection.
            ["ConnectionStrings:DefaultConnection"] = "Server=db.example.invalid;Database=Any;Trusted_Connection=True;Connect Timeout=1",
        };
    }

    private sealed class ShortKeyFactory : PmoApiFactory
    {
        protected override IDictionary<string, string?> Overrides => new Dictionary<string, string?>
        {
            ["Jwt:signingkey"] = "too-short",
        };
    }

    private static string AllMessages(Exception? e)
    {
        var text = "";
        for (; e != null; e = e.InnerException) text += e.Message + " | ";
        return text;
    }

    [Fact]
    public void Application_does_not_start_with_a_remote_database_in_testing()
    {
        using var factory = new RemoteDatabaseFactory();
        var error = Assert.ThrowsAny<Exception>(() => factory.CreateApiClient());
        Assert.Contains("non-local", AllMessages(error));
    }

    [Fact]
    public void Application_does_not_start_with_a_weak_signing_key()
    {
        using var factory = new ShortKeyFactory();
        var error = Assert.ThrowsAny<Exception>(() => factory.CreateApiClient());
        Assert.Contains("Jwt:signingkey", AllMessages(error));
    }
}

[Collection(ApiCollection.Name)]
public class TestHostIsolationTests(ApiFixture api)
{
    [Fact]
    public async Task Tests_run_on_a_disposable_localdb_database_only()
    {
        var (server, database) = await api.WithDbAsync(db =>
        {
            var connection = db.Database.GetDbConnection();
            return Task.FromResult((connection.DataSource, connection.Database));
        });

        Assert.Equal(TestDatabase.Server, server, ignoreCase: true);
        Assert.StartsWith(TestDatabase.NamePrefix, database);
        Assert.NotEqual("PMO_Dev", database);
        Assert.NotEqual("PMO_Demo", database);
        Assert.NotEqual("MIO", database);
    }

    [Fact]
    public void Test_host_runs_in_the_testing_environment_and_ignores_user_secrets()
    {
        var environment = api.Factory.Services.GetRequiredService<IHostEnvironment>();
        var configuration = api.Factory.Services.GetRequiredService<IConfiguration>();

        Assert.Equal("Testing", environment.EnvironmentName);
        // The developer's user-secrets define Seed:AdminPassword; the test host must not see it.
        Assert.Null(configuration["Seed:AdminPassword"]);
        Assert.Equal(api.Factory.Database.ConnectionString, configuration.GetConnectionString("DefaultConnection"));
        Assert.Equal(TestSecrets.SigningKey, configuration["Jwt:signingkey"]);
    }

    [Fact]
    public void Clock_email_and_storage_are_test_doubles()
    {
        var services = api.Factory.Services;
        Assert.IsType<TestClock>(services.GetRequiredService<TimeProvider>());
        Assert.IsType<FakeEmailService>(services.GetRequiredService<MIO.Core.Interfaces.IEmailService>());
        Assert.IsType<FakeS3Service>(services.GetRequiredService<MIO.Core.Interfaces.IS3Service>());
    }

    [Fact]
    public void Test_database_helper_refuses_other_servers_and_names()
    {
        Assert.Throws<InvalidOperationException>(() =>
            TestDatabase.EnsureSafe("Server=db.example.invalid;Database=PMO_Test_x;Trusted_Connection=True"));
        Assert.Throws<InvalidOperationException>(() =>
            TestDatabase.EnsureSafe(@"Server=(localdb)\MSSQLLocalDB;Database=PMO_Dev;Trusted_Connection=True"));
        Assert.Throws<InvalidOperationException>(() =>
            TestDatabase.EnsureSafe(@"Server=(localdb)\MSSQLLocalDB;Database=MIO;Trusted_Connection=True"));
    }
}
