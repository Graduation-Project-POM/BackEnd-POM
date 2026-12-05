namespace MIO2.Core.DTOs.GroupDTOs;

public record GroupResponseDto(
    int Id,
    string Name,
    string? Description,
    DateOnly StartDate,
    int TrainerId,
    int StudentCount,
    string? TrainerName,
    string? TrainerEmail,
    string? TrainerSpecialization,
    bool IsArchived = false,
    DateTime? ArchivedAt = null
);