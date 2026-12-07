using System.ComponentModel.DataAnnotations;

namespace MIO2.Core.DTOs.GroupDTOs;

public record GroupStudentDto(
    [Required]
    int StudentId,
    [Required]
    string FullName,
    [Required]
    DateOnly JoinDate,
    // Group-scoped (P6-D08): distinct problems the student submitted to in this group's
    // contests that are not cancelled (archived ones included). Bank work and contests of
    // other groups are not counted; this is never the student's global total.
    [Required]
    int ProblemSolved
);