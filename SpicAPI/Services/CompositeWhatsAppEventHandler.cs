using SPIC.Notifications.Channels.WhatsApp;
using SPIC.WhatsApp.Interfaces;
using SPIC.WhatsApp.Models;
using SPIC.WhatsApp.Services;

namespace SpicAPI.Services;

/// <summary>
/// The WhatsApp webhook takes one <see cref="IWhatsAppEventHandler"/>; this one passes every event to each inner handler
/// in order. In the API: first <see cref="WhatsAppReceiptHandler"/> (receipts onto NotificationMessages), then the library's
/// <see cref="LoggingWhatsAppEventHandler"/> (the log line that is today the only trace of a Guest House or Welfare
/// delivery failure, with Meta's error code). Each call has its own try/catch, so one failing never stops the next and
/// the webhook never sees an exception (it would answer 500 and Meta would retry). Only the exception type is logged.
/// </summary>
public sealed class CompositeWhatsAppEventHandler : IWhatsAppEventHandler
{
    private readonly IReadOnlyList<IWhatsAppEventHandler> _handlers;
    private readonly ILogger<CompositeWhatsAppEventHandler> _log;

    public CompositeWhatsAppEventHandler(IReadOnlyList<IWhatsAppEventHandler> handlers, ILogger<CompositeWhatsAppEventHandler> log)
    {
        _handlers = handlers ?? throw new ArgumentNullException(nameof(handlers));
        _log = log;
    }

    public Task OnMessageReceivedAsync(WhatsAppIncomingMessage message, CancellationToken cancellationToken) =>
        EachAsync(h => h.OnMessageReceivedAsync(message, cancellationToken), "message");

    public Task OnStatusUpdatedAsync(WhatsAppStatusUpdate status, CancellationToken cancellationToken) =>
        EachAsync(h => h.OnStatusUpdatedAsync(status, cancellationToken), "status");

    private async Task EachAsync(Func<IWhatsAppEventHandler, Task> call, string what)
    {
        foreach (var handler in _handlers)
        {
            try
            {
                await call(handler);
            }
            catch (Exception ex)
            {
                try { _log.LogWarning("WhatsApp {Event} handler {Handler} failed: {ExceptionType}", what, handler.GetType().Name, ex.GetType().Name); }
                catch { /* logging must never fail the webhook */ }
            }
        }
    }
}

public static class WhatsAppEventHandlerRegistration
{
    /// <summary>
    /// Registers the composite as THE <see cref="IWhatsAppEventHandler"/>, with the receipt handler and the library's logging
    /// handler as its inner handlers (concrete types). Call BEFORE <c>AddWhatsAppIntegration</c>, which only TryAdds its default.
    /// </summary>
    public static IServiceCollection AddWhatsAppEventHandlers(this IServiceCollection services)
    {
        services.AddSingleton<WhatsAppReceiptHandler>();
        services.AddSingleton<LoggingWhatsAppEventHandler>();
        services.AddSingleton<IWhatsAppEventHandler>(sp => new CompositeWhatsAppEventHandler(
            new IWhatsAppEventHandler[] { sp.GetRequiredService<WhatsAppReceiptHandler>(), sp.GetRequiredService<LoggingWhatsAppEventHandler>() },
            sp.GetRequiredService<ILogger<CompositeWhatsAppEventHandler>>()));
        return services;
    }
}
