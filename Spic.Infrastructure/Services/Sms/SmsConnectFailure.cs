using System.Net.Http;

namespace Spic.Infrastructure.Services.Sms;

/// <summary>Tells "the connection never opened" (so nothing reached the provider) from every other failure.</summary>
internal static class SmsConnectFailure
{
    /// <summary>True only for a name-resolution failure, a TLS handshake failure, or a ConnectionError whose inner
    /// exceptions include a SocketException ConnectionRefused (nothing listens, so nothing was sent). Any other
    /// ConnectionError may have failed after request bytes were written, a timeout or a cancelled call is not
    /// "not attempted" either: the provider may already have the request.
    /// Same rule as SPIC.WhatsApp/Services/WhatsAppService.cs (NothingWasSent): keep the two in step.</summary>
    public static bool NothingWasSent(HttpRequestException ex)
    {
        if (ex.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError) return true;
        if (ex.HttpRequestError != HttpRequestError.ConnectionError) return false;
        for (Exception? e = ex.InnerException; e is not null; e = e.InnerException)
            if (e is System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.ConnectionRefused }) return true;
        return false;
    }
}
