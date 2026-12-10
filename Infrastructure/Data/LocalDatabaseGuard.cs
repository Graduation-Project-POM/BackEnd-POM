using Microsoft.Data.SqlClient;

namespace MIO.Infrastructure;

public static class LocalDatabaseGuard
{
    public const string TestingEnvironment = "Testing";

    public static bool RequiresLocalDatabase(string? environmentName) =>
        string.Equals(environmentName, "Development", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(environmentName, TestingEnvironment, StringComparison.OrdinalIgnoreCase);

    public static bool IsLocalServer(string? dataSource)
    {
        if (string.IsNullOrWhiteSpace(dataSource)) return false;

        var host = dataSource
            .Replace("tcp:", "", StringComparison.OrdinalIgnoreCase)
            .Replace("np:", "", StringComparison.OrdinalIgnoreCase)
            .Replace("lpc:", "", StringComparison.OrdinalIgnoreCase)
            .Split('\\', ',')[0]
            .Trim()
            .ToLowerInvariant();

        return host is "(localdb)" or "." or "(local)" or "localhost" or "127.0.0.1" or "::1"
               || host == Environment.MachineName.ToLowerInvariant();
    }

    public static string? GetDataSource(string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString)) return null;
        try
        {
            return new SqlConnectionStringBuilder(connectionString).DataSource;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    public static void EnsureAllowed(string? connectionString, string? environmentName)
    {
        if (!RequiresLocalDatabase(environmentName) || string.IsNullOrWhiteSpace(connectionString))
            return;

        var dataSource = GetDataSource(connectionString);
        if (!IsLocalServer(dataSource))
            throw new InvalidOperationException(
                $"Refusing to use database server '{dataSource ?? "<unreadable>"}' in the '{environmentName}' environment. " +
                "Development and automated tests may only use a local SQL Server " +
                "((localdb), localhost, 127.0.0.1 or this machine). " +
                "Set ConnectionStrings:DefaultConnection in user-secrets to a local database.");
    }
}
