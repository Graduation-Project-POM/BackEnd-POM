using System.Data;
using System.Net.Mail;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using MIO.Core.Entities;
using MIO.Core.Enums;
using MIO.Infrastructure.Services;

namespace MIO.Infrastructure.Maintenance;

public static class AdminRecovery
{
    public const string Command = "reset-admin-password";

    public const int ExitOk = 0;
    public const int ExitUsage = 3;
    public const int ExitTargetRefused = 4;
    public const int ExitIncompatible = 5;
    public const int ExitFailed = 6;
    public const int ExitPasswordRejected = 7;
    public const int ExitEmailInUse = 8;
    public const int ExitNoAdmin = 9;

    private static readonly string[] Forbidden = ["PMO_Demo", "MIO", "db42154"];
    private const string LockName = "PMO_AdminRecovery";

    public sealed class Hooks
    {
        public Func<AppDbContext, Task>? BeforeCommit { get; init; }
    }

    public static async Task<int> RunAsync(
        string[] args, TextReader input, TextWriter output, Func<string, string?> environment,
        Func<string, string?>? prompt = null, TimeProvider? time = null, Hooks? hooks = null)
    {
        string? confirmTarget = null, passwordVariable = null, newEmail = null, auditFile = null;
        var connectionVariable = AdminBootstrap.DefaultConnectionVariable;
        bool fromStdin = false, fromPrompt = false, dryRun = false;
        for (var i = 0; i < args.Length; i++)
        {
            string? Next() => i + 1 < args.Length ? args[++i] : null;
            switch (args[i])
            {
                case "--confirm-target": confirmTarget = Next(); break;
                case "--password-prompt": fromPrompt = true; break;
                case "--password-stdin": fromStdin = true; break;
                case "--password-env": passwordVariable = Next(); break;
                case "--connection-env": connectionVariable = Next() ?? ""; break;
                case "--set-email": newEmail = Next(); break;
                case "--audit-file": auditFile = Next(); break;
                case "--dry-run": dryRun = true; break;
                case "--password":
                case "--connection":
                    return Usage(output, $"{args[i]} is not accepted on the command line; use --password-prompt, --password-stdin or --password-env, and --connection-env.");
                default: return Usage(output, $"Unknown argument '{args[i]}'.");
            }
        }
        var sources = (fromPrompt ? 1 : 0) + (fromStdin ? 1 : 0) + (passwordVariable != null ? 1 : 0);
        if (dryRun ? sources != 0 : sources != 1)
            return Usage(output, dryRun
                ? "--dry-run takes no password."
                : "Give exactly one of --password-prompt, --password-stdin or --password-env <VARIABLE>.");
        if (string.IsNullOrWhiteSpace(confirmTarget))
            return Usage(output, "--confirm-target <database> is required.");
        if (string.IsNullOrWhiteSpace(connectionVariable))
            return Usage(output, "--connection-env needs a variable name.");
        if (newEmail != null)
        {
            newEmail = Identifiers.Email(newEmail);
            if (newEmail.Length is 0 or > 256 || !MailAddress.TryCreate(newEmail, out var parsed) ||
                !string.Equals(parsed.Address, newEmail, StringComparison.OrdinalIgnoreCase) || newEmail.Contains(' '))
                return Usage(output, "--set-email is not a valid e-mail address.");
        }

        var connection = environment(connectionVariable);
        if (string.IsNullOrWhiteSpace(connection))
            return Usage(output, $"The environment variable {connectionVariable} does not hold a connection string.");

        SqlConnectionStringBuilder builder;
        try { builder = new SqlConnectionStringBuilder(connection); }
        catch (ArgumentException) { return Usage(output, "The connection string could not be read."); }

        var database = builder.InitialCatalog;
        output.WriteLine("PMO administrator recovery" + (dryRun ? " (dry run: nothing is written)" : ""));
        output.WriteLine($"Target: server {builder.DataSource}, database {database}");
        if (string.IsNullOrWhiteSpace(database))
            return Refused(output, "The connection string must name a database.");
        if (Forbidden.Any(f => string.Equals(f, database, StringComparison.OrdinalIgnoreCase)))
            return Refused(output, $"The database {database} is never used by this tool.");
        if (!string.Equals(confirmTarget, database, StringComparison.Ordinal))
            return Refused(output, "--confirm-target must be the exact name of the target database.");

        string? chosen = null;
        if (!dryRun)
        {
            string? confirmation;
            if (fromPrompt)
            {
                if (prompt == null) return Usage(output, "--password-prompt needs an interactive console.");
                chosen = prompt("New administrator password: ");
                confirmation = prompt("Type it again: ");
            }
            else if (fromStdin)
            {
                chosen = input.ReadLine()?.TrimStart('﻿');
                confirmation = input.ReadLine();
                confirmation ??= chosen;
            }
            else
            {
                chosen = environment(passwordVariable!);
                confirmation = chosen;
            }

            if (string.IsNullOrEmpty(chosen) || chosen.Length < AdminBootstrap.MinimumPasswordLength || chosen.Length > AdminBootstrap.MaximumPasswordLength)
            {
                output.WriteLine($"REJECTED: the password must be {AdminBootstrap.MinimumPasswordLength} to {AdminBootstrap.MaximumPasswordLength} characters long. Nothing was written.");
                return ExitPasswordRejected;
            }
            if (!string.Equals(chosen, confirmation, StringComparison.Ordinal))
            {
                output.WriteLine("REJECTED: the two passwords differ. Nothing was written.");
                return ExitPasswordRejected;
            }
        }

        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(connection).Options;
        try
        {
            await using var db = new AppDbContext(options);

            var known = db.Database.GetMigrations().ToList();
            var applied = (await db.Database.GetAppliedMigrationsAsync()).ToList();
            if (known.Except(applied).Any() || applied.Except(known).Any())
            {
                output.WriteLine($"INCOMPATIBLE: {applied.Count} migrations applied, {known.Count} expected. Apply the migrations first. Nothing was written.");
                return ExitIncompatible;
            }

            byte[]? hash = null, salt = null;
            if (!dryRun)
                (hash, salt) = await PasswordHashGate.RunAsync(() =>
                {
                    Security.CreatePasswordHash(chosen!, out var h, out var s);
                    return (h, s);
                });

            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            await db.Database.ExecuteSqlRawAsync(
                "DECLARE @r int; EXEC @r = sp_getapplock @Resource = {0}, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 30000; " +
                "IF @r < 0 THROW 51000, 'admin recovery lock not acquired', 1;", LockName);

            var admin = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.UserName == AdminBootstrap.AdminUserName);
            if (admin == null || admin.RoleID != Role.Admin)
            {
                await tx.RollbackAsync();
                output.WriteLine($"REFUSED: there is no '{AdminBootstrap.AdminUserName}' administrator account. Nothing was written (this tool never creates one).");
                return ExitNoAdmin;
            }
            await AccountTokenService.LockAccountAsync(db, admin.Id);

            var changeEmail = newEmail != null && !string.Equals(admin.Email, newEmail, StringComparison.OrdinalIgnoreCase);
            if (changeEmail && await db.Users.AnyAsync(u => u.Email == newEmail && u.Id != admin.Id))
            {
                await tx.RollbackAsync();
                output.WriteLine("REFUSED: the new e-mail address belongs to another account. Nothing was written.");
                return ExitEmailInUse;
            }

            var now = (time ?? TimeProvider.System).GetUtcNow().UtcDateTime;
            var activeSessions = await db.UserSessions.CountAsync(s => s.UserId == admin.Id && s.RevokedAt == null);
            var openTokens = await db.UserTokens.CountAsync(t => t.UserId == admin.Id && t.UsedAt == null && t.RevokedAt == null);
            var waitingMail = await db.EmailOutbox.CountAsync(m => m.UserId == admin.Id &&
                (m.State == EmailOutboxState.Pending || m.State == EmailOutboxState.RetryScheduled));

            output.WriteLine($"Account: id {admin.Id}, user name '{admin.UserName}', administrator, {(admin.IsActive ? "active" : "DEACTIVATED")}, " +
                             $"verification exempt: {(admin.EmailVerificationExempt ? "yes" : "no")}");
            output.WriteLine($"E-mail address: {Mask(admin.Email)}" + (changeEmail ? $" -> {Mask(newEmail!)}" : " (unchanged)"));
            output.WriteLine($"Changes: password {(dryRun ? "would be" : "is")} replaced; 'must change password' cleared; " +
                             $"{activeSessions} active session(s) ended; {openTokens} unused link(s) cancelled; {waitingMail} waiting e-mail(s) withdrawn.");
            if (!admin.IsActive)
                output.WriteLine("NOTE: the account is deactivated and stays so; it cannot sign in until an administrator reactivates it.");

            if (dryRun)
            {
                await tx.RollbackAsync();
                output.WriteLine("DRY RUN PASSED: nothing was written.");
                return ExitOk;
            }

            var updated = await db.Users.Where(u => u.Id == admin.Id).ExecuteUpdateAsync(u => u
                .SetProperty(x => x.PasswordHash, hash!)
                .SetProperty(x => x.PasswordSalt, salt!)
                .SetProperty(x => x.MustChangePassword, false)
                .SetProperty(x => x.LastUpdatedAt, now));
            if (updated != 1) throw new InvalidOperationException("The account changed during recovery.");

            if (changeEmail)
                await db.Users.Where(u => u.Id == admin.Id).ExecuteUpdateAsync(u => u
                    .SetProperty(x => x.Email, newEmail!)
                    .SetProperty(x => x.EmailVerifiedAt, (DateTime?)null));

            await db.UserTokens
                .Where(t => t.UserId == admin.Id && t.UsedAt == null && t.RevokedAt == null)
                .ExecuteUpdateAsync(u => u.SetProperty(t => t.RevokedAt, (DateTime?)now));
            await SessionRevocation.RevokeAllAsync(db, admin.Id, SessionRevocationReason.PasswordChanged, now);
            await EmailOutbox.SupersedePendingAsync(db, admin.Id, now);

            if (hooks?.BeforeCommit != null) await hooks.BeforeCommit(db);
            await tx.CommitAsync();

            var after = await db.Users.AsNoTracking().SingleAsync(u => u.Id == admin.Id);
            var passwordWorks = Security.VerifyPasswordHash(chosen!, after.PasswordHash, after.PasswordSalt);
            var sessionsLeft = await db.UserSessions.CountAsync(s => s.UserId == admin.Id && s.RevokedAt == null);
            var tokensLeft = await db.UserTokens.CountAsync(t => t.UserId == admin.Id && t.UsedAt == null && t.RevokedAt == null);
            var intact = after.UserName == admin.UserName && after.RoleID == Role.Admin && after.IsActive == admin.IsActive &&
                         after.EmailVerificationExempt == admin.EmailVerificationExempt && after.CreatedAt == admin.CreatedAt;
            output.WriteLine($"VERIFIED: password check {(passwordWorks ? "passes" : "FAILS")}; active sessions {sessionsLeft}; unused links {tokensLeft}; " +
                             $"id, user name, role, status and exemption {(intact ? "unchanged" : "CHANGED")}.");

            Audit(auditFile, output, new
            {
                operation = Command,
                at = now.ToString("O"),
                server = builder.DataSource,
                database,
                accountId = admin.Id,
                passwordReplaced = true,
                emailChanged = changeEmail,
                emailBefore = Mask(admin.Email),
                emailAfter = changeEmail ? Mask(newEmail!) : Mask(admin.Email),
                sessionsEnded = activeSessions,
                linksCancelled = openTokens,
                emailsWithdrawn = waitingMail,
                verified = passwordWorks && sessionsLeft == 0 && tokensLeft == 0 && intact,
            });

            output.WriteLine($"DONE: the '{AdminBootstrap.AdminUserName}' account was recovered.");
            return passwordWorks && sessionsLeft == 0 && tokensLeft == 0 && intact ? ExitOk : ExitFailed;
        }
        catch (Exception ex) when (ex is SqlException or DbUpdateException or InvalidOperationException)
        {
            output.WriteLine($"FAILED ({ex.GetType().Name}). Nothing was written.");
            return ExitFailed;
        }
    }

    public static string Mask(string email)
    {
        var at = email.IndexOf('@');
        return at <= 0 ? "***" : email[0] + "***" + email[at..];
    }

    private static void Audit(string? file, TextWriter output, object record)
    {
        var line = JsonSerializer.Serialize(record);
        output.WriteLine("AUDIT " + line);
        if (string.IsNullOrWhiteSpace(file)) return;
        try { File.AppendAllText(file, line + Environment.NewLine); }
        catch (Exception ex) { output.WriteLine($"NOTE: the audit file could not be written ({ex.GetType().Name}); the line above is the record."); }
    }

    private static int Usage(TextWriter output, string message)
    {
        output.WriteLine($"USAGE ERROR: {message}");
        output.WriteLine("Usage: reset-admin-password --confirm-target <database> (--password-prompt | --password-stdin | --password-env <VARIABLE> | --dry-run) " +
                         "[--set-email <address>] [--connection-env <VARIABLE>] [--audit-file <path>]");
        return ExitUsage;
    }

    private static int Refused(TextWriter output, string message)
    {
        output.WriteLine($"REFUSED: {message}");
        return ExitTargetRefused;
    }

    public static string? ReadMasked(string label)
    {
        if (Console.IsInputRedirected) return null;
        Console.Write(label);
        var buffer = new System.Text.StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Backspace)
            {
                if (buffer.Length > 0) { buffer.Length--; Console.Write("\b \b"); }
                continue;
            }
            if (!char.IsControl(key.KeyChar)) { buffer.Append(key.KeyChar); Console.Write('*'); }
        }
        Console.WriteLine();
        return buffer.ToString();
    }
}
