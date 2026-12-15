using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Spic.Infrastructure.Data;

namespace SpicAPI.Notifications;

/// <summary>
/// Authenticates the outside door by the X-Notify-Key header. It is not a default scheme: only an endpoint that names
/// <see cref="NotifyKeys.Scheme"/> runs it, so a notify key reaches nothing else, and a JWT (Authorization header) is never read here.
/// The client is found by the key's SHA-256 hash; the hash is then compared in constant time. The key is never logged.
/// </summary>
public sealed class NotifyKeyAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    private const int MaxKeyLength = 200;
    private static readonly TimeSpan LastUsedInterval = TimeSpan.FromMinutes(1);

    public NotifyKeyAuthenticationHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : base(options, logger, encoder) { }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(NotifyKeys.Header, out var values) || values.Count == 0) return AuthenticateResult.NoResult();
        if (values.Count != 1) return AuthenticateResult.Fail("Invalid API key.");
        var key = values[0];
        if (string.IsNullOrWhiteSpace(key)) return AuthenticateResult.NoResult();
        if (key.Length > MaxKeyLength) return AuthenticateResult.Fail("Invalid API key.");

        var hash = NotifyKeys.Hash(key);
        var db = Context.RequestServices.GetRequiredService<AppDbContext>();
        var client = await db.NotificationApiClients.FirstOrDefaultAsync(c => c.KeyHash == hash, Context.RequestAborted);
        if (client == null
            || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(client.KeyHash), Encoding.ASCII.GetBytes(hash))
            || !client.IsActive || client.RevokedAt != null)
            return AuthenticateResult.Fail("Invalid API key.");

        var now = DateTime.UtcNow;
        if (client.LastUsedAt == null || now - client.LastUsedAt.Value >= LastUsedInterval)
        {
            try
            {
                client.LastUsedAt = now;
                await db.SaveChangesAsync(Context.RequestAborted);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A bookkeeping failure must not turn a valid key into a 401.
                Logger.LogWarning("Could not record last use for notification client {ClientId}: {Error}", client.Id, ex.GetType().Name);
            }
        }

        var identity = new ClaimsIdentity(new[]
        {
            new Claim(NotifyKeys.ClientIdClaim, client.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new Claim(ClaimTypes.Name, client.Name),
        }, NotifyKeys.Scheme);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), NotifyKeys.Scheme));
    }
}
