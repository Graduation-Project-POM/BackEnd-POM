using MIO.Core.Entities;

namespace MIO2.Core.Entities;

public class GroupStudent
{
    public int Id { get; set; }
    public int GroupId { get; set; }
    public Group Group { get; set; } = null!;

    public int StudentId { get; set; }
    public Student Student { get; set; } = null!;

    public DateOnly JoinDate { get; set; }   // set from TimeProvider (UTC date) by the service that creates it (BUG-20)
}