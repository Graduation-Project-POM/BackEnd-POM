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
                    activationEmailSent = created.ActivationLinkSent,
                    verificationEmailSent = !created.ActivationLinkSent
                });
        }

        [HttpPost("register")]
        [AllowAnonymous]
        [EnableRateLimiting(RateLimiterExtensions.RegistrationPolicy)]
        public async Task<IActionResult> Register(CreateUserDTO dto)
        {
            throttle.EnsureRegistrationAllowedForEmail(dto.Email);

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

        [HttpPost("{id:int}/email-change")]
        [Authorize(Roles = "Admin")]
        public async Task<ActionResult> RequestEmailChange(int id, MIO.Core.DTOs.EmailChangeRequest request, [FromServices] AccountLinkService links)
        {
            await links.RequestEmailChangeAsync(id, request?.NewEmail);
            return Ok(new { message = AccountLinkService.EmailChangeRequested });
        }

        [HttpPost("{id:int}/send-activation")]
        [Authorize(Roles = "Admin")]
        public async Task<ActionResult> SendActivation(int id, [FromServices] AccountLinkService links)
        {
            await links.SendActivationByAdminAsync(id);
            return Ok(new { message = "Activation link sent." });
        }

        [HttpPut("me/password")]
        [Authorize]
        public async Task<ActionResult> ChangeOwnPassword(MIO.Core.DTOs.UserDtos.ChangePasswordDTO dto)
        {
            var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
            var sessionId = Guid.TryParseExact(User.FindFirstValue(MIO.Infrastructure.Services.AuthService.SessionClaim), "N", out var sid)
                ? sid : (Guid?)null;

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
