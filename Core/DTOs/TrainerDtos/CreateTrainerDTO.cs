using System.ComponentModel.DataAnnotations;
using MIO.Core.Entities;
namespace MIO.Core.DTOs.TrainerDtos
{
    public class CreateTrainerDTO
    {
        [Required]
        public string Specialization { get; set; }

        [Required]
        public int userId { get; set; }

     
        
       
    }
}
