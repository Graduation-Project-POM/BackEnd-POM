using MIO.API.Extensions;
using MIO.Core.Settings;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MIO.Core.DTOs;
using MIO.Core.Interfaces;
using MIO.Infrastructure.Services;

namespace MIO.API.Controllers;
[ApiController]
[Route("[Controller]")]
[Authorize]
public class AuthController(JwtOptions jwtOptions,IUserService userServices, IAuthService authService,
                            MIO.Infrastructure.Services.AccountThrottle throttle) : ControllerBase
{
    private int CurrentUserId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    private Guid? CurrentSessionId =>
        Guid.TryParseExact(User.FindFirstValue(AuthService.SessionClaim), "N", out var id) ? id : null;

    private string? UserAgent => Request.Headers.UserAgent.ToString();

    [HttpPost]
    [Route("auth")]
    [EnableRateLimiting("AuthLimiter")]
    [AllowAnonymous]
    public async Task<ActionResult<AuthResponseDTO>>AuthenticateUser([FromBody]AuthenticationRequest? request)
    {
        if (request == null ||
            string.IsNullOrWhiteSpace(request.UserName) ||
            string.IsNullOrWhiteSpace(request.Password))
        {
            return BadRequest("Please enter your login data");
        }

        // Limits are keyed on what was typed (trimmed, case-insensitive) and on the client
        // address, and are checked before any password hashing.
        var account = MIO.Infrastructure.Services.Identifiers.Login(request.UserName);
        var address = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        throttle.EnsurePasswordCheckAllowed(account, address, countAttempt: true);

        MIO.Core.Entities.User? user;
        try
        {
            user = await userServices.GetUserService(request);
        }
        catch (AppException ex) when (ex.ErrorCode == "INVALID_CREDENTIALS")
        {
            throttle.RecordFailedPassword(account, address);
            throw;
        }
        catch (AppException)
        {
            // The password was right; the account is pending, deactivated or incomplete.
            throttle.RecordSuccessfulPassword(account);
            throw;
        }

        if (user ==null)
            throw new AppException("INVALID_CREDENTIALS", MIO.Infrastructure.Services.UserServices.SignInFailedMessage, StatusCodes.Status401Unauthorized);

        throttle.RecordSuccessfulPassword(account);

        var accessToken = await authService.CreateToken(jwtOptions, user, UserAgent);
        return Ok(accessToken);

    }

    [HttpPost("refresh")]
    [EnableRateLimiting(RateLimiterExtensions.RefreshPolicy)]
    // Anonymous on purpose: it's called once the access token has expired. The
    // refresh token itself is the credential.
    [AllowAnonymous]
    public async Task<IActionResult> Refresh([FromBody] RefreshRequest request)
    {
        var refreshedToken = await authService.Refresh(jwtOptions, request, UserAgent);
        return Ok(refreshedToken);
    }

    // ── E-mailed account links ───────────────────────────────────────────────
    // All anonymous. Requests for a link always get the same answer, whether or not an
    // account exists; a link that cannot be used always gets the same error.

    private const string LinkRequested = "If this address belongs to an account that needs it, a message has been sent.";

    [HttpPost("verify-email")]
    [AllowAnonymous]
    [EnableRateLimiting("AuthLimiter")]
    public async Task<IActionResult> VerifyEmail([FromBody] LinkTokenRequest request, [FromServices] MIO.Infrastructure.Services.AccountLinkService links)
    {
        var alreadyConfirmed = await links.VerifyEmailAsync(request?.Token);
        return Ok(new
        {
            message = alreadyConfirmed ? "Your e-mail address is already confirmed." : "Your e-mail address has been confirmed.",
            alreadyConfirmed,
        });
    }

    /// <summary>What the page of an e-mailed link should show. Uses nothing up.</summary>
    [HttpPost("link-status")]
    [AllowAnonymous]
    [EnableRateLimiting("AuthLimiter")]
    public async Task<IActionResult> LinkStatus([FromBody] LinkStatusRequest request, [FromServices] MIO.Infrastructure.Services.AccountLinkService links)
    {
        return Ok(new { state = await links.LinkStatusAsync(request?.Token, request?.Kind) });
    }

    [HttpPost("resend-verification")]
    [AllowAnonymous]
    [EnableRateLimiting("AuthLimiter")]
    public async Task<IActionResult> ResendVerification([FromBody] EmailRequest request, [FromServices] MIO.Infrastructure.Services.AccountLinkService links)
    {
        await links.ResendForEmailAsync(request?.Email);
        return Ok(new { message = LinkRequested });
    }

    [HttpPost("activate")]
    [AllowAnonymous]
    [EnableRateLimiting("AuthLimiter")]
    public async Task<IActionResult> Activate([FromBody] LinkPasswordRequest request, [FromServices] MIO.Infrastructure.Services.AccountLinkService links)
    {
        await links.ActivateAsync(request?.Token, request?.NewPassword);
        return Ok(new { message = "Your account is activated. You can sign in now." });
    }

    // OD-57, step 2: the owner of the new address opens the link. The address is replaced,
    // every session of the account ends, and the user signs in again.
    [HttpPost("confirm-email-change")]
    [AllowAnonymous]
    [EnableRateLimiting("AuthLimiter")]
    public async Task<IActionResult> ConfirmEmailChange([FromBody] LinkTokenRequest request, [FromServices] MIO.Infrastructure.Services.AccountLinkService links)
    {
        await links.ConfirmEmailChangeAsync(request?.Token);
        return Ok(new { message = "Your e-mail address has been changed. Please sign in again." });
    }

    [HttpPost("forgot-password")]
    [AllowAnonymous]
    [EnableRateLimiting("AuthLimiter")]
    public async Task<IActionResult> ForgotPassword([FromBody] EmailRequest request, [FromServices] MIO.Infrastructure.Services.AccountLinkService links)
    {
        await links.RequestPasswordResetAsync(request?.Email);
        return Ok(new { message = LinkRequested });
    }

    [HttpPost("reset-password")]
    [AllowAnonymous]
    [EnableRateLimiting("AuthLimiter")]
    public async Task<IActionResult> ResetPassword([FromBody] LinkPasswordRequest request, [FromServices] MIO.Infrastructure.Services.AccountLinkService links)
    {
        await links.ResetPasswordAsync(request?.Token, request?.NewPassword);
        return Ok(new { message = "Your password has been changed. Please sign in." });
    }

    // Ends the session this request was made with. Other devices stay signed in.
    [HttpPost("logout")]
    public async Task<IActionResult> Logout([FromBody] LogoutRequest? request)
    {
        if (await authService.LogOut(jwtOptions, request, CurrentUserId, CurrentSessionId))
            return Ok("Logged out successfully");
        else
        {
            return Ok();
        }
    }

    // Ends every session of the caller, on all devices, including this one.
    [HttpPost("logout-all")]
    public async Task<IActionResult> LogoutAll()
    {
        var ended = await authService.LogOutAll(CurrentUserId);
        return Ok(new { message = "Signed out on all devices", sessionsEnded = ended });
    }

    // The caller's own active sessions.
    [HttpGet("sessions")]
    public async Task<ActionResult<IReadOnlyList<SessionDto>>> GetSessions() =>
        Ok(await authService.GetSessions(CurrentUserId, CurrentSessionId));

    // Ends one of the caller's own sessions (for example a lost phone).
    [HttpDelete("sessions/{sessionId:guid}")]
    public async Task<IActionResult> RevokeSession(Guid sessionId)
    {
        await authService.RevokeSession(CurrentUserId, sessionId);
        return NoContent();
    }
}
