using System.Net.Http;

namespace Spic.Infrastructure.Services.Sms;

/// <summary>Tells "the connection never opened" (so nothing reached the provider) from every other failure.</summary>
internal static class SmsConnectFailure
{
    /// <summary>True only for a name-resolution, connection or TLS handshake failure. A timeout, a cancelled call
    /// or any other exception is not "not attempted": the provider may already have the request.</summary>
    public static bool NothingWasSent(HttpRequestException ex) =>
        ex.HttpRequestError is HttpRequestError.NameResolutionError
            or HttpRequestError.ConnectionError
            or HttpRequestError.SecureConnectionError;
}
