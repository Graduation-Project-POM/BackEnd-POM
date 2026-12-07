using System.ComponentModel.DataAnnotations;

namespace MIO2.Core.DTOs.GroupDTOs;

public record UpdateGroupDto(
    [MaxLength(150)]
    string Name,
    [MaxLength(2000)]
    string? Description,
    // Admins only: reassigns the group to this trainer when set.
    int? TrainerId = null
);