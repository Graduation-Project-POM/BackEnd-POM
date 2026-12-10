namespace MIO.Core.Settings
{
    public class EmailSettings
    {
            public string SenderEmail { get; set; } = string.Empty;
            public string SenderPassword { get; set; } = string.Empty;
            public string SenderName { get; set; } = string.Empty;
            public string SmtpHost { get; set; } = string.Empty;
            public int Port { get; set; }

            /// <summary>
            /// Local testing only (Development and Testing environments; start-up refuses it
            /// elsewhere): when set, messages are written to this folder as .eml files instead
            /// of being sent, so links can be followed without a mail server.
            /// </summary>
            public string PickupDirectory { get; set; } = string.Empty;
    }
}
