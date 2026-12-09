using System.Data;
using System.Net.Mail;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using MIO.Core.Entities;
using MIO.Core.Enums;
using MIO.Infrastructure.Services;

namespace MIO.Infrastructure.Maintenance;

/// <summary>
/// Explicit first-administrator bootstrap (ARCH-06, decision 7-D7 B). The application never creates
/// an account when it starts; the first administrator is created once, on purpose, with:
///
///   dotnet MIO2.dll seed-admin --confirm-target &lt;database&gt; --password-stdin   (password on standard input)
///   dotnet MIO2.dll seed-admin --confirm-target &lt;database&gt; --password-env PMO_ADMIN_PASSWORD
///
/// Options: --connection-env &lt;VAR&gt; names the environment variable holding the connection string
/// (default ConnectionStrings__DefaultConnection, the variable the application itself reads);
/// --email &lt;address&gt; sets the administrator's e-mail (default admin@pmo.ps).
///
/// Neither the password nor the connection string is accepted on the command line, and neither
/// is ever printed. There is no default or fallback password and no HTTP endpoint. An existing
/// "admin" account is never changed or reset; running the command again changes nothing
/// (idempotent), and concurrent runs create at most one account (application lock + unique index).
/// It runs before the web host exists: no start-up task, e-mail or storage service is involved.
///
/// Exit codes: 0 created, or already present (nothing changed); 3 usage; 4 target refused;
/// 5 database schema not up to date; 6 failed (nothing written); 7 password rejected;
/// 8 the e-mail address belongs to another account.
/// </summary>
public static class AdminBootstrap
{
    public const string Command = "seed-admin";
    public const string AdminUserName = "admin";
    public const string DefaultEmail = "admin@pmo.ps";
    public const string DefaultConnectionVariable = "ConnectionStrings__DefaultConnection";
    public const int MinimumPasswordLength = 8;
    public const int MaximumPasswordLength = 128;

    public const int ExitOk = 0;
    public const int ExitUsage = 3;
    public const int ExitTargetRefused = 4;
    public const int ExitIncompatible = 5;
    public const int ExitFailed = 6;
    public const int ExitPasswordRejected = 7;
    public const int ExitEmailInUse = 8;

    // Databases this tool never touches (project rule; same list as the reconciliation tool).
    private static readonly string[] Forbidden = ["PMO_Demo", "MIO"];
    private const string LockName = "PMO_SeedAdmin";

    /// <param name="environment">Reads an environment variable (a seam for tests).</param>
    public static async Task<int> RunAsync(
        string[] args, TextReader input, TextWriter output, Func<string, string?> environment, TimeProvider? time = null)
    {
        // ── Arguments ───────────────────────────────────────────────────────────
        string? confirmTarget = null, passwordVariable = null, email = null;
        var connectionVariable = DefaultConnectionVariable;
        var passwordFromStdin = false;
        for (var i = 0; i < args.Length; i++)
        {
            string? Next() => i + 1 < args.Length ? args[++i] : null;
            switch (args[i])
            {
                case "--confirm-target": confirmTarget = Next(); break;
                case "--password-stdin": passwordFromStdin = true; break;
                case "--password-env": passwordVariable = Next(); break;
                case "--connection-env": connectionVariable = Next() ?? ""; break;
                case "--email": email = Next(); break;
                case "--password":
                case "--connection":
                    return Usage(output, $"{args[i]} is not accepted on the command line; use --password-stdin / --password-env or --connection-env.");
                default: return Usage(output, $"Unknown argument '{args[i]}'.");
            }
        }
        if (passwordFromStdin == (passwordVariable != null))
            return Usage(output, "Give exactly one of --password-stdin or --password-env <VARIABLE>.");
        if (string.IsNullOrWhiteSpace(confirmTarget))
            return Usage(output, "--confirm-target <database> is required.");
        if (string.IsNullOrWhiteSpace(connectionVariable))
            return Usage(output, "--connection-env needs a variable name.");
        email = (email ?? DefaultEmail).Trim();
        if (email.Length > 256 || !MailAddress.TryCreate(email, out _))
            return Usage(output, "--email is not a valid e-mail address.");

        var connection = environment(connectionVariable);
        if (string.IsNullOrWhiteSpace(connection))
            return Usage(output, $"The environment variable {connectionVariable} does not hold a connection string.");

        SqlConnectionStringBuilder builder;
        try { builder = new SqlConnectionStringBuilder(connection); }
        catch (ArgumentException) { return Usage(output, "The connection string could not be read."); }

        var database = builder.InitialCatalog;
        output.WriteLine("PMO first-administrator bootstrap");
        output.WriteLine($"Target: server {builder.DataSource}, database {database}");   // never the connection string

        // ── Target ──────────────────────────────────────────────────────────────
        if (string.IsNullOrWhiteSpace(database))
            return Refused(output, "The connection string must name a database.");
        if (Forbidden.Any(f => string.Equals(f, database, StringComparison.OrdinalIgnoreCase)))
            return Refused(output, $"The database {database} is never used by this tool.");
        if (!string.Equals(confirmTarget, database, StringComparison.Ordinal))
            return Refused(output, "--confirm-target must be the exact name of the target database.");

        // ── Password (read only after the target is accepted; never echoed) ────────
        // Windows PowerShell 5.1 puts a UTF-8 byte order mark in front of text it pipes to a
        // program; it is never part of the password (it would make the account unusable).
        var password = passwordFromStdin ? input.ReadLine()?.TrimStart('\uFEFF') : environment(passwordVariable!);
        if (string.IsNullOrEmpty(password) || password.Length < MinimumPasswordLength || password.Length > MaximumPasswordLength)
        {
            output.WriteLine($"REJECTED: the password must be {MinimumPasswordLength} to {MaximumPasswordLength} characters long. Nothing was written.");
            return ExitPasswordRejected;
        }

        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(connection).Options;
        try
        {
            await using var db = new AppDbContext(options);

            // ── Schema ──────────────────────────────────────────────────────────
            var known = db.Database.GetMigrations().ToList();
            var applied = (await db.Database.GetAppliedMigrationsAsync()).ToList();
            if (known.Except(applied).Any() || applied.Except(known).Any())
            {
                output.WriteLine($"INCOMPATIBLE: {applied.Count} migrations applied, {known.Count} expected. Apply the migrations first. Nothing was written.");
                return ExitIncompatible;
            }

            // ── Create, under an exclusive application lock ────────────────────────
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            await db.Database.ExecuteSqlRawAsync(
                "DECLARE @r int; EXEC @r = sp_getapplock @Resource = {0}, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 30000; " +
                "IF @r < 0 THROW 51000, 'seed-admin lock not acquired', 1;", LockName);

            if (await db.Users.AnyAsync(u => u.UserName == AdminUserName))
            {
                await tx.RollbackAsync();
                output.WriteLine($"ALREADY PRESENT: the '{AdminUserName}' account exists. Nothing was changed (it is never reset here).");
                return ExitOk;
            }
            if (await db.Users.AnyAsync(u => u.Email == email))
            {
                await tx.RollbackAsync();
                output.WriteLine("REFUSED: the e-mail address belongs to another account. Nothing was written.");
                return ExitEmailInUse;
            }

            var (hash, salt) = await PasswordHashGate.RunAsync(() =>
            {
                Security.CreatePasswordHash(password, out var h, out var s);
                return (h, s);
            });
            var now = (time ?? TimeProvider.System).GetUtcNow().UtcDateTime;
            db.Users.Add(new User
            {
                FirstName = "System",
                MiddleName = "",
                LastName = "Admin",
                Email = email,
                UserName = AdminUserName,
                PasswordHash = hash,
                PasswordSalt = salt,
                PhoneNumber = null,
                Gender = Gender.Male,
                ProfileImageUrl = "",
                IsActive = true,
                // The first administrator must be able to sign in before any e-mail can be sent;
                // it is exempt from verification (never recorded as verified).
                EmailVerificationExempt = true,
                CreatedAt = now,
                LastUpdatedAt = now,
                RoleID = Role.Admin,
            });
            await db.SaveChangesAsync();
            await tx.CommitAsync();

            output.WriteLine($"CREATED: the '{AdminUserName}' administrator account.");
            return ExitOk;
        }
        catch (Exception ex) when (ex is SqlException or DbUpdateException or InvalidOperationException)
        {
            // Type only: messages can contain server details.
            output.WriteLine($"FAILED ({ex.GetType().Name}). Nothing was written.");
            return ExitFailed;
        }
    }

    private static int Usage(TextWriter output, string message)
    {
        output.WriteLine($"USAGE ERROR: {message}");
        output.WriteLine("Usage: seed-admin --confirm-target <database> (--password-stdin | --password-env <VARIABLE>) " +
                         "[--connection-env <VARIABLE>] [--email <address>]");
        return ExitUsage;
    }

    private static int Refused(TextWriter output, string message)
    {
        output.WriteLine($"REFUSED: {message}");
        return ExitTargetRefused;
    }
}
