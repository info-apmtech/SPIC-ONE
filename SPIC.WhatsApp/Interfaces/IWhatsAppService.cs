using SPIC.WhatsApp.Models;

namespace SPIC.WhatsApp.Interfaces;

/// <summary>Sends messages through the WhatsApp Cloud API.</summary>
public interface IWhatsAppService
{
    Task<WhatsAppMessageResponse> SendTextAsync(WhatsAppTextMessageRequest request, CancellationToken cancellationToken = default);
    Task<WhatsAppMessageResponse> SendTemplateAsync(WhatsAppTemplateMessageRequest request, CancellationToken cancellationToken = default);
}
