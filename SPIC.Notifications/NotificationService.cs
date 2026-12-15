using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using SPIC.Core.Entities;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Dispatch;
using SPIC.Notifications.Recipients;
using SPIC.WhatsApp.Models;
using Spic.Infrastructure.Data;

namespace SPIC.Notifications;

/// <summary>
/// Turns a request into outbox rows. <see cref="EnqueueAsync"/> never resolves or calls an <see cref="INotificationChannel"/>:
/// delivery is the dispatcher's job, so a provider outage cannot slow or fail the caller. <see cref="SendNowAsync"/> is
/// the one inline path (OTP and other time-critical sends).
/// </summary>
public sealed class NotificationService : INotificationService
{
    /// <summary>The title stored on every sensitive row; the caller's title (an email subject) is used in memory only.</summary>
    public const string SensitiveTitle = "Sensitive message";
    private const int MaxTitleLength = 200;
    private const int MaxRecipientLength = 200;

    private static readonly NotificationChannelKind[] PushKinds =
        { NotificationChannelKind.Fcm, NotificationChannelKind.Apns, NotificationChannelKind.WebPush, NotificationChannelKind.Windows };

    private static readonly NotificationStatus[] RequeueableStatuses =
        { NotificationStatus.Failed, NotificationStatus.NotSent, NotificationStatus.Skipped, NotificationStatus.Expired };

    private readonly IServiceScopeFactory _scopes;
    private readonly INotificationAudienceResolver _audiences;
    private readonly INotificationContactResolver _contacts;
    private readonly IOptionsMonitor<WhatsAppOptions> _whatsApp;
    private readonly IOptionsMonitor<NotificationOptions> _options;
    private readonly NotificationSignal _signal;
    private readonly ILogger<NotificationService> _log;

    public NotificationService(IServiceScopeFactory scopes, INotificationAudienceResolver audiences, INotificationContactResolver contacts,
        IOptionsMonitor<WhatsAppOptions> whatsApp, IOptionsMonitor<NotificationOptions> options, NotificationSignal signal, ILogger<NotificationService> log)
    {
        _scopes = scopes;
        _audiences = audiences;
        _contacts = contacts;
        _whatsApp = whatsApp;
        _options = options;
        _signal = signal;
        _log = log;
    }

    /// <summary>
    /// Saves the request as outbox rows. Throws <see cref="ArgumentException"/> for an invalid request and lets storage
    /// exceptions propagate (the caller must learn that the message could not be queued); never calls a provider.
    /// </summary>
    public async Task<NotificationReceipt> EnqueueAsync(NotificationRequest request, AppDbContext? db = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Sensitive) throw new ArgumentException("Sensitive content is sent with SendNowAsync, not queued.", nameof(request));
        var channels = Validate(request);

        // The caller's own context: add only, the caller commits (or rolls back) together with its own change. The existing
        // rows of the key are locked (FOR UPDATE) only when the caller has a transaction open on PostgreSQL: the lock then
        // lasts until the caller commits. Without one a lock would end with its own statement, so none is taken.
        if (db != null)
            return await BuildAsync(request, channels, db, lockExisting: db.Database.IsNpgsql() && db.Database.CurrentTransaction != null, ct);

        // Own scope. Two callers racing on the same SourceKey: the loser's save hits the unique index; its second
        // pass finds the winner's rows and counts them AlreadyPresent. Every row of a failed save is discarded with that scope.
        // On PostgreSQL the read and the save run in one transaction that locks the key's existing rows (as the admin
        // Resend does), so a second repeat waits for the first and then sees the row it requeued (Queued, or already
        // claimed) instead of the Failed row it would otherwise have read: only one caller requeues a row.
        var attempts = request.SourceKey != null && !request.Sensitive ? 2 : 1;
        for (var attempt = 1; ; attempt++)
        {
            using var scope = _scopes.CreateScope();
            var own = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            try
            {
                NotificationReceipt receipt;
                if (own.Database.IsNpgsql())
                {
                    // The API's pool retries on failure, and a user-started transaction must run inside the execution strategy.
                    receipt = await own.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
                    {
                        own.ChangeTracker.Clear();
                        await using var tx = await own.Database.BeginTransactionAsync(ct);
                        var built = await BuildAsync(request, channels, own, lockExisting: true, ct);
                        await own.SaveChangesAsync(ct);
                        await tx.CommitAsync(ct);
                        return built;
                    });
                }
                else
                {
                    receipt = await BuildAsync(request, channels, own, lockExisting: false, ct);
                    await own.SaveChangesAsync(ct);
                }
                // Committed: wake the dispatcher now rather than at its next poll. (A caller's own db is not committed yet.)
                _signal.Notify();
                return receipt;
            }
            catch (DbUpdateException ex) when (attempt < attempts && IsUniqueViolation(ex))
            {
                // The type only: with "Include Error Detail" the exception carries the duplicate key, which holds the recipient.
                _log.LogInformation("Notification enqueue for {Module} hit a duplicate ({ExceptionType}, concurrent caller); re-reading.",
                    request.SourceModule, ex.GetType().Name);
            }
        }
    }

    /// <summary>
    /// Sends one message to one recipient on one channel inline and returns the provider's answer (including a
    /// provider-generated code). Throws <see cref="ArgumentException"/> for an invalid request and lets storage exceptions
    /// (recipient lookup, saving the row) propagate, in which case nothing was sent. A row with the same SourceKey that
    /// already exists is reported as a failed result, not sent again. A provider failure is returned as a result, never thrown.
    /// The row is written as Sending first (shaped for storage when <c>Sensitive</c>: title replaced by
    /// <see cref="SensitiveTitle"/>, no body, data, template parameters, attachments or key, phone masked); the channel
    /// gets the real values (title included) and <paramref name="secretText"/>
    /// in memory only. A failure is never retried by the dispatcher: it is recorded as Failed, except that a send that
    /// was cut off by the timeout or threw without a clear provider answer is recorded as Unknown on SMS and WhatsApp
    /// and on any sensitive row. The returned
    /// <c>Error</c> never contains the secret or the real recipient.
    /// <para>If the process dies mid-send, the row is left Sending and the stale-lock sweep handles it: a sensitive,
    /// SMS or WhatsApp row becomes Unknown; a non-sensitive Email row is requeued and may be sent again by the
    /// dispatcher (accepted: an email repeat is harmless).</para>
    /// </summary>
    public async Task<NotificationSendResult> SendNowAsync(NotificationRequest request, string? secretText = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var channels = Validate(request);
        if (channels.Count != 1) throw new ArgumentException("SendNowAsync takes exactly one channel.", nameof(request));
        if (request.Audience != null || request.UserIds.Count + request.EmailAddresses.Count + request.PhoneNumbers.Count != 1)
            throw new ArgumentException("SendNowAsync takes exactly one recipient and no audience.", nameof(request));

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var userIds = request.UserIds.Where(u => !string.IsNullOrWhiteSpace(u)).Select(u => u.Trim()).ToList();
        var candidates = await ExpandAsync(request, channels, userIds, db, ct);
        if (candidates.Count != 1)
            throw new ArgumentException(candidates.Count == 0
                ? "The recipient has no usable address for this channel."
                : "SendNowAsync takes exactly one recipient (the user has several devices).", nameof(request));

        var c = candidates[0];
        var now = DateTime.UtcNow;
        var stored = NewRow(request, c, now, Serialize(BuildPayload(request, shapeForStorage: true)), shapeForStorage: true);
        stored.Status = NotificationStatus.Sending;
        stored.AttemptCount = 1;
        // Locked like a claimed row, so a crash mid-send is swept (to Unknown when sensitive or SMS/WhatsApp).
        stored.LockedUntil = now.AddSeconds(_options.CurrentValue.EffectiveLockSeconds);

        try
        {
            db.Set<NotificationMessage>().Add(stored);
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            return new NotificationSendResult(Guid.Empty, false, "A message with this SourceKey was already recorded; not sent again.", null);
        }

        // What the channel sees: the same row with the real body, recipient and attachments, never saved.
        var real = NewRow(request, c, now, stored.PayloadJson, shapeForStorage: false);
        real.Id = stored.Id;
        real.Status = stored.Status;
        real.AttemptCount = stored.AttemptCount;
        real.LockedUntil = stored.LockedUntil;
        real.Recipient = stored.Recipient;
        var delivery = new NotificationDelivery(real, c.Recipient, BuildPayload(request, shapeForStorage: false), real.Attachments, secretText);

        var result = await scope.ServiceProvider.GetRequiredService<NotificationProcessor>().SendNowAndRecordAsync(real, delivery, ct);
        var ok = result.Outcome == ChannelOutcome.Sent;
        var error = ok ? null : NotificationProcessor.Clean(result.ErrorMessage ?? result.Outcome.ToString(), int.MaxValue, delivery);
        return new NotificationSendResult(stored.Id, ok, error, result.ProviderGeneratedCode);
    }

    private static bool IsUniqueViolation(DbUpdateException ex) => ex.InnerException is PostgresException { SqlState: "23505" };

    // ---- validation ------------------------------------------------------------------------------

    private List<NotificationChannelKind> Validate(NotificationRequest r)
    {
        if (string.IsNullOrWhiteSpace(r.Title)) throw new ArgumentException("Title is required.", nameof(r));
        if (string.IsNullOrWhiteSpace(r.SourceModule)) throw new ArgumentException("SourceModule is required.", nameof(r));

        var channels = r.Channels.ToList();
        if (r.AllPushChannels) channels.AddRange(PushKinds);
        channels = channels.Distinct().ToList();
        if (channels.Count == 0) throw new ArgumentException("At least one channel is required.", nameof(r));

        if (r.EmailAsOneMessage)
        {
            if (r.UserIds.Count > 0 || r.Audience != null)
                throw new ArgumentException("EmailAsOneMessage takes listed email addresses only, not user ids or an audience.", nameof(r));
            if (channels.Any(c => c != NotificationChannelKind.Email))
                throw new ArgumentException("EmailAsOneMessage is for the Email channel only.", nameof(r));
            if (OneMessageAddresses(r).Count == 0)
                throw new ArgumentException("EmailAsOneMessage needs at least one email address.", nameof(r));
        }

        var hasRecipient = r.UserIds.Count > 0 || r.EmailAddresses.Count > 0 || r.PhoneNumbers.Count > 0 || r.Audience != null;
        if (!hasRecipient) throw new ArgumentException("At least one recipient or an audience is required.", nameof(r));

        var max = _options.CurrentValue.MaxAttachmentBytes;
        long total = r.Attachments.Sum(a => (long)(a.Content?.Length ?? 0));
        if (total > max) throw new ArgumentException($"Attachments total {total} bytes; the limit is {max}.", nameof(r));

        if (channels.Contains(NotificationChannelKind.WhatsApp) && r.WhatsAppTemplate == null && !r.AllowWhatsAppFreeText)
            throw new ArgumentException("WhatsApp needs a template unless free text is allowed.", nameof(r));

        return channels;
    }

    // ---- building the rows -----------------------------------------------------------------------

    private sealed record Candidate(NotificationChannelKind Channel, string Recipient, string? UserId, int? DeviceId);

    private async Task<NotificationReceipt> BuildAsync(NotificationRequest r, List<NotificationChannelKind> channels, AppDbContext db, bool lockExisting, CancellationToken ct)
    {
        var userIds = r.UserIds.Where(u => !string.IsNullOrWhiteSpace(u)).Select(u => u.Trim()).ToList();
        if (r.Audience != null) userIds.AddRange(await _audiences.ResolveUserIdsAsync(r.Audience, db, ct));
        userIds = userIds.Distinct(StringComparer.Ordinal).ToList();

        var candidates = await ExpandAsync(r, channels, userIds, db, ct);
        var now = DateTime.UtcNow;
        var existing = await LoadExistingAsync(r, db, lockExisting, ct);
        var payloadJson = Serialize(BuildPayload(r, shapeForStorage: true));

        var ids = new List<Guid>();
        int created = 0, requeued = 0, alreadyPresent = 0;

        foreach (var c in candidates)
        {
            if (existing.TryGetValue((c.Channel, c.Recipient), out var row))
            {
                ids.Add(row.Id);
                if (RequeueableStatuses.Contains(row.Status))
                {
                    row.Status = NotificationStatus.Queued;
                    row.AttemptCount = 0;
                    row.RequeueCount++;
                    row.NextAttemptAt = now;
                    row.LockedUntil = null;
                    row.ErrorCode = null;
                    row.ErrorMessage = null;
                    // The old bytes were emptied at the final status: the new request's bytes replace them.
                    if (c.Channel == NotificationChannelKind.Email) await ReplaceAttachmentsAsync(row, r, db, ct);
                    requeued++;
                }
                else alreadyPresent++;
                continue;
            }

            var message = NewRow(r, c, now, payloadJson, shapeForStorage: true);
            db.Set<NotificationMessage>().Add(message);
            if (r.SourceKey != null && !r.Sensitive) existing[(c.Channel, c.Recipient)] = message;
            ids.Add(message.Id);
            created++;
        }

        return new NotificationReceipt(ids.Distinct().ToList(), created, requeued, alreadyPresent);
    }

    /// <summary>Replaces the attachments of a requeued row with the request's (none when the request has none): never duplicated.</summary>
    private static async Task ReplaceAttachmentsAsync(NotificationMessage row, NotificationRequest r, AppDbContext db, CancellationToken ct)
    {
        var old = await db.Set<NotificationAttachment>().Where(a => a.MessageId == row.Id).ToListAsync(ct);
        db.Set<NotificationAttachment>().RemoveRange(old);
        foreach (var a in r.Attachments)
            db.Set<NotificationAttachment>().Add(new NotificationAttachment { MessageId = row.Id, FileName = a.FileName, ContentType = a.ContentType, Content = a.Content });
    }

    /// <summary>
    /// One Queued row. <paramref name="shapeForStorage"/> applies the sensitive rules (fixed title; no body, html, data,
    /// template parameters, attachments or key; phone masked); false gives the in-memory view a channel sends from.
    /// </summary>
    private static NotificationMessage NewRow(NotificationRequest r, Candidate c, DateTime now, string? payloadJson, bool shapeForStorage)
    {
        var hide = r.Sensitive && shapeForStorage;
        var message = new NotificationMessage
        {
            Id = Guid.NewGuid(),
            Channel = c.Channel,
            Recipient = hide && IsPhone(c.Channel) ? PhoneNumbers.Mask(c.Recipient) : c.Recipient,
            TargetUserId = c.UserId,
            DeviceId = c.DeviceId,
            Title = hide ? SensitiveTitle : Truncate(r.Title.Trim(), MaxTitleLength),
            Body = hide ? null : r.Body,
            HtmlBody = hide ? null : r.HtmlBody,
            PayloadJson = payloadJson,
            SourceModule = r.SourceModule.Trim(),
            SourceKey = r.Sensitive ? null : r.SourceKey,
            ClientId = r.ClientId,
            Status = NotificationStatus.Queued,
            Priority = r.Priority,
            Sensitive = r.Sensitive,
            NextAttemptAt = now,
            CreatedAt = now,
            ExpiresAt = r.ExpiresAt,
        };
        if (c.Channel == NotificationChannelKind.Email && !hide)
            foreach (var a in r.Attachments)
                message.Attachments.Add(new NotificationAttachment { MessageId = message.Id, FileName = a.FileName, ContentType = a.ContentType, Content = a.Content });
        return message;
    }

    private async Task<List<Candidate>> ExpandAsync(NotificationRequest r, List<NotificationChannelKind> channels, List<string> userIds, AppDbContext db, CancellationToken ct)
    {
        var contacts = userIds.Count > 0 && channels.Any(c => c is NotificationChannelKind.Email or NotificationChannelKind.Sms or NotificationChannelKind.WhatsApp)
            ? await _contacts.ResolveAsync(userIds, r.ContactRule ?? NotificationContactRule.Default, r.PhoneFormat, db, ct)
            : new Dictionary<string, NotificationContact>();

        var list = new List<Candidate>();
        var seen = new HashSet<(NotificationChannelKind, string)>();
        void Add(NotificationChannelKind channel, string? recipient, string? userId, int? deviceId = null)
        {
            if (string.IsNullOrEmpty(recipient) || recipient.Length > MaxRecipientLength) return;
            var key = (channel, recipient);
            if (seen.Add(key)) list.Add(new Candidate(channel, recipient, userId, deviceId));
        }

        // Users first, so a row that is both a user's address and a listed address keeps its TargetUserId.
        foreach (var channel in channels)
        {
            switch (channel)
            {
                case NotificationChannelKind.Email:
                    foreach (var id in userIds) if (contacts.TryGetValue(id, out var ce)) Add(channel, ce.Email?.ToLowerInvariant(), id);
                    if (r.EmailAsOneMessage) Add(channel, OneMessageAddresses(r).FirstOrDefault(), null);
                    else foreach (var e in r.EmailAddresses) Add(channel, e?.Trim().ToLowerInvariant(), null);
                    break;
                case NotificationChannelKind.Sms:
                case NotificationChannelKind.WhatsApp:
                    foreach (var id in userIds) if (contacts.TryGetValue(id, out var cp)) Add(channel, cp.Phone, id);
                    foreach (var p in r.PhoneNumbers)
                    {
                        var phone = NotificationContactResolver.NormalizePhone(p, r.PhoneFormat, _whatsApp.CurrentValue.DefaultCountryCode);
                        if (phone == null) _log.LogWarning("Notification for {Module}: a listed phone number is not valid for the {Format} format; skipped.", r.SourceModule, r.PhoneFormat);
                        Add(channel, phone, null);
                    }
                    break;
                default:
                    break;
            }
        }

        var pushChannels = channels.Where(c => PushKinds.Contains(c)).ToList();
        if (pushChannels.Count > 0 && userIds.Count > 0)
        {
            var devices = await db.NotificationDevices.AsNoTracking()
                .Where(d => d.IsActive && userIds.Contains(d.UserId))
                .Select(d => new { d.Id, d.UserId, d.Platform }).ToListAsync(ct);
            foreach (var channel in pushChannels)
                foreach (var d in devices.Where(d => PushChannelFor(d.Platform) == channel).OrderBy(d => d.Id))
                    Add(channel, "device:" + d.Id, d.UserId, d.Id);
        }

        return list;
    }

    /// <summary>
    /// The rows already stored for the request's key. <paramref name="lockRows"/> (PostgreSQL, inside a transaction) reads
    /// them with <c>FOR UPDATE</c>, in Id order: a concurrent repeat waits here until this one commits and then reads the
    /// committed row, so a requeue is never made from a stale Failed row.
    /// </summary>
    private static async Task<Dictionary<(NotificationChannelKind, string), NotificationMessage>> LoadExistingAsync(NotificationRequest r, AppDbContext db,
        bool lockRows, CancellationToken ct)
    {
        var map = new Dictionary<(NotificationChannelKind, string), NotificationMessage>();
        if (r.SourceKey == null || r.Sensitive) return map;

        var module = r.SourceModule.Trim();
        var key = r.SourceKey;
        var stored = lockRows
            ? await db.Set<NotificationMessage>()
                .FromSqlRaw("SELECT * FROM \"NotificationMessages\" WHERE \"SourceModule\" = {0} AND \"SourceKey\" = {1} ORDER BY \"Id\" FOR UPDATE", module, key)
                .ToListAsync(ct)
            : await db.Set<NotificationMessage>().Where(m => m.SourceModule == module && m.SourceKey == key).ToListAsync(ct);
        foreach (var m in stored)
            map[(m.Channel, m.Recipient)] = m;
        // Rows the caller added to its own context and has not saved yet.
        foreach (var m in db.Set<NotificationMessage>().Local.Where(m => m.SourceModule == module && m.SourceKey == key))
            map[(m.Channel, m.Recipient)] = m;
        return map;
    }

    // ---- small helpers ---------------------------------------------------------------------------

    private static bool IsPhone(NotificationChannelKind c) => c is NotificationChannelKind.Sms or NotificationChannelKind.WhatsApp;

    private static NotificationChannelKind PushChannelFor(NotificationDevicePlatform p) => p switch
    {
        NotificationDevicePlatform.Android => NotificationChannelKind.Fcm,
        NotificationDevicePlatform.iOS or NotificationDevicePlatform.MacCatalyst => NotificationChannelKind.Apns,
        NotificationDevicePlatform.Web => NotificationChannelKind.WebPush,
        _ => NotificationChannelKind.Windows,
    };

    /// <summary>The listed addresses of a one-message email: trimmed, lower-cased, blanks and repeats (ignoring case) dropped, in order.</summary>
    private static List<string> OneMessageAddresses(NotificationRequest r) =>
        r.EmailAddresses.Where(e => !string.IsNullOrWhiteSpace(e)).Select(e => e.Trim().ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToList();

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    /// <summary><paramref name="shapeForStorage"/>: a sensitive request loses its Data and template parameters.</summary>
    private static NotificationPayload BuildPayload(NotificationRequest r, bool shapeForStorage)
    {
        var hide = r.Sensitive && shapeForStorage;
        return new NotificationPayload
        {
            Route = r.Route,
            Data = !hide && r.Data is { Count: > 0 } ? r.Data : null,
            ReplyToEmail = r.ReplyToEmail,
            ReplyToName = r.ReplyToName,
            Cc = r.Cc.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).ToList(),
            // A sensitive row is sent to exactly one recipient (SendNowAsync), so it never carries more.
            AlsoTo = hide || !r.EmailAsOneMessage ? new() : OneMessageAddresses(r).Skip(1).ToList(),
            // A sensitive template keeps its name and language only: the parameters are where the secret goes.
            WhatsAppTemplate = hide && r.WhatsAppTemplate != null ? r.WhatsAppTemplate with { BodyParameters = new() } : r.WhatsAppTemplate,
            AllowWhatsAppFreeText = r.AllowWhatsAppFreeText,
        };
    }

    private static string? Serialize(NotificationPayload payload)
    {
        var empty = payload.Route == null && payload.Data == null && payload.ReplyToEmail == null && payload.ReplyToName == null
                    && payload.Cc.Count == 0 && payload.AlsoTo.Count == 0 && payload.WhatsAppTemplate == null && !payload.AllowWhatsAppFreeText;
        return empty ? null : JsonSerializer.Serialize(payload);
    }
}
