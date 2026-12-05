namespace MIO.Core.DTOs;

/// <summary>A token taken from an e-mailed link.</summary>
public class LinkTokenRequest
{
    public string? Token { get; set; }
}

/// <summary>A token from an e-mailed link plus the password its owner chooses.</summary>
public class LinkPasswordRequest
{
    public string? Token { get; set; }
    public string? NewPassword { get; set; }
}

/// <summary>An e-mail address typed by an anonymous visitor.</summary>
public class EmailRequest
{
    public string? Email { get; set; }
}
