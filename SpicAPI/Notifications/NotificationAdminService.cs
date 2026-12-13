using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Spic.Infrastructure.Data;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;
using SPIC.Core.Notifications;
using SPIC.Notifications;
using SPIC.Notifications.Abstractions;

namespace SpicAPI.Notifications;

/// <summary>
/// The administrator's view of the notification outbox: paged list, counts, detail and the message actions (resend, resend an
/// Unknown row, mark sent, cancel). Every action locks the row (SELECT ... FOR UPDATE on PostgreSQL), checks the status rule,
/// changes the row and writes one <see cref="NotificationAdminAction"/> row, all in one transaction. Never logs a recipient,
/// body or key.
/// </summary>
public sealed class NotificationAdminService
{
    private const int MaxRecipientSearch = 200;
    private const string DeletedClientPrefix = "ext:id:";

    private readonly AppDbContext _db;
    private readonly IOptionsMonitor<NotificationOptions> _options;
    private readonly IEnumerable<INotificationChannel> _channels;
    private readonly ILogger<NotificationAdminService> _log;

    public NotificationAdminService(AppDbContext db, IOptionsMonitor<NotificationOptions> options,
        IEnumerable<INotificationChannel> channels, ILogger<NotificationAdminService> log)
    {
        _db = db;
        _options = options;
        _channels = channels;
        _log = log;
    }

    // ---------------------------------------------------------------- queries

    private IQueryable<NotificationMessage> Filter(NotificationAdminQuery q, bool withStatus)
    {
        var rows = _db.NotificationMessages.AsNoTracking().AsQueryable();
        if (withStatus && q.Status is NotificationStatus status) rows = rows.Where(m => m.Status == status);
        if (q.Channel is NotificationChannelKind channel) rows = rows.Where(m => m.Channel == channel);
        if (!string.IsNullOrWhiteSpace(q.SourceModule)) { var module = q.SourceModule.Trim(); rows = rows.Where(m => m.SourceModule == module); }
        if (q.ClientId is int clientId) rows = rows.Where(m => m.ClientId == clientId);
        if (q.FromUtc is DateTime from) rows = rows.Where(m => m.CreatedAt >= from);
        if (q.ToUtc is DateTime to) rows = rows.Where(m => m.CreatedAt < to);
        var search = q.Recipient?.Trim();
        if (!string.IsNullOrEmpty(search))
        {
            if (search.Length > MaxRecipientSearch) search = search[..MaxRecipientSearch];
            var needle = search.ToLower();
            rows = rows.Where(m => m.Recipient.ToLower().Contains(needle));
        }
        return rows;
    }

    public async Task<PageResult<NotificationAdminMessageRowDto>> ListAsync(NotificationAdminQuery q, CancellationToken ct)
    {
        var page = Math.Max(1, q.Page);
        var size = Math.Clamp(q.PageSize, 1, 100);
        var filtered = Filter(q, withStatus: true);
        var total = await filtered.CountAsync(ct);
        var rows = await filtered
            .OrderByDescending(m => m.CreatedAt).ThenBy(m => m.Id)
            .Skip((page - 1) * size).Take(size)
            .Select(m => new RowSource
            {
                Id = m.Id, Channel = m.Channel, Recipient = m.Recipient, TargetUserId = m.TargetUserId, Title = m.Title,
                SourceModule = m.SourceModule, ClientId = m.ClientId, Status = m.Status, Sensitive = m.Sensitive,
                AttemptCount = m.AttemptCount, RequeueCount = m.RequeueCount, ErrorCode = m.ErrorCode, CreatedAt = m.CreatedAt,
                SentAt = m.SentAt, NextAttemptAt = m.NextAttemptAt,
            })
            .ToListAsync(ct);

        var clientIds = rows.Where(r => r.ClientId != null).Select(r => r.ClientId!.Value).Distinct().ToList();
        var names = clientIds.Count == 0
            ? new Dictionary<int, string>()
            : await _db.NotificationApiClients.AsNoTracking().Where(c => clientIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Name, ct);

        return new PageResult<NotificationAdminMessageRowDto>
        {
            Items = rows.Select(r => ToRow(r, names)).ToList(),
            Total = total,
            Page = page,
            PageSize = size,
        };
    }

    public async Task<List<NotificationAdminCountDto>> CountsAsync(NotificationAdminQuery q, CancellationToken ct) =>
        await Filter(q, withStatus: false)
            .GroupBy(m => new { m.Channel, m.Status })
            .Select(g => new NotificationAdminCountDto { Channel = g.Key.Channel, Status = g.Key.Status, Count = g.Count() })
            .ToListAsync(ct);

    public async Task<List<string>> ModulesAsync(CancellationToken ct) =>
        await _db.NotificationMessages.AsNoTracking().Select(m => m.SourceModule).Distinct().OrderBy(m => m).ToListAsync(ct);

    public async Task<NotificationAdminMessageDetailDto?> DetailAsync(Guid id, CancellationToken ct)
    {
        var m = await _db.NotificationMessages.AsNoTracking().Where(x => x.Id == id)
            .Select(x => new
            {
                Row = new RowSource
                {
                    Id = x.Id, Channel = x.Channel, Recipient = x.Recipient, TargetUserId = x.TargetUserId, Title = x.Title,
                    SourceModule = x.SourceModule, ClientId = x.ClientId, Status = x.Status, Sensitive = x.Sensitive,
                    AttemptCount = x.AttemptCount, RequeueCount = x.RequeueCount, ErrorCode = x.ErrorCode, CreatedAt = x.CreatedAt,
                    SentAt = x.SentAt, NextAttemptAt = x.NextAttemptAt,
                },
                x.SourceKey, x.Body, x.HtmlBody, x.PayloadJson, x.DeviceId, x.Priority, x.ProviderMessageId, x.ErrorMessage,
                x.LockedUntil, x.DeliveredAt, x.ReadAt, x.ExpiresAt,
            })
            .FirstOrDefaultAsync(ct);
        if (m is null) return null;

        string? clientName = null;
        if (m.Row.ClientId is int cid)
            clientName = await _db.NotificationApiClients.AsNoTracking().Where(c => c.Id == cid).Select(c => c.Name).FirstOrDefaultAsync(ct);
        var names = m.Row.ClientId is int c2 && clientName != null ? new Dictionary<int, string> { [c2] = clientName } : new Dictionary<int, string>();

        string? platform = null, deviceName = null;
        if (m.DeviceId is int did)
        {
            var dev = await _db.NotificationDevices.AsNoTracking().Where(d => d.Id == did).Select(d => new { d.Platform, d.DeviceName }).FirstOrDefaultAsync(ct);
            platform = dev?.Platform.ToString();
            deviceName = dev?.DeviceName;
        }

        string? targetName = null;
        if (!string.IsNullOrEmpty(m.Row.TargetUserId))
            targetName = await _db.Users.AsNoTracking().Where(u => u.Id == m.Row.TargetUserId).Select(u => u.Name).FirstOrDefaultAsync(ct);

        var attachments = await _db.NotificationAttachments.AsNoTracking().Where(a => a.MessageId == id).OrderBy(a => a.Id)
            .Select(a => new NotificationAdminAttachmentDto { FileName = a.FileName, ContentType = a.ContentType, SizeBytes = a.Content.Length })
            .ToListAsync(ct);

        var idText = id.ToString("D");
        var history = await _db.NotificationAdminActions.AsNoTracking()
            .Where(a => a.TargetType == "Message" && a.TargetId == idText)
            .OrderByDescending(a => a.At).ThenByDescending(a => a.Id)
            .Select(a => new NotificationAdminAuditDto { At = a.At, UserName = a.UserName, Action = a.Action, Detail = a.Detail })
            .ToListAsync(ct);

        var row = ToRow(m.Row, names);
        var sensitive = m.Row.Sensitive;
        return new NotificationAdminMessageDetailDto
        {
            Id = row.Id, Channel = row.Channel, Recipient = row.Recipient, TargetUserId = row.TargetUserId, Title = row.Title,
            SourceModule = row.SourceModule, SourceLabel = row.SourceLabel, Status = row.Status, Sensitive = row.Sensitive,
            AttemptCount = row.AttemptCount, RequeueCount = row.RequeueCount, ErrorCode = row.ErrorCode, CreatedAt = row.CreatedAt,
            SentAt = row.SentAt, NextAttemptAt = row.NextAttemptAt, Actions = row.Actions,
            SourceKey = m.SourceKey,
            Body = sensitive ? null : m.Body,
            HtmlBody = sensitive ? null : m.HtmlBody,
            PayloadJson = sensitive ? null : m.PayloadJson,
            ClientId = m.Row.ClientId, ClientName = clientName, DeviceId = m.DeviceId, DevicePlatform = platform, DeviceName = deviceName,
            TargetUserName = targetName, Priority = m.Priority, ProviderMessageId = m.ProviderMessageId, ErrorMessage = m.ErrorMessage,
            LockedUntil = m.LockedUntil, DeliveredAt = m.DeliveredAt, ReadAt = m.ReadAt, ExpiresAt = m.ExpiresAt,
            Attachments = attachments, History = history,
        };
    }

    // ---------------------------------------------------------------- actions

    public async Task<NotificationAdminActionResult> ApplyAsync(Guid id, NotificationAdminMessageAction action, bool confirmDuplicate,
        string userId, string userName, CancellationToken ct)
    {
        // The pool retries on failure, and a user-started transaction must run inside the execution strategy.
        var strategy = _db.Database.CreateExecutionStrategy();
        var outcome = await strategy.ExecuteAsync(async () =>
        {
            _db.ChangeTracker.Clear();
            await using var tx = await _db.Database.BeginTransactionAsync(ct);

            NotificationMessage? msg;
            if (_db.Database.IsNpgsql())
            {
                var locked = await _db.NotificationMessages
                    .FromSqlRaw("SELECT * FROM \"NotificationMessages\" WHERE \"Id\" = {0} FOR UPDATE", id)
                    .ToListAsync(ct);
                msg = locked.SingleOrDefault();
            }
            else
            {
                msg = await _db.NotificationMessages.FirstOrDefaultAsync(m => m.Id == id, ct);
            }

            if (msg is null) return Refuse(NotificationAdminOutcome.NotFound, "Message not found.");
            if (msg.Status == NotificationStatus.Sending)
                return Refuse(NotificationAdminOutcome.Conflict, "This message is being sent right now. Try again in a minute.");
            if (msg.Sensitive)
                return Refuse(NotificationAdminOutcome.BadRequest, "Sensitive messages cannot be changed.");
            if (!NotificationAdminRules.IsAllowed(action, msg.Status, msg.Sensitive))
                return Refuse(NotificationAdminOutcome.Conflict, $"This action is not available for a {msg.Status} message.");
            if (action == NotificationAdminMessageAction.ResendUnknown && !confirmDuplicate)
                return Refuse(NotificationAdminOutcome.BadRequest, "Confirm that the recipient may get this message twice.");

            var now = DateTime.UtcNow;
            var old = msg.Status;
            var detailNote = "";
            switch (action)
            {
                case NotificationAdminMessageAction.Resend:
                case NotificationAdminMessageAction.ResendUnknown:
                    msg.Status = NotificationStatus.Queued;
                    msg.AttemptCount = 0;
                    msg.RequeueCount += 1;
                    msg.NextAttemptAt = now;
                    msg.LockedUntil = null;
                    msg.ErrorCode = null;
                    msg.ErrorMessage = null;
                    if (msg.ExpiresAt is DateTime exp && exp <= now)
                    {
                        msg.ExpiresAt = null;
                        detailNote = "; expiry cleared";
                    }
                    break;
                case NotificationAdminMessageAction.MarkSent:
                    msg.Status = NotificationStatus.Sent;
                    msg.LockedUntil = null;
                    msg.ErrorCode = NotificationAdminRules.MarkedSentCode;
                    msg.ErrorMessage = NotificationAdminRules.MarkedSentMessage;
                    var attachments = await _db.NotificationAttachments.Where(a => a.MessageId == id).ToListAsync(ct);
                    foreach (var a in attachments) a.Content = Array.Empty<byte>();
                    break;
                case NotificationAdminMessageAction.Cancel:
                    msg.Status = NotificationStatus.Skipped;
                    msg.LockedUntil = null;
                    msg.ErrorCode = NotificationAdminRules.CancelledCode;
                    msg.ErrorMessage = NotificationAdminRules.CancelledMessage;
                    break;
            }

            _db.NotificationAdminActions.Add(new NotificationAdminAction
            {
                At = now,
                UserId = Truncate(userId, 450),
                UserName = Truncate(userName, 256),
                Action = action.ToString(),
                TargetType = "Message",
                TargetId = id.ToString("D"),
                Detail = $"{old} -> {msg.Status}{detailNote}",
            });
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return new ApplyOutcome(true, NotificationAdminOutcome.Ok, "Done.");
        });

        if (!outcome.Success)
            return new NotificationAdminActionResult { Success = false, Message = outcome.Message, Outcome = outcome.Outcome };

        _log.LogInformation("Notification admin action {Action} on message {MessageId} by user {UserId}", action, id, userId);
        _db.ChangeTracker.Clear();
        return new NotificationAdminActionResult
        {
            Success = true,
            Message = "Done.",
            Outcome = NotificationAdminOutcome.Ok,
            Row = await DetailAsync(id, ct),
        };
    }

    // ---------------------------------------------------------------- helpers

    private sealed record ApplyOutcome(bool Success, NotificationAdminOutcome Outcome, string Message);

    private static ApplyOutcome Refuse(NotificationAdminOutcome outcome, string message) => new(false, outcome, message);

    private static string Truncate(string? value, int max) => string.IsNullOrEmpty(value) ? "" : value.Length <= max ? value : value[..max];

    private sealed class RowSource
    {
        public Guid Id { get; set; }
        public NotificationChannelKind Channel { get; set; }
        public string Recipient { get; set; } = "";
        public string? TargetUserId { get; set; }
        public string Title { get; set; } = "";
        public string SourceModule { get; set; } = "";
        public int? ClientId { get; set; }
        public NotificationStatus Status { get; set; }
        public bool Sensitive { get; set; }
        public int AttemptCount { get; set; }
        public int RequeueCount { get; set; }
        public string? ErrorCode { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? SentAt { get; set; }
        public DateTime NextAttemptAt { get; set; }
    }

    private static NotificationAdminMessageRowDto ToRow(RowSource r, IReadOnlyDictionary<int, string> clientNames) => new()
    {
        Id = r.Id, Channel = r.Channel, Recipient = r.Recipient, TargetUserId = r.TargetUserId, Title = r.Title,
        SourceModule = r.SourceModule, SourceLabel = Label(r, clientNames), Status = r.Status, Sensitive = r.Sensitive,
        AttemptCount = r.AttemptCount, RequeueCount = r.RequeueCount, ErrorCode = r.ErrorCode, CreatedAt = r.CreatedAt,
        SentAt = r.SentAt, NextAttemptAt = r.NextAttemptAt,
        Actions = NotificationAdminRules.ActionsFor(r.Status, r.Sensitive).Select(a => a.ToString()).ToList(),
    };

    private static string? Label(RowSource r, IReadOnlyDictionary<int, string> clientNames)
    {
        if (r.ClientId is int id && clientNames.TryGetValue(id, out var name)) return name;
        if (r.SourceModule.StartsWith(DeletedClientPrefix, StringComparison.Ordinal))
        {
            var n = r.SourceModule[DeletedClientPrefix.Length..];
            if (n.Length > 0 && n.All(char.IsAsciiDigit)) return "Deleted client " + n;
        }
        return null;
    }
}
