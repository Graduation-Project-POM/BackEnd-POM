using MIO.Core.Entities;
using MIO.Core.Enums;

namespace MIO2.Core.Entities
{
    public class Gallery
    {
        public int Id { get; set; }
        public required string FileKey { get; set; } 
        public string? Title { get; set; }
        
        public MediaCategory Category { get; set; }
        
        public long? Size { get; set; }
        public char Type { get; set; }
        public string? Description { get; set; }
        /// <summary>Live relationship to the administrator who added the item (FK, NO ACTION).
        /// Cleared — never transferred or restored — when that account is deleted (OD-77).</summary>
        public int? UploadedByID { get; set; }
        public User? User { get; set; }

        /// <summary>Immutable: who added the item. Audit only; never grants anything.</summary>
        public int AddedByUserId { get; set; }

        /// <summary>OD-74: only published, non-removed records are visible to the public.</summary>
        public bool IsPublished { get; set; }

        /// <summary>Last publication (audit); kept when the item is unpublished or removed.</summary>
        public DateTime? PublishedAt { get; set; }

        /// <summary>Who last published the item (audit only, no FK, never grants anything).</summary>
        public int? PublishedByUserId { get; set; }
        public required string RefType { get; set; }
        public int RefID { get; set; }  

        public bool IsDeleted { get; set; }=false;

    }
}
