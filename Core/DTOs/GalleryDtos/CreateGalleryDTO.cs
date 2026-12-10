using System.ComponentModel.DataAnnotations;
using MIO.Core.Enums;

namespace MIO.Core.DTOs.GalleryDtos
{
    public class CreateGalleryDTO
    {
        [Required]
        [MaxLength(500)]
        public string? FileKey { get; set; }

        [MaxLength(200)]
        public string? Title { get; set; }
        [MaxLength(2000)]
        public string? Description { get; set; }

        public MediaCategory Category { get; set; }

        [Required]
        [MaxLength(50)]
        public string RefType { get; set; } = null!;

        [Range(0, int.MaxValue)]
        public int? RefID { get; set; }
    }
}
