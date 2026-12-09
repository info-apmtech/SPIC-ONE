using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SPIC.Core.Interfaces;

namespace Spic.Infrastructure.Services.Sms;

public static class SmsServiceCollectionExtensions
{
    /// <summary>
    /// Binds "Sms" and registers the ISmsSender that Sms:Provider selects ("Log" by default).
    /// MSG91 calls use a named HttpClient with a 10 second timeout.
    /// </summary>
    public static IServiceCollection AddSpicSms(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(SmsOptions.SectionName);
        services.Configure<SmsOptions>(section);
        services.AddHttpClient(Msg91SmsSender.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(10));
        // No HTTP loggers on this client: unlike MSG91 (key travels in a header, redacted by the
        // default HttpClient logging handler), the APM gateway's own fixed contract puts the ApiKey
        // AND the OTP response in play around the request URI - .NET's default HttpClient logging
        // logs the full request URI (including query string) at Information level with no built-in
        // redaction for query parameters. Same pattern already used for FarmerWeatherService's
        // HttpClient (Program.cs), for the identical reason (its API key is also in the URL).
        services.AddHttpClient(ApmGatewaySmsSender.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(10))
            .RemoveAllLoggers();

        var provider = section.Get<SmsOptions>()?.EffectiveProvider ?? SmsOptions.LogProvider;
        if (provider == SmsOptions.Msg91Provider)
            services.AddSingleton<ISmsSender, Msg91SmsSender>();
        else if (provider == SmsOptions.ApmGatewayProvider)
            services.AddSingleton<ISmsSender, ApmGatewaySmsSender>();
        else
            services.AddSingleton<ISmsSender, LogSmsSender>();

        return services;
    }
}
