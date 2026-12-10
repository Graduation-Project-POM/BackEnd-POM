namespace MIO.Core.DTOs;

public class LinkTokenRequest
{
    public string? Token { get; set; }
}

public class LinkPasswordRequest
{
    public string? Token { get; set; }
    public string? NewPassword { get; set; }
}

public class EmailChangeRequest
{
    public string? NewEmail { get; set; }
    public string? CurrentPassword { get; set; }
}

public class EmailRequest
{
    public string? Email { get; set; }
}
