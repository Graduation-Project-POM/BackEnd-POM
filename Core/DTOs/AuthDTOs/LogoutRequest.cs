using System.ComponentModel.DataAnnotations;

namespace MIO.Core.DTOs;

public class LogoutRequest
{
  
    
    public string? RefreshToken { get; set; }
}