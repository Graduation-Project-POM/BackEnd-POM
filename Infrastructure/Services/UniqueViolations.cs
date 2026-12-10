using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace MIO.Infrastructure.Services
{
    /// <summary>
    /// BUG-09: recognises a save that failed because a unique index rejected it (SQL Server
    /// errors 2601/2627), and which index it was. Any other database failure is not a
    /// uniqueness conflict and must not be reported as one.
    /// </summary>
    public static class UniqueViolations
    {
        public const string UserEmail = "IX_Users_Email";
        public const string UserName = "IX_Users_UserName";

        public static bool Any(DbUpdateException ex) =>
            ex.InnerException is SqlException { Number: 2601 or 2627 };

        public static bool Is(DbUpdateException ex, string indexName) =>
            ex.InnerException is SqlException { Number: 2601 or 2627 } sql &&
            sql.Message.Contains(indexName, StringComparison.OrdinalIgnoreCase);
    }
}
