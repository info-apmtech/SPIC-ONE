using SPIC.WhatsApp.Models;

namespace SPIC.WhatsApp.Interfaces;

/// <summary>Verifies and processes Meta webhook calls. Contains no HTTP response handling.</summary>
public interface IWhatsAppWebhookService
{
    /// <summary>GET handshake: succeeds only for mode=subscribe, a matching token and a challenge.</summary>
    WhatsAppVerificationResult Verify(string? mode, string? verifyToken, string? challenge);

    /// <summary>POST: validates X-Hub-Signature-256 (when an AppSecret is set) over the raw body, then parses it.</summary>
    Task<WhatsAppWebhookResult> ProcessAsync(string rawBody, string? signatureHeader, CancellationToken cancellationToken = default);
}

/// <summary>
/// Optional hook so a host application can persist or react to events (for example save them in
/// its own database). The library never touches a database itself. The default implementation
/// only logs.
/// </summary>
public interface IWhatsAppEventHandler
{
    Task OnMessageReceivedAsync(WhatsAppIncomingMessage message, CancellationToken cancellationToken);
    Task OnStatusUpdatedAsync(WhatsAppStatusUpdate status, CancellationToken cancellationToken);
}
