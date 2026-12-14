using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Spic.Infrastructure.Data;
using SPIC.Core.Compliance;
using SPIC.Core.Entities;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Channels.Email;
using SPIC.Notifications.Modules;
using SpicAPI.Notifications.Modules;

namespace SpicAPI.Services.Compliance;

/// <summary>
/// In-app notifications and email for Compliance events. Called after the certificate change is committed, so it
/// saves its own notification rows; emails go out on a background task that touches no DbContext (the addresses
/// are read here, before the request ends). Recipients come from ComplianceWorkflow.Recipients.
/// </summary>
public sealed class ComplianceNotifier : IComplianceNotifier
{
    private const int MaxMessage = 500;

    private readonly AppDbContext _db;
    private readonly ComplianceAccess _access;
    private readonly ComplianceMailService _mail;
    private readonly ILogger<ComplianceNotifier> _log;
    private readonly IServiceScopeFactory _scopes;
    private readonly INotificationModuleSwitch _moduleSwitch;
    private readonly IOptions<ContactUsMailOptions> _mailOptions;
    private readonly IOptionsMonitor<EmailOptions> _emailOptions;
    private readonly IConfiguration _config;

    public ComplianceNotifier(AppDbContext db, ComplianceAccess access, ComplianceMailService mail, IServiceScopeFactory scopes,
        INotificationModuleSwitch moduleSwitch, IOptions<ContactUsMailOptions> mailOptions, IOptionsMonitor<EmailOptions> emailOptions,
        IConfiguration config, ILogger<ComplianceNotifier> log)
    {
        _scopes = scopes;
        _moduleSwitch = moduleSwitch;
        _mailOptions = mailOptions;
        _emailOptions = emailOptions;
        _config = config;
        _db = db;
        _access = access;
        _mail = mail;
        _log = log;
    }

    public async Task OnEventAsync(ComplianceCertificate cert, ComplianceNotificationType type, ComplianceStage? stage,
        string actorName, string? actorUserId = null)
    {
        var approvers = type == ComplianceNotificationType.ApprovalNeeded && stage is not null
            ? await _access.ApproverUserIdsAsync(stage.Value, cert.StateId)
            : new List<string>();
        var watchers = await _access.WatcherUserIdsAsync();
        var recipients = ComplianceWorkflow.Recipients(type, cert.CreatedByUserId, approvers, watchers, actorUserId);
        if (recipients.Count == 0) return;

        var docType = await _db.ComplianceDocumentTypes.AsNoTracking().Where(t => t.Id == cert.DocumentTypeId)
            .Select(t => t.Name).FirstOrDefaultAsync() ?? "Certificate";
        var stateName = cert.StateId is int sid
            ? await _db.States.AsNoTracking().Where(s => s.Id == sid).Select(s => s.StateName).FirstOrDefaultAsync()
            : null;
        var (title, message) = Compose(cert, type, stage, docType, stateName, string.IsNullOrWhiteSpace(actorName) ? "a user" : actorName,
            ComplianceWorkflow.IndiaToday(DateTime.UtcNow));

        var now = DateTime.Now;
        // Rows are written through a short-lived context of their own: if the save fails, nothing stays tracked on
        // the caller's (request or scanner) context, so later saves in that scope are not poisoned.
        using (var scope = _scopes.CreateScope())
        {
            var writer = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            writer.ComplianceNotifications.AddRange(recipients.Select(userId => new ComplianceNotification
            {
                TargetUserId = userId, Title = title, Message = message, CertificateId = cert.Id, Type = type, CreatedAt = now
            }));
            await writer.SaveChangesAsync();
        }

        try
        {
            var emails = await EmailAddressesAsync(_db, recipients);
            if (emails.Count == 0) return;
            var subject = $"SPIC ONE Compliance: {title} — {docType}";
            var body = $"<p>{WebUtility.HtmlEncode(message)}</p><p>Open SPIC ONE and go to Compliance to view the certificate.</p>";
            // Switch on: the notification library sends it unless it cannot reproduce these exact messages; then the old path below.
            if (_moduleSwitch.IsOn(NotificationModules.Compliance) && await TryQueueAsync(recipients, emails, subject, body, cert.Id, type)) return;
            var mail = _mail;
            var log = _log;
            _ = Task.Run(async () =>
            {
                try { await mail.TrySendAsync(emails, subject, body); }
                catch (Exception ex) { log.LogWarning(ex, "Compliance mail task failed."); }
            });
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not prepare Compliance email for certificate {Id} ({Type}).", cert.Id, type);
        }
    }

    /// <summary>
    /// True when the event is handled: queued through the notification library, or deliberately not sent because
    /// <c>Compliance:EmailEnabled</c> is not true (the old path would send nothing either). False when the library cannot
    /// reproduce the messages exactly, so the old path must send them. Never throws; a failed enqueue sends by the old path
    /// (one warning).
    /// </summary>
    private async Task<bool> TryQueueAsync(IReadOnlyList<string> recipients, List<string> emails, string subject, string body, int certificateId, ComplianceNotificationType type)
    {
        try
        {
            if (!EmailEnabled())
            {
                _log.LogInformation("Compliance mail skipped (Compliance:EmailEnabled is off) ({Count} recipient(s)).", recipients.Count);
                return true;
            }

            var request = ComplianceEmail.Build(_mailOptions.Value, _emailOptions.CurrentValue, recipients, emails, subject, body);
            if (request is null)
            {
                _log.LogWarning("A Compliance email for certificate {Id} ({Type}) cannot be queued exactly as it is sent today; it is sent directly.", certificateId, type);
                return false;
            }

            // A scope of its own: the mail is sent after the event is saved and never rolls back with it, and the caller's context is not shared.
            using var scope = _scopes.CreateScope();
            await scope.ServiceProvider.GetRequiredService<INotificationService>().EnqueueAsync(request);
            return true;
        }
        catch (Exception ex)
        {
            // The enqueue saves in one transaction, so a failure means nothing was queued: the old path sends it (a repeat is harmless, a lost email is not).
            // Only the exception type is logged: its message could carry an address.
            _log.LogWarning("The Compliance email for certificate {Id} ({Type}) could not be queued ({Error}); it is sent directly.", certificateId, type, ex.GetType().Name);
            return false;
        }
    }

    private static int _warnedMalformed;

    /// <summary>True only when Compliance:EmailEnabled is exactly "true"; a malformed value is off plus one warning per process (as the old mail service does).</summary>
    private bool EmailEnabled()
    {
        var raw = _config["Compliance:EmailEnabled"];
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (bool.TryParse(raw.Trim(), out var on)) return on;
        if (Interlocked.Exchange(ref _warnedMalformed, 1) == 0)
            _log.LogWarning("Compliance:EmailEnabled has the value \"{Value}\", which is not true or false; treating it as off.", raw);
        return false;
    }

    /// <summary>The address each recipient is mailed at: the Identity email only, no employee-record fallback (extracted unchanged).</summary>
    internal static Task<List<string>> EmailAddressesAsync(AppDbContext db, IReadOnlyList<string> recipients) =>
        db.Users.AsNoTracking()
            .Where(u => recipients.Contains(u.Id) && u.Email != null && u.Email != "")
            .Select(u => u.Email!).ToListAsync();

    /// <summary>Title (short) and message (names the document, state, stage and actor) for one event.</summary>
    internal static (string Title, string Message) Compose(ComplianceCertificate cert, ComplianceNotificationType type,
        ComplianceStage? stage, string docType, string? stateName, string actor, DateOnly today)
    {
        var label = string.IsNullOrWhiteSpace(stateName) ? docType : $"{docType} ({stateName})";
        string title, message;
        switch (type)
        {
            case ComplianceNotificationType.ApprovalNeeded:
            {
                title = "Approval needed";
                var s = stage ?? ComplianceStage.State;
                var previous = PreviousRequiredStage(cert, s);
                message = previous is null
                    ? $"{label} was submitted by {actor} and is waiting for {s} approval."
                    : $"{label} was approved at {previous} stage by {actor} and now needs {s} approval.";
                break;
            }
            case ComplianceNotificationType.StageApproved:
            {
                title = "Certificate approved";
                var s = stage ?? ComplianceStage.State;
                var next = ComplianceWorkflow.NextStage(s, cert.ReqState, cert.ReqCentral, cert.ReqGovernment);
                message = next is null
                    ? $"{label} was approved at {s} stage by {actor}."
                    : $"{label} was approved at {s} stage by {actor} and is now waiting for {next} approval.";
                break;
            }
            case ComplianceNotificationType.Rejected:
            {
                title = "Certificate rejected";
                var s = stage ?? cert.RejectedStage;
                var reason = string.IsNullOrWhiteSpace(cert.RejectionReason) ? null : cert.RejectionReason.Trim();
                message = $"{label} was rejected{(s is null ? string.Empty : $" at {s} stage")} by {actor}." + (reason is null ? string.Empty : $" Reason: {reason}");
                break;
            }
            case ComplianceNotificationType.Completed:
                title = "Certificate approved and complete";
                message = stage is null
                    ? $"{label} was submitted by {actor} and needs no approval, so it is approved and complete."
                    : $"{label} was approved at {stage} stage by {actor} and is now approved and complete.";
                break;
            case ComplianceNotificationType.ExpiringSoon:
            {
                title = "Certificate expiring soon";
                var days = ComplianceWorkflow.DaysLeft(cert.DateOfExpiry, today);
                message = $"{label} expires on {cert.DateOfExpiry:dd MMM yyyy}" + (days is null ? "." : days == 0 ? " (today)." : $" ({days} day{(days == 1 ? "" : "s")} left).");
                break;
            }
            default:
            {
                title = "Certificate expired";
                var days = ComplianceWorkflow.DaysLeft(cert.DateOfExpiry, today);
                message = $"{label} expired on {cert.DateOfExpiry:dd MMM yyyy}" + (days is null ? "." : $" ({-days} day{(days == -1 ? "" : "s")} ago).");
                break;
            }
        }
        if (message.Length > MaxMessage) message = message[..(MaxMessage - 1)] + "…";
        return (title, message);
    }

    /// <summary>The required stage just before <paramref name="stage"/> in this certificate's chain, or null for the first.</summary>
    private static ComplianceStage? PreviousRequiredStage(ComplianceCertificate cert, ComplianceStage stage)
    {
        ComplianceStage? previous = null;
        foreach (var s in new[] { ComplianceStage.State, ComplianceStage.Central, ComplianceStage.Government })
        {
            if (s >= stage) break;
            var required = s switch
            {
                ComplianceStage.State => cert.ReqState,
                ComplianceStage.Central => cert.ReqCentral,
                _ => cert.ReqGovernment
            };
            if (required) previous = s;
        }
        return previous;
    }
}
