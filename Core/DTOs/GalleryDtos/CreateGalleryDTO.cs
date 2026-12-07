using System.ComponentModel.DataAnnotations;
using MIO.Core.Enums;

namespace MIO2.Core.DTOs.GalleryDtos
{
    public class CreateGalleryDTO
    {
        /// <summary>The fileKey returned by /Gallery/upload or /Gallery/upload-url.</summary>
        [Required]
        [MaxLength(500)]
        public string? FileKey { get; set; }

        [MaxLength(200)]
        public string? Title { get; set; }
        [MaxLength(2000)]
        public string? Description { get; set; }

        /// <summary>GalleryImage or GalleryVideo.</summary>
        public MediaCategory Category { get; set; }

        [Required]
        [MaxLength(50)]
        public string RefType { get; set; } = null!;

        /// <summary>Optional id of the related item; 0 when there is none (BUG-17: was always 1).</summary>
        [Range(0, int.MaxValue)]
        public int? RefID { get; set; }
    }
}
