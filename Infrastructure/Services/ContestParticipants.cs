using Microsoft.EntityFrameworkCore;

namespace MIO.Infrastructure.Services;

public static class ContestParticipants
{
    public static async Task<Dictionary<int, int>> CountByContestAsync(
        this AppDbContext db, IReadOnlyCollection<int> contestIds)
    {
        if (contestIds.Count == 0)
            return new Dictionary<int, int>();

        return await db.ProblemStudents
            .Where(ps => contestIds.Contains(ps.ContestId))
            .GroupBy(ps => ps.ContestId)
            .Select(g => new { ContestId = g.Key, Count = g.Select(x => x.StudentId).Distinct().Count() })
            .ToDictionaryAsync(x => x.ContestId, x => x.Count);
    }

    public static async Task<int> CountForContestAsync(this AppDbContext db, int contestId)
        => (await db.CountByContestAsync([contestId])).GetValueOrDefault(contestId);
}
