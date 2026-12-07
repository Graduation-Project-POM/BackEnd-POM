using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using MIO.Core.Enums;
using MIO.Infrastructure;
using MIO.Infrastructure.Maintenance;
using MIO2.Tests.Infrastructure;
using Xunit;

namespace MIO2.Tests;

/// <summary>A disposable database of its own for the reconciliation tool tests.</summary>
public sealed class CliHost : IAsyncLifetime
{
    public PmoApiFactory Factory { get; } = new();
    public TestData Data { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        TestDatabase.EnsureSafe(Factory.Database.ConnectionString);
        using (var scope = Factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
        Data = new TestData(Factory);
    }

    public Task DisposeAsync()
    {
        Factory.Dispose();
        Factory.Database.Drop();
        return Task.CompletedTask;
    }
}

/// <summary>
/// Phase 6 (P6-D11, P6-D12, §28–§30): the internal reconciliation command. Dry run changes
/// nothing; apply runs only on allowlisted disposable databases, writes only the three counter
/// columns, is idempotent and rolls a failed batch back.
/// </summary>
public class Phase6ReconciliationCliTests(CliHost host) : IClassFixture<CliHost>
{
    private PmoApiFactory F => host.Factory;
    private TestData Data => host.Data;
    private string Connection => F.Database.ConnectionString;
    private string DbName => F.Database.Name;

    private static async Task<(int Code, string Output)> RunAsync(params string[] args) => await RunWithAsync(null, args);

    private static async Task<(int Code, string Output)> RunWithAsync(ReconciliationHooks? hooks, params string[] args)
    {
        var output = new StringWriter();
        var code = await CounterReconciliation.RunAsync(args, output, hooks);
        return (code, output.ToString());
    }

    /// <summary>
    /// Deterministic fingerprint of every table: a hash of all rows (ordered by every column)
    /// per table. Columns listed in <paramref name="excluded"/> ("Table.Column") are left out.
    /// </summary>
    private async Task<Dictionary<string, string>> FingerprintAsync(params string[] excluded)
    {
        var result = new Dictionary<string, string>();
        await using var connection = new SqlConnection(Connection);
        await connection.OpenAsync();
        var columns = new List<(string Table, string Column)>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText =
                "SELECT c.TABLE_NAME, c.COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS c " +
                "JOIN INFORMATION_SCHEMA.TABLES t ON t.TABLE_NAME = c.TABLE_NAME AND t.TABLE_SCHEMA = c.TABLE_SCHEMA " +
                "WHERE t.TABLE_TYPE = 'BASE TABLE' AND c.DATA_TYPE NOT IN ('timestamp', 'rowversion') ORDER BY c.TABLE_NAME, c.ORDINAL_POSITION";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) columns.Add((reader.GetString(0), reader.GetString(1)));
        }
        foreach (var table in columns.GroupBy(c => c.Table))
        {
            var kept = table.Where(c => !excluded.Contains($"{c.Table}.{c.Column}", StringComparer.OrdinalIgnoreCase))
                .Select(c => $"[{c.Column}]").ToList();
            var list = string.Join(", ", kept);
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT {list} FROM [{table.Key}] ORDER BY {list}";
            var builder = new StringBuilder();
            await using var reader = await command.ExecuteReaderAsync();
            var rows = 0;
            while (await reader.ReadAsync())
            {
                rows++;
                for (var i = 0; i < reader.FieldCount; i++)
                    builder.Append(reader.IsDBNull(i) ? "␀" : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)).Append('␟');
                builder.Append('␞');
            }
            result[table.Key] = $"{rows}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())))}";
        }
        return result;
    }

    private static void AssertSameFingerprint(Dictionary<string, string> before, Dictionary<string, string> after)
    {
        Assert.Equal(before.Keys.Order(), after.Keys.Order());
        foreach (var table in before.Keys)
            Assert.True(before[table] == after[table], $"table {table} changed");
    }

    /// <summary>A small realistic data set, written through the API, then deliberately corrupted counters.</summary>
    private async Task<(List<int> Students, List<int> Problems)> CorruptedDataAsync()
    {
        var trainer = await Data.CreateUserAsync(Role.Trainer);
        var users = new List<TestUser>();
        for (var i = 0; i < 3; i++) users.Add(await Data.CreateUserAsync(Role.Student));
        var bank = await Data.CreateProblemAsync(trainer);
        var contest = await P6.RunningContestAsync(Data, trainer, users.ToArray());
        var cancelled = await P6.RunningContestAsync(Data, trainer, users.ToArray());
        foreach (var u in users)
        {
            var client = await Data.ClientForAsync(u);
            await P6.BankSubmitAsync(client, bank);
            await P6.SubmitAsync(client, contest.ProblemId, contest.ContestId);
            await P6.SubmitAsync(client, cancelled.ProblemId, cancelled.ContestId);
        }
        await P6.CancelAsync(await Data.ClientForAsync(trainer), cancelled.ContestId);
        var students = users.Select(u => u.StudentId!.Value).ToList();
        int[] problems = [bank, contest.ProblemId, cancelled.ProblemId];
        (await P6.OracleAsync(F)).AssertAllStoredCounters("before corruption");

        // Values an older version could have stored: cancelled contributions still counted, etc.
        await P6.Db(F, db => db.Students.Where(s => s.Id == students[0]).ExecuteUpdateAsync(u => u.SetProperty(s => s.ProblemSolved, 3)));
        await P6.Db(F, db => db.Students.Where(s => s.Id == students[1]).ExecuteUpdateAsync(u => u.SetProperty(s => s.TotalPoints, 77)));
        await P6.Db(F, db => db.Students.Where(s => s.Id == students[2]).ExecuteUpdateAsync(u => u.SetProperty(s => s.ProblemSolved, 0).SetProperty(s => s.TotalPoints, 5)));
        await P6.Db(F, db => db.Problems.Where(p => p.ID == cancelled.ProblemId).ExecuteUpdateAsync(u => u.SetProperty(p => p.SolvedCount, 3)));
        await P6.Db(F, db => db.Problems.Where(p => p.ID == bank).ExecuteUpdateAsync(u => u.SetProperty(p => p.SolvedCount, 1)));
        return (students, problems.ToList());
    }

    // ── Target and argument rules ────────────────────────────────────────────

    [Theory]
    [InlineData("PMO_Dev", "--apply", "--confirm-target", "PMO_Dev")]
    [InlineData("PMO_Demo")]
    [InlineData("PMO_Demo", "--dry-run")]
    [InlineData("MIO")]
    [InlineData("PMO_Production", "--apply", "--confirm-target", "PMO_Production")]
    [InlineData("SomeOther", "--apply", "--confirm-target", "SomeOther")]
    public async Task Forbidden_and_read_only_targets_are_refused_before_any_connection(string database, params string[] extra)
    {
        // The refusal happens before a connection is opened, so these databases are never touched.
        var (code, output) = await RunAsync(["--connection", $@"Server=(localdb)\MSSQLLocalDB;Database={database};Trusted_Connection=True;TrustServerCertificate=True", .. extra]);
        Assert.Equal(CounterReconciliation.ExitTargetRefused, code);
        Assert.Contains("Refused", output);
        Assert.DoesNotContain("Migrations:", output);
        Assert.DoesNotContain("Trusted_Connection", output);   // never the connection string
    }

    [Theory]
    [InlineData(@"Server=db.example.com;Database=PMO_Test_x;User ID=u;Password=p;TrustServerCertificate=True")]
    [InlineData(@"Server=tcp:10.0.0.5,1433;Database=PMO_Test_x;Trusted_Connection=True;TrustServerCertificate=True")]
    public async Task Remote_servers_are_refused_and_the_password_is_never_printed(string connection)
    {
        foreach (var mode in new[] { "--dry-run", "--apply" })
        {
            var (code, output) = await RunAsync("--connection", connection, mode, "--confirm-target", "PMO_Test_x");
            if (mode == "--dry-run")
                (code, output) = await RunAsync("--connection", connection, mode);
            Assert.Equal(CounterReconciliation.ExitTargetRefused, code);
            Assert.DoesNotContain("Password", output, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("=p;", output);
        }
    }

    [Fact]
    public async Task Apply_needs_the_exact_confirmation_and_contradictory_arguments_are_rejected()
    {
        var before = await FingerprintAsync();
        Assert.Equal(CounterReconciliation.ExitTargetRefused, (await RunAsync("--connection", Connection, "--apply")).Code);
        Assert.Equal(CounterReconciliation.ExitTargetRefused, (await RunAsync("--connection", Connection, "--apply", "--confirm-target", DbName.ToLowerInvariant())).Code);
        Assert.Equal(CounterReconciliation.ExitTargetRefused, (await RunAsync("--connection", Connection, "--apply", "--confirm-target", "PMO_Test_other")).Code);
        Assert.Equal(CounterReconciliation.ExitUsage, (await RunAsync("--connection", Connection, "--apply", "--dry-run", "--confirm-target", DbName)).Code);
        Assert.Equal(CounterReconciliation.ExitUsage, (await RunAsync()).Code);
        Assert.Equal(CounterReconciliation.ExitUsage, (await RunAsync("--connection", Connection, "--batch-size", "0")).Code);
        Assert.Equal(CounterReconciliation.ExitUsage, (await RunAsync("--connection", Connection, "--batch-size", "1001")).Code);
        Assert.Equal(CounterReconciliation.ExitUsage, (await RunAsync("--connection", Connection, "--force")).Code);
        AssertSameFingerprint(before, await FingerprintAsync());
    }

    [Fact]
    public async Task The_tool_has_no_http_route()
    {
        using var client = F.CreateApiClient();
        foreach (var route in new[] { "/reconcile-counters", "/api/reconcile-counters", "/Admin/reconcile-counters" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(route)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync(route, null)).StatusCode);
        }
        var routes = typeof(Program).Assembly.GetTypes()
            .SelectMany(t => t.GetCustomAttributes(true).Concat(t.GetMethods().SelectMany(m => m.GetCustomAttributes(true))))
            .OfType<Microsoft.AspNetCore.Mvc.Routing.IRouteTemplateProvider>()
            .Select(r => r.Template ?? "");
        Assert.DoesNotContain(routes, r => r.Contains("reconcil", StringComparison.OrdinalIgnoreCase));
    }

    // ── Schema compatibility ─────────────────────────────────────────────────

    [Fact]
    public async Task A_database_with_pending_migrations_is_reported_incompatible_and_left_alone()
    {
        var other = new TestDatabase();
        TestDatabase.EnsureSafe(other.ConnectionString);
        try
        {
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(other.ConnectionString).Options;
            await using (var db = new AppDbContext(options))
            {
                var migrations = db.Database.GetMigrations().ToList();
                await db.GetService<IMigrator>().MigrateAsync(migrations[^2]);   // one behind
            }
            var (code, output) = await RunAsync("--connection", other.ConnectionString);
            Assert.Equal(CounterReconciliation.ExitIncompatible, code);
            Assert.Contains("1 pending", output);
            Assert.Equal(CounterReconciliation.ExitIncompatible,
                (await RunAsync("--connection", other.ConnectionString, "--apply", "--confirm-target", other.Name)).Code);
            await using (var db = new AppDbContext(options))
                Assert.Single(await db.Database.GetPendingMigrationsAsync());   // nothing was migrated
        }
        finally
        {
            SqlConnection.ClearAllPools();
            other.Drop();
        }
    }

    [Fact]
    public async Task A_database_that_does_not_exist_is_reported_without_creating_it()
    {
        var name = TestDatabase.NamePrefix + Guid.NewGuid().ToString("N");
        var (code, output) = await RunAsync("--connection", $@"Server=(localdb)\MSSQLLocalDB;Database={name};Trusted_Connection=True;TrustServerCertificate=True");
        Assert.Equal(CounterReconciliation.ExitIncompatible, code);
        Assert.Contains("Stopped", output);
        await using var master = new SqlConnection(@"Server=(localdb)\MSSQLLocalDB;Database=master;Trusted_Connection=True;TrustServerCertificate=True");
        await master.OpenAsync();
        await using var command = master.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sys.databases WHERE name = @n";
        command.Parameters.AddWithValue("@n", name);
        Assert.Equal(0, (int)(await command.ExecuteScalarAsync())!);
    }

    // ── Dry run, apply, idempotence, failure ─────────────────────────────────

    [Fact]
    public async Task Dry_run_reports_every_difference_with_its_cause_and_changes_nothing_then_apply_repairs_only_the_counters()
    {
        var (students, problems) = await CorruptedDataAsync();
        var csv = Path.Combine(Path.GetTempPath(), $"pmo-recon-{Guid.NewGuid():N}.csv");
        try
        {
            var before = await FingerprintAsync();
            var (code, output) = await RunAsync("--connection", Connection, "--report", csv);   // dry run is the default
            Assert.Equal(CounterReconciliation.ExitDifferences, code);
            Assert.Contains("dry run (changes nothing)", output);
            Assert.Contains($"Target: server (localdb)\\MSSQLLocalDB, database {DbName}", output);
            Assert.Contains($"student {students[0]} Students.ProblemSolved 3 2", output);
            Assert.Contains("cancelled-contest contributions (confirmed)", output);
            Assert.Contains($"student {students[1]} Students.TotalPoints 77 0", output);
            Assert.Contains($"student {students[2]} Students.ProblemSolved 0 2", output);
            Assert.Contains($"problem {problems[2]} Problems.SolvedCount 3 0", output);
            Assert.Contains($"problem {problems[0]} Problems.SolvedCount 1 3", output);
            Assert.DoesNotContain("@", output);   // ids and numbers only: no e-mail, name or text
            var lines = await File.ReadAllLinesAsync(csv);
            Assert.Equal("kind,id,column,stored,computed,difference,cause,confidence", lines[0]);
            Assert.Equal(7, lines.Length);   // six mismatched values
            AssertSameFingerprint(before, await FingerprintAsync());

            Assert.Equal(CounterReconciliation.ExitDifferences, (await RunAsync("--connection", Connection, "--dry-run")).Code);
            AssertSameFingerprint(before, await FingerprintAsync());

            // Apply: only the three counter columns may differ afterwards.
            var withoutCounters = await FingerprintAsync([.. CounterReconciliation.RepairableColumns]);
            var applied = await RunAsync("--connection", Connection, "--apply", "--confirm-target", DbName, "--batch-size", "2");
            Assert.Equal(CounterReconciliation.ExitOk, applied.Code);
            Assert.Contains("Verification after repair: 0 mismatched value(s) remain.", applied.Output);
            AssertSameFingerprint(withoutCounters, await FingerprintAsync([.. CounterReconciliation.RepairableColumns]));
            (await P6.OracleAsync(F)).AssertAllStoredCounters("after apply");

            // Idempotent: a second apply finds and changes nothing.
            var repaired = await FingerprintAsync();
            var again = await RunAsync("--connection", Connection, "--apply", "--confirm-target", DbName);
            Assert.Equal(CounterReconciliation.ExitOk, again.Code);
            Assert.Contains("Mismatched values: 0", again.Output);
            Assert.Contains("Applied 0 batch(es)", again.Output);
            AssertSameFingerprint(repaired, await FingerprintAsync());
            Assert.Equal(CounterReconciliation.ExitOk, (await RunAsync("--connection", Connection)).Code);
        }
        finally
        {
            File.Delete(csv);
        }
    }

    [Fact]
    public async Task A_failing_batch_is_rolled_back_earlier_batches_stay_and_a_rerun_completes()
    {
        var (students, _) = await CorruptedDataAsync();
        var mismatchedStudents = students.Order().ToList();
        var failures = 0;
        var hooks = new ReconciliationHooks
        {
            BeforeBatchCommit = (kind, batch) =>
            {
                if (kind == "students" && batch == 1) { failures++; throw new InvalidOperationException("injected"); }
                return Task.CompletedTask;
            },
        };
        var withoutCounters = await FingerprintAsync([.. CounterReconciliation.RepairableColumns]);
        var stored = new Dictionary<int, (int, int)>();
        foreach (var id in mismatchedStudents) stored[id] = await P6.StoredAsync(F, id);

        var (code, output) = await RunWithAsync(hooks, "--connection", Connection, "--apply", "--confirm-target", DbName, "--batch-size", "1");
        Assert.Equal(CounterReconciliation.ExitRepairFailed, code);
        Assert.Equal(1, failures);
        Assert.Contains("Repair stopped in batch 2; that batch was rolled back, 1 earlier batch(es) stay committed.", output);
        Assert.DoesNotContain("injected", output);   // the cause type only, not the message

        var oracle = await P6.OracleAsync(F);
        oracle.AssertStoredCounters([mismatchedStudents[0]], [], "committed batch");
        Assert.Equal(stored[mismatchedStudents[1]], await P6.StoredAsync(F, mismatchedStudents[1]));   // rolled back
        Assert.Equal(stored[mismatchedStudents[2]], await P6.StoredAsync(F, mismatchedStudents[2]));   // never reached
        AssertSameFingerprint(withoutCounters, await FingerprintAsync([.. CounterReconciliation.RepairableColumns]));

        // No application lock is left behind, and a re-run finishes the repair.
        await using (var connection = new SqlConnection(Connection))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM sys.dm_tran_locks WHERE resource_type = 'APPLICATION' AND resource_database_id = DB_ID()";
            Assert.Equal(0, (int)(await command.ExecuteScalarAsync())!);
        }
        Assert.Equal(CounterReconciliation.ExitOk, (await RunAsync("--connection", Connection, "--apply", "--confirm-target", DbName, "--batch-size", "1")).Code);
        (await P6.OracleAsync(F)).AssertAllStoredCounters("after re-run");
    }

    [Fact]
    public async Task Apply_waits_for_a_held_statistics_lock_instead_of_overwriting_a_newer_value()
    {
        var (students, _) = await CorruptedDataAsync();
        var target = students.Order().First();
        await using var holder = new SqlConnection(Connection);
        await holder.OpenAsync();
        var transaction = (SqlTransaction)await holder.BeginTransactionAsync();
        await using (var command = holder.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = $"EXEC sp_getapplock @Resource = 'pmo:student-stats:{target}', @LockMode = 'Exclusive', @LockOwner = 'Transaction'";
            await command.ExecuteNonQueryAsync();
        }
        var run = RunAsync("--connection", Connection, "--apply", "--confirm-target", DbName, "--batch-size", "1");
        await Task.Delay(500);
        Assert.False(run.IsCompleted);   // the batch waits for the lock
        await transaction.RollbackAsync();
        await transaction.DisposeAsync();
        Assert.Equal(CounterReconciliation.ExitOk, (await run).Code);
        (await P6.OracleAsync(F)).AssertAllStoredCounters("after waiting");
    }
}
