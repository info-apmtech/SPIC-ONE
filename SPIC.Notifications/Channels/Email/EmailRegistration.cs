using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace SPIC.Notifications.Channels.Email;

internal static class EmailRegistration
{
    /// <summary>Binds <see cref="EmailOptions"/> and the transport; <see cref="EmailChannel"/> itself is found by the assembly scan.</summary>
    internal static IServiceCollection AddEmailChannelServices(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<EmailOptions>(config.GetSection(EmailOptions.SectionName));
        services.AddSingleton<IEmailTransport, MailKitEmailTransport>();
        return services;
    }
}
