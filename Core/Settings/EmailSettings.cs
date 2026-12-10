namespace MIO.Core.Settings
{
    public class EmailSettings
    {
            public string SenderEmail { get; set; } = string.Empty;
            public string SenderPassword { get; set; } = string.Empty;
            public string SenderName { get; set; } = string.Empty;
            public string SmtpHost { get; set; } = string.Empty;
            public int Port { get; set; }
    }
}
