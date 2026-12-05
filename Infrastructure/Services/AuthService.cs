using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.IdentityModel.Tokens;
using MIO.Core.Settings;
using MIO.Core.DTOs;
using MIO.Core.Entities;
using MIO.Infrastructure;
using MIO.Infrastructure.Services;
using MIO2.Core.Interfaces;
using Org.BouncyCastle.Crypto.Generators;

namespace MIO2.Infrastructure.Services;

public class AuthService :IAuthService
{
    private readonly AppDbContext _dbContext;
  

    private readonly TimeProvider _time;

    public AuthService(AppDbContext dbContext, TimeProvider timeProvider)
    {
        _dbContext=dbContext;
        _time = timeProvider;
    }
    
    public async Task<AuthResponseDTO> CreateToken(JwtOptions jwtOptions,User user)
    {
        // Callers verify the password first, so this doesn't reveal which accounts exist.
        if (!user.IsActive)
            throw new AppException("ACCOUNT_INACTIVE", "Your account has been deactivated", StatusCodes.Status403Forbidden);

        var expires = _time.GetUtcNow().UtcDateTime.AddMinutes(jwtOptions.lifetime);


        var accessToken = GenerateAccessToken(jwtOptions, user);


        var refreshToken = GenerateRefreshToken();

        user.RefreshTokenHash = Security.HashRefreshToken(refreshToken);
        user.RefreshTokenExpiresAt = _time.GetUtcNow().UtcDateTime.AddDays(7);
        user.RefreshTokenRevokedAt = null;
        await _dbContext.SaveChangesAsync();

        var trainerId = await _dbContext.Trainers
            .Where(t => t.UserId == user.Id)
            .Select(t => (int?)t.Id)
            .FirstOrDefaultAsync();

        return new AuthResponseDTO
        {
            AccessToken = accessToken,
            RefreshToken = refreshToken,
            ExpiresAt = expires,
            UserId = user.Id,
            UserName = user.UserName,
            Role = user.RoleID.ToString(),
            TrainerId = trainerId
        };
    }
    
    // Identified by the refresh token alone, so it works after the access token
    // has expired. Each call issues a new 7-day refresh token, so the session
    // slides forward for as long as the user keeps using the app.
    public async Task<AuthResponseDTO> Refresh(JwtOptions jwtOptions,RefreshRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.RefreshToken))
            throw new AppException("Invalid refresh token", StatusCodes.Status401Unauthorized);

        var incomingHash = Security.HashRefreshToken(request.RefreshToken);
        var user = await _dbContext.Users
            .FirstOrDefaultAsync(u => u.RefreshTokenHash == incomingHash);
    
        if (user == null)
            throw new AppException("Invalid refresh token", StatusCodes.Status401Unauthorized);

        // Deactivated, no longer accepted or incomplete since login: stop renewing.
        var denial = await AccountAccess.DenialAsync(_dbContext, user, StatusCodes.Status401Unauthorized);
        if (denial != null)
            throw denial;
    
        if (user.RefreshTokenRevokedAt != null)
            throw new AppException("Refresh token has been revoked",StatusCodes.Status401Unauthorized);
    
        if (user.RefreshTokenExpiresAt == null || user.RefreshTokenExpiresAt <= _time.GetUtcNow().UtcDateTime)
            throw new AppException("Refresh token has expired",StatusCodes.Status401Unauthorized);
    
        // Rotate refresh token
        var newRefreshToken = GenerateRefreshToken();
        user.RefreshTokenHash = Security.HashRefreshToken(newRefreshToken);
        user.RefreshTokenExpiresAt = _time.GetUtcNow().UtcDateTime.AddDays(7);
        user.RefreshTokenRevokedAt = null;

        await _dbContext.SaveChangesAsync();

        var newAccessToken = GenerateAccessToken(jwtOptions, user);
    
        return new AuthResponseDTO
        {
            AccessToken = newAccessToken,
            RefreshToken = newRefreshToken
        };
    }

    public async Task<bool> LogOut(LogoutRequest request,int userId)
    {
        var user = await _dbContext.Users
            .FirstOrDefaultAsync(u => u.Id == userId);
        
        
        if (user == null )
            throw new AppException("Invalid refresh token", StatusCodes.Status401Unauthorized);
        
        
        var incomingHash = Security.HashRefreshToken(request.RefreshToken);
        if (incomingHash != user.RefreshTokenHash)
            throw new AppException("Invalid refresh token", StatusCodes.Status401Unauthorized);
        
        if (user.RefreshTokenRevokedAt != null)
            return false;
        
        user.RefreshTokenRevokedAt = _time.GetUtcNow().UtcDateTime;
        await _dbContext.SaveChangesAsync();
        return true;
        
    }
    
    private static string GenerateRefreshToken()
    {
        var bytes = new byte[64];
        using var rng = RandomNumberGenerator.Create();
        rng.GetBytes(bytes);
        return Convert.ToBase64String(bytes);
    }
    
    
    private string GenerateAccessToken(JwtOptions jwtOptions, User user)
    {
        var expires = _time.GetUtcNow().UtcDateTime.AddMinutes(jwtOptions.lifetime);

        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new Claim(ClaimTypes.Name, user.UserName),
            new Claim(ClaimTypes.Role, user.RoleID.ToString())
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