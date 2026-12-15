using OpenTelemetry.Instrumentation.Http;
using SPIC.Notifications.Channels.Push;

namespace SpicAPI.Notifications;

/// <summary>
/// Keeps push provider calls out of Application Insights dependency telemetry: their URLs carry device tokens (the APNs
/// path, the web push endpoint, the WNS channel URI). Application Insights 3.x collects outgoing HTTP through the
/// OpenTelemetry HttpClient instrumentation, so this chains a filter after whatever filter is already set (Application
/// Insights sets its own), for every named options instance. Requests are recognised by the marker the push transport
/// puts on each one (<see cref="PushHttpClients.IsPushRequest"/>), not by host, because web push hosts vary.
/// </summary>
public static class PushTelemetryFilter
{
    public static IServiceCollection ExcludePushFromHttpClientTelemetry(this IServiceCollection services)
    {
        services.PostConfigureAll<HttpClientTraceInstrumentationOptions>(o =>
        {
            var previous = o.FilterHttpRequestMessage;
            o.FilterHttpRequestMessage = request => !PushHttpClients.IsPushRequest(request) && (previous == null || previous(request));
        });
        return services;
    }
}
