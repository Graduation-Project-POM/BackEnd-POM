using MIO.Core.DTOs.UserDtos;

namespace MIO.Core.DTOs.TrainerDtos
{
    public class TrainerResponseDTO
    {
        public int Id { get; set; }
        public required string Specialization { get; set; }
        public bool IsAccepted { get; set; }
        public required BasicUserDTO BasicUser { get; set; }

    }
}
