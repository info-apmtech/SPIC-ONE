using MimeKit;
using SPIC.Core.Entities;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Channels.Email;
using SPIC.Notifications.Modules;
using SpicAPI.Services;

namespace SpicAPI.Notifications.Modules;

/// <summary>
/// Builds the <see cref="NotificationRequest"/> for the two modules that email through
/// <see cref="ContactUsMailService"/> today (Contact Us, Stock Reconciliation).
///
/// Every method returns null when the notification library cannot reproduce the old message exactly. The caller
/// then sends that one message by the old path, so with the switch on nobody receives anything different:
///   - the subject is empty, has leading or trailing spaces, or is longer than 200 characters (the library trims
///     and truncates a title);
///   - a To address is not a plain address, has an upper-case letter, is longer than 200 characters or repeats
///     another To address (the library lower-cases and de-duplicates the To list, and keeps no display name);
///   - a To or Cc entry would not be accepted by the old path's own parsing or by the channel's (the channel drops
///     such an entry silently where the old path fails the whole send);
///   - the To list is empty, the HTML body is empty, or the attachment is empty, nameless or over the limit;
///   - the attachment content type is not a plain "type/subtype".
/// </summary>
public static class ModuleEmail
{
    private const int MaxTitleLength = 200;
    private const int MaxRecipientLength = 200;

    public static NotificationRequest? ContactUs(ContactUsMailOptions mail, string replyToEmail, string replyToName, string subject, string htmlBody)
    {
        if (string.IsNullOrWhiteSpace(mail.Host)) return null;
        var to = ToList(mail.To.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim()));
        if (to == null) return null;
        if (!string.IsNullOrWhiteSpace(replyToEmail) && !Accepted(replyToEmail)) return null;
        if (!SubjectAndBodyFit(subject, htmlBody)) return null;

        var request = Base(NotificationModules.ContactUs, to, subject, htmlBody);
        if (!string.IsNullOrWhiteSpace(replyToEmail))
        {
            request.ReplyToEmail = replyToEmail;
            request.ReplyToName = replyToName;
        }
        return request;
    }

    public static NotificationRequest? StockReport(string to, string? cc, string subject, string htmlBody, string fileName, byte[] content, string contentType, long maxAttachmentBytes)
    {
        var toList = ToList(ContactUsMailService.SplitAddresses(to));
        if (toList == null) return null;
        var ccList = ContactUsMailService.SplitAddresses(cc).ToList();
        if (ccList.Any(c => !Accepted(c))) return null;
        if (!SubjectAndBodyFit(subject, htmlBody)) return null;

        // The old path attaches nothing for an empty or nameless file; the library would attach it.
        if (string.IsNullOrWhiteSpace(fileName) || content is not { Length: > 0 } || content.Length > maxAttachmentBytes) return null;
        var type = PlainContentType(contentType);
        if (type == null) return null;

        var request = Base(NotificationModules.StockReconciliation, toList, subject, htmlBody);
        request.Cc = ccList;
        request.Attachments.Add(new NotificationAttachmentInput(fileName, type, content));
        return request;
    }

    /// <summary>
    /// True when the notification library would send From the same name and address, through the same server, as the
    /// old service: both read "Alerts:Email" but have different defaults for a missing FromName.
    /// </summary>
    public static bool SenderMatches(ContactUsMailOptions mail, EmailOptions email) =>
        !string.IsNullOrWhiteSpace(mail.Host) && !string.IsNullOrWhiteSpace(email.Host)
        && !string.IsNullOrWhiteSpace(mail.FromAddress) && string.Equals(mail.FromAddress, email.FromAddress, StringComparison.Ordinal)
        && string.Equals(FromName(mail.FromName), FromName(email.FromName), StringComparison.Ordinal);

    private static string FromName(string? name) => string.IsNullOrWhiteSpace(name) ? "SPIC" : name;

    private static NotificationRequest Base(string module, List<string> to, string subject, string htmlBody) => new()
    {
        Channels = new() { NotificationChannelKind.Email },
        EmailAddresses = to,
        EmailAsOneMessage = true,
        Title = subject,
        HtmlBody = htmlBody,
        SourceModule = module,
    };

    private static bool SubjectAndBodyFit(string subject, string htmlBody) =>
        !string.IsNullOrWhiteSpace(subject) && subject == subject.Trim() && subject.Length <= MaxTitleLength
        && !string.IsNullOrWhiteSpace(htmlBody);

    /// <summary>The To list as the library will send it, or null when it would differ from the old message.</summary>
    private static List<string>? ToList(IEnumerable<string> entries)
    {
        var list = new List<string>();
        foreach (var entry in entries)
        {
            if (entry.Length > MaxRecipientLength || entry != entry.ToLowerInvariant()) return null;
            if (!Accepted(entry) || !MailboxAddress.TryParse(entry, out var parsed) || parsed.Address != entry) return null;
            if (list.Contains(entry, StringComparer.OrdinalIgnoreCase)) return null;
            list.Add(entry);
        }
        return list.Count == 0 ? null : list;
    }

    /// <summary>Accepted by the old path (<c>MailboxAddress.Parse</c>) and by the channel (an '@' and <c>TryParse</c>).</summary>
    private static bool Accepted(string address)
    {
        var value = address.Trim();
        if (!value.Contains('@') || !MailboxAddress.TryParse(value, out _)) return false;
        try { MailboxAddress.Parse(value); return true; }
        catch (Exception ex) when (ex is ParseException or FormatException or ArgumentException) { return false; }
    }

    /// <summary>"type/subtype" with no parameters, equal for the old path's builder and the channel's parser; else null.</summary>
    private static string? PlainContentType(string? raw)
    {
        var value = (raw ?? string.Empty).Trim();
        if (value.Length == 0) return "application/octet-stream";
        var old = ContactUsMailService.BuildContentType(value);
        if (!ContentType.TryParse(value, out var parsed) || parsed.Parameters.Count > 0) return null;
        return string.Equals(parsed.MimeType, old.MimeType, StringComparison.OrdinalIgnoreCase) && string.Equals(parsed.MimeType, value, StringComparison.OrdinalIgnoreCase)
            ? value
            : null;
    }
}
