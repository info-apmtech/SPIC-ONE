using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SPIC.WhatsApp.Interfaces;
using SPIC.WhatsApp.Models;
using SPIC.WhatsApp.Services;

namespace SPIC.WhatsApp.Extensions;

public static class WhatsAppServiceExtensions
{
    /// <summary>
    /// Binds the "WhatsApp" section, registers the named HttpClient and the services.
    /// Nothing is required at startup so the API still boots without Meta credentials;
    /// sending then returns a clear "not configured" result instead of throwing.
    /// Replace <see cref="IWhatsAppEventHandler"/> (registered before this call) to persist events.
    /// </summary>
    public static IServiceCollection AddWhatsAppIntegration(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<WhatsAppOptions>(configuration.GetSection(WhatsAppOptions.SectionName));

        services.AddHttpClient(WhatsAppOptions.HttpClientName, (sp, client) =>
        {
            var o = configuration.GetSection(WhatsAppOptions.SectionName).Get<WhatsAppOptions>() ?? new WhatsAppOptions();
            client.Timeout = TimeSpan.FromSeconds(o.TimeoutSeconds > 0 ? o.TimeoutSeconds : 15);
        });

        services.TryAddSingleton<IWhatsAppEventHandler, LoggingWhatsAppEventHandler>();
        services.TryAddSingleton<IWhatsAppWebhookService, WhatsAppWebhookService>();
        services.TryAddScoped<IWhatsAppService, WhatsAppService>();
        return services;
    }
}
