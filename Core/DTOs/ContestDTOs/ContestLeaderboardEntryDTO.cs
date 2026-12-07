namespace MIO.Core.DTOs.ContestDTOs;

public class ContestLeaderboardEntryDTO
{
    public int Rank { get; set; }
    public int StudentId { get; set; }
    public string StudentName { get; set; } = string.Empty;
    public int Score { get; set; }
    /// <summary>
    /// True when the contest was cancelled: the row is a read-only historical result that
    /// counts in no global statistic (P6-D13).
    /// </summary>
    public bool ContestCancelled { get; set; }
}
