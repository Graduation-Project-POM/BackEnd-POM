using MIO.Core.Settings;
using MIO.Core.DTOs;
using MIO.Core.Entities;

namespace MIO2.Core.Interfaces;

public interface IAuthService
{
    Task<AuthResponseDTO> CreateToken(JwtOptions jwtOptions, User user, string? userAgent = null);
    Task<AuthResponseDTO> Refresh(JwtOptions jwtOptions, RefreshRequest request, string? userAgent = null);
    Task<bool> LogOut(JwtOptions jwtOptions, LogoutRequest? request, int userId, Guid? sessionId);
    Task<int> LogOutAll(int userId);
    Task<IReadOnlyList<SessionDto>> GetSessions(int userId, Guid? currentSessionId);
    Task RevokeSession(int userId, Guid sessionId);
}