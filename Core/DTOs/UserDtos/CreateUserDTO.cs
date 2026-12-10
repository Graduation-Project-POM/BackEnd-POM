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
            // Optional: generated from the user's name when left empty.
            [MinLength(4)]
            [MaxLength(64)]
            public string? UserName { get; set; }
            [Phone]
            [MaxLength(32)]
            public string? PhoneNumber { get; set; }
            public Gender? Gender { get; set; }

            [MaxLength(500)]
            // Default null (not ""), so an omitted value still fails the implicit [Required] check with 400, as before 7B.
            public string ProfileImageUrl { get; set; } = null!;
            // Optional: a secure random password is generated when null or "".
            // RegularExpression skips empty values, so "" isn't rejected; any
            // password that is supplied still needs at least 8 characters.
            [RegularExpression(@"^[\s\S]{8,}$", ErrorMessage = "The field Password must be at least 8 characters.")]
             public string? Password { get; set; }
            [Required]
            [Range(1, 10)] 
             public required Role RoleID { get; set; }

             // Admin create only; defaults to active. Ignored by public sign-up.
             public bool? IsActive { get; set; }
    }

    
}
