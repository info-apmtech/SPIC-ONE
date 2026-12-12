using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SPIC.Core.Entities;
using SPIC.WhatsApp.Interfaces;
using SPIC.WhatsApp.Models;
using Spic.Infrastructure.Data;

namespace SPIC.Notifications.Channels.WhatsApp;

/// <summary>
/// Applies Meta delivery receipts to <c>NotificationMessages</c>, forward only. Never throws: the webhook endpoint
/// answers 500 on an exception and Meta would then retry forever.
/// </summary>
public sealed class WhatsAppReceiptHandler : IWhatsAppEventHandler
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<WhatsAppReceiptHandler> _logger;

    public WhatsAppReceiptHandler(IServiceScopeFactory scopes, ILogger<WhatsAppReceiptHandler> logger)
    {
        _scopes = scopes;
        _logger = logger;
    }

    public Task OnMessageReceivedAsync(WhatsAppIncomingMessage message, CancellationToken cancellationToken)
    {
        try
        {
            _logger.LogInformation("WhatsApp message received: id {MessageId}, type {MessageType}, supported {Supported}",
                message.MessageId, message.MessageType, message.IsSupported);
        }
        catch { /* logging must never fail the webhook */ }
        return Task.CompletedTask;
    }

    public async Task OnStatusUpdatedAsync(WhatsAppStatusUpdate status, CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(status.MessageId)) return;
            if (status.State is not (WhatsAppDeliveryState.Delivered or WhatsAppDeliveryState.Read or WhatsAppDeliveryState.Failed)) return;

            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.NotificationMessages
                .FirstOrDefaultAsync(m => m.Channel == NotificationChannelKind.WhatsApp && m.ProviderMessageId == status.MessageId, cancellationToken);
            if (row == null) return; // not ours (for example an old Guest House message)

            var at = status.Timestamp?.UtcDateTime ?? DateTime.UtcNow;
            var from = row.Status;
            var open = from is NotificationStatus.Sent or NotificationStatus.Unknown;
            var changed = false;

            switch (status.State)
            {
                case WhatsAppDeliveryState.Delivered when open:
                    row.Status = NotificationStatus.Delivered;
                    row.DeliveredAt ??= at;
                    changed = true;
                    break;
                case WhatsAppDeliveryState.Read when open || from == NotificationStatus.Delivered:
                    row.Status = NotificationStatus.Read;
                    row.ReadAt ??= at;
                    row.DeliveredAt ??= at;
                    changed = true;
                    break;
                case WhatsAppDeliveryState.Failed when open:
                    row.Status = NotificationStatus.Failed;
                    row.ErrorCode = status.ErrorCode?.ToString();
                    row.ErrorMessage = Truncate(status.ErrorMessage, 500);
                    changed = true;
                    break;
            }

            if (changed) await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            // Type only: no message id, no number.
            try { _logger.LogWarning("WhatsApp receipt could not be applied: {ExceptionType}", ex.GetType().Name); } catch { }
        }
    }

    private static string? Truncate(string? s, int max) => s is { Length: > 0 } && s.Length > max ? s[..max] : s;
}
