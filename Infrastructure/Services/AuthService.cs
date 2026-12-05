using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using MIO.Core.Settings;
using MIO.Core.DTOs;
using MIO.Core.Entities;
using MIO.Infrastructure;
using MIO.Infrastructure.Services;
using MIO2.Core.Interfaces;

namespace MIO2.Infrastructure.Services;

/// <summary>
/// Sign-in, token renewal and sign-out, built on independent device sessions
/// (see SESSION_SECURITY_DESIGN.md).
///
///  - Every sign-in creates its own session; other sessions of the user are not touched.
///  - A refresh token is valid once. Renewal replaces it and moves the session's expiry
///    forward (sliding window). Nothing but a successful renewal extends a session.
///  - Using a refresh token that was already replaced ends that one session.
///  - Access tokens name their session, so ending a session stops its access tokens on
///    the next request.
/// </summary>
public class AuthService : IAuthService
{
    public const string SessionClaim = "sid";
    public const int RefreshLifetimeDays = 7;
    private const int KeepEndedSessionsDays = 30;

    private readonly AppDbContext _dbContext;
    private readonly TimeProvider _time;
    private readonly ILogger<AuthService> _logger;

    public AuthService(AppDbContext dbContext, TimeProvider timeProvider, ILogger<AuthService> logger)
    {
        _dbContext = dbContext;
        _time = timeProvider;
        _logger = logger;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    // ── Sign-in ──────────────────────────────────────────────────────────────

    public async Task<AuthResponseDTO> CreateToken(JwtOptions jwtOptions, User user, string? userAgent = null)
    {
        // Callers verify the password first, so this doesn't reveal which accounts exist.
        if (!user.IsActive)
            throw new AppException(AccountAccess.Inactive, "Your account has been deactivated", StatusCodes.Status403Forbidden);

        var now = Now;

        // Housekeeping for this user only: sessions that ended more than a month ago.
        var cutoff = now.AddDays(-KeepEndedSessionsDays);
        await _dbContext.UserSessions
            .Where(s => s.UserId == user.Id && (s.ExpiresAt < cutoff || (s.RevokedAt != null && s.RevokedAt < cutoff)))
            .ExecuteDeleteAsync();

        var (session, refreshToken) = await StartSessionAsync(jwtOptions, user.Id, userAgent, now);

        var trainerId = await _dbContext.Trainers
            .Where(t => t.UserId == user.Id)
            .Select(t => (int?)t.Id)
            .FirstOrDefaultAsync();

        return new AuthResponseDTO
        {
            AccessToken = GenerateAccessToken(jwtOptions, user, session.Id),
            RefreshToken = refreshToken,
            ExpiresAt = now.AddMinutes(jwtOptions.lifetime),
            UserId = user.Id,
            UserName = user.UserName,
            Role = user.RoleID.ToString(),
            TrainerId = trainerId,
            MustChangePassword = user.MustChangePassword
        };
    }

    private async Task<(UserSession Session, string RefreshToken)> StartSessionAsync(
        JwtOptions jwtOptions, int userId, string? userAgent, DateTime now)
    {
        var session = new UserSession
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            Generation = 1,
            CreatedAt = now,
            LastUsedAt = now,
            ExpiresAt = now.AddDays(RefreshLifetimeDays),
            DeviceLabel = DeviceLabels.FromUserAgent(userAgent),
        };
        var refreshToken = RefreshTokens.Create(jwtOptions.signingkey, session.Id, session.Generation);
        session.RefreshTokenHash = Security.HashRefreshToken(refreshToken);

        _dbContext.UserSessions.Add(session);
        await _dbContext.SaveChangesAsync();
        return (session, refreshToken);
    }

    // ── Renewal ──────────────────────────────────────────────────────────────

    // Identified by the refresh token alone, so it works after the access token has expired.
    public async Task<AuthResponseDTO> Refresh(JwtOptions jwtOptions, RefreshRequest request, string? userAgent = null)
    {
        var token = request?.RefreshToken;
        if (string.IsNullOrWhiteSpace(token))
            throw InvalidRefreshToken();

        if (!RefreshTokens.HasSessionFormat(token))
            return await UpgradeLegacyRefreshTokenAsync(jwtOptions, token, userAgent);

        var parsed = RefreshTokens.TryParse(jwtOptions.signingkey, token) ?? throw InvalidRefreshToken();
        var now = Now;

        var session = await _dbContext.UserSessions
            .AsNoTracking()
            .Include(s => s.User)
            .FirstOrDefaultAsync(s => s.Id == parsed.SessionId);
        if (session == null)
            throw InvalidRefreshToken();

        if (session.RevokedAt != null)
            throw new AppException("SESSION_REVOKED", "This session has been signed out. Please sign in again.", StatusCodes.Status401Unauthorized);

        if (session.ExpiresAt <= now)
            throw new AppException("SESSION_EXPIRED", "This session has expired. Please sign in again.", StatusCodes.Status401Unauthorized);

        // A genuine token of this session that is not the current one was replaced
        // earlier and is being used again.
        if (parsed.Generation != session.Generation)
            throw await EndSessionAfterReuseAsync(session, now);

        if (Security.HashRefreshToken(token) != session.RefreshTokenHash)
            throw InvalidRefreshToken();

        // Deactivated, no longer accepted or incomplete since sign-in: stop renewing.
        var denial = await AccountAccess.DenialAsync(_dbContext, session.User, StatusCodes.Status401Unauthorized);
        if (denial != null)
            throw denial;

        // Replace the token in one conditional statement. Of several requests that present
        // the same token at the same moment exactly one succeeds here.
        var nextGeneration = session.Generation + 1;
        var newRefreshToken = RefreshTokens.Create(jwtOptions.signingkey, session.Id, nextGeneration);
        var newHash = Security.HashRefreshToken(newRefreshToken);
        var newExpiry = now.AddDays(RefreshLifetimeDays);

        var rotated = await _dbContext.UserSessions
            .Where(s => s.Id == session.Id && s.Generation == session.Generation && s.RevokedAt == null)
            .ExecuteUpdateAsync(u => u
                .SetProperty(s => s.RefreshTokenHash, newHash)
                .SetProperty(s => s.Generation, nextGeneration)
                .SetProperty(s => s.LastUsedAt, now)
                .SetProperty(s => s.ExpiresAt, newExpiry));

        // Another request used this same token first: for the server that is the token
        // being used twice.
        if (rotated == 0)
            throw await EndSessionAfterReuseAsync(session, now);

        return new AuthResponseDTO
        {
            AccessToken = GenerateAccessToken(jwtOptions, session.User, session.Id),
            RefreshToken = newRefreshToken
        };
    }

    private async Task<AppException> EndSessionAfterReuseAsync(UserSession session, DateTime now)
    {
        var ended = await _dbContext.UserSessions
            .Where(s => s.Id == session.Id && s.RevokedAt == null)
            .ExecuteUpdateAsync(u => u
                .SetProperty(s => s.RevokedAt, now)
                .SetProperty(s => s.RevokedReason, SessionRevocationReason.ReuseDetected));

        // Security event. Identifiers only; never a token or a hash.
        if (ended > 0)
            _logger.LogWarning(
                "Refresh token reuse detected. Session {SessionId} of user {UserId} was ended; the user's other sessions are unaffected.",
                session.Id, session.UserId);

        return new AppException(
            "REFRESH_TOKEN_REUSED",
            "This session was ended for your security. Please sign in again.",
            StatusCodes.Status401Unauthorized);
    }

    /// <summary>
    /// A refresh token issued before device sessions existed (stored on the user row) is
    /// accepted exactly once and exchanged for a session, so nobody is signed out by the upgrade.
    /// </summary>
    private async Task<AuthResponseDTO> UpgradeLegacyRefreshTokenAsync(JwtOptions jwtOptions, string token, string? userAgent)
    {
        var incomingHash = Security.HashRefreshToken(token);
        var user = await _dbContext.Users.AsNoTracking().FirstOrDefaultAsync(u => u.RefreshTokenHash == incomingHash);
        if (user == null)
            throw InvalidRefreshToken();

        var denial = await AccountAccess.DenialAsync(_dbContext, user, StatusCodes.Status401Unauthorized);
        if (denial != null)
            throw denial;

        var now = Now;
        if (user.RefreshTokenRevokedAt != null)
            throw new AppException("Refresh token has been revoked", StatusCodes.Status401Unauthorized);
        if (user.RefreshTokenExpiresAt == null || user.RefreshTokenExpiresAt <= now)
            throw new AppException("Refresh token has expired", StatusCodes.Status401Unauthorized);

        await using var transaction = await _dbContext.Database.BeginTransactionAsync();

        // Consume the legacy token; only one request can do this.
        var consumed = await _dbContext.Users
            .Where(u => u.Id == user.Id && u.RefreshTokenHash == incomingHash && u.RefreshTokenRevokedAt == null)
            .ExecuteUpdateAsync(u => u
                .SetProperty(x => x.RefreshTokenHash, (string?)null)
                .SetProperty(x => x.RefreshTokenExpiresAt, (DateTime?)null));
        if (consumed == 0)
            throw InvalidRefreshToken();

        var (session, refreshToken) = await StartSessionAsync(jwtOptions, user.Id, userAgent, now);
        await transaction.CommitAsync();

        return new AuthResponseDTO
        {
            AccessToken = GenerateAccessToken(jwtOptions, user, session.Id),
            RefreshToken = refreshToken
        };
    }

    // ── Sign-out and session management ──────────────────────────────────────

    /// <summary>
    /// Ends the session the request was made with. If a refresh token is sent as well it
    /// has to belong to that same session.
    /// </summary>
    public async Task<bool> LogOut(JwtOptions jwtOptions, LogoutRequest? request, int userId, Guid? sessionId)
    {
        if (sessionId == null)
            throw InvalidRefreshToken();

        if (!string.IsNullOrWhiteSpace(request?.RefreshToken))
        {
            var parsed = RefreshTokens.TryParse(jwtOptions.signingkey, request.RefreshToken);
            if (parsed == null || parsed.SessionId != sessionId)
                throw InvalidRefreshToken();
        }

        return await RevokeAsync(userId, sessionId.Value, SessionRevocationReason.Logout) > 0;
    }

    public Task<int> LogOutAll(int userId) =>
        SessionRevocation.RevokeAllAsync(_dbContext, userId, SessionRevocationReason.LogoutAll, Now);

    public async Task<IReadOnlyList<SessionDto>> GetSessions(int userId, Guid? currentSessionId)
    {
        var now = Now;
        return await _dbContext.UserSessions
            .AsNoTracking()
            .Where(s => s.UserId == userId && s.RevokedAt == null && s.ExpiresAt > now)
            .OrderByDescending(s => s.LastUsedAt)
            .Select(s => new SessionDto
            {
                Id = s.Id,
                DeviceLabel = s.DeviceLabel,
                CreatedAt = s.CreatedAt,
                LastUsedAt = s.LastUsedAt,
                ExpiresAt = s.ExpiresAt,
                IsCurrent = s.Id == currentSessionId
            })
            .ToListAsync();
    }

    /// <summary>Ends one of the caller's own sessions. Someone else's session id is "not found".</summary>
    public async Task RevokeSession(int userId, Guid sessionId)
    {
        var exists = await _dbContext.UserSessions.AnyAsync(s => s.Id == sessionId && s.UserId == userId);
        if (!exists)
            throw new AppException("SESSION_NOT_FOUND", "Session not found", StatusCodes.Status404NotFound);

        await RevokeAsync(userId, sessionId, SessionRevocationReason.RevokedByUser);
    }

    private Task<int> RevokeAsync(int userId, Guid sessionId, string reason)
    {
        var now = Now;
        return _dbContext.UserSessions
            .Where(s => s.Id == sessionId && s.UserId == userId && s.RevokedAt == null)
            .ExecuteUpdateAsync(u => u
                .SetProperty(s => s.RevokedAt, now)
                .SetProperty(s => s.RevokedReason, reason));
    }

    private static AppException InvalidRefreshToken() =>
        new("Invalid refresh token", StatusCodes.Status401Unauthorized);

    // ── Access token ─────────────────────────────────────────────────────────

    private string GenerateAccessToken(JwtOptions jwtOptions, User user, Guid sessionId)
    {
        var expires = Now.AddMinutes(jwtOptions.lifetime);

        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new Claim(ClaimTypes.Name, user.UserName),
            new Claim(ClaimTypes.Role, user.RoleID.ToString()),
            new Claim(SessionClaim, sessionId.ToString("N"))
        };

        var token = new JwtSecurityToken(
            issuer: jwtOptions.Issuer,
            audience: jwtOptions.Audience,
            claims: claims,
            expires: expires,
            signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtOptions.signingkey)),
                SecurityAlgorithms.HmacSha256)
        );

        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}

/// <summary>Ending all sessions of a user; shared by sign-out-everywhere and account changes.</summary>
public static class SessionRevocation
{
    /// <summary>
    /// Ends every active session of the user (optionally keeping one) and disables a
    /// refresh token from before device sessions. Returns the number of sessions ended.
    /// Takes part in the caller's transaction if there is one.
    /// </summary>
    public static async Task<int> RevokeAllAsync(
        AppDbContext db, int userId, string reason, DateTime now, Guid? exceptSessionId = null)
    {
        await db.Users
            .Where(u => u.Id == userId && u.RefreshTokenHash != null && u.RefreshTokenRevokedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.RefreshTokenRevokedAt, (DateTime?)now));

        return await db.UserSessions
            .Where(s => s.UserId == userId && s.RevokedAt == null && (exceptSessionId == null || s.Id != exceptSessionId))
            .ExecuteUpdateAsync(u => u
                .SetProperty(s => s.RevokedAt, now)
                .SetProperty(s => s.RevokedReason, reason));
    }
}

/// <summary>
/// A coarse label so a user can recognise their sessions ("Chrome on Windows"). Derived
/// from the User-Agent header; the header itself, the IP address and any other
/// identifying detail are not kept.
/// </summary>
public static class DeviceLabels
{
    public static string FromUserAgent(string? userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent)) return "Unknown device";

        var browser =
            userAgent.Contains("Edg/", StringComparison.Ordinal) ? "Edge" :
            userAgent.Contains("OPR/", StringComparison.Ordinal) ? "Opera" :
            userAgent.Contains("Firefox/", StringComparison.Ordinal) ? "Firefox" :
            userAgent.Contains("Chrome/", StringComparison.Ordinal) ? "Chrome" :
            userAgent.Contains("Safari/", StringComparison.Ordinal) ? "Safari" :
            "Browser";

        var system =
            userAgent.Contains("Android", StringComparison.Ordinal) ? "Android" :
            userAgent.Contains("iPhone", StringComparison.Ordinal) || userAgent.Contains("iPad", StringComparison.Ordinal) ? "iOS" :
            userAgent.Contains("Windows", StringComparison.Ordinal) ? "Windows" :
            userAgent.Contains("Mac OS", StringComparison.Ordinal) ? "macOS" :
            userAgent.Contains("Linux", StringComparison.Ordinal) ? "Linux" :
            "unknown system";

        return $"{browser} on {system}";
    }
}
