using System.ComponentModel.DataAnnotations;

namespace MIO2.Core.DTOs.GroupDTOs;

public record CreateGroupDto(
    [Required]
    [MaxLength(150)]
    string Name,
    [MaxLength(2000)]
    string? Description,
    int TrainerId
);