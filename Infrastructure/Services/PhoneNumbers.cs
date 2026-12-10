using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace MIO.Infrastructure.Services
{
    public static class PhoneNumbers
    {
        public const string UniqueIndexName = "IX_Users_PhoneNumber";

        public static string? Normalize(string? phone)
        {
            if (string.IsNullOrWhiteSpace(phone))
                return null;

            var trimmed = phone.Trim();
            var digits = new string(trimmed.Where(char.IsDigit).ToArray());
            if (digits.Length == 0)
                return null;

            return trimmed.StartsWith('+') ? "+" + digits : digits;
        }

        public static bool IsDuplicatePhone(DbUpdateException ex) =>
            ex.InnerException is SqlException { Number: 2601 or 2627 } sql &&
            sql.Message.Contains(UniqueIndexName, StringComparison.OrdinalIgnoreCase);
    }
}
