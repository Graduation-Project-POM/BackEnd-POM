using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using MIO.Infrastructure.Services;

namespace MIO.Infrastructure.Maintenance;

/// <summary>Test seam: called before each apply batch commits (failure injection).</summary>
public sealed class ReconciliationHooks
{
    public Func<string, int, Task>? BeforeBatchCommit { get; init; }
}

/// <summary>
/// Internal maintenance command (P6-D11): compares the stored counters with the values of the
/// one statistics definition (<see cref="StudentStatistics"/>) and, only when explicitly asked
/// on an allowlisted disposable database, repairs them. There is no HTTP endpoint for it and
/// it never runs on its own; it is started from the command line:
///
///   dotnet run -- reconcile-counters --connection "&lt;connection string&gt;" [--dry-run]
///   dotnet run -- reconcile-counters --connection "..." --apply --confirm-target &lt;database&gt;
///
/// It runs before the web host is built, so no startup task, seeding, session, e-mail or
/// storage service is involved. The report contains ids and numbers only.
/// </summary>
public static class CounterReconciliation
{
    public const string Command = "reconcile-counters";

    public const int ExitOk = 0;               // dry run without differences, or apply completed
    public const int ExitDifferences = 2;      // dry run found differences (nothing changed)
    public const int ExitUsage = 3;            // missing or contradictory arguments
    public const int ExitTargetRefused = 4;    // server or database not allowed for this mode
    public const int ExitIncompatible = 5;     // migrations or schema not as expected
    public const int ExitRepairFailed = 6;     // a batch failed and was rolled back

    /// <summary>The only columns apply mode may write.</summary>
    public static readonly IReadOnlyList<string> RepairableColumns =
        ["Students.ProblemSolved", "Students.TotalPoints", "Problems.SolvedCount"];

    // Databases this tool never touches, not even to read.
    private static readonly string[] Forbidden = ["PMO_Demo", "MIO"];
    // Databases that may be read (dry run) but never repaired by this workflow.
    private static readonly string[] ReadOnlyTargets = ["PMO_Dev"];
    // Disposable databases: automated tests, restored copies and repair rehearsals.
    private static readonly Regex ApplyAllowlist = new("^PMO_(Test|Restore|Rehearsal)_[A-Za-z0-9_]+$", RegexOptions.CultureInvariant);

    public static async Task<int> RunAsync(string[] args, TextWriter output, ReconciliationHooks? hooks = null)
    {
        // ── Arguments ────────────────────────────────────────────────────────
        string? connection = null, confirmTarget = null, reportPath = null;
        bool apply = false, dryRun = false;
        var batchSize = 100;
        for (var i = 0; i < args.Length; i++)
        {
            string? Next() => i + 1 < args.Length ? args[++i] : null;
            switch (args[i])
            {
                case "--connection": connection = Next(); break;
                case "--dry-run": dryRun = true; break;
                case "--apply": apply = true; break;
                case "--confirm-target": confirmTarget = Next(); break;
                case "--report": reportPath = Next(); break;
                case "--batch-size":
                    if (!int.TryParse(Next(), NumberStyles.None, CultureInfo.InvariantCulture, out batchSize) || batchSize is < 1 or > 1000)
                        return Usage(output, "--batch-size must be a number from 1 to 1000.");
                    break;
                default: return Usage(output, $"Unknown argument '{args[i]}'.");
            }
        }
        if (string.IsNullOrWhiteSpace(connection)) return Usage(output, "--connection is required.");
        if (apply && dryRun) return Usage(output, "--apply and --dry-run cannot be combined.");

        SqlConnectionStringBuilder builder;
        try { builder = new SqlConnectionStringBuilder(connection); }
        catch (ArgumentException) { return Usage(output, "The connection string could not be read."); }

        var server = builder.DataSource;
        var database = builder.InitialCatalog;
        output.WriteLine("PMO counter reconciliation");
        output.WriteLine($"Mode: {(apply ? "APPLY (repairs counters)" : "dry run (changes nothing)")}");
        output.WriteLine($"Target: server {server}, database {database}");   // never the full connection string

        // ── Target ───────────────────────────────────────────────────────────
        if (string.IsNullOrWhiteSpace(database))
            return Usage(output, "The connection string must name a database.");
        if (!LocalDatabaseGuard.IsLocalServer(server))
            return Refused(output, "Only a local SQL Server may be used.");
        if (Forbidden.Any(f => string.Equals(f, database, StringComparison.OrdinalIgnoreCase)))
            return Refused(output, $"The database {database} is never used by this tool.");
        if (apply)
        {
            if (ReadOnlyTargets.Any(f => string.Equals(f, database, StringComparison.OrdinalIgnoreCase)))
                return Refused(output, $"Repairing {database} needs the owner's separate approval and the documented procedure; this tool refuses it.");
            if (!server.Equals(@"(localdb)\MSSQLLocalDB", StringComparison.OrdinalIgnoreCase))
                return Refused(output, @"Apply mode runs only on (localdb)\MSSQLLocalDB.");
            if (!ApplyAllowlist.IsMatch(database))
                return Refused(output, "Apply mode runs only on a disposable database (PMO_Test_*, PMO_Restore_*, PMO_Rehearsal_*).");
            if (!string.Equals(confirmTarget, database, StringComparison.Ordinal))
                return Refused(output, "Apply mode needs --confirm-target with the exact database name.");
        }

        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(connection).Options;
        await using var db = new AppDbContext(options);
        db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;

        // ── Schema ───────────────────────────────────────────────────────────
        try
        {
            var known = db.Database.GetMigrations().ToList();
            var applied = (await db.Database.GetAppliedMigrationsAsync()).ToList();
            var pending = known.Except(applied).Count();
            var unknown = applied.Except(known).Count();
            var modelChanges = db.Database.HasPendingModelChanges();
            var missingColumns = await MissingColumnsAsync(db);
            var compatible = pending == 0 && unknown == 0 && !modelChanges && missingColumns.Count == 0;
            output.WriteLine($"Migrations: {applied.Count} applied, {known.Count} known, {pending} pending, {unknown} unknown; " +
                             $"model changes: {(modelChanges ? "yes" : "none")}; schema {(compatible ? "compatible" : "NOT compatible")}");
            if (missingColumns.Count > 0)
                output.WriteLine($"Missing counter columns: {string.Join(", ", missingColumns)}");
            if (!compatible)
            {
                output.WriteLine("Stopped: the database is not at the schema this tool was built for.");
                return ExitIncompatible;
            }
        }
        catch (Exception ex) when (SqlError(ex) is not null)
        {
            // EF's execution strategy wraps some SQL errors (e.g. a database that does not exist).
            output.WriteLine($"Stopped: the database could not be read (SQL error {SqlError(ex)!.Number}).");
            return ExitIncompatible;
        }

        output.WriteLine($"Counter columns inspected: {string.Join(", ", RepairableColumns)}");

        var report = await CompareAsync(db);
        Print(output, report, details: true);
        if (reportPath != null)
            await WriteCsvAsync(reportPath, report);

        if (!apply)
            return report.Mismatches.Count == 0 ? ExitOk : ExitDifferences;

        // ── Apply ────────────────────────────────────────────────────────────
        // Independent batches, each in its own transaction under the statistics locks; the
        // values are recomputed from the source rows inside the batch (never copied from the
        // report), so a batch can never write a stale value over a newer one. A failed batch is
        // rolled back; earlier batches stay committed and a re-run continues where it stopped.
        var stats = new StudentStatistics(db);
        var studentIds = report.Mismatches.Where(m => m.Kind == "student").Select(m => m.Id).Distinct().Order().ToList();
        var problemIds = report.Mismatches.Where(m => m.Kind == "problem").Select(m => m.Id).Distinct().Order().ToList();
        var batchNumber = 0;
        try
        {
            foreach (var batch in studentIds.Chunk(batchSize))
            {
                await using var transaction = await db.Database.BeginTransactionAsync();
                await stats.LockAsync(batch, []);
                await stats.RecomputeStudentsAsync(batch);
                if (hooks?.BeforeBatchCommit != null) await hooks.BeforeBatchCommit("students", batchNumber);
                await transaction.CommitAsync();
                batchNumber++;
            }
            foreach (var batch in problemIds.Chunk(batchSize))
            {
                await using var transaction = await db.Database.BeginTransactionAsync();
                await stats.LockAsync([], batch);
                await stats.RecomputeProblemsAsync(batch);
                if (hooks?.BeforeBatchCommit != null) await hooks.BeforeBatchCommit("problems", batchNumber);
                await transaction.CommitAsync();
                batchNumber++;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            output.WriteLine($"Repair stopped in batch {batchNumber + 1}; that batch was rolled back, {batchNumber} earlier batch(es) stay committed. " +
                             $"Cause: {ex.GetType().Name}. Re-run the command to continue.");
            return ExitRepairFailed;
        }

        output.WriteLine($"Applied {batchNumber} batch(es): {studentIds.Count} student(s), {problemIds.Count} problem(s).");
        var after = await CompareAsync(db);
        output.WriteLine($"Verification after repair: {after.Mismatches.Count} mismatched value(s) remain.");
        return after.Mismatches.Count == 0 ? ExitOk : ExitRepairFailed;
    }

    // ── Comparison ───────────────────────────────────────────────────────────

    public sealed record Mismatch(string Kind, int Id, string Column, int Stored, int Computed, string Cause, string Confidence);

    public sealed record Report(
        int StudentsInspected, int ProblemsInspected, List<Mismatch> Mismatches,
        int LegacyRowsWithoutSubmission, int LegacyRowsWithDifferentCounters, int LegacyStudentScoreNonZero);

    /// <summary>
    /// Every category is compared in a single read-committed statement (stored and computed
    /// values from the same statement; no dirty reads, no locks held between statements).
    /// </summary>
    public static async Task<Report> CompareAsync(AppDbContext db)
    {
        var bankPublished = StudentStatistics.QualifyingBank(db);
        var bankAll = db.ProblemBankSubmissions;
        var contest = StudentStatistics.QualifyingContest(db);
        var contestAll = db.ProblemStudents;
        var graded = StudentStatistics.QualifyingGraded(db);

        var students = await db.Students
            .Select(s => new
            {
                s.Id,
                StoredSolved = s.ProblemSolved,
                StoredPoints = s.TotalPoints,
                Solved = bankPublished.Where(b => b.StudentId == s.Id).Select(b => b.ProblemId)
                    .Union(contest.Where(c => c.StudentId == s.Id).Select(c => c.ProblemId)).Count(),
                Points = graded.Where(g => g.StudentId == s.Id).Sum(g => g.Score) ?? 0,
                // The same values under earlier definitions, to explain a difference.
                SolvedWithCancelled = bankPublished.Where(b => b.StudentId == s.Id).Select(b => b.ProblemId)
                    .Union(contestAll.Where(c => c.StudentId == s.Id).Select(c => c.ProblemId)).Count(),
                SolvedWithDrafts = bankAll.Where(b => b.StudentId == s.Id).Select(b => b.ProblemId)
                    .Union(contest.Where(c => c.StudentId == s.Id).Select(c => c.ProblemId)).Count(),
                SolvedAdded = bankPublished.Where(b => b.StudentId == s.Id).Select(b => b.ProblemId).Distinct().Count() +
                              contest.Where(c => c.StudentId == s.Id).Select(c => c.ProblemId).Distinct().Count(),
                PointsWithCancelled = contestAll.Where(c => c.StudentId == s.Id && c.Score != null).Sum(c => c.Score) ?? 0,
            })
            .Where(x => x.StoredSolved != x.Solved || x.StoredPoints != x.Points)
            .OrderBy(x => x.Id)
            .ToListAsync();

        var problems = await db.Problems
            .Select(p => new
            {
                p.ID,
                Stored = p.SolvedCount,
                Computed = bankPublished.Where(b => b.ProblemId == p.ID).Select(b => b.StudentId)
                    .Union(contest.Where(c => c.ProblemId == p.ID).Select(c => c.StudentId)).Count(),
                WithCancelled = bankPublished.Where(b => b.ProblemId == p.ID).Select(b => b.StudentId)
                    .Union(contestAll.Where(c => c.ProblemId == p.ID).Select(c => c.StudentId)).Count(),
                WithDrafts = bankAll.Where(b => b.ProblemId == p.ID).Select(b => b.StudentId)
                    .Union(contest.Where(c => c.ProblemId == p.ID).Select(c => c.StudentId)).Count(),
            })
            .Where(x => x.Stored != x.Computed)
            .OrderBy(x => x.ID)
            .ToListAsync();

        var mismatches = new List<Mismatch>();
        foreach (var s in students)
        {
            if (s.StoredSolved != s.Solved)
            {
                var (cause, confidence) =
                    s.StoredSolved == s.SolvedWithCancelled && s.SolvedWithCancelled != s.Solved ? ("cancelled-contest contributions", "confirmed")
                    : s.StoredSolved == s.SolvedWithDrafts && s.SolvedWithDrafts != s.Solved ? ("draft bank submissions", "likely")
                    : s.StoredSolved == s.SolvedAdded && s.SolvedAdded != s.Solved ? ("duplicate problem counting", "likely")
                    : s.StoredSolved > s.Solved ? ("stale counter (sources no longer present)", "unknown")
                    : ("stale counter", "unknown");
                mismatches.Add(new Mismatch("student", s.Id, "Students.ProblemSolved", s.StoredSolved, s.Solved, cause, confidence));
            }
            if (s.StoredPoints != s.Points)
            {
                var (cause, confidence) =
                    s.StoredPoints == s.PointsWithCancelled && s.PointsWithCancelled != s.Points ? ("cancelled-contest contributions", "confirmed")
                    : ("stale counter", "unknown");
                mismatches.Add(new Mismatch("student", s.Id, "Students.TotalPoints", s.StoredPoints, s.Points, cause, confidence));
            }
        }
        foreach (var p in problems)
        {
            var (cause, confidence) =
                p.Stored == p.WithCancelled && p.WithCancelled != p.Computed ? ("cancelled-contest contributions", "confirmed")
                : p.Stored == p.WithDrafts && p.WithDrafts != p.Computed ? ("draft bank submissions", "likely")
                : ("stale counter", "unknown");
            mismatches.Add(new Mismatch("problem", p.ID, "Problems.SolvedCount", p.Stored, p.Computed, cause, confidence));
        }

        // Legacy, informational only: never repaired, never read as results (P6-D07).
        var legacyWithout = await db.ContestStudents.CountAsync(cs =>
            !db.ProblemStudents.Any(ps => ps.ContestId == cs.ContestId && ps.StudentId == cs.StudentId));
        var legacyDifferent = await db.ContestStudents.CountAsync(cs =>
            cs.ProblemSolved != db.ProblemStudents.Where(ps => ps.ContestId == cs.ContestId && ps.StudentId == cs.StudentId)
                .Select(ps => ps.ProblemId).Distinct().Count() ||
            cs.Score != (db.ProblemStudents.Where(ps => ps.ContestId == cs.ContestId && ps.StudentId == cs.StudentId)
                .Sum(ps => ps.Score) ?? 0));
        var legacyScore = await db.Students.CountAsync(s => s.Score != 0);

        return new Report(
            await db.Students.CountAsync(), await db.Problems.CountAsync(), mismatches,
            legacyWithout, legacyDifferent, legacyScore);
    }

    private static void Print(TextWriter output, Report report, bool details)
    {
        var m = report.Mismatches;
        output.WriteLine($"Students inspected: {report.StudentsInspected}; problems inspected: {report.ProblemsInspected}");
        output.WriteLine($"Mismatched values: {m.Count} (students affected: {m.Where(x => x.Kind == "student").Select(x => x.Id).Distinct().Count()}, " +
                         $"problems affected: {m.Count(x => x.Kind == "problem")})");
        foreach (var g in m.GroupBy(x => x.Column).OrderBy(g => g.Key))
            output.WriteLine($"  {g.Key}: {g.Count()}");
        output.WriteLine("By cause:");
        foreach (var g in m.GroupBy(x => (x.Cause, x.Confidence)).OrderBy(g => g.Key.Cause))
            output.WriteLine($"  {g.Key.Cause} ({g.Key.Confidence}): {g.Count()}");
        output.WriteLine("Legacy values (not repaired, not used as results):");
        output.WriteLine($"  ContestStudents rows without any submission: {report.LegacyRowsWithoutSubmission}");
        output.WriteLine($"  ContestStudents rows whose legacy counters differ from the submissions: {report.LegacyRowsWithDifferentCounters}");
        output.WriteLine($"  Students with a non-zero legacy Score column: {report.LegacyStudentScoreNonZero}");
        if (!details || m.Count == 0) return;
        output.WriteLine("Details (kind id column stored computed difference cause confidence):");
        foreach (var x in m)
            output.WriteLine($"  {x.Kind} {x.Id} {x.Column} {x.Stored} {x.Computed} {x.Computed - x.Stored:+#;-#;0} {x.Cause} ({x.Confidence})");
    }

    private static async Task WriteCsvAsync(string path, Report report)
    {
        await using var writer = new StreamWriter(path, append: false);
        await writer.WriteLineAsync("kind,id,column,stored,computed,difference,cause,confidence");
        foreach (var x in report.Mismatches)
            await writer.WriteLineAsync(string.Join(',', x.Kind, x.Id, x.Column, x.Stored, x.Computed, x.Computed - x.Stored, x.Cause, x.Confidence));
    }

    private static async Task<List<string>> MissingColumnsAsync(AppDbContext db)
    {
        var present = await db.Database.SqlQueryRaw<string>(
                "SELECT TABLE_NAME + '.' + COLUMN_NAME AS Value FROM INFORMATION_SCHEMA.COLUMNS " +
                "WHERE (TABLE_NAME = 'Students' AND COLUMN_NAME IN ('ProblemSolved', 'TotalPoints')) " +
                "OR (TABLE_NAME = 'Problems' AND COLUMN_NAME = 'SolvedCount')")
            .ToListAsync();
        return RepairableColumns.Except(present, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static SqlException? SqlError(Exception ex) => ex as SqlException ?? ex.InnerException as SqlException;

    private static int Usage(TextWriter output, string problem)
    {
        output.WriteLine($"Usage error: {problem}");
        output.WriteLine($"  {Command} --connection \"<connection string>\" [--dry-run] [--report <file.csv>]");
        output.WriteLine($"  {Command} --connection \"<connection string>\" --apply --confirm-target <database> [--batch-size <n>]");
        return ExitUsage;
    }

    private static int Refused(TextWriter output, string reason)
    {
        output.WriteLine($"Refused: {reason}");
        return ExitTargetRefused;
    }
}
