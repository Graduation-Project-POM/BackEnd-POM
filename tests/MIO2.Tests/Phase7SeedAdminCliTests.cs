using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MIO.Core.Enums;
using MIO.Infrastructure.Maintenance;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>
/// ARCH-06 (7-D7 B): the explicit first-administrator command. Runs only against this class's
/// own disposable database (CliHost); start-up itself never writes (see StartupTaskTests).
/// </summary>
public class Phase7SeedAdminCliTests(CliHost host) : IClassFixture<CliHost>
{
    private const string ConnectionVariable = "PMO_TEST_SEED_CONNECTION";
    private const string PasswordVariable = "PMO_TEST_SEED_PASSWORD";
    private const string Password = "A-synthetic-Admin-Passw0rd";

    private PmoApiFactory F => host.Factory;
    private string DbName => F.Database.Name;

    private async Task<(int Code, string Output)> RunAsync(
        string[] args, string? stdin = null, string? password = null, string? connection = null)
    {
        var env = new Dictionary<string, string?>
        {
            [ConnectionVariable] = connection ?? F.Database.ConnectionString,
            [PasswordVariable] = password,
        };
        using var output = new StringWriter();
        var code = await AdminBootstrap.RunAsync(args, new StringReader(stdin ?? ""), output,
            name => env.TryGetValue(name, out var v) ? v : null);
        return (code, output.ToString());
    }

    private string[] Args(params string[] extra) =>
        ["--connection-env", ConnectionVariable, "--confirm-target", DbName, .. extra];

    private Task<int> AdminCountAsync() =>
        WithDb(db => db.Users.CountAsync(u => u.UserName == AdminBootstrap.AdminUserName));

    private async Task<T> WithDb<T>(Func<MIO.Infrastructure.AppDbContext, Task<T>> action)
    {
        using var scope = F.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<MIO.Infrastructure.AppDbContext>());
    }

    /// <summary>Each test starts without an "admin" account (disposable database only).</summary>
    private Task RemoveAdminAsync() =>
        WithDb(db => db.Users.Where(u => u.UserName == AdminBootstrap.AdminUserName).ExecuteDeleteAsync());

    [Fact]
    public async Task First_run_creates_one_exempt_administrator_and_concurrent_or_repeated_runs_change_nothing()
    {
        await RemoveAdminAsync();

        // Four simultaneous first runs: exactly one account, every run succeeds.
        var runs = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => RunAsync(Args("--password-stdin"), stdin: Password)));
        Assert.All(runs, r => Assert.Equal(AdminBootstrap.ExitOk, r.Code));
        Assert.Single(runs, r => r.Output.Contains("CREATED"));
        Assert.Equal(1, await AdminCountAsync());

        var admin = await WithDb(db => db.Users.AsNoTracking().SingleAsync(u => u.UserName == AdminBootstrap.AdminUserName));
        Assert.Equal(Role.Admin, admin.RoleID);
        Assert.True(admin.IsActive);
        Assert.True(admin.EmailVerificationExempt);
        Assert.Null(admin.EmailVerifiedAt);
        Assert.Equal(AdminBootstrap.DefaultEmail, admin.Email);

        // The administrator signs in with the chosen password; the old hard-coded one never works.
        Assert.Equal(HttpStatusCode.OK, (await host.Data.LoginRawAsync(AdminBootstrap.AdminUserName, Password)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Data.LoginRawAsync(AdminBootstrap.AdminUserName, "Admin" + "1234")).StatusCode);

        // A later run (another password, from the environment) never resets or duplicates it.
        var again = await RunAsync(Args("--password-env", PasswordVariable), password: "A-different-Passw0rd!");
        Assert.Equal(AdminBootstrap.ExitOk, again.Code);
        Assert.Contains("ALREADY PRESENT", again.Output);
        Assert.Equal(1, await AdminCountAsync());
        var unchanged = await WithDb(db => db.Users.AsNoTracking().SingleAsync(u => u.UserName == AdminBootstrap.AdminUserName));
        Assert.Equal(admin.PasswordHash, unchanged.PasswordHash);
        Assert.Equal(HttpStatusCode.OK, (await host.Data.LoginRawAsync(AdminBootstrap.AdminUserName, Password)).StatusCode);

        // Neither the password nor the connection string is ever printed.
        foreach (var r in runs.Append(again))
        {
            Assert.DoesNotContain(Password, r.Output);
            Assert.DoesNotContain("A-different-Passw0rd!", r.Output);
            Assert.DoesNotContain(F.Database.ConnectionString, r.Output);
        }
    }

    [Fact]
    public async Task Byte_order_mark_from_a_PowerShell_pipe_is_not_part_of_the_password()
    {
        await RemoveAdminAsync();

        // `$pw | dotnet MIO2.dll seed-admin ... --password-stdin` in Windows PowerShell 5.1
        // sends EF BB BF before the text; the reader then sees U+FEFF as the first character.
        var run = await RunAsync(Args("--password-stdin"), stdin: "\uFEFF" + Password + "\r\n");
        Assert.Equal(AdminBootstrap.ExitOk, run.Code);
        Assert.Contains("CREATED", run.Output);

        Assert.Equal(HttpStatusCode.OK, (await host.Data.LoginRawAsync(AdminBootstrap.AdminUserName, Password)).StatusCode);
    }

    /// <summary>
    /// Process level: the real executable, with raw bytes on standard input exactly as Windows
    /// PowerShell 5.1 pipes them (UTF-8 byte order mark, UTF-8 text, CR LF). Reading through the
    /// console code page (e.g. 720) turned the mark into three ordinary characters stored in the
    /// password, and mangled non-ASCII letters; the password must arrive exactly as typed.
    /// </summary>
    [Fact]
    public async Task The_real_process_reads_piped_utf8_bytes_with_a_byte_order_mark_as_the_exact_password()
    {
        await RemoveAdminAsync();
        const string utf8Password = "Ünïcode-Admin-Passw0rd-يس";

        var exe = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "MIO2.exe" : "MIO2");
        var start = new System.Diagnostics.ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        start.ArgumentList.Add(AdminBootstrap.Command);
        foreach (var arg in Args("--password-stdin")) start.ArgumentList.Add(arg);
        start.Environment[ConnectionVariable] = F.Database.ConnectionString;

        using var process = System.Diagnostics.Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        byte[] bytes = [0xEF, 0xBB, 0xBF, .. System.Text.Encoding.UTF8.GetBytes(utf8Password), 0x0D, 0x0A];
        await process.StandardInput.BaseStream.WriteAsync(bytes);
        process.StandardInput.Close();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await process.WaitForExitAsync(timeout.Token);
        var output = await stdout + await stderr;

        Assert.True(process.ExitCode == AdminBootstrap.ExitOk, $"exit {process.ExitCode}: {output}");
        Assert.Contains("CREATED", output);
        Assert.DoesNotContain(utf8Password, output);
        Assert.DoesNotContain(F.Database.ConnectionString, output);

        Assert.Equal(HttpStatusCode.OK, (await host.Data.LoginRawAsync(AdminBootstrap.AdminUserName, utf8Password)).StatusCode);
        await RemoveAdminAsync();
    }

    [Fact]
    public async Task Password_from_the_environment_creates_the_administrator_with_the_given_email()
    {
        await RemoveAdminAsync();
        var email = $"{Guid.NewGuid():N}@example.test";
        var (code, output) = await RunAsync(Args("--password-env", PasswordVariable, "--email", email), password: Password);
        Assert.Equal(AdminBootstrap.ExitOk, code);
        Assert.Contains("CREATED", output);
        Assert.Equal(email, await WithDb(db => db.Users.Where(u => u.UserName == AdminBootstrap.AdminUserName).Select(u => u.Email).SingleAsync()));
        await RemoveAdminAsync();
    }

    [Theory]
    [InlineData("")]           // nothing on standard input: there is no default password
    [InlineData("short")]      // below the minimum length
    public async Task Missing_or_weak_password_is_rejected_and_nothing_is_written(string stdin)
    {
        await RemoveAdminAsync();
        var (code, output) = await RunAsync(Args("--password-stdin"), stdin: stdin);
        Assert.Equal(AdminBootstrap.ExitPasswordRejected, code);
        Assert.Contains("Nothing was written", output);
        Assert.Equal(0, await AdminCountAsync());

        // An unset password variable is rejected the same way.
        Assert.Equal(AdminBootstrap.ExitPasswordRejected, (await RunAsync(Args("--password-env", PasswordVariable), password: null)).Code);
        Assert.Equal(0, await AdminCountAsync());
    }

    [Fact]
    public async Task Secrets_on_the_command_line_and_malformed_arguments_are_refused_before_anything_runs()
    {
        await RemoveAdminAsync();
        var cases = new[]
        {
            Args("--password", Password),                                   // secret on the command line
            ["--connection", F.Database.ConnectionString, "--confirm-target", DbName, "--password-stdin"],
            Args(),                                                         // no password source
            Args("--password-stdin", "--password-env", PasswordVariable),   // two password sources
            ["--connection-env", ConnectionVariable, "--password-stdin"],   // no --confirm-target
            Args("--password-stdin", "--email", "not-an-address"),
            Args("--password-stdin", "--unknown"),
        };
        foreach (var args in cases)
        {
            var (code, output) = await RunAsync(args, stdin: Password);
            Assert.Equal(AdminBootstrap.ExitUsage, code);
            Assert.DoesNotContain(Password, output);
            Assert.DoesNotContain(F.Database.ConnectionString, output);
        }

        // No connection string in the named variable.
        Assert.Equal(AdminBootstrap.ExitUsage,
            (await RunAsync(["--connection-env", "PMO_TEST_UNSET", "--confirm-target", DbName, "--password-stdin"], stdin: Password)).Code);
        Assert.Equal(0, await AdminCountAsync());
    }

    [Theory]
    [InlineData("PMO_Demo")]
    [InlineData("MIO")]
    public async Task Protected_databases_are_refused_without_connecting(string database)
    {
        // Refused on the name alone, before any connection is opened.
        var connection = $@"Server=(localdb)\MSSQLLocalDB;Database={database};Trusted_Connection=True;TrustServerCertificate=True";
        var (code, output) = await RunAsync(["--connection-env", ConnectionVariable, "--confirm-target", database, "--password-stdin"],
            stdin: Password, connection: connection);
        Assert.Equal(AdminBootstrap.ExitTargetRefused, code);
        Assert.Contains("never used", output);
    }

    [Fact]
    public async Task Target_must_be_confirmed_by_its_exact_name()
    {
        await RemoveAdminAsync();
        var (code, _) = await RunAsync(["--connection-env", ConnectionVariable, "--confirm-target", DbName.ToLowerInvariant() + "x", "--password-stdin"], stdin: Password);
        Assert.Equal(AdminBootstrap.ExitTargetRefused, code);
        Assert.Equal(0, await AdminCountAsync());
    }

    [Fact]
    public async Task Database_without_the_current_migrations_is_refused_and_not_created()
    {
        // A disposable name that does not exist: no migrations are applied there.
        var empty = new TestDatabase();
        try
        {
            var (code, output) = await RunAsync(["--connection-env", ConnectionVariable, "--confirm-target", empty.Name, "--password-stdin"],
                stdin: Password, connection: empty.ConnectionString);
            Assert.Equal(AdminBootstrap.ExitIncompatible, code);
            Assert.Contains("INCOMPATIBLE", output);
        }
        finally
        {
            empty.Drop();
        }
    }

    [Fact]
    public async Task Email_of_another_account_is_refused_and_nothing_is_written()
    {
        await RemoveAdminAsync();
        var other = await host.Data.CreateUserAsync(Role.Trainer);
        var (code, _) = await RunAsync(Args("--password-stdin", "--email", other.Email), stdin: Password);
        Assert.Equal(AdminBootstrap.ExitEmailInUse, code);
        Assert.Equal(0, await AdminCountAsync());
    }
}
