using Microsoft.AspNetCore.Mvc;
using MIO.Core.DTOs;
using MIO.Core.DTOs.UserDtos;
using MIO.Core.Entities;

namespace MIO.Core.Interfaces
{
    public interface IUserService
    {
        Task<CreatedUserResult> CreateUser(CreateUserDTO userDTO);

        Task<CreatedUserResult> RegisterUser(CreateUserDTO userDTO);

        Task<IEnumerable<ApprovalResponseDTO>> GetApprovalsService();

        //Task<bool> IsUserExist(AuthenticationRequest request);

        Task<User?> GetUserService(AuthenticationRequest request);

         Task<UserResponseDTO?> GetUserByIDService(int UserId);

        

        Task<IEnumerable<UserResponseDTO>> GetUsersService();

        Task<User?> UpdateUserService(int id, AdminUpdateUserDTO userDTO);


        Task<User> DeleteUserService(int id);   // throws 404 when missing

        Task<UserResponseDTO?> GetCurrentUserService();
        Task<User?> UpdateCurrentUserService(UpdateUserDTO userDTO);
        Task ChangeOwnPasswordAsync(string currentPassword, string newPassword, Guid? keepSessionId);
        Task RequestOwnEmailChangeAsync(string? newEmail, string? currentPassword);

    }
}
