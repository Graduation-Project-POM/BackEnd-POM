using System.ComponentModel.DataAnnotations;

namespace MIO.Core.DTOs;

public class LogoutRequest
{
  
    
    // Optional. Sign-out ends the session of the access token used for the request; if a
    // refresh token is sent too, it has to belong to that same session.
    public string? RefreshToken { get; set; }
}