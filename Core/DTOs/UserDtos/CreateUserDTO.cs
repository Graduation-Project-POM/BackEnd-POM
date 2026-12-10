using MIO.Core.Enums;
using System.ComponentModel.DataAnnotations;

namespace MIO.Core.DTOs.UserDtos
{
    public class CreateUserDTO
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
            [MinLength(4)]
            [MaxLength(64)]
            public string? UserName { get; set; }
            [Phone]
            [MaxLength(32)]
            public string? PhoneNumber { get; set; }
            public Gender? Gender { get; set; }

            [MaxLength(500)]
            public string ProfileImageUrl { get; set; } = null!;
            [RegularExpression(@"^[\s\S]{8,}$", ErrorMessage = "The field Password must be at least 8 characters.")]
             public string? Password { get; set; }
            [Required]
            [Range(1, 10)] 
             public required Role RoleID { get; set; }

             public bool? IsActive { get; set; }
    }

    
}
