using System.ComponentModel.DataAnnotations;

namespace MIO.Core.DTOs.GroupDTOs;

public record GroupStudentDto(
    [Required]
    int StudentId,
    [Required]
    string FullName,
    [Required]
    DateOnly JoinDate,
    [Required]
    int ProblemSolved
);