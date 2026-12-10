namespace MIO.Core.DTOs
{
    public class AuthenticationRequest
    {
        // Default null (not ""), so an omitted value still fails the implicit [Required] check with 400, as before 7B.
        public string UserName { get; set; } = null!;
        public string Password { get; set; } = null!;
    }
}
