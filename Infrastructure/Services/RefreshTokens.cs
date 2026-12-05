using System.Security.Cryptography;
using System.Text;

namespace MIO.Infrastructure.Services;

/// <summary>
/// Format of a session refresh token:
///
///     v2.{sessionId}.{generation}.{secret}.{signature}
///
///  - sessionId   the session the token belongs to;
///  - generation  which token of that session it is (1, 2, 3, …);
///  - secret      256 random bits;
///  - signature   HMAC-SHA256 over the three parts, with a key derived from the server's
///                signing key.
///
/// The signature lets the server tell a token it really issued from random text, without
/// keeping old tokens. That is what makes reuse detection reliable: a correctly signed
/// token whose generation is not the session's current one was rotated away earlier and
/// is being used again.
/// </summary>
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

    /// <summary>Null unless the text is a correctly signed session refresh token.</summary>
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

    /// <summary>True when the text looks like a session token (used to tell it from a legacy one).</summary>
    public static bool HasSessionFormat(string? token) =>
        token != null && token.StartsWith(Prefix + ".", StringComparison.Ordinal);

    private static string Sign(string signingKey, string payload)
    {
        // A separate key for this purpose, derived from the signing key, so a refresh-token
        // signature can never be mistaken for (or reused as) anything else.
        var key = HMACSHA256.HashData(Encoding.UTF8.GetBytes(signingKey), "pmo:refresh-token:v2"u8);
        return Base64Url(HMACSHA256.HashData(key, Encoding.ASCII.GetBytes(payload)));
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
