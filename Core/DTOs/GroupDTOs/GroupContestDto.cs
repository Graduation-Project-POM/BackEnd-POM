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
    // Distinct students who submitted to this contest (see ContestParticipants).
    int ParticipantCount = 0,
    // The contest's state (derived from the dates; Cancelled overrides them) and when it was cancelled.
    ContestStatus Status = ContestStatus.Upcoming,
    DateTime? CancelledAt = null
);