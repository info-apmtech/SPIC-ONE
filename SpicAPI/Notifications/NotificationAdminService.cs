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
            if (action is NotificationAdminMessageAction.Resend or NotificationAdminMessageAction.ResendUnknown
                && await _db.NotificationAttachments.AnyAsync(a => a.MessageId == id && a.Content.Length == 0, ct))
                return Refuse(NotificationAdminOutcome.BadRequest, NotificationAdminRules.AttachmentGoneMessage);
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
                    msg.ProviderMessageId = null;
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
                    break;
                case NotificationAdminMessageAction.Cancel:
                    msg.Status = NotificationStatus.Skipped;
                    msg.LockedUntil = null;
                    msg.ErrorCode = NotificationAdminRules.CancelledCode;
                    msg.ErrorMessage = NotificationAdminRules.CancelledMessage;
                    break;
            }

            // Every final status empties the attachment bytes (MarkSent, Cancel); the attachment rows stay.
            if (NotificationStatusRules.IsFinal(msg.Status))
            {
                var attachments = await _db.NotificationAttachments.Where(a => a.MessageId == id).ToListAsync(ct);
                foreach (var a in attachments) a.Content = Array.Empty<byte>();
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

    // ---------------------------------------------------------------- API clients

    public async Task<NotificationStatus?> StatusOfAsync(Guid id, CancellationToken ct) =>
        await _db.NotificationMessages.AsNoTracking().Where(m => m.Id == id).Select(m => (NotificationStatus?)m.Status).FirstOrDefaultAsync(ct);

    public async Task<List<NotificationAdminClientDto>> ListClientsAsync(CancellationToken ct)
    {
        var clients = await _db.NotificationApiClients.AsNoTracking().OrderBy(c => c.Name).ThenBy(c => c.Id).ToListAsync(ct);
        var counts = await _db.NotificationMessages.AsNoTracking().Where(m => m.ClientId != null)
            .GroupBy(m => m.ClientId!.Value).Select(g => new { Id = g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Id, x => x.N, ct);
        return clients.Select(c => ToClientDto(c, counts.TryGetValue(c.Id, out var n) ? n : 0)).ToList();
    }

    /// <summary>The first problem of a create / update body, or null when it is valid. Names are matched against the enums, so "99" is not a role.</summary>
    public static string? ValidateClient(NotificationAdminClientEditDto? edit)
    {
        if (edit is null) return "Send the client details.";
        var name = edit.Name?.Trim() ?? "";
        if (name.Length < 1 || name.Length > 100) return "Name must be 1 to 100 characters.";
        if (edit.RateLimitPerMinute < 1 || edit.RateLimitPerMinute > 10000) return "Rate limit must be between 1 and 10000 per minute.";
        if (edit.AllowedChannels is null || edit.AllowedChannels.Length == 0) return "Choose at least one channel.";
        if (edit.AllowedChannels.Any(k => NotificationChannelMap.ToFlag(k) == NotificationChannelFlags.None)) return "Unknown channel.";
        var role = CanonicalName<AppRole>(edit.FixedAudienceRole);
        if (!string.IsNullOrWhiteSpace(edit.FixedAudienceRole))
        {
            if (role is null) return "Unknown audience role.";
            if (role == nameof(AppRole.Farmer)) return "An API client cannot target Farmers.";
        }
        if (!string.IsNullOrWhiteSpace(edit.FixedAudiencePermission) && CanonicalName<PagePermission>(edit.FixedAudiencePermission) is null)
            return "Unknown audience permission.";
        return null;
    }

    private static string? CanonicalName<TEnum>(string? value) where TEnum : struct, Enum
    {
        var v = value?.Trim();
        if (string.IsNullOrEmpty(v)) return null;
        return Enum.GetNames<TEnum>().FirstOrDefault(n => string.Equals(n, v, StringComparison.OrdinalIgnoreCase));
    }

    public Task<NotificationAdminResult<NotificationAdminClientKeyDto>> CreateClientAsync(NotificationAdminClientEditDto edit, string userId, string userName, CancellationToken ct)
    {
        var problem = ValidateClient(edit);
        if (problem != null) return Task.FromResult(NotificationAdminResult<NotificationAdminClientKeyDto>.Fail(NotificationAdminOutcome.BadRequest, problem));

        return InTransactionAsync(async () =>
        {
            var (key, hash, prefix) = NotifyKeys.Generate();
            var now = DateTime.UtcNow;
            var client = new NotificationApiClient
            {
                Name = edit.Name.Trim(), KeyHash = hash, KeyPrefix = prefix, IsActive = true, CreatedAt = now,
                AllowedChannels = NotificationChannelMap.ToFlags(edit.AllowedChannels),
                AllowUserTargeting = edit.AllowUserTargeting,
                FixedAudienceRole = CanonicalName<AppRole>(edit.FixedAudienceRole),
                FixedAudiencePermission = CanonicalName<PagePermission>(edit.FixedAudiencePermission),
                RateLimitPerMinute = edit.RateLimitPerMinute,
            };
            _db.NotificationApiClients.Add(client);
            await _db.SaveChangesAsync(ct);
            AddAudit(userId, userName, NotificationAdminActionNames.ClientCreate, "Client", client.Id.ToString(), $"Created; channels: {string.Join(", ", NotificationChannelMap.ToKinds(client.AllowedChannels))}");
            await _db.SaveChangesAsync(ct);
            return NotificationAdminResult<NotificationAdminClientKeyDto>.Ok(new NotificationAdminClientKeyDto { Client = ToClientDto(client, 0), Key = key });
        }, ct, "create", userId);
    }

    public Task<NotificationAdminResult<NotificationAdminClientDto>> UpdateClientAsync(int id, NotificationAdminClientEditDto edit, string userId, string userName, CancellationToken ct)
    {
        var problem = ValidateClient(edit);
        if (problem != null) return Task.FromResult(NotificationAdminResult<NotificationAdminClientDto>.Fail(NotificationAdminOutcome.BadRequest, problem));

        return InTransactionAsync(async () =>
        {
            var client = await LoadClientAsync(id, ct);
            if (client is null) return NotificationAdminResult<NotificationAdminClientDto>.Fail(NotificationAdminOutcome.NotFound, "Client not found.");

            var changed = new List<string>();
            void Set<T>(string field, T current, T next, Action<T> apply)
            {
                if (EqualityComparer<T>.Default.Equals(current, next)) return;
                apply(next);
                changed.Add(field);
            }
            Set(nameof(client.Name), client.Name, edit.Name.Trim(), v => client.Name = v);
            Set(nameof(client.AllowedChannels), client.AllowedChannels, NotificationChannelMap.ToFlags(edit.AllowedChannels), v => client.AllowedChannels = v);
            Set(nameof(client.AllowUserTargeting), client.AllowUserTargeting, edit.AllowUserTargeting, v => client.AllowUserTargeting = v);
            Set(nameof(client.FixedAudienceRole), client.FixedAudienceRole, CanonicalName<AppRole>(edit.FixedAudienceRole), v => client.FixedAudienceRole = v);
            Set(nameof(client.FixedAudiencePermission), client.FixedAudiencePermission, CanonicalName<PagePermission>(edit.FixedAudiencePermission), v => client.FixedAudiencePermission = v);
            Set(nameof(client.RateLimitPerMinute), client.RateLimitPerMinute, edit.RateLimitPerMinute, v => client.RateLimitPerMinute = v);

            if (changed.Count > 0)
            {
                AddAudit(userId, userName, NotificationAdminActionNames.ClientUpdate, "Client", id.ToString(), "Changed: " + string.Join(", ", changed));
                await _db.SaveChangesAsync(ct);
            }
            return NotificationAdminResult<NotificationAdminClientDto>.Ok(ToClientDto(client, await CountMessagesAsync(id, ct)));
        }, ct, "update", userId);
    }

    /// <summary>Disable: IsActive false and RevokedAt now (the key stops at the door at once). Enable: IsActive true, RevokedAt cleared. No change, no audit row.</summary>
    public Task<NotificationAdminResult<NotificationAdminClientDto>> SetClientActiveAsync(int id, bool active, string userId, string userName, CancellationToken ct) =>
        InTransactionAsync(async () =>
        {
            var client = await LoadClientAsync(id, ct);
            if (client is null) return NotificationAdminResult<NotificationAdminClientDto>.Fail(NotificationAdminOutcome.NotFound, "Client not found.");
            if (client.IsActive != active || (!active && client.RevokedAt == null) || (active && client.RevokedAt != null))
            {
                client.IsActive = active;
                client.RevokedAt = active ? null : DateTime.UtcNow;
                AddAudit(userId, userName, active ? NotificationAdminActionNames.ClientEnable : NotificationAdminActionNames.ClientDisable,
                    "Client", id.ToString(), active ? "Enabled" : "Disabled");
                await _db.SaveChangesAsync(ct);
            }
            return NotificationAdminResult<NotificationAdminClientDto>.Ok(ToClientDto(client, await CountMessagesAsync(id, ct)));
        }, ct, active ? "enable" : "disable", userId);

    /// <summary>A new key; the old one stops at once. The plain key is in the result only.</summary>
    public Task<NotificationAdminResult<NotificationAdminClientKeyDto>> RotateClientKeyAsync(int id, string userId, string userName, CancellationToken ct) =>
        InTransactionAsync(async () =>
        {
            var client = await LoadClientAsync(id, ct);
            if (client is null) return NotificationAdminResult<NotificationAdminClientKeyDto>.Fail(NotificationAdminOutcome.NotFound, "Client not found.");
            var (key, hash, prefix) = NotifyKeys.Generate();
            client.KeyHash = hash;
            client.KeyPrefix = prefix;
            AddAudit(userId, userName, NotificationAdminActionNames.ClientRotateKey, "Client", id.ToString(), "Key replaced");
            await _db.SaveChangesAsync(ct);
            return NotificationAdminResult<NotificationAdminClientKeyDto>.Ok(new NotificationAdminClientKeyDto { Client = ToClientDto(client, await CountMessagesAsync(id, ct)), Key = key });
        }, ct, "rotate-key", userId);

    /// <summary>
    /// Removes the client. Its messages stay (SourceModule "ext:id:n" is kept, ClientId becomes null through the foreign key), so no
    /// key can read them through the outside door any more.
    /// </summary>
    public Task<NotificationAdminResult<object>> DeleteClientAsync(int id, string userId, string userName, CancellationToken ct) =>
        InTransactionAsync<object>(async () =>
        {
            var client = await LoadClientAsync(id, ct);
            if (client is null) return NotificationAdminResult<object>.Fail(NotificationAdminOutcome.NotFound, "Client not found.");
            if (!_db.Database.IsNpgsql())
            {
                // PostgreSQL applies ON DELETE SET NULL itself; other providers only for tracked rows.
                foreach (var m in await _db.NotificationMessages.Where(m => m.ClientId == id).ToListAsync(ct)) m.ClientId = null;
            }
            _db.NotificationApiClients.Remove(client);
            AddAudit(userId, userName, NotificationAdminActionNames.ClientDelete, "Client", id.ToString(), $"Deleted client \"{client.Name}\"");
            await _db.SaveChangesAsync(ct);
            return NotificationAdminResult<object>.Ok(new { success = true, message = "Client deleted." });
        }, ct, "delete", userId);

    // ---------------------------------------------------------------- devices

    public async Task<PageResult<NotificationAdminDeviceDto>> ListDevicesAsync(NotificationAdminDeviceQuery q, CancellationToken ct)
    {
        var page = Math.Max(1, q.Page);
        var size = Math.Clamp(q.PageSize, 1, 100);
        var devices = _db.NotificationDevices.AsNoTracking().AsQueryable();
        if (q.Platform is NotificationDevicePlatform platform) devices = devices.Where(d => d.Platform == platform);
        if (q.Active is bool active) devices = devices.Where(d => d.IsActive == active);

        var joined = from d in devices
                     join u in _db.Users.AsNoTracking() on d.UserId equals u.Id into g
                     from u in g.DefaultIfEmpty()
                     select new { Device = d, UserName = u == null ? null : (u.Name != null && u.Name != "" ? u.Name : u.UserName), LoginName = u == null ? null : u.UserName, Email = u == null ? null : u.Email };

        var search = q.User?.Trim();
        if (!string.IsNullOrEmpty(search))
        {
            if (search.Length > MaxRecipientSearch) search = search[..MaxRecipientSearch];
            var needle = search.ToLower();
            var exact = search;
            joined = joined.Where(x => x.Device.UserId == exact
                || (x.UserName != null && x.UserName.ToLower().Contains(needle)) || (x.LoginName != null && x.LoginName.ToLower().Contains(needle))
                || (x.Email != null && x.Email.ToLower().Contains(needle)));
        }

        var total = await joined.CountAsync(ct);
        var rows = await joined.OrderByDescending(x => x.Device.LastSeenAt).ThenBy(x => x.Device.Id)
            .Skip((page - 1) * size).Take(size)
            .Select(x => new NotificationAdminDeviceDto
            {
                Id = x.Device.Id, UserId = x.Device.UserId, UserName = x.UserName, Platform = x.Device.Platform, AppVersion = x.Device.AppVersion,
                DeviceName = x.Device.DeviceName, IsActive = x.Device.IsActive, CreatedAt = x.Device.CreatedAt, LastSeenAt = x.Device.LastSeenAt,
                DeactivatedAt = x.Device.DeactivatedAt, DeactivatedReason = x.Device.DeactivatedReason,
            })
            .ToListAsync(ct);
        return new PageResult<NotificationAdminDeviceDto> { Items = rows, Total = total, Page = page, PageSize = size };
    }

    /// <summary>Active devices only; one that is already inactive is a Conflict.</summary>
    public Task<NotificationAdminResult<object>> DeactivateDeviceAsync(int id, string userId, string userName, CancellationToken ct) =>
        InTransactionAsync<object>(async () =>
        {
            NotificationDevice? device;
            if (_db.Database.IsNpgsql())
                device = (await _db.NotificationDevices.FromSqlRaw("SELECT * FROM \"NotificationDevices\" WHERE \"Id\" = {0} FOR UPDATE", id).ToListAsync(ct)).SingleOrDefault();
            else
                device = await _db.NotificationDevices.FirstOrDefaultAsync(d => d.Id == id, ct);
            if (device is null) return NotificationAdminResult<object>.Fail(NotificationAdminOutcome.NotFound, "Device not found.");
            if (!device.IsActive) return NotificationAdminResult<object>.Fail(NotificationAdminOutcome.Conflict, "This device is already inactive.");
            device.IsActive = false;
            device.DeactivatedAt = DateTime.UtcNow;
            device.DeactivatedReason = "admin";
            AddAudit(userId, userName, NotificationAdminActionNames.DeviceDeactivate, "Device", id.ToString(), $"Deactivated {device.Platform} device");
            await _db.SaveChangesAsync(ct);
            return NotificationAdminResult<object>.Ok(new { success = true, message = "Device deactivated." });
        }, ct, "deactivate-device", userId);

    // ---------------------------------------------------------------- channel health

    /// <summary>Built only from the on/off option and each channel's Kind / IsConfigured. No configuration value is read into the result.</summary>
    public Task<NotificationAdminHealthDto> HealthAsync()
    {
        var options = _options.CurrentValue;
        var registered = _channels.ToList();
        var dto = new NotificationAdminHealthDto { DispatcherEnabled = options.DispatcherEnabled };
        foreach (var kind in Enum.GetValues<NotificationChannelKind>())
        {
            var channels = registered.Where(c => c.Kind == kind).ToList();
            var isRegistered = channels.Count > 0;
            var configured = false;
            foreach (var channel in channels)
            {
                try { if (channel.IsConfigured) { configured = true; break; } }
                catch { /* an unreadable setting counts as not configured; the message is never kept */ }
            }
            var enabled = options.IsChannelEnabled(kind);
            dto.Channels.Add(new NotificationAdminChannelHealthDto
            {
                Channel = kind, Enabled = enabled, Registered = isRegistered, Configured = configured,
                State = !isRegistered ? "Not installed" : !enabled ? "Switched off" : !configured ? "Not configured" : "Ready",
            });
        }
        return Task.FromResult(dto);
    }

    // ---------------------------------------------------------------- client / device helpers

    /// <summary>Runs <paramref name="work"/> in one transaction inside the execution strategy; commits only when it returns Ok.</summary>
    private async Task<NotificationAdminResult<T>> InTransactionAsync<T>(Func<Task<NotificationAdminResult<T>>> work, CancellationToken ct, string what, string userId)
    {
        var strategy = _db.Database.CreateExecutionStrategy();
        var result = await strategy.ExecuteAsync(async () =>
        {
            _db.ChangeTracker.Clear();
            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            var r = await work();
            if (r.Outcome == NotificationAdminOutcome.Ok) await tx.CommitAsync(ct);
            return r;
        });
        _db.ChangeTracker.Clear();
        if (result.Outcome == NotificationAdminOutcome.Ok)
            _log.LogInformation("Notification admin {What} by user {UserId}", what, userId);
        return result;
    }

    private async Task<NotificationApiClient?> LoadClientAsync(int id, CancellationToken ct)
    {
        if (_db.Database.IsNpgsql())
            return (await _db.NotificationApiClients.FromSqlRaw("SELECT * FROM \"NotificationApiClients\" WHERE \"Id\" = {0} FOR UPDATE", id).ToListAsync(ct)).SingleOrDefault();
        return await _db.NotificationApiClients.FirstOrDefaultAsync(c => c.Id == id, ct);
    }

    private Task<int> CountMessagesAsync(int clientId, CancellationToken ct) => _db.NotificationMessages.AsNoTracking().CountAsync(m => m.ClientId == clientId, ct);

    private void AddAudit(string userId, string userName, string action, string targetType, string targetId, string? detail) =>
        _db.NotificationAdminActions.Add(new NotificationAdminAction
        {
            At = DateTime.UtcNow, UserId = Truncate(userId, 450), UserName = Truncate(userName, 256), Action = action,
            TargetType = targetType, TargetId = targetId, Detail = detail,
        });

    private static NotificationAdminClientDto ToClientDto(NotificationApiClient c, int messageCount) => new()
    {
        Id = c.Id, Name = c.Name, KeyPrefix = c.KeyPrefix, AllowedChannels = NotificationChannelMap.ToKinds(c.AllowedChannels),
        AllowUserTargeting = c.AllowUserTargeting, FixedAudienceRole = c.FixedAudienceRole, FixedAudiencePermission = c.FixedAudiencePermission,
        RateLimitPerMinute = c.RateLimitPerMinute, IsActive = c.IsActive, CreatedAt = c.CreatedAt, LastUsedAt = c.LastUsedAt,
        RevokedAt = c.RevokedAt, MessageCount = messageCount,
    };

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

/// <summary>The result of a client / device change: Ok with a value, or a refusal the controller maps to 404 / 409 / 400.</summary>
public sealed class NotificationAdminResult<T>
{
    public NotificationAdminOutcome Outcome { get; private init; }
    public string Message { get; private init; } = "";
    public T? Value { get; private init; }
    public static NotificationAdminResult<T> Ok(T value) => new() { Outcome = NotificationAdminOutcome.Ok, Value = value };
    public static NotificationAdminResult<T> Fail(NotificationAdminOutcome outcome, string message) => new() { Outcome = outcome, Message = message };
}
