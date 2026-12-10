using System.ComponentModel.DataAnnotations;

namespace MIO.Core.DTOs.GroupDTOs;

public record UpdateGroupDto(
    [MaxLength(150)]
    string Name,
    [MaxLength(2000)]
    string? Description,
    // Admins only: reassigns the group to this trainer when set.
    int? TrainerId = null
);