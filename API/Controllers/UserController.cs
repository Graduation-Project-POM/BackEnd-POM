using MIO.API.Extensions;
using MIO.Core.Settings;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using MIO.Core.DTOs;
using MIO.Core.DTOs.UserDtos;
using MIO.Core.Entities;
using MIO.Core.Interfaces;
using MIO.Infrastructure.Services;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;

namespace MIO.API.Controllers
{
    [ApiController]
    [Route("[Controller]")]
    [Authorize]
    public class UserController(IUserService userServices,
                                MIO.Infrastructure.Services.AccountThrottle throttle) : ControllerBase
    {
        
        [HttpPost]
        [Route("")]
        [Authorize(Roles ="Admin")]
        public async Task<ActionResult> createUser(CreateUserDTO userDTO)
        {  
              var created=  await userServices.CreateUser(userDTO);
              
                return new OkObjectResult(new
                {
                    message = "User Created successfully",
                    userId = created.User!.Id,
                    // No password is ever returned. Without one in the request the user
                    // receives an activation link and chooses it; with one, a link to
                    // confirm the address, and the password must be changed at first sign-in.
                    activationEmailSent = created.ActivationLinkSent,
                    verificationEmailSent = !created.ActivationLinkSent
                });
        }

        [HttpPost("register")]
        [AllowAnonymous]
        [EnableRateLimiting(RateLimiterExtensions.RegistrationPolicy)]
        public async Task<IActionResult> Register(CreateUserDTO dto)
        {
            // Second, independent layer next to the per-address limit: the same e-mail
            // address (trimmed, case-insensitive) can only be tried a few times per hour.
            throttle.EnsureRegistrationAllowedForEmail(dto.Email);

            // One answer for every outcome that depends on the e-mail address or phone number
            // (OD-59): no user id, and no hint whether an account already existed.
            await userServices.RegisterUser(dto);
            return Ok(new
            {
                message = "If these details can be used, we have sent a confirmation link to the e-mail address. Please check your inbox."
            });
        }

        [HttpGet]
        [Route("")]
        [Authorize(Roles ="Admin")]
        public async Task<ActionResult<IEnumerable<UserResponseDTO>>> GetUsers()
        {
            var records = await userServices.GetUsersService();
            return Ok(records);
        }


        // Sign-up requests from every self-registering role (students and
        // trainers), pending and approved, for the admin Approvals page.
        [HttpGet("approvals")]
        [Authorize(Roles ="Admin")]
        public async Task<ActionResult<IEnumerable<ApprovalResponseDTO>>> GetApprovals()
        {
            return Ok(await userServices.GetApprovalsService());
        }

        [HttpGet("me")]
        [Authorize]
        public async Task<ActionResult> GetCurrentUser()
        {
            return Ok(await userServices.GetCurrentUserService());
        }

        [HttpPut("me")]
        [Authorize]
        public async Task<ActionResult> UpdateCurrentUser(UpdateUserDTO userDTO)
        {
            if (userDTO == null)
                return BadRequest("User data cannot be null");

            var updated = await userServices.UpdateCurrentUserService(userDTO);
            return Ok(new
            {
                message = "Profile updated successfully",
                userId = updated!.Id
            });
        }

        // OD-57: the signed-in user asks to change their own e-mail address (password required).
        // The current address stays in use until the link sent to the new one is opened.
        [HttpPost("me/email-change")]
        [Authorize]
        public async Task<ActionResult> RequestOwnEmailChange(MIO.Core.DTOs.EmailChangeRequest request)
        {
            var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
            var account = "user-id:" + userId;
            var address = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            throttle.EnsurePasswordCheckAllowed(account, address, countAttempt: false);
            try
            {
                await userServices.RequestOwnEmailChangeAsync(request?.NewEmail, request?.CurrentPassword);
            }
            catch (AppException ex) when (ex.ErrorCode == "INVALID_CREDENTIALS")
            {
                throttle.RecordFailedPassword(account, address);
                throw;
            }

            throttle.RecordSuccessfulPassword(account);
            return Ok(new { message = AccountLinkService.EmailChangeRequested });
        }

        // OD-57: an administrator starts the same change for an account in use. The account's
        // owner still has to confirm at the new address; nothing changes before that.
        [HttpPost("{id:int}/email-change")]
        [Authorize(Roles = "Admin")]
        public async Task<ActionResult> RequestEmailChange(int id, MIO.Core.DTOs.EmailChangeRequest request, [FromServices] AccountLinkService links)
        {
            await links.RequestEmailChangeAsync(id, request?.NewEmail);
            return Ok(new { message = AccountLinkService.EmailChangeRequested });
        }

        // An administrator sends the activation link again (for example after it expired).
        [HttpPost("{id:int}/send-activation")]
        [Authorize(Roles = "Admin")]
        public async Task<ActionResult> SendActivation(int id, [FromServices] AccountLinkService links)
        {
            await links.SendActivationByAdminAsync(id);
            return Ok(new { message = "Activation link sent." });
        }

        // The signed-in user changes their own password (current password required).
        [HttpPut("me/password")]
        [Authorize]
        public async Task<ActionResult> ChangeOwnPassword(MIO.Core.DTOs.UserDtos.ChangePasswordDTO dto)
        {
            var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
            var sessionId = Guid.TryParseExact(User.FindFirstValue(MIO.Infrastructure.Services.AuthService.SessionClaim), "N", out var sid)
                ? sid : (Guid?)null;

            // Guessing the current password is limited exactly like guessing it at sign-in.
            var account = "user-id:" + userId;
            var address = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            throttle.EnsurePasswordCheckAllowed(account, address, countAttempt: false);
            try
            {
                await userServices.ChangeOwnPasswordAsync(dto.CurrentPassword, dto.NewPassword, sessionId);
            }
            catch (AppException ex) when (ex.ErrorCode == "INVALID_CREDENTIALS")
            {
                throttle.RecordFailedPassword(account, address);
                throw;
            }

            throttle.RecordSuccessfulPassword(account);
            return Ok(new { message = "Password changed. Your other devices have been signed out." });
        }

        [HttpGet]
        [Route("{id}")]
        [Authorize(Roles ="Admin")]
        public async Task<ActionResult> GetUserById(int id)
        {
            var  user= await userServices.GetUserByIDService(id);
            return Ok(user);
        }

        [HttpPut]
        [Route("{id}")]
        [Authorize(Roles ="Admin")]
        public async Task<ActionResult> UpdateUser(int id, AdminUpdateUserDTO userDTO)
        {

            if (userDTO == null)
                return new BadRequestObjectResult("User data cannot be null");

            if (id <= 0)
                return new BadRequestObjectResult("Invalid user ID");

            
            var updatedUser = await userServices.UpdateUserService(id, userDTO);

                if (updatedUser == null)
                    return NotFound($"User with ID {id} not found");

                return new OkObjectResult(new
                {
                    message = "User updated successfully",
                    userId = updatedUser.Id
                });

        }

        [HttpDelete]
        [Route("{id}")]
        [Authorize(Roles ="Admin")]
        public async Task<ActionResult> DeleteUser(int id)
        {

            if (id <= 0)
                return new BadRequestObjectResult("Invalid user ID");

          
                var deletedUser = await userServices.DeleteUserService(id);

                return new OkObjectResult(new
                {
                    message = "User Deleted successfully",
                    userId = deletedUser.Id
                });
            

        }

    }



}
