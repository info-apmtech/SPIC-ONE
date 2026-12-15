using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace SPIC.Notifications.Channels.Email;

/// <summary>Real SMTP send. Same TLS and auth choices as ContactUsMailService. Not exercised by tests (no network).</summary>
public sealed class MailKitEmailTransport : IEmailTransport
{
    public async Task SendAsync(MimeMessage message, EmailOptions options, CancellationToken ct)
    {
        using var client = new SmtpClient { Timeout = 30_000 };

        var security = options.UseStartTls ? SecureSocketOptions.StartTls : SecureSocketOptions.Auto;
        await client.ConnectAsync(options.Host, options.Port, security, ct);

        if (!string.IsNullOrWhiteSpace(options.UserName))
            await client.AuthenticateAsync(options.UserName, options.Password, ct);

        await client.SendAsync(message, ct);

        // The message is accepted. A failing QUIT must not turn that into a failure (a retry would send it twice).
        // The using disposes the client.
        await QuietlyAsync(() => client.DisconnectAsync(true, ct));
    }

    /// <summary>Runs <paramref name="action"/> and ignores any exception, including cancellation.</summary>
    internal static async Task QuietlyAsync(Func<Task> action)
    {
        try { await action(); }
        catch { /* deliberately ignored */ }
    }
}
