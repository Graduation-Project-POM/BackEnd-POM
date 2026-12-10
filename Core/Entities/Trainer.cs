using System.ComponentModel.DataAnnotations.Schema;
using MIO2.Core.Entities;

namespace MIO.Core.Entities
{
    public class Trainer
    {
        public int Id { get; set; }

        public required string Specialization { get; set; }
        public bool IsAccepted { get; set; } = true;
        public int UserId { get; set; }
        public User User { get; set; } = null!;

        public ICollection<Contest> Contests { get; set; } = [];
    }
}
