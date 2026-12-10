using System.ComponentModel.DataAnnotations;
using MIO.Core.Enums;

namespace MIO.Core.DTOs.GroupDTOs;

public record GroupContestDto(
    [Required]
    int ContestId,
    string Title,
    DateOnly AddDate,
    DateTime StartAt,
    DateTime EndAt,
    int ParticipantCount = 0,
    ContestStatus Status = ContestStatus.Upcoming,
    DateTime? CancelledAt = null
);