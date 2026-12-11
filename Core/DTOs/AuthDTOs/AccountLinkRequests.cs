namespace MIO.Core.DTOs;

/// <summary>A token taken from an e-mailed link.</summary>
public class LinkTokenRequest
{
    public string? Token { get; set; }
}

/// <summary>
/// A token from an e-mailed link and the page it was opened on: "verify", "activate",
/// "reset" or "emailChange".
/// </summary>
public class LinkStatusRequest
{
    public string? Token { get; set; }
    public string? Kind { get; set; }
}

/// <summary>A token from an e-mailed link plus the password its owner chooses.</summary>
public class LinkPasswordRequest
{
    public string? Token { get; set; }
    public string? NewPassword { get; set; }
}

/// <summary>A request to change the account's e-mail address. The password is required when the owner asks.</summary>
public class EmailChangeRequest
{
    public string? NewEmail { get; set; }
    public string? CurrentPassword { get; set; }
}

/// <summary>An e-mail address typed by an anonymous visitor.</summary>
public class EmailRequest
{
    public string? Email { get; set; }
}
