using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Spic.Infrastructure.Data;
using SPIC.Core.Entities;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Modules;
using SPIC.WhatsApp.Interfaces;
using SPIC.WhatsApp.Models;
using SPIC.WhatsApp.Services;
using SpicAPI.Controllers;
using SpicAPI.Notifications.Modules;

namespace SpicAPI.Services;

/// <summary>
/// Welfare Scheme WhatsApp notifications over the shared SPIC.WhatsApp library (<see cref="IWhatsAppService"/>).
///
/// Who is told, and where the number comes from:
///  - Dealer (submitted / approved): DealerRegistration.WhatsAppNumber. The application snapshot
///    (WelfareApplication.MobileNumber) is the dealer's OfficialContactNumber, NOT the WhatsApp number, so it is
///    never used, and neither is the dealer login's phone number. A blank number skips the message.
///  - RM / SM(SMM): active Employeelogin of that role whose Region / State equals the dealer's (the same rule
///    WelfareSchemeApprovalController.BuildDealerGeoScope applies to who may act), on an active user account of
///    that role. Number = EmployeeInformation.OfficialPhoneNumber.
///  - DGM-MD&amp;CS / SDWA Admin: active users whose active Designation grants SDWA.* / SDWAAdmin.* (exactly what
///    WelfareSchemeApprovalController.GetDesignationApproverFlagsAsync checks). Number = the official number.
///  Official number only: personal / login phone numbers are never used. Every eligible user is notified;
///  recipients are de-duplicated by normalized phone number.
///
/// Rules every method follows:
///  - call it only AFTER the submission / approval has been committed (it re-reads the committed status and
///    refuses to send unless the application really is at the expected stage);
///  - once per application, type, cycle and recipient phone: the unique row in the shared GuestHouseWhatsAppNotifications table (Welfare rows: WelfareApplicationId set, booking NULL) is
///    claimed first, so a concurrent or repeated call sends nothing;
///  - it NEVER throws and never touches the application or approval data - a WhatsApp problem is recorded on the
///    notification row and logged.
/// </summary>
public interface IWelfareWhatsAppNotifier
{
	/// <summary>Dealer: welfare_scheme_submitted, for a new submission or a resubmission that has just been committed.</summary>
	Task NotifySubmittedAsync(int applicationId);

	/// <summary>
	/// After a stage approval has been committed. <paramref name="actingRole"/> is the resolved acting capacity
	/// (MO / RM / SMM, AppRole.AVP = the DGM-MD&amp;CS stage marker, AppRole.RMD = the SDWA Admin stage marker).
	/// </summary>
	Task NotifyApprovedAsync(int applicationId, AppRole actingRole);

	/// <summary>
	/// Dealer: welfare_scheme_rejected, after a rejection by any level has been committed (same acting-role markers
	/// as <see cref="NotifyApprovedAsync"/>). Once per rejection event; a rejection after resubmission is a new one.
	/// </summary>
	Task NotifyRejectedAsync(int applicationId, AppRole actingRole);
}

public sealed class WelfareWhatsAppNotifier : IWelfareWhatsAppNotifier
{
	private readonly AppDbContext _db;
	private readonly IWhatsAppService _whatsApp;
	private readonly IOptionsMonitor<WelfareWhatsAppOptions> _options;
	private readonly IOptionsMonitor<WhatsAppOptions> _whatsAppOptions;
	private readonly ILogger<WelfareWhatsAppNotifier> _logger;
	private readonly INotificationService _notifications;
	private readonly INotificationModuleSwitch _moduleSwitch;

	public WelfareWhatsAppNotifier(
		AppDbContext db,
		IWhatsAppService whatsApp,
		IOptionsMonitor<WelfareWhatsAppOptions> options,
		IOptionsMonitor<WhatsAppOptions> whatsAppOptions,
		ILogger<WelfareWhatsAppNotifier> logger,
		INotificationService notifications,
		INotificationModuleSwitch moduleSwitch)
	{
		_db = db;
		_whatsApp = whatsApp;
		_options = options;
		_whatsAppOptions = whatsAppOptions;
		_logger = logger;
		_notifications = notifications;
		_moduleSwitch = moduleSwitch;
	}

	internal sealed record Recipient(string? UserId, string? RawPhone, string? Name, string Label);

	private sealed record CommittedApplication(WelfareApplicationStatus Status, WelfareSchemeType Scheme, int DealerId, string? ApplicationNumber);

	// ---- public entry points ---------------------------------------------------------------------

	public async Task NotifySubmittedAsync(int applicationId)
	{
		try
		{
			var options = _options.CurrentValue;
			if (!options.Enabled) return;

			var app = await LoadAsync(applicationId);
			if (app == null) return;
			// A draft is never a submission; anything else means the dealer's submit / resubmit really committed.
			if (app.Status == WelfareApplicationStatus.Draft)
			{
				_logger.LogInformation("Welfare WhatsApp submission message skipped for application {ApplicationId}: it is still a draft.", applicationId);
				return;
			}

			var template = options.SchemeSubmitted;
			if (!IsConfigured(template, "SchemeSubmitted", applicationId)) return;

			var cycle = await CycleAsync(applicationId);
			await SendToAsync(applicationId, GuestHouseWhatsAppNotificationType.WelfareSubmitted, cycle, template,
				new[] { await DealerRecipientAsync(app.DealerId) },
				_ => new List<string> { CleanParameter(SchemeName(app.Scheme), "Welfare Scheme") }); // {{1}} scheme display name
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Welfare WhatsApp submission message for application {ApplicationId} failed unexpectedly; the application is unaffected.", applicationId);
		}
	}

	public async Task NotifyApprovedAsync(int applicationId, AppRole actingRole)
	{
		try
		{
			var options = _options.CurrentValue;
			if (!options.Enabled) return;

			var app = await LoadAsync(applicationId);
			if (app == null) return;

			// Which stage was just approved decides the status the application must NOW be in, the template and the audience.
			WelfareApplicationStatus expected;
			GuestHouseWhatsAppNotificationType type;
			WelfareWhatsAppTemplate template;
			string key;
			switch (actingRole)
			{
				case AppRole.MO:
					expected = WelfareApplicationStatus.RMReview; type = GuestHouseWhatsAppNotificationType.WelfarePendingRm;
					template = options.PendingRm; key = "PendingRm"; break;
				case AppRole.RM:
					expected = WelfareApplicationStatus.SMReview; type = GuestHouseWhatsAppNotificationType.WelfarePendingSmm;
					template = options.PendingSmm; key = "PendingSmm"; break;
				case AppRole.SMM:
					expected = WelfareApplicationStatus.DGMMDCSReview; type = GuestHouseWhatsAppNotificationType.WelfarePendingDgmMdcs;
					template = options.PendingHodMdcs; key = "PendingHodMdcs"; break;
				case AppRole.AVP: // internal marker for the DGM-MD&CS (SDWA permission) stage
					expected = WelfareApplicationStatus.SDWAAdminReview; type = GuestHouseWhatsAppNotificationType.WelfarePendingSdwaAdmin;
					template = options.ApprovedSdwaAdmin; key = "ApprovedSdwaAdmin"; break;
				case AppRole.RMD: // internal marker for the SDWA Admin stage: this is the FINAL approval
					expected = WelfareApplicationStatus.Approved; type = GuestHouseWhatsAppNotificationType.WelfareApproved;
					template = options.SchemeApproved; key = "SchemeApproved"; break;
				default:
					_logger.LogInformation("Welfare WhatsApp: no notification is defined for an approval by {Role} (application {ApplicationId}).", actingRole, applicationId);
					return;
			}

			if (app.Status != expected)
			{
				_logger.LogInformation("Welfare WhatsApp {Type} skipped for application {ApplicationId}: status is {Status}, expected {Expected}.", type, applicationId, app.Status, expected);
				return;
			}
			if (!IsConfigured(template, key, applicationId)) return;

			var cycle = await CycleAsync(applicationId);
			switch (type)
			{
				case GuestHouseWhatsAppNotificationType.WelfarePendingRm:
					await SendToAsync(applicationId, type, cycle, template, await RmRecipientsAsync(app.DealerId), _ => new List<string>());
					break;
				case GuestHouseWhatsAppNotificationType.WelfarePendingSmm:
					await SendToAsync(applicationId, type, cycle, template, await SmmRecipientsAsync(app.DealerId), _ => new List<string>());
					break;
				case GuestHouseWhatsAppNotificationType.WelfarePendingDgmMdcs:
					await SendToAsync(applicationId, type, cycle, template, await PermissionRecipientsAsync(PagePermission.SDWA, "DGM-MD&CS"), _ => new List<string>());
					break;
				case GuestHouseWhatsAppNotificationType.WelfarePendingSdwaAdmin:
					await SendToAsync(applicationId, type, cycle, template, await PermissionRecipientsAsync(PagePermission.SDWAAdmin, "SDWA Admin"),
						r => new List<string> { CleanParameter(r.Name, "SDWA Admin") }); // {{1}} "Dear {{1}}" = the recipient's name
					break;
				case GuestHouseWhatsAppNotificationType.WelfareApproved:
					await SendToAsync(applicationId, type, cycle, template, new[] { await DealerRecipientAsync(app.DealerId) },
						_ => new List<string> { CleanParameter(SchemeName(app.Scheme), "Welfare Scheme") }); // {{1}} scheme display name
					break;
			}
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Welfare WhatsApp notification after approval by {Role} for application {ApplicationId} failed unexpectedly; the approval is unaffected.", actingRole, applicationId);
		}
	}

	public async Task NotifyRejectedAsync(int applicationId, AppRole actingRole)
	{
		try
		{
			var options = _options.CurrentValue;
			if (!options.Enabled) return;

			var app = await LoadAsync(applicationId);
			if (app == null) return;

			// The status a rejection by this level leaves behind (WelfareSchemeApprovalController.PreviousStage).
			WelfareApplicationStatus expected;
			switch (actingRole)
			{
				case AppRole.MO: expected = WelfareApplicationStatus.ReturnedToDealer; break;
				case AppRole.RM: expected = WelfareApplicationStatus.MOReview; break;
				case AppRole.SMM: expected = WelfareApplicationStatus.RMReview; break;
				case AppRole.AVP: expected = WelfareApplicationStatus.SMReview; break;      // DGM-MD&CS stage marker
				case AppRole.RMD: expected = WelfareApplicationStatus.DGMMDCSReview; break; // SDWA Admin stage marker
				default:
					_logger.LogInformation("Welfare WhatsApp: no rejection notification is defined for {Role} (application {ApplicationId}).", actingRole, applicationId);
					return;
			}
			if (app.Status != expected)
			{
				_logger.LogInformation("Welfare WhatsApp rejection message skipped for application {ApplicationId}: status is {Status}, expected {Expected}.", applicationId, app.Status, expected);
				return;
			}

			// The newest audit entry must be that very rejection (never an approval, resubmission or save).
			var last = await _db.WelfareApplicationActionLogs.AsNoTracking()
				.Where(l => l.WelfareApplicationId == applicationId)
				.OrderByDescending(l => l.Id)
				.Select(l => new { l.Action, l.ActorLevel })
				.FirstOrDefaultAsync();
			if (last == null || last.Action != "Rejected" || last.ActorLevel != actingRole)
			{
				_logger.LogInformation("Welfare WhatsApp rejection message skipped for application {ApplicationId}: the latest action is not a rejection by {Role}.", applicationId, actingRole);
				return;
			}

			var template = options.SchemeRejected;
			if (!IsConfigured(template, "SchemeRejected", applicationId)) return;

			// Each rejection adds a "Rejected" audit row, so the cycle is unique per rejection event and stable on repeats.
			var cycle = await CycleAsync(applicationId);
			await SendToAsync(applicationId, GuestHouseWhatsAppNotificationType.WelfareRejected, cycle, template,
				new[] { await DealerRecipientAsync(app.DealerId) },
				_ => new List<string> { CleanParameter(SchemeName(app.Scheme), "Welfare Scheme") }); // {{1}} scheme display name
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Welfare WhatsApp rejection message after rejection by {Role} for application {ApplicationId} failed unexpectedly; the rejection is unaffected.", actingRole, applicationId);
		}
	}

	// ---- recipient resolution --------------------------------------------------------------------

	// Dealer: the dealer's WhatsApp number from the dealer master, never the login phone or the application's official-contact snapshot.
	private async Task<Recipient> DealerRecipientAsync(int dealerId)
	{
		var dealer = await _db.DealerRegistrations.AsNoTracking()
			.Where(d => d.Id == dealerId)
			.Select(d => new { d.WhatsAppNumber })
			.FirstOrDefaultAsync();
		return new Recipient(null, dealer?.WhatsAppNumber, null, $"dealer {dealerId}");
	}

	// RM: same rule as the approval scope (WelfareSchemeApprovalController.BuildDealerGeoScope): login.RegionId == dealer.Region.
	private async Task<IReadOnlyList<Recipient>> RmRecipientsAsync(int dealerId)
	{
		var dealer = await _db.DealerRegistrations.AsNoTracking().Where(d => d.Id == dealerId).Select(d => new { d.Region }).FirstOrDefaultAsync();
		if (dealer == null || dealer.Region <= 0)
		{
			_logger.LogWarning("Welfare WhatsApp: no RM can be resolved for dealer {DealerId}: the dealer has no Region.", dealerId);
			return Array.Empty<Recipient>();
		}
		var region = dealer.Region;
		return await LoginRecipientsAsync(AppRole.RM, l => l.RegionId == region, "RM");
	}

	// SM: same rule as the approval scope: login.StateId == dealer.StateId.
	private async Task<IReadOnlyList<Recipient>> SmmRecipientsAsync(int dealerId)
	{
		var dealer = await _db.DealerRegistrations.AsNoTracking().Where(d => d.Id == dealerId).Select(d => new { d.StateId }).FirstOrDefaultAsync();
		if (dealer == null || dealer.StateId <= 0)
		{
			_logger.LogWarning("Welfare WhatsApp: no SM can be resolved for dealer {DealerId}: the dealer has no State.", dealerId);
			return Array.Empty<Recipient>();
		}
		var state = dealer.StateId;
		return await LoginRecipientsAsync(AppRole.SMM, l => l.StateId == state, "SM");
	}

	// The login a user acts with is the current row of EmployeeloginSelection (active first, then highest Id) -
	// that row's location is what ends up in their token, so only a user whose CURRENT row matches can act on the dealer.
	internal async Task<IReadOnlyList<Recipient>> LoginRecipientsAsync(AppRole role, Func<EmployeeRegistration.Employeelogin, bool> inScope, string label)
	{
		var rows = await (
			from login in _db.Employeelogins.AsNoTracking()
			join user in _db.Users.AsNoTracking() on login.UserId equals user.Id
			where login.IsActive && user.IsActive && login.Role == role && user.Role == role
			select new { Login = login, UserId = user.Id, UserName = user.Name }).ToListAsync();

		var current = rows.GroupBy(r => r.UserId)
			.Select(g => g.OrderByDescending(r => r.Login.Id).First())
			.Where(r => inScope(r.Login))
			.ToList();

		return await WithOfficialPhonesAsync(current.Select(r => (r.UserId, r.UserName, r.Login.EmployeeInformationID)).ToList(), label);
	}

	// DGM-MD&CS / SDWA Admin: active designation granting the permission, on an active user (same check as the approval API).
	internal async Task<IReadOnlyList<Recipient>> PermissionRecipientsAsync(PagePermission permission, string label)
	{
		var designations = await _db.Designations.AsNoTracking().Where(d => d.IsActive).Select(d => new { d.Id, d.RoleAccess }).ToListAsync();
		var designationIds = designations.Where(d => RoleAccessPermissions.HasPage(d.RoleAccess, permission)).Select(d => d.Id).ToList();
		if (designationIds.Count == 0)
		{
			_logger.LogWarning("Welfare WhatsApp: no active designation grants {Permission}; nobody to notify as {Label}.", permission, label);
			return Array.Empty<Recipient>();
		}

		var users = await _db.Users.AsNoTracking()
			.Where(u => u.IsActive && u.DesignationId != null && designationIds.Contains(u.DesignationId.Value))
			.Select(u => new { u.Id, u.Name }).ToListAsync();
		if (users.Count == 0) return Array.Empty<Recipient>();

		var userIds = users.Select(u => u.Id).ToList();
		var logins = await _db.Employeelogins.AsNoTracking().Where(l => l.IsActive && userIds.Contains(l.UserId)).ToListAsync();
		var loginByUser = logins.GroupBy(l => l.UserId).ToDictionary(g => g.Key, g => g.OrderByDescending(l => l.Id).First());

		var entries = new List<(string UserId, string? UserName, int EmployeeInformationId)>();
		foreach (var u in users)
		{
			if (loginByUser.TryGetValue(u.Id, out var login))
				entries.Add((u.Id, u.Name, login.EmployeeInformationID));
			else
				_logger.LogWarning("Welfare WhatsApp: {Label} user {UserId} has no active employee login, so no official phone number; skipped.", label, u.Id);
		}
		return await WithOfficialPhonesAsync(entries, label);
	}

	// Attaches EmployeeInformation.OfficialPhoneNumber (and name) to each user. Personal / login numbers are deliberately not used.
	private async Task<IReadOnlyList<Recipient>> WithOfficialPhonesAsync(List<(string UserId, string? UserName, int EmployeeInformationId)> users, string label)
	{
		if (users.Count == 0) return Array.Empty<Recipient>();
		var infoIds = users.Select(u => u.EmployeeInformationId).Distinct().ToList();
		var infos = await _db.EmployeeInformation.AsNoTracking().Where(e => infoIds.Contains(e.Id))
			.Select(e => new { e.Id, e.Name, e.OfficialPhoneNumber }).ToDictionaryAsync(e => e.Id);

		var result = new List<Recipient>();
		foreach (var u in users)
		{
			infos.TryGetValue(u.EmployeeInformationId, out var info);
			var name = !string.IsNullOrWhiteSpace(info?.Name) ? info!.Name : u.UserName;
			result.Add(new Recipient(u.UserId, info?.OfficialPhoneNumber, name, $"{label} user {u.UserId}"));
		}
		return result;
	}

	// ---- each recipient, isolated --------------------------------------------------------------

	private async Task SendToAsync(int applicationId, GuestHouseWhatsAppNotificationType type, int cycle, WelfareWhatsAppTemplate template,
		IEnumerable<Recipient> recipients, Func<Recipient, List<string>> parameters)
	{
		var countryCode = _whatsAppOptions.CurrentValue.DefaultCountryCode;
		var seenPhones = new HashSet<string>(StringComparer.Ordinal);
		var any = false;

		foreach (var r in recipients)
		{
			any = true;
			try
			{
				var phone = WhatsAppService.NormalizePhoneNumber(r.RawPhone, countryCode);
				if (phone == null)
				{
					_logger.LogWarning("Welfare WhatsApp {Type} skipped for application {ApplicationId}, {Recipient}: the phone number is {Reason}.",
						type, applicationId, r.Label, string.IsNullOrWhiteSpace(r.RawPhone) ? "missing" : "invalid");
					continue;
				}
				if (!seenPhones.Add(phone))
				{
					_logger.LogInformation("Welfare WhatsApp {Type} for application {ApplicationId}: {Recipient} shares a number already messaged; skipped.", type, applicationId, r.Label);
					continue;
				}
				await DeliverAsync(applicationId, type, cycle, template, r, phone, parameters(r));
			}
			catch (Exception ex)
			{
				// One recipient's problem must never stop the others.
				_logger.LogError(ex, "Welfare WhatsApp {Type} for application {ApplicationId}, {Recipient} failed unexpectedly.", type, applicationId, r.Label);
			}
		}

		if (!any)
			_logger.LogWarning("Welfare WhatsApp {Type} for application {ApplicationId}: no eligible recipient was found.", type, applicationId);
	}

	// ---- the switch, per recipient -----------------------------------------------------------------

	/// <summary>
	/// The last step for one recipient, after the business rules: who (already normalised and de-duplicated), which template,
	/// language and parameters are decided above. Switch off (Notifications:Modules:Welfare absent or false): the old path,
	/// unless the outbox already owns this recipient's message (it was queued or sent while the switch was on). Switch on: the
	/// notification library, unless the old path already sent it or is sending it to this recipient, or the library cannot
	/// reproduce the message exactly (then the old path sends it).
	/// </summary>
	private async Task DeliverAsync(int applicationId, GuestHouseWhatsAppNotificationType type, int cycle, WelfareWhatsAppTemplate template,
		Recipient recipient, string phone, List<string> parameters)
	{
		if (_moduleSwitch.IsOn(NotificationModules.Welfare) && await TryQueueAsync(applicationId, type, cycle, template, recipient, phone, parameters))
			return;
		await SendOldPathAsync(applicationId, type, cycle, template, recipient, phone, parameters);
	}

	private async Task SendOldPathAsync(int applicationId, GuestHouseWhatsAppNotificationType type, int cycle, WelfareWhatsAppTemplate template,
		Recipient recipient, string phone, List<string> parameters)
	{
		var key = WhatsAppMoveGuard.WelfareKey(applicationId, type.ToString(), cycle);
		if (await WhatsAppMoveGuard.OutboxHasAsync(_db, NotificationModules.Welfare, key, phone, _logger, CancellationToken.None))
		{
			_logger.LogInformation("Welfare WhatsApp {Type} for application {ApplicationId}, {Recipient} is already in the notification outbox; not sent again.",
				type, applicationId, recipient.Label);
			return;
		}
		await SendOnceAsync(applicationId, type, cycle, template, recipient.UserId, phone, parameters);
	}

	/// <summary>
	/// True when this recipient's message is handled by the switched-on path: queued (or requeued after a Failed / NotSent
	/// row, the library's rule), already present, skipped because the old path owns it, or not queued because the old table
	/// or the outbox could not be reached (logged; never sent twice). False when the old path must send this one message:
	/// the library cannot hand Meta the same number, or it rejects the request. Never throws.
	/// </summary>
	private async Task<bool> TryQueueAsync(int applicationId, GuestHouseWhatsAppNotificationType type, int cycle, WelfareWhatsAppTemplate template,
		Recipient recipient, string phone, List<string> parameters)
	{
		try
		{
			var old = await _db.GuestHouseWhatsAppNotifications.AsNoTracking()
				.Where(n => n.WelfareApplicationId == applicationId && n.NotificationType == type && n.CycleNo == cycle && n.Recipient == phone)
				.Select(n => (GuestHouseWhatsAppNotificationStatus?)n.Status)
				.FirstOrDefaultAsync();
			// Sent, or Sending (in flight, or a crash mid-call: the old path never resends it either).
			if (old != null && old != GuestHouseWhatsAppNotificationStatus.Failed)
			{
				_logger.LogInformation("Welfare WhatsApp {Type} for application {ApplicationId}, {Recipient} was already sent by the old path; not queued.",
					type, applicationId, recipient.Label);
				return true;
			}
		}
		catch (Exception ex)
		{
			// Without this answer a queued message could repeat one the old path sent: nothing is sent to this recipient.
			_logger.LogWarning("Welfare WhatsApp {Type} for application {ApplicationId}, {Recipient} not queued: the old notification table could not be read ({ExceptionType}).",
				type, applicationId, recipient.Label, ex.GetType().Name);
			return true;
		}

		// The old path's key and the number it hands the service are the notifier's normalised value. The library normalises it
		// once more before storing it, which only changes a number that still starts with "00" (typed "0000..."): such a
		// message goes by the old path so the stored recipient, the cross-check and Meta's digits stay the same.
		if (WhatsAppService.NormalizePhoneNumber(phone, _whatsAppOptions.CurrentValue.DefaultCountryCode) != phone)
		{
			_logger.LogWarning("Welfare WhatsApp {Type} for application {ApplicationId}, {Recipient} cannot be queued with the same number; it is sent directly.",
				type, applicationId, recipient.Label);
			return false;
		}

		var request = new NotificationRequest
		{
			PhoneNumbers = new() { phone },
			PhoneFormat = NotificationPhoneFormat.International,
			Channels = new() { NotificationChannelKind.WhatsApp },
			WhatsAppTemplate = new WhatsAppTemplateInput(template.TemplateName, template.LanguageCode, new List<string>(parameters)),
			Title = "Welfare: " + type,
			SourceModule = NotificationModules.Welfare,
			SourceKey = WhatsAppMoveGuard.WelfareKey(applicationId, type.ToString(), cycle),
		};
		try
		{
			// One request per recipient. No db argument: the library's own scope saves at once; the unique (module, key, channel,
			// recipient) index makes a concurrent second enqueue a no-op. The old table is not written.
			var receipt = await _notifications.EnqueueAsync(request, null, CancellationToken.None);
			if (receipt.Created + receipt.Requeued + receipt.AlreadyPresent == 0)
				_logger.LogWarning("Welfare WhatsApp {Type} for application {ApplicationId}, {Recipient} not queued: the phone number is not usable.",
					type, applicationId, recipient.Label);
			return true;
		}
		catch (ArgumentException ex)
		{
			_logger.LogWarning("Welfare WhatsApp {Type} for application {ApplicationId}, {Recipient} was rejected by the notification library ({ExceptionType}); it is sent directly.",
				type, applicationId, recipient.Label, ex.GetType().Name);
			return false;
		}
		catch (Exception ex)
		{
			// It may have been stored before the failure: the old path does not send it as well.
			_logger.LogError("Welfare WhatsApp {Type} for application {ApplicationId}, {Recipient} could not be queued ({ExceptionType}); the application is unaffected.",
				type, applicationId, recipient.Label, ex.GetType().Name);
			return true;
		}
	}

	// ---- claim, send, record (the old path) --------------------------------------------------------

	private async Task SendOnceAsync(int applicationId, GuestHouseWhatsAppNotificationType type, int cycle, WelfareWhatsAppTemplate template,
		string? userId, string phone, List<string> parameters)
	{
		var row = await ClaimAsync(applicationId, type, cycle, template.TemplateName, userId, phone);
		if (row == null) return; // already sent / being sent by someone else for this cycle

		WhatsAppMessageResponse result;
		try
		{
			// CancellationToken.None on purpose: a client disconnect must not abandon a claimed send half-way.
			result = await _whatsApp.SendTemplateAsync(new WhatsAppTemplateMessageRequest
			{
				To = phone,
				TemplateName = template.TemplateName,
				LanguageCode = template.LanguageCode,
				BodyParameters = parameters
			}, CancellationToken.None);
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Welfare WhatsApp {Type} send for application {ApplicationId} threw.", type, applicationId);
			result = WhatsAppMessageResponse.Fail("The WhatsApp send failed unexpectedly.");
		}

		row.AttemptCount += 1;
		row.UpdatedAt = DateTime.Now;
		if (result.Success)
		{
			row.Status = GuestHouseWhatsAppNotificationStatus.Sent;
			row.MessageId = result.MessageId;
			row.SentAt = DateTime.Now;
			row.ErrorMessage = null;
			row.ErrorCode = null;
		}
		else
		{
			row.Status = GuestHouseWhatsAppNotificationStatus.Failed;
			row.ErrorMessage = Truncate(result.ErrorMessage ?? "WhatsApp send failed.", 1000);
			row.ErrorCode = result.ErrorCode;
			_logger.LogWarning("Welfare WhatsApp {Type} for application {ApplicationId} was not sent: {Error} (code {Code}, trace {Trace})",
				type, applicationId, row.ErrorMessage, result.ErrorCode, result.TraceId);
		}

		try
		{
			await _db.SaveChangesAsync();
		}
		catch (Exception ex)
		{
			// The message may already be with Meta; the row stays Sending (never auto-resent) rather than risking a duplicate.
			_logger.LogError(ex, "Could not record the outcome of Welfare WhatsApp {Type} for application {ApplicationId}.", type, applicationId);
		}
		finally
		{
			_db.Entry(row).State = EntityState.Detached;
		}
	}

	/// <summary>
	/// Claims the right to send. Returns the (tracked, Sending) row for the single winner, or null for everyone
	/// else. The filtered unique (WelfareApplicationId, type, CycleNo, Recipient) index makes the INSERT the atomic claim; a Failed row
	/// is re-claimed with a single conditional UPDATE so two retries cannot both win.
	/// </summary>
	private async Task<GuestHouseWhatsAppNotification?> ClaimAsync(int applicationId, GuestHouseWhatsAppNotificationType type, int cycle, string templateName, string? userId, string phone)
	{
		var existing = await _db.GuestHouseWhatsAppNotifications.AsNoTracking()
			.Where(n => n.WelfareApplicationId == applicationId && n.NotificationType == type && n.CycleNo == cycle && n.Recipient == phone)
			.Select(n => new { n.Id, n.Status })
			.FirstOrDefaultAsync();

		if (existing != null)
		{
			if (existing.Status != GuestHouseWhatsAppNotificationStatus.Failed)
				return null; // Sent, or another request is sending it right now

			var won = await _db.GuestHouseWhatsAppNotifications
				.Where(n => n.Id == existing.Id && n.Status == GuestHouseWhatsAppNotificationStatus.Failed)
				.ExecuteUpdateAsync(s => s
					.SetProperty(n => n.Status, GuestHouseWhatsAppNotificationStatus.Sending)
					.SetProperty(n => n.TemplateName, templateName)
					.SetProperty(n => n.UpdatedAt, DateTime.Now));
			return won == 1 ? await _db.GuestHouseWhatsAppNotifications.FirstAsync(n => n.Id == existing.Id) : null;
		}

		var row = new GuestHouseWhatsAppNotification
		{
			WelfareApplicationId = applicationId,
			NotificationType = type,
			CycleNo = cycle,
			RecipientUserId = userId,
			Recipient = phone,
			TemplateName = templateName,
			Status = GuestHouseWhatsAppNotificationStatus.Sending,
			CreatedAt = DateTime.Now,
			UpdatedAt = DateTime.Now
		};
		_db.GuestHouseWhatsAppNotifications.Add(row);
		try
		{
			await _db.SaveChangesAsync();
			return row;
		}
		catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
		{
			// A concurrent request claimed it between our check and insert.
			_db.Entry(row).State = EntityState.Detached;
			return null;
		}
		catch
		{
			_db.Entry(row).State = EntityState.Detached;
			throw;
		}
	}

	// ---- helpers ---------------------------------------------------------------------------------

	// Re-read the committed state (no tracking, so nothing the controller has in memory can mislead it).
	private async Task<CommittedApplication?> LoadAsync(int applicationId)
	{
		var a = await _db.WelfareApplications.AsNoTracking()
			.Where(x => x.Id == applicationId)
			.Select(x => new CommittedApplication(x.Status, x.SchemeName, x.DealerId, x.ApplicationNumber))
			.FirstOrDefaultAsync();
		if (a == null)
			_logger.LogWarning("Welfare WhatsApp notification skipped: application {ApplicationId} not found.", applicationId);
		return a;
	}

	/// <summary>
	/// The notification cycle. The audit log gains a Submitted / Resubmitted / Rejected row every time the
	/// application is (re)submitted or sent back, so the count is stable through one forward pass (repeated or
	/// racing calls collapse to one message) and moves on for the next legitimate round.
	/// </summary>
	private Task<int> CycleAsync(int applicationId) =>
		_db.WelfareApplicationActionLogs.AsNoTracking()
			.CountAsync(l => l.WelfareApplicationId == applicationId
				&& (l.Action == "Submitted" || l.Action == "Resubmitted" || l.Action == "Rejected"));

	private bool IsConfigured(WelfareWhatsAppTemplate template, string key, int applicationId)
	{
		if (!string.IsNullOrWhiteSpace(template.TemplateName) && !string.IsNullOrWhiteSpace(template.LanguageCode))
			return true;
		_logger.LogWarning("Welfare WhatsApp notification skipped for application {ApplicationId}: WelfareWhatsApp:{Key} needs both TemplateName and the exact registered LanguageCode.", applicationId, key);
		return false;
	}

	private static string SchemeName(WelfareSchemeType scheme) => SDWAWelfareApplicationController.GetSchemeDisplayName(scheme);

	/// <summary>Meta rejects empty parameters and parameters with line breaks / tabs / runs of spaces.</summary>
	internal static string CleanParameter(string? value, string fallback)
	{
		var cleaned = Regex.Replace(value ?? "", @"\s+", " ").Trim();
		return cleaned.Length == 0 ? fallback : Truncate(cleaned, 100)!;
	}

	private static string? Truncate(string? value, int max) =>
		value == null || value.Length <= max ? value : value.Substring(0, max);
}
