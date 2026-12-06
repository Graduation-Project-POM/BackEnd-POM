using System.ComponentModel.DataAnnotations;

namespace MIO2.Core.DTOs.GalleryDtos
{
    /// <summary>PUT /Gallery/{id}: the editable text of a gallery record (OD-74).</summary>
    public class UpdateGalleryDto
    {
        [MaxLength(200)]
        public string? Title { get; set; }

        [MaxLength(2000)]
        public string? Description { get; set; }
    }

    /// <summary>PATCH /Gallery/{id}/publication.</summary>
    public class GalleryPublicationDto
    {
        [Required]
        public bool? IsPublished { get; set; }
    }
}
