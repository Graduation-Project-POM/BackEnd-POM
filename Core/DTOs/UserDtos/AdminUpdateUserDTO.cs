using System.ComponentModel.DataAnnotations;
using MIO.Core.Enums;

namespace MIO.Core.DTOs.UserDtos
{
    public class AdminUpdateUserDTO : UpdateUserDTO
    {
            [MinLength(8)]
            public string? NewPassword { get; set; }

            [Range(1, 10)]
            public Role? RoleID { get; set; }

            public bool? IsActive { get; set; }
    }
}
