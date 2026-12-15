using System.Text.RegularExpressions;
using SPIC.Notifications.Channels.Push;

namespace SPIC.Notifications.Channels.Windows;

/// <summary>The checked Entra app credential. <see cref="ToString"/> never prints the secret.</summary>
public sealed record WnsCredential(string TenantId, string ClientId, string ClientSecret)
{
    public override string ToString() => $"WnsCredential {{ TenantId = {TenantId}, ClientId = {ClientId}, ClientSecret = *** }}";
}

/// <summary>Windows push (WNS) settings (<c>Notifications:Windows</c>). <see cref="ClientSecret"/> is a secret: environment variable only.</summary>
public sealed class WindowsPushOptions
{
    public const string SectionName = "Notifications:Windows";

    private static readonly Regex DnsSafe = new(@"^[A-Za-z0-9](?:[A-Za-z0-9.\-]{0,251}[A-Za-z0-9])?\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Entra tenant: a GUID or a DNS-safe name (it goes into the token URL path).</summary>
    public string? TenantId { get; set; }

    /// <summary>The Entra application (client) id registered for the Windows app's WNS identity.</summary>
    public string? ClientId { get; set; }

    /// <summary>The Entra client secret (secret).</summary>
    public string? ClientSecret { get; set; }

    /// <summary>Extra host suffixes (".x.y") a channel URI may point at, added to <see cref="PushTokenRules.DefaultWnsHostSuffixes"/>.</summary>
    public List<string> AllowedHostSuffixes { get; set; } = new();

    /// <summary>The defaults plus the configured entries, trimmed, lower-case and distinct.</summary>
    public IReadOnlyCollection<string> EffectiveAllowedHostSuffixes =>
        PushTokenRules.DefaultWnsHostSuffixes
            .Concat(AllowedHostSuffixes.Where(h => !string.IsNullOrWhiteSpace(h)))
            .Select(h => h.Trim().ToLowerInvariant())
            .Distinct()
            .ToList();

    /// <summary>False on any missing part or a TenantId that is not a GUID or DNS-safe name; never throws.</summary>
    public bool TryReadCredential(out WnsCredential credential)
    {
        credential = null!;
        try
        {
            var tenant = TenantId?.Trim();
            var client = ClientId?.Trim();
            var secret = ClientSecret;
            if (string.IsNullOrEmpty(tenant) || string.IsNullOrEmpty(client) || string.IsNullOrWhiteSpace(secret)) return false;
            if (!DnsSafe.IsMatch(tenant) || tenant.Contains("..", StringComparison.Ordinal)) return false;
            credential = new WnsCredential(tenant, client, secret);
            return true;
        }
        catch (Exception)
        {
            // Anything at all: not configured. IsConfigured must never throw.
            credential = null!;
            return false;
        }
    }
}
