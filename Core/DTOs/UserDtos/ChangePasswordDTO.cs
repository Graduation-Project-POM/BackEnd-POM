using System.ComponentModel.DataAnnotations;

namespace MIO.Core.DTOs.UserDtos;

public class ChangePasswordDTO
{
    [Required]
    public string CurrentPassword { get; set; } = string.Empty;

    [Required]
    [MinLength(8, ErrorMessage = "The new password must be at least 8 characters long.")]
    [MaxLength(256)]
    public string NewPassword { get; set; } = string.Empty;
}
