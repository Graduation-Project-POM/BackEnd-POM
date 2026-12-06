using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using MimeKit;
using MIO.Core.Settings;
using MIO.Infrastructure.Services;
using Xunit;

namespace MIO2.Tests;

/// <summary>
/// SEC-20: the real e-mail sender with the updated MailKit/MimeKit. Nothing leaves the machine:
/// the "server" is an in-process listener on the loopback address that never accepts a message.
/// </summary>
public class EmailLibraryCompatibilityTests
{
    /// <summary>A loopback SMTP endpoint that offers no STARTTLS and records every command it receives.</summary>
    private sealed class LoopbackSmtp : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        private readonly Task loop;
        public List<string> Commands { get; } = [];
        public int Connections;
        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        public LoopbackSmtp()
        {
            listener.Start();
            loop = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = await listener.AcceptTcpClientAsync(stop.Token); } catch { return; }
                    Interlocked.Increment(ref Connections);
                    using (client)
                    {
                        var stream = client.GetStream();
                        using var reader = new StreamReader(stream, Encoding.ASCII);
                        await using var writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
                        await writer.WriteLineAsync("220 loopback ESMTP test");
                        try
                        {
                            while (await reader.ReadLineAsync(stop.Token) is { } line)
                            {
                                lock (Commands) Commands.Add(line);
                                if (line.StartsWith("EHLO", StringComparison.OrdinalIgnoreCase)) await writer.WriteLineAsync("250 loopback");
                                else if (line.StartsWith("QUIT", StringComparison.OrdinalIgnoreCase)) { await writer.WriteLineAsync("221 bye"); break; }
                                else await writer.WriteLineAsync("502 not implemented");
                            }
                        }
                        catch { /* client closed */ }
                    }
                }
            });
        }

        public async ValueTask DisposeAsync()
        {
            stop.Cancel();
            listener.Stop();
            try { await loop; } catch { }
        }
    }

    private static EmailService Sender(int port) => new(NullLogger<EmailService>.Instance, new EmailSettings
    {
        SmtpHost = "127.0.0.1", Port = port, SenderEmail = "sender@example.test", SenderName = "PMO", SenderPassword = "not-a-real-password",
    });

    [Fact]
    public async Task Without_starttls_the_sender_refuses_to_authenticate_or_send_and_reports_failure()
    {
        await using var server = new LoopbackSmtp();

        var sent = await Sender(server.Port).SendEmailAsync("student@example.test", "Subject", "<p>Body</p>");

        Assert.False(sent);                                                    // failure is reported, not thrown
        Assert.Equal(1, server.Connections);
        lock (server.Commands)
        {
            Assert.DoesNotContain(server.Commands, c => c.StartsWith("AUTH", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(server.Commands, c => c.StartsWith("MAIL", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Theory]
    [InlineData("\"victim\r\nRCPT TO:<attacker@example.test>\"@example.test")]   // GHSA-g7hc-96xr-gvvx shape
    [InlineData("\"a\nDATA\"@example.test")]
    public async Task A_recipient_carrying_line_breaks_is_rejected_before_any_connection(string recipient)
    {
        Assert.ThrowsAny<ParseException>(() => MailboxAddress.Parse(recipient));
        await using var server = new LoopbackSmtp();

        Assert.False(await Sender(server.Port).SendEmailAsync(recipient, "Subject", "<p>Body</p>"));
        Assert.Equal(0, server.Connections);
    }

    [Fact]
    public async Task The_message_shape_used_by_the_sender_is_unchanged()
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress("PMO", "sender@example.test"));
        message.To.Add(MailboxAddress.Parse("student@example.test"));
        message.Subject = "Accepted in PMO";
        message.Body = new BodyBuilder { HtmlBody = "<p>Dear <strong>A &amp; B</strong></p>" }.ToMessageBody();

        using var buffer = new MemoryStream();
        await message.WriteToAsync(buffer);
        var text = Encoding.ASCII.GetString(buffer.ToArray());

        Assert.Contains("From: PMO <sender@example.test>", text);
        Assert.Contains("To: student@example.test", text);
        Assert.Contains("Subject: Accepted in PMO", text);
        Assert.Contains("Content-Type: text/html", text);
        Assert.Contains("<p>Dear <strong>A &amp; B</strong></p>", text);
    }
}
