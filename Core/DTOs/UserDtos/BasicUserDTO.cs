namespace MIO.Core.DTOs.UserDtos
{
    public class BasicUserDTO
    {
        public int Id { get; set; }
        public required string FirstName { get; set; }
        public required string LastName { get; set; }
        // Null when the caller is not allowed to see it.
        public string? Email { get; set; }
        public required string UserName { get; set; }
        public string? PhoneNumber { get; set; }

    }
}
