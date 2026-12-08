using System.ComponentModel.DataAnnotations;
using MIO.Core.Enums;

namespace MIO.Core.DTOs.UserDtos
{
    public class UpdateUserDTO
    {
            [Required]
            [MinLength(2)]
            [MaxLength(100)]
            public required string FirstName { get; set; }

            [MaxLength(100)]
            public string? MiddleName { get; set; }
            [Required]
            [MinLength(2)]
            [MaxLength(100)]
             public required string LastName { get; set; }
            [Required]
            [EmailAddress]
            [MaxLength(256)]
            public string Email { get; set; } = string.Empty;
            [Required]
            [MinLength(4)]  
            [MaxLength(64)]
            public required string UserName { get; set; }
            [Phone]
            [MaxLength(32)]
            public string? PhoneNumber { get; set; }
            public Gender? Gender { get; set; }

            [MaxLength(500)]
            // Default null (not ""), so an omitted value still fails the implicit [Required] check with 400, as before 7B.
            public string ProfileImageUrl { get; set; } = null!;

            [MaxLength(1000)]
            public string? Bio { get; set; }
    }
}
