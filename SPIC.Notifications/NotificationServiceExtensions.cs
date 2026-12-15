using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Channels.Email;
using SPIC.Notifications.Channels.Push;
using SPIC.Notifications.Dispatch;
using SPIC.Notifications.Recipients;

namespace SPIC.Notifications;

public static class NotificationServiceExtensions
{
    /// <summary>
    /// Binds <see cref="NotificationOptions"/> and registers every non-abstract <see cref="INotificationChannel"/>
    /// in this assembly as a singleton, so later channel tasks never edit this file.
    /// </summary>
    public static IServiceCollection AddSpicNotifications(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<NotificationOptions>(config.GetSection(NotificationOptions.SectionName));

        services.AddSingleton<SPIC.Notifications.Modules.INotificationModuleSwitch, SPIC.Notifications.Modules.NotificationModuleSwitch>();
        services.AddScoped<INotificationAudienceResolver, NotificationAudienceResolver>();
        services.AddScoped<INotificationContactResolver, NotificationContactResolver>();
        services.AddScoped<INotificationService, NotificationService>();

        // Dispatch. The hosted NotificationDispatcher is registered by the API (Program.cs), not here.
        services.AddSingleton<NotificationSignal>();
        services.AddScoped<INotificationQueue, PostgresNotificationQueue>();
        services.AddScoped<NotificationProcessor>();

        services.AddEmailChannelServices(config);
        services.AddPushChannelServices(config);

        var channelType = typeof(INotificationChannel);
        foreach (var type in typeof(NotificationServiceExtensions).Assembly.GetTypes()
                     .Where(t => t is { IsClass: true, IsAbstract: false } && channelType.IsAssignableFrom(t)))
        {
            services.AddSingleton(type);
            services.AddSingleton(channelType, sp => sp.GetRequiredService(type));
        }

        return services;
    }
}
