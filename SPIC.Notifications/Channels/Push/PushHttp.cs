using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace SPIC.Notifications.Channels.Push;

/// <summary>Names of the <see cref="HttpClient"/>s registered for push; none follows redirects.</summary>
public static class PushHttpClients
{
    public const string Fcm = "push.fcm";
    public const string Apns = "push.apns";
    public const string WebPush = "push.webpush";
    public const string Wns = "push.wns";
    public const string OAuth = "push.oauth";
}

/// <param name="Client">One of <see cref="PushHttpClients"/>.</param>
/// <param name="Http2">Send over HTTP/2 only (APNs).</param>
public sealed record PushHttpRequest(string Client, HttpMethod Method, Uri Uri, IReadOnlyDictionary<string, string> Headers,
    byte[]? Body, string? ContentType, bool Http2 = false);

/// <param name="Headers">Response and content headers, case-insensitive.</param>
/// <param name="Body">At most 64 KB of the response body.</param>
public sealed record PushHttpResponse(int Status, IReadOnlyDictionary<string, string> Headers, string Body);

/// <summary>The one place push channels touch the network, so tests use a fake.</summary>
public interface IPushTransport
{
    Task<PushHttpResponse> SendAsync(PushHttpRequest request, CancellationToken ct);
}

internal sealed class HttpPushTransport(IHttpClientFactory clients) : IPushTransport
{
    internal const int MaxBodyBytes = 64 * 1024;

    public async Task<PushHttpResponse> SendAsync(PushHttpRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var message = new HttpRequestMessage(request.Method, request.Uri);
        if (request.Http2)
        {
            message.Version = HttpVersion.Version20;
            message.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
        }
        if (request.Body != null)
        {
            var content = new ByteArrayContent(request.Body);
            if (request.ContentType != null) content.Headers.ContentType = MediaTypeHeaderValue.Parse(request.ContentType);
            message.Content = content;
        }
        foreach (var (name, value) in request.Headers)
        {
            // Content-* headers belong on the content; the rest go on the request.
            if (message.Content != null && name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase))
                message.Content.Headers.TryAddWithoutValidation(name, value);
            else
                message.Headers.TryAddWithoutValidation(name, value);
        }

        using var response = await clients.CreateClient(request.Client).SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in response.Headers) headers[h.Key] = string.Join(", ", h.Value);
        foreach (var h in response.Content.Headers) headers[h.Key] = string.Join(", ", h.Value);

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[MaxBodyBytes];
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read), ct);
            if (n == 0) break;
            read += n;
        }
        return new PushHttpResponse((int)response.StatusCode, headers, Encoding.UTF8.GetString(buffer, 0, read));
    }
}
