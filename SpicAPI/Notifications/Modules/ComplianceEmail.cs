using MimeKit;
using SPIC.Core.Entities;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Channels.Email;
using SPIC.Notifications.Modules;
using SpicAPI.Services;

namespace SpicAPI.Notifications.Modules;

/// <summary>
/// Builds the <see cref="NotificationRequest"/> for the Compliance email (today <c>ComplianceMailService</c>: one message per
/// address, From the shared "Alerts:Email" settings).
///
/// Returns null when the notification library cannot reproduce the old messages exactly. The caller then sends that one event by
/// the old path, so with the switch on nobody receives anything different:
///   - the library would send From a different name, address or server (<see cref="ModuleEmail.SenderMatches"/>);
///   - the subject is empty, has leading or trailing spaces, or is longer than 200 characters (the library trims and truncates a title);
///   - the HTML body is empty, or there is no user or no address;
///   - an address is longer than 200 characters (the library drops it) or is not a plain address the old path would also parse
///     (the library keeps no display name).
/// Letter case and a repeated address are NOT reasons: the old path de-duplicates ignoring case, and so does the library (it
/// sends one message to the one mailbox; only the To header text is lower case).
/// </summary>
public static class ComplianceEmail
{
    private const int MaxTitleLength = 200;
    private const int MaxRecipientLength = 200;

    /// <param name="userIds">The recipients; the library looks each one's address up itself (Identity email only).</param>
    /// <param name="addresses">The addresses the old path would mail (read with the old query), used to prove the copy is exact.</param>
    public static NotificationRequest? Build(ContactUsMailOptions mail, EmailOptions email, IReadOnlyList<string> userIds,
        IReadOnlyList<string> addresses, string subject, string htmlBody)
    {
        if (!ModuleEmail.SenderMatches(mail, email)) return null;
        var users = userIds.Where(u => !string.IsNullOrWhiteSpace(u)).ToList();
        if (users.Count == 0) return null;
        if (string.IsNullOrWhiteSpace(subject) || subject != subject.Trim() || subject.Length > MaxTitleLength) return null;
        if (string.IsNullOrWhiteSpace(htmlBody)) return null;

        var any = false;
        foreach (var address in addresses)
        {
            if (string.IsNullOrWhiteSpace(address)) continue;
            if (!Plain(address.Trim())) return null;
            any = true;
        }
        if (!any) return null;

        return new NotificationRequest
        {
            UserIds = users,
            ContactRule = new NotificationContactRule(NotificationEmailSource.IdentityOnly, NotificationPhoneSource.OfficialThenIdentity),
            Channels = new() { NotificationChannelKind.Email },
            Title = subject,
            HtmlBody = htmlBody,
            SourceModule = NotificationModules.Compliance,
        };
    }

    private static bool Plain(string value)
    {
        if (value.Length > MaxRecipientLength || !value.Contains('@')) return false;
        if (!MailboxAddress.TryParse(value, out var parsed) || parsed.Address != value) return false;
        try { MailboxAddress.Parse(value); return true; }
        catch (Exception ex) when (ex is ParseException or FormatException or ArgumentException) { return false; }
    }
}
