using System.ComponentModel.DataAnnotations;

namespace MIO.Core.DTOs.GalleryDtos
{
    public class UpdateGalleryDto
    {
        [MaxLength(200)]
        public string? Title { get; set; }

        [MaxLength(2000)]
        public string? Description { get; set; }
    }

    public class GalleryPublicationDto
    {
        [Required]
        public bool? IsPublished { get; set; }
    }
}
