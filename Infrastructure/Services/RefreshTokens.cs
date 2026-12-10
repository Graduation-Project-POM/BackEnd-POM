using System.Security.Cryptography;
using System.Text;

namespace MIO.Infrastructure.Services;

public static class RefreshTokens
{
    public const string Prefix = "v2";

    public sealed record Parsed(Guid SessionId, int Generation);

    public static string Create(string signingKey, Guid sessionId, int generation)
    {
        var secret = Base64Url(RandomNumberGenerator.GetBytes(32));
        var payload = $"{Prefix}.{sessionId:N}.{generation}.{secret}";
        return $"{payload}.{Sign(signingKey, payload)}";
    }

    public static Parsed? TryParse(string signingKey, string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 512) return null;

        var parts = token.Split('.');
        if (parts.Length != 5 || parts[0] != Prefix) return null;
        if (!Guid.TryParseExact(parts[1], "N", out var sessionId)) return null;
        if (!int.TryParse(parts[2], out var generation) || generation < 1) return null;

        var payload = string.Join('.', parts[0], parts[1], parts[2], parts[3]);
        var expected = Encoding.ASCII.GetBytes(Sign(signingKey, payload));
        var actual = Encoding.ASCII.GetBytes(parts[4]);
        return CryptographicOperations.FixedTimeEquals(expected, actual)
            ? new Parsed(sessionId, generation)
            : null;
    }

    public static bool HasSessionFormat(string? token) =>
        token != null && token.StartsWith(Prefix + ".", StringComparison.Ordinal);

    private static string Sign(string signingKey, string payload)
    {
        var key = HMACSHA256.HashData(Encoding.UTF8.GetBytes(signingKey), "pmo:refresh-token:v2"u8);
        return Base64Url(HMACSHA256.HashData(key, Encoding.ASCII.GetBytes(payload)));
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
