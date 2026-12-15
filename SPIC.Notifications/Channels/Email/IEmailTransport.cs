using MimeKit;

namespace SPIC.Notifications.Channels.Email;

/// <summary>Seam over the SMTP connection so the channel can be tested without a network.</summary>
public interface IEmailTransport
{
    Task SendAsync(MimeMessage message, EmailOptions options, CancellationToken ct);
}
