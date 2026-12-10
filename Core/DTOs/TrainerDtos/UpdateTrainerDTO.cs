using System.ComponentModel.DataAnnotations;

namespace MIO.Core.DTOs.TrainerDtos
{
    public class UpdateTrainerDTO
    {
        [Required]
        [MaxLength(150)]
        public string Specialization { get; set; } = string.Empty;

    }
}
