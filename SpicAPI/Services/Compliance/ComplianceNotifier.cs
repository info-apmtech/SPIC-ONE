using System.Net;
using Microsoft.EntityFrameworkCore;
using Spic.Infrastructure.Data;
using SPIC.Core.Compliance;
using SPIC.Core.Entities;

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

    public ComplianceNotifier(AppDbContext db, ComplianceAccess access, ComplianceMailService mail, IServiceScopeFactory scopes, ILogger<ComplianceNotifier> log)
    {
        _scopes = scopes;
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
