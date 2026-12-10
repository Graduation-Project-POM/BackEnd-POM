using MIO2.Core.Entities;

namespace MIO.Core.Entities;

public class Group
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public DateOnly StartDate { get; set; }   // set from TimeProvider (UTC date) by the service that creates it (BUG-20)

    public int? TrainerId { get; set; }

    // An archived group is closed: it keeps its members, trainer, contests and every
    // result, but it is left out of the default lists and nothing can be added to it.
    // Used for groups whose contests have history, which can never be deleted.
    public bool IsArchived { get; set; }
    public DateTime? ArchivedAt { get; set; }
    public Trainer? Trainer { get; set; }

    public ICollection<GroupStudent> GroupStudents { get; set; } = [];
    public ICollection<GroupContest> GroupContests { get; set; } = [];
}