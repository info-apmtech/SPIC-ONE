using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace SPIC.Notifications.Channels.Push;

internal static class PushRegistration
{
    /// <summary>
    /// Binds <see cref="PushOptions"/>, the transport, the device store and the named HTTP clients (none follows redirects;
    /// 30 s timeout). The channels themselves are found by the assembly scan.
    /// </summary>
    internal static IServiceCollection AddPushChannelServices(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<PushOptions>(config.GetSection(PushOptions.SectionName));
        services.AddSingleton<IPushTransport, HttpPushTransport>();
        services.AddSingleton<IPushDeviceStore, EfPushDeviceStore>();

        foreach (var name in new[] { PushHttpClients.Fcm, PushHttpClients.Apns, PushHttpClients.WebPush, PushHttpClients.Wns, PushHttpClients.OAuth })
        {
            services.AddHttpClient(name, c => c.Timeout = TimeSpan.FromSeconds(30))
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    ConnectTimeout = TimeSpan.FromSeconds(15),
                    PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                });
        }
        return services;
    }
}
