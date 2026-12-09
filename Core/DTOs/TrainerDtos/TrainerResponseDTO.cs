using MIO.Core.DTOs.UserDtos;

namespace MIO.Core.DTOs.TrainerDtos
{
    public class TrainerResponseDTO
    {
        public int Id { get; set; }
        public required string Specialization { get; set; }
        public bool IsAccepted { get; set; }
        /// <summary>
        /// Whether the account is active; filled only in the administrators' trainer list
        /// (GET /Trainer), so the admin UI offers only active trainers for group assignment.
        /// Null elsewhere: account status is not shown on profiles.
        /// </summary>
        public bool? IsActive { get; set; }
        public required BasicUserDTO BasicUser { get; set; }

    }
}
