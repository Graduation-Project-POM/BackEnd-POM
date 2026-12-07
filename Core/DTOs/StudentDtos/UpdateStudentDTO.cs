using System.ComponentModel.DataAnnotations;

namespace MIO.Core.DTOs.StudentDtos
{
    public class UpdateStudentDTO
    {
        [Required] 
        [MaxLength(50)]
        public string? GradeLevel { get; set; }
        [Required]
        [MaxLength(100)]
        public string? City { get; set; }
        [Required]
        [MinLength(2)]
        [MaxLength(150)]
        public string? SchoolName { get; set; }
        [Required]
        [MinLength(9)]
        [MaxLength(9)]
        public string? NationalId { get; set; }
        
    }
}
