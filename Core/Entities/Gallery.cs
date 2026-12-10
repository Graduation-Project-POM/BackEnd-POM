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
        public int? UploadedByID { get; set; }
        public User? User { get; set; }

        public int AddedByUserId { get; set; }

        public bool IsPublished { get; set; }

        public DateTime? PublishedAt { get; set; }

        public int? PublishedByUserId { get; set; }
        public required string RefType { get; set; }
        public int RefID { get; set; }  

        public bool IsDeleted { get; set; }=false;

    }
}
