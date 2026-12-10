namespace MIO.Core.Settings
{
    public class JwtOptions
    {
            public string Issuer { get; set; } = string.Empty;
            public string Audience { get; set; } = string.Empty;
            public int lifetime { get; set; }
            public string signingkey { get; set; } = string.Empty;
    }
}
