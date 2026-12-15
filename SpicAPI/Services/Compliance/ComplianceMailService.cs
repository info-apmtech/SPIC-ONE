using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Options;
using MimeKit;

namespace SpicAPI.Services.Compliance;

/// <summary>Reads the Compliance safety switches: on only when explicitly "true"; a malformed value is off plus one warning.</summary>
public static class ComplianceSwitches
{
    public static bool IsOn(IConfiguration config, string key, ILogger log)
    {
        var raw = config[key];
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (bool.TryParse(raw.Trim(), out var on)) return on;
        log.LogWarning("{Key} has the value \"{Value}\", which is not true or false; treating it as off.", key, raw);
        return false;
    }
}

/// <summary>
/// Compliance email on the shared "Alerts:Email" SMTP section (host, port, StartTLS, credentials, From), the same
/// settings ContactUsMailService uses. Unlike that service it never throws: with no host configured it logs
/// "Compliance mail skipped" and returns false, and any send failure is logged and returns false.
/// </summary>
public class ComplianceMailService
{
    private static readonly TimeSpan SmtpTimeout = TimeSpan.FromSeconds(30);

    private readonly ContactUsMailOptions _options;
    private readonly ILogger<ComplianceMailService> _log;
    private readonly IConfiguration _config;
    private int _warned;

    public ComplianceMailService(IOptions<ContactUsMailOptions> options, IConfiguration config, ILogger<ComplianceMailService> log)
    {
        _config = config;
        _options = options.Value;
        _log = log;
    }

    /// <summary>One message per address, over one SMTP connection. True only when every message was sent.</summary>
    public virtual async Task<bool> TrySendAsync(IEnumerable<string> to, string subject, string htmlBody)
    {
        try
        {
            var addresses = (to ?? Array.Empty<string>())
                .Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (addresses.Count == 0) return false;

            // Safety switch: mail is off unless Compliance:EmailEnabled is explicitly true.
            var raw = _config["Compliance:EmailEnabled"];
            var warnOnce = Interlocked.Exchange(ref _warned, 1) == 0;
            if (!(bool.TryParse(raw?.Trim(), out var enabled) && enabled))
            {
                if (!string.IsNullOrWhiteSpace(raw) && !bool.TryParse(raw.Trim(), out _) && warnOnce)
                    _log.LogWarning("Compliance:EmailEnabled has the value \"{Value}\", which is not true or false; treating it as off.", raw);
                _log.LogInformation("Compliance mail skipped (Compliance:EmailEnabled is off) ({Count} recipient(s), subject \"{Subject}\").", addresses.Count, subject);
                return false;
            }

            if (string.IsNullOrWhiteSpace(_options.Host) || string.IsNullOrWhiteSpace(_options.FromAddress))
            {
                _log.LogInformation("Compliance mail skipped: Alerts:Email host or from address is not configured ({Count} recipient(s), subject \"{Subject}\").",
                    addresses.Count, subject);
                return false;
            }

            using var client = new SmtpClient { Timeout = (int)SmtpTimeout.TotalMilliseconds };
            var security = _options.UseStartTls ? SecureSocketOptions.StartTls : SecureSocketOptions.Auto;
            await client.ConnectAsync(_options.Host, _options.Port, security);
            if (!string.IsNullOrWhiteSpace(_options.UserName))
                await client.AuthenticateAsync(_options.UserName, _options.Password);

            var allSent = true;
            foreach (var address in addresses)
            {
                try
                {
                    await client.SendAsync(BuildMessage(_options, address, subject, htmlBody));
                }
                catch (Exception ex)
                {
                    allSent = false;
                    _log.LogWarning(ex, "Compliance mail to {Address} failed.", address);
                }
            }
            await client.DisconnectAsync(true);
            return allSent;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Compliance mail failed (subject \"{Subject}\").", subject);
            return false;
        }
    }

    /// <summary>The one message sent to one address (extracted unchanged, so a test can compare it with the notification library's).</summary>
    internal static MimeMessage BuildMessage(ContactUsMailOptions options, string address, string subject, string htmlBody)
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(
            string.IsNullOrWhiteSpace(options.FromName) ? "SPIC" : options.FromName, options.FromAddress));
        message.To.Add(MailboxAddress.Parse(address));
        message.Subject = subject;
        message.Body = new BodyBuilder { HtmlBody = htmlBody }.ToMessageBody();
        return message;
    }
}
