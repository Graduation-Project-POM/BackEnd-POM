using Microsoft.Data.SqlClient;
using MIO.Infrastructure;

namespace MIO2.Tests.Infrastructure;

/// <summary>
/// A uniquely named, disposable database on SQL Server LocalDB. Every safety check
/// here is deliberate: tests may only ever create or drop databases whose name starts
/// with <see cref="NamePrefix"/> on the LocalDB instance of this machine.
/// </summary>
public sealed class TestDatabase
{
    public const string Server = @"(localdb)\MSSQLLocalDB";
    public const string NamePrefix = "PMO_Test_";

    public string Name { get; } = NamePrefix + Guid.NewGuid().ToString("N");

    public string ConnectionString =>
        $"Server={Server};Database={Name};Trusted_Connection=True;MultipleActiveResultSets=true;TrustServerCertificate=True";

    private static string MasterConnectionString =>
        $"Server={Server};Database=master;Trusted_Connection=True;TrustServerCertificate=True";

    public TestDatabase()
    {
        EnsureSafe(ConnectionString);
    }

    /// <summary>Throws unless the connection string is a LocalDB test database.</summary>
    public static void EnsureSafe(string connectionString)
    {
        var builder = new SqlConnectionStringBuilder(connectionString);

        if (!string.Equals(builder.DataSource, Server, StringComparison.OrdinalIgnoreCase) ||
            !LocalDatabaseGuard.IsLocalServer(builder.DataSource))
            throw new InvalidOperationException($"Tests may only use {Server}; got '{builder.DataSource}'.");

        if (!builder.InitialCatalog.StartsWith(NamePrefix, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"Tests may only use databases named {NamePrefix}*; got '{builder.InitialCatalog}'.");
    }

    public void Drop() => DropDatabase(Name);

    /// <summary>Removes test databases left behind by an aborted earlier run.</summary>
    public static void DropLeftovers()
    {
        var names = new List<string>();
        using (var connection = new SqlConnection(MasterConnectionString))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT name FROM sys.databases WHERE name LIKE @prefix ESCAPE '\\'";
            command.Parameters.AddWithValue("@prefix", NamePrefix.Replace("_", "\\_") + "%");
            using var reader = command.ExecuteReader();
            while (reader.Read()) names.Add(reader.GetString(0));
        }

        foreach (var name in names)
            DropDatabase(name);
    }

    private static void DropDatabase(string name)
    {
        // Never drop anything that is not a test database.
        if (!name.StartsWith(NamePrefix, StringComparison.Ordinal) || name.Any(c => !(char.IsLetterOrDigit(c) || c == '_')))
            throw new InvalidOperationException($"Refusing to drop database '{name}'.");

        SqlConnection.ClearAllPools();
        using var connection = new SqlConnection(MasterConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            $"IF DB_ID('{name}') IS NOT NULL BEGIN " +
            $"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]; END";
        command.ExecuteNonQuery();
    }
}
