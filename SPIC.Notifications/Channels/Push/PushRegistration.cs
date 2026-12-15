using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SPIC.Notifications.Channels.Apns;
using SPIC.Notifications.Channels.Fcm;
using SPIC.Notifications.Channels.WebPush;
using SPIC.Notifications.Channels.Windows;

namespace SPIC.Notifications.Channels.Push;

internal static class PushRegistration
{
    /// <summary>
    /// Binds <see cref="PushOptions"/>, the transport, the device store and the named HTTP clients (none follows redirects;
    /// 30 s timeout; no HttpClientFactory loggers, because the request URL carries the device token for APNs, web push and
    /// WNS). The channels themselves are found by the assembly scan.
    /// </summary>
    internal static IServiceCollection AddPushChannelServices(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<PushOptions>(config.GetSection(PushOptions.SectionName));
        services.AddSingleton<IPushTransport, HttpPushTransport>();
        services.AddSingleton<IPushDeviceStore, EfPushDeviceStore>();
        services.AddFcmChannelServices(config);
        services.AddApnsChannelServices(config);
        services.AddWebPushChannelServices(config);
        services.AddWindowsChannelServices(config);

        foreach (var name in new[] { PushHttpClients.Fcm, PushHttpClients.Apns, PushHttpClients.WebPush, PushHttpClients.Wns, PushHttpClients.OAuth })
        {
            services.AddHttpClient(name, c => c.Timeout = TimeSpan.FromSeconds(30))
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    ConnectTimeout = TimeSpan.FromSeconds(15),
                    PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                })
                .RemoveAllLoggers();
        }
        return services;
    }

    /// <summary>Binds <see cref="FcmOptions"/> and the Google access token source; <see cref="FcmChannel"/> is found by the assembly scan.</summary>
    internal static IServiceCollection AddFcmChannelServices(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<FcmOptions>(config.GetSection(FcmOptions.SectionName));
        services.AddSingleton<IFcmAccessTokenSource, GoogleServiceAccountTokenSource>();
        return services;
    }

    /// <summary>Binds <see cref="ApnsOptions"/> and the provider token signer; <see cref="ApnsChannel"/> is found by the assembly scan.</summary>
    internal static IServiceCollection AddApnsChannelServices(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<ApnsOptions>(config.GetSection(ApnsOptions.SectionName));
        services.AddSingleton<ApnsTokenSigner>();
        return services;
    }

    /// <summary>Binds <see cref="WebPushOptions"/> and the VAPID signer; <see cref="WebPushChannel"/> is found by the assembly scan.</summary>
    internal static IServiceCollection AddWebPushChannelServices(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<WebPushOptions>(config.GetSection(WebPushOptions.SectionName));
        services.AddSingleton<VapidSigner>();
        return services;
    }

    /// <summary>Binds <see cref="WindowsPushOptions"/> and the Entra token source; <see cref="WnsChannel"/> is found by the assembly scan.</summary>
    internal static IServiceCollection AddWindowsChannelServices(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<WindowsPushOptions>(config.GetSection(WindowsPushOptions.SectionName));
        services.AddSingleton<IWnsAccessTokenSource, EntraWnsTokenSource>();
        return services;
    }
}
