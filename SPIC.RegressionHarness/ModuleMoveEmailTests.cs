using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MimeKit;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;
using SPIC.Core.Interfaces;
using SPIC.Notifications;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Channels.Email;
using SPIC.Notifications.Dispatch;
using SPIC.Notifications.Modules;
using SPIC.Notifications.Recipients;
using SPIC.WhatsApp.Models;
using Spic.Infrastructure.Data;
using SpicAPI.Controllers;
using SpicAPI.Notifications.Modules;
using SpicAPI.Services;

namespace SPIC.RegressionHarness;

/// <summary>
/// Task 6 of plan 4: Contact Us and the two Stock Reconciliation emails behind their module switches. The real controllers run
/// over fakes; the "same message" tests push the queued request through the real <see cref="NotificationService"/> (InMemory) and the
/// real <see cref="EmailChannel"/> (recording transport) and compare the result, at MimeMessage level, with what the old service builds.
/// Nothing is sent and no network is opened.
/// </summary>
internal static class ModuleMoveEmailTests
{
	private const string XlsxType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

	public static void Run()
	{
		Console.WriteLine("Module move: Contact Us and Stock Reconciliation email");

		ContactUs_SwitchOff_UsesOldServiceOnly();
		StockReport_SwitchOff_UsesOldServiceOnly();
		StockDaily_SwitchOff_UsesOldServiceOnly();
		ContactUs_SwitchOn_SameMessage();
		StockReport_SwitchOn_SameMessage();
		StockDaily_SwitchOn_SameMessage();
		ContactUs_SwitchOn_MissingHostStill500();
		ContactUs_SwitchOn_EnqueueThrows500();
		ContactUs_SwitchOn_Subject201Chars_UsesOldPath();
		StockReport_SwitchOn_AttachmentOverLimit_UsesOldPath();
		StockReport_SwitchOn_EnqueueThrows_Returns502Shape();
		StockDaily_SwitchOn_EnqueueThrows_Returns502Shape();
		StockReport_SwitchOn_UpperCaseTo_Queued_SameMailbox();
		StockReport_SwitchOn_RepeatedTo_Queued_OnceOnHeader();
		StockReport_SwitchOn_DisplayNameTo_UsesOldPath();
		ContactUs_SwitchOn_UpperCaseConfiguredTo_Queued();
		StockReport_SwitchOn_CcCaseRepeatAndToCcOverlap_Unchanged();
		StockReport_SwitchOn_BadAddress_UsesOldPath();
		StockReport_SwitchOn_EmptyTo_UsesOldPath();
		ContactUs_SwitchOn_BadConfiguredAddress_UsesOldPath();
		ModuleEmail_FallsBackWhenTheLibraryWouldChangeTheMessage();
		ModuleEmail_SenderMatches();
		SwitchOn_OtherModuleSwitchDoesNotCount();
	}

	// ---- fakes ------------------------------------------------------------------------------------

	private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
	{
		public T CurrentValue { get; } = value;
		public T Get(string? name) => CurrentValue;
		public IDisposable? OnChange(Action<T, string?> listener) => null;
	}

	private sealed class Switch(params string[] on) : INotificationModuleSwitch
	{
		public bool IsOn(string module) => on.Contains(module);
	}

	private sealed class FakeNotifications : INotificationService
	{
		public readonly List<NotificationRequest> Requests = new();
		public Exception? Throw;
		public Task<NotificationReceipt> EnqueueAsync(NotificationRequest request, AppDbContext? db = null, CancellationToken ct = default)
		{
			Requests.Add(request);
			if (Throw != null) throw Throw;
			return Task.FromResult(new NotificationReceipt(new[] { Guid.NewGuid() }, 1, 0, 0));
		}
		public Task<NotificationSendResult> SendNowAsync(NotificationRequest request, string? secretText = null, CancellationToken ct = default) =>
			throw new InvalidOperationException("These modules never call SendNowAsync.");
	}

	private sealed record OldCall(string To, string? Cc, string Subject, string Html, string FileName, byte[] Content, string ContentType);
	private sealed record OldContactCall(string ReplyToEmail, string ReplyToName, string Subject, string Html);

	private sealed class FakeOldMail : IContactUsMailService
	{
		public readonly List<OldCall> Reports = new();
		public readonly List<OldContactCall> Enquiries = new();
		public Exception? Throw;

		public Task SendAsync(string replyToEmail, string replyToName, string subject, string htmlBody, CancellationToken cancellationToken)
		{
			Enquiries.Add(new OldContactCall(replyToEmail, replyToName, subject, htmlBody));
			if (Throw != null) throw Throw;
			return Task.CompletedTask;
		}

		public Task SendWithAttachmentAsync(string to, string? cc, string subject, string htmlBody, string attachmentFileName, byte[] attachmentContent,
			string attachmentContentType, CancellationToken cancellationToken)
		{
			Reports.Add(new OldCall(to, cc, subject, htmlBody, attachmentFileName, attachmentContent, attachmentContentType));
			if (Throw != null) throw Throw;
			return Task.CompletedTask;
		}
	}

	private sealed class FakeStockService : IStockReconciliationService
	{
		public static readonly byte[] Workbook = { 80, 75, 3, 4, 9, 8, 7 };
		public DailyCombinedStockMailResult Daily = new()
		{
			IsValid = true, Subject = "Urea & GFL Stock - 14-12-2026", HtmlBody = "<p>Daily &amp; stock</p>",
			ExcelAttachment = Workbook, AttachmentFileName = "Daily_Stock_20261214.xlsx",
		};

		public byte[] BuildExcel(StockReconciliationResult result) => Workbook;
		public string BuildFileName(DateTime asOnDate) => $"State_Wise_Stock_Reconciliation_{asOnDate:yyyyMMdd}.xlsx";
		public Task<DailyCombinedStockMailResult> BuildDailyStockMailAsync(DateTime currentBusinessDate, CancellationToken cancellationToken = default) => Task.FromResult(Daily);
		public Task<StockReconciliationResult> BuildAsync(StockReconciliationInput input, DateTime asOnDate, CancellationToken cancellationToken = default) => throw new NotSupportedException();
		public Task<StockReconciliationResult> BuildFromDatabaseAsync(StockReconciliationDatabaseQueryRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
		public Task<StockReconciliationFilterOptions> GetFilterOptionsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
		public Task<GflStockTableDto> BuildGflStockMatrixFromDatabaseAsync(DateTime asOnDate, CancellationToken cancellationToken = default) => throw new NotSupportedException();
	}

	private sealed class NoAudience : INotificationAudienceResolver
	{
		public Task<IReadOnlyList<string>> ResolveUserIdsAsync(NotificationAudience audience, AppDbContext db, CancellationToken ct) =>
			Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
	}

	private sealed class Transport : IEmailTransport
	{
		public MimeMessage? Last;
		public Task SendAsync(MimeMessage message, EmailOptions options, CancellationToken ct) { Last = message; return Task.CompletedTask; }
	}

	// ---- option and controller builders -----------------------------------------------------------

	private static ContactUsMailOptions MailOptions(params string[] to) => new()
	{
		Host = "smtp.test", FromAddress = "from@spic.test", FromName = "SPIC Test", To = to.Length == 0 ? new() { "ops@spic.test", "team@spic.test" } : to.ToList(),
	};

	private static EmailOptions EmailFor(ContactUsMailOptions m) => new() { Host = m.Host, FromAddress = m.FromAddress, FromName = m.FromName };

	private sealed class Fx
	{
		public readonly FakeNotifications Notifications = new();
		public readonly FakeOldMail Old = new();
		public readonly FakeStockService Stock = new();
		public ContactUsMailOptions Mail = MailOptions();
		public EmailOptions Email;
		public NotificationOptions Options = new();
		public IContactUsMailService OldService;
		private readonly string[] _on;

		public Fx(params string[] switchedOn) { _on = switchedOn; Email = EmailFor(Mail); OldService = Old; }

		public ContactUsController ContactUs() =>
			new(OldService, NullLogger<ContactUsController>.Instance, Notifications, new Switch(_on), Opt.Create(Mail), new Monitor<EmailOptions>(Email));

		public StockReconciliationController StockController() =>
			new(Stock, OldService, Opt.Create(Mail), NullLogger<StockReconciliationController>.Instance, Notifications, new Switch(_on),
				new Monitor<EmailOptions>(Email), new Monitor<NotificationOptions>(Options));
	}

	private static class Opt
	{
		public static IOptions<T> Create<T>(T value) where T : class => Microsoft.Extensions.Options.Options.Create(value);
	}

	private static ContactUsMessage Enquiry(string subject = "Fertiliser stock") => new()
	{
		FullName = "Ravi <Kumar>", EmailAddress = "Ravi.Kumar@Farm.test", Subject = subject, Message = "Need & want <b>stock</b>",
	};

	private static StockReconciliationSendEmailRequest SendRequest(string to = "a@x.com; b@x.com,c@x.com", string? cc = "d@x.com\ne@x.com", string? subject = "Recon report") => new()
	{
		To = to, Cc = cc, Subject = subject, Result = new StockReconciliationResult { AsOnDate = new DateTime(2026, 12, 14), Company = "SPIC" },
	};

	private static int? Code(IActionResult r) => (r as IStatusCodeActionResult)?.StatusCode;

	private static StockReconciliationEmailOutcome? Outcome(IActionResult r) => (r as ObjectResult)?.Value as StockReconciliationEmailOutcome;

	private static IActionResult Enquire(ContactUsController c, ContactUsMessage m) => c.SendEnquiry(m, CancellationToken.None).GetAwaiter().GetResult();
	private static IActionResult SendEmail(StockReconciliationController c, StockReconciliationSendEmailRequest r) => c.SendEmail(r, CancellationToken.None).GetAwaiter().GetResult();
	private static IActionResult SendDaily(StockReconciliationController c, DailyCombinedStockMailRequest r) => c.SendDailyMail(r, CancellationToken.None).GetAwaiter().GetResult();

	// ---- pushing a request through the real service and channel ------------------------------------

	private static MimeMessage Deliver(NotificationRequest request, EmailOptions email)
	{
		var dbName = Guid.NewGuid().ToString();
		var services = new ServiceCollection();
		services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName).ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
		using var provider = services.BuildServiceProvider();
		var whatsApp = new Monitor<WhatsAppOptions>(new WhatsAppOptions());
		var service = new NotificationService(provider.GetRequiredService<IServiceScopeFactory>(), new NoAudience(), new NotificationContactResolver(whatsApp),
			whatsApp, new Monitor<NotificationOptions>(new NotificationOptions()), new NotificationSignal(), NullLogger<NotificationService>.Instance);
		service.EnqueueAsync(request).GetAwaiter().GetResult();

		using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(dbName)
			.ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);
		var row = db.NotificationMessages.Include(m => m.Attachments).AsNoTracking().Single();
		var payload = row.PayloadJson == null ? new NotificationPayload() : System.Text.Json.JsonSerializer.Deserialize<NotificationPayload>(row.PayloadJson)!;
		var transport = new Transport();
		var result = new EmailChannel(new Monitor<EmailOptions>(email), transport)
			.SendAsync(new NotificationDelivery(row, row.Recipient, payload, row.Attachments.ToList(), null), CancellationToken.None).GetAwaiter().GetResult();
		Check.Equal("the channel accepted the queued message", ChannelOutcome.Sent, result.Outcome);
		return transport.Last!;
	}

	private static string Mailboxes(InternetAddressList list) => string.Join("|", list.Mailboxes.Select(m => $"{m.Name}<{m.Address}>"));

	private static string Addresses(InternetAddressList list) =>
		string.Join("|", list.Mailboxes.Select(m => m.Address.ToLowerInvariant()).Distinct());

	private static string Attachments(MimeMessage m) => string.Join("|", m.Attachments.OfType<MimePart>().Select(p =>
	{
		using var ms = new MemoryStream();
		p.Content.DecodeTo(ms);
		return $"{p.FileName};{p.ContentType.MimeType};{Convert.ToBase64String(ms.ToArray())}";
	}));

	private static void SameMessage(string name, MimeMessage old, MimeMessage neu, bool withAttachment)
	{
		Check.Equal($"{name}: From name and address", Mailboxes(old.From), Mailboxes(neu.From));
		Check.Equal($"{name}: To addresses in order (ignoring case, first occurrence of a repeat)", Addresses(old.To), Addresses(neu.To));
		Check.Equal($"{name}: Cc", Mailboxes(old.Cc), Mailboxes(neu.Cc));
		Check.Equal($"{name}: Reply-To address and name", Mailboxes(old.ReplyTo), Mailboxes(neu.ReplyTo));
		Check.Equal($"{name}: Subject", old.Subject, neu.Subject);
		Check.Equal($"{name}: HTML body text", old.HtmlBody, neu.HtmlBody);
		Check.Equal($"{name}: no plain-text part on either", old.TextBody, neu.TextBody);
		Check.Equal($"{name}: attachment name, type and bytes", Attachments(old), Attachments(neu));
		Check.That($"{name}: attachment presence as expected", (Attachments(neu).Length > 0) == withAttachment);
		Check.That($"{name}: Bcc empty", neu.Bcc.Count == 0);
	}

	// ---- tests ------------------------------------------------------------------------------------

	private static void ContactUs_SwitchOff_UsesOldServiceOnly()
	{
		var fx = new Fx(NotificationModules.StockReconciliation); // the other module's switch only
		var result = Enquire(fx.ContactUs(), Enquiry());
		Check.Equal("ContactUs_SwitchOff: answers 200", 200, Code(result));
		Check.Equal("ContactUs_SwitchOff: zero requests to the notification service", 0, fx.Notifications.Requests.Count);
		Check.Equal("ContactUs_SwitchOff: one old send", 1, fx.Old.Enquiries.Count);
		var call = fx.Old.Enquiries[0];
		Check.Equal("ContactUs_SwitchOff: old reply-to address", "Ravi.Kumar@Farm.test", call.ReplyToEmail);
		Check.Equal("ContactUs_SwitchOff: old reply-to name", "Ravi <Kumar>", call.ReplyToName);
		Check.Equal("ContactUs_SwitchOff: old subject", "Contact Us Enquiry - General Enquiry - Fertiliser stock", call.Subject);
		Check.That("ContactUs_SwitchOff: old body is escaped inline HTML", call.Html.Contains("Ravi &lt;Kumar&gt;") && call.Html.Contains("Need &amp; want &lt;b&gt;stock&lt;/b&gt;"));
	}

	private static void StockReport_SwitchOff_UsesOldServiceOnly()
	{
		var fx = new Fx(NotificationModules.ContactUs);
		var result = SendEmail(fx.StockController(), SendRequest());
		var outcome = Outcome(result);
		Check.Equal("StockReport_SwitchOff: answers 200", 200, Code(result));
		Check.That("StockReport_SwitchOff: Sent with the old text", outcome is { Attempted: true, Sent: true } && outcome.Message == "The reconciliation was emailed to a@x.com; b@x.com,c@x.com.");
		Check.Equal("StockReport_SwitchOff: zero requests to the notification service", 0, fx.Notifications.Requests.Count);
		Check.Equal("StockReport_SwitchOff: one old send", 1, fx.Old.Reports.Count);
		var call = fx.Old.Reports[0];
		Check.Equal("StockReport_SwitchOff: old To argument as typed", "a@x.com; b@x.com,c@x.com", call.To);
		Check.Equal("StockReport_SwitchOff: old Cc argument as typed", "d@x.com\ne@x.com", call.Cc);
		Check.Equal("StockReport_SwitchOff: old subject", "Recon report", call.Subject);
		Check.Equal("StockReport_SwitchOff: old content type", XlsxType, call.ContentType);
		Check.Equal("StockReport_SwitchOff: old file name", "State_Wise_Stock_Reconciliation_20261214.xlsx", call.FileName);
	}

	private static void StockDaily_SwitchOff_UsesOldServiceOnly()
	{
		var fx = new Fx();
		var result = SendDaily(fx.StockController(), new DailyCombinedStockMailRequest { To = "a@x.com", Cc = null, AsOnDate = new DateTime(2026, 12, 14) });
		Check.Equal("StockDaily_SwitchOff: answers 200", 200, Code(result));
		Check.Equal("StockDaily_SwitchOff: zero requests", 0, fx.Notifications.Requests.Count);
		Check.Equal("StockDaily_SwitchOff: one old send with the package subject", "Urea & GFL Stock - 14-12-2026", fx.Old.Reports.Single().Subject);
	}

	private static void ContactUs_SwitchOn_SameMessage()
	{
		// The old message is built from what the controller hands the old service with the switch off.
		var off = new Fx();
		Enquire(off.ContactUs(), Enquiry());
		var o = off.Old.Enquiries.Single();
		var oldMessage = ContactUsMailService.BuildContactUsMessage(off.Mail, o.ReplyToEmail, o.ReplyToName, o.Subject, o.Html);

		var on = new Fx(NotificationModules.ContactUs);
		var result = Enquire(on.ContactUs(), Enquiry());
		Check.Equal("ContactUs_SwitchOn: answers 200 as today", 200, Code(result));
		Check.That("ContactUs_SwitchOn: body is { sent = true } as today", (result as ObjectResult)?.Value?.ToString() == "{ sent = True }");
		Check.Equal("ContactUs_SwitchOn: the old service is not used", 0, on.Old.Enquiries.Count);
		Check.Equal("ContactUs_SwitchOn: exactly one request", 1, on.Notifications.Requests.Count);
		var request = on.Notifications.Requests.Single();
		Check.Equal("ContactUs_SwitchOn: source module", "ContactUs", request.SourceModule);
		Check.That("ContactUs_SwitchOn: no SourceKey, one message, Email only", request.SourceKey == null && request.EmailAsOneMessage && request.Channels.SequenceEqual(new[] { NotificationChannelKind.Email }));
		Check.That("ContactUs_SwitchOn: no Cc and no attachment", request.Cc.Count == 0 && request.Attachments.Count == 0);

		SameMessage("ContactUs_SwitchOn_SameMessage", oldMessage, Deliver(request, on.Email), withAttachment: false);
	}

	private static void StockReport_SwitchOn_SameMessage()
	{
		var off = new Fx();
		SendEmail(off.StockController(), SendRequest());
		var o = off.Old.Reports.Single();
		var oldMessage = ContactUsMailService.BuildReportMessage(off.Mail, o.To, o.Cc, o.Subject, o.Html, o.FileName, o.Content, o.ContentType);

		var on = new Fx(NotificationModules.StockReconciliation);
		var result = SendEmail(on.StockController(), SendRequest());
		var outcome = Outcome(result);
		Check.Equal("StockReport_SwitchOn: answers 200", 200, Code(result));
		Check.That("StockReport_SwitchOn: Sent = true with the same text as the old path", outcome is { Attempted: true, Sent: true } && outcome.Message == "The reconciliation was emailed to a@x.com; b@x.com,c@x.com.");
		Check.Equal("StockReport_SwitchOn: the old service is not used", 0, on.Old.Reports.Count);
		var request = on.Notifications.Requests.Single();
		Check.Equal("StockReport_SwitchOn: source module", "StockReconciliation", request.SourceModule);
		Check.That("StockReport_SwitchOn: no SourceKey", request.SourceKey == null);
		Check.Equal("StockReport_SwitchOn: To after the old splitting", "a@x.com,b@x.com,c@x.com", string.Join(",", request.EmailAddresses));
		Check.Equal("StockReport_SwitchOn: Cc after the old splitting", "d@x.com,e@x.com", string.Join(",", request.Cc));

		SameMessage("StockReport_SwitchOn_SameMessage", oldMessage, Deliver(request, on.Email), withAttachment: true);
	}

	private static void StockDaily_SwitchOn_SameMessage()
	{
		var daily = new DailyCombinedStockMailRequest { To = "a@x.com; b@x.com", Cc = "c@x.com", Subject = null, AsOnDate = new DateTime(2026, 12, 14) };
		var off = new Fx();
		SendDaily(off.StockController(), daily);
		var o = off.Old.Reports.Single();
		var oldMessage = ContactUsMailService.BuildReportMessage(off.Mail, o.To, o.Cc, o.Subject, o.Html, o.FileName, o.Content, o.ContentType);

		var on = new Fx(NotificationModules.StockReconciliation);
		var result = SendDaily(on.StockController(), daily);
		Check.Equal("StockDaily_SwitchOn: answers 200", 200, Code(result));
		Check.Equal("StockDaily_SwitchOn: same text as the old path", "Daily stock report emailed successfully to a@x.com; b@x.com.", Outcome(result)?.Message);
		Check.Equal("StockDaily_SwitchOn: the old service is not used", 0, on.Old.Reports.Count);
		Check.Equal("StockDaily_SwitchOn: source module", "StockReconciliation", on.Notifications.Requests.Single().SourceModule);

		SameMessage("StockDaily_SwitchOn_SameMessage", oldMessage, Deliver(on.Notifications.Requests.Single(), on.Email), withAttachment: true);
	}

	private static void ContactUs_SwitchOn_MissingHostStill500()
	{
		var fx = new Fx(NotificationModules.ContactUs);
		fx.Mail.Host = "";
		fx.Email.Host = "";
		// The real old service: it throws for a missing host before any network call.
		fx.OldService = new ContactUsMailService(Opt.Create(fx.Mail), NullLogger<ContactUsMailService>.Instance);
		var result = Enquire(fx.ContactUs(), Enquiry());
		Check.Equal("ContactUs_SwitchOn_MissingHost: still 500", 500, Code(result));
		Check.Equal("ContactUs_SwitchOn_MissingHost: same message", "The enquiry could not be sent right now. Please try again later.", (result as ObjectResult)?.Value);
		Check.Equal("ContactUs_SwitchOn_MissingHost: nothing queued", 0, fx.Notifications.Requests.Count);

		var empty = new Fx(NotificationModules.ContactUs);
		empty.Mail.To = new();
		empty.OldService = new ContactUsMailService(Opt.Create(empty.Mail), NullLogger<ContactUsMailService>.Instance);
		Check.Equal("ContactUs_SwitchOn_EmptyTo: still 500", 500, Code(Enquire(empty.ContactUs(), Enquiry())));
		Check.Equal("ContactUs_SwitchOn_EmptyTo: nothing queued", 0, empty.Notifications.Requests.Count);
	}

	private static void ContactUs_SwitchOn_EnqueueThrows500()
	{
		foreach (var ex in new Exception[] { new InvalidOperationException("db down"), new ArgumentException("rejected") })
		{
			var fx = new Fx(NotificationModules.ContactUs);
			fx.Notifications.Throw = ex;
			var result = Enquire(fx.ContactUs(), Enquiry());
			Check.Equal($"ContactUs_SwitchOn_EnqueueThrows500 ({ex.GetType().Name}): 500", 500, Code(result));
			Check.Equal($"ContactUs_SwitchOn_EnqueueThrows500 ({ex.GetType().Name}): same text", "The enquiry could not be sent right now. Please try again later.", (result as ObjectResult)?.Value);
			Check.Equal($"ContactUs_SwitchOn_EnqueueThrows500 ({ex.GetType().Name}): not resent by the old path", 0, fx.Old.Enquiries.Count);
		}
	}

	private static void ContactUs_SwitchOn_Subject201Chars_UsesOldPath()
	{
		var prefix = "Contact Us Enquiry - General Enquiry - ";
		var fx = new Fx(NotificationModules.ContactUs);
		var result = Enquire(fx.ContactUs(), Enquiry(new string('s', 201 - prefix.Length)));
		Check.Equal("ContactUs_SwitchOn_Subject201Chars: answers 200", 200, Code(result));
		Check.Equal("ContactUs_SwitchOn_Subject201Chars: old path sent it", 1, fx.Old.Enquiries.Count);
		Check.Equal("ContactUs_SwitchOn_Subject201Chars: the subject is untouched", 201, fx.Old.Enquiries[0].Subject.Length);
		Check.Equal("ContactUs_SwitchOn_Subject201Chars: nothing queued", 0, fx.Notifications.Requests.Count);

		var edge = new Fx(NotificationModules.ContactUs);
		Enquire(edge.ContactUs(), Enquiry(new string('s', 200 - prefix.Length)));
		Check.Equal("ContactUs_SwitchOn_Subject200Chars: queued", 1, edge.Notifications.Requests.Count);
		Check.Equal("ContactUs_SwitchOn_Subject200Chars: old path not used", 0, edge.Old.Enquiries.Count);
	}

	private static void StockReport_SwitchOn_AttachmentOverLimit_UsesOldPath()
	{
		var fx = new Fx(NotificationModules.StockReconciliation);
		fx.Options.MaxAttachmentBytes = FakeStockService.Workbook.Length - 1;
		var result = SendEmail(fx.StockController(), SendRequest());
		Check.Equal("StockReport_SwitchOn_AttachmentOverLimit: answers 200", 200, Code(result));
		Check.That("StockReport_SwitchOn_AttachmentOverLimit: old text", Outcome(result)?.Sent == true);
		Check.Equal("StockReport_SwitchOn_AttachmentOverLimit: old path sent it", 1, fx.Old.Reports.Count);
		Check.Equal("StockReport_SwitchOn_AttachmentOverLimit: nothing queued", 0, fx.Notifications.Requests.Count);

		var exact = new Fx(NotificationModules.StockReconciliation);
		exact.Options.MaxAttachmentBytes = FakeStockService.Workbook.Length;
		SendEmail(exact.StockController(), SendRequest());
		Check.Equal("StockReport_SwitchOn_AttachmentAtLimit: queued", 1, exact.Notifications.Requests.Count);
		Check.Equal("StockReport_SwitchOn_AttachmentAtLimit: old path not used", 0, exact.Old.Reports.Count);
	}

	private static void StockReport_SwitchOn_EnqueueThrows_Returns502Shape()
	{
		var fx = new Fx(NotificationModules.StockReconciliation);
		fx.Notifications.Throw = new InvalidOperationException("queue is down");
		var result = SendEmail(fx.StockController(), SendRequest());
		var outcome = Outcome(result);
		Check.Equal("StockReport_SwitchOn_EnqueueThrows: 502", 502, Code(result));
		Check.That("StockReport_SwitchOn_EnqueueThrows: Attempted, not Sent", outcome is { Attempted: true, Sent: false });
		Check.Equal("StockReport_SwitchOn_EnqueueThrows: the exception message as the old failure text",
			"The reconciliation was generated, but the email could not be sent: queue is down", outcome?.Message);
		Check.Equal("StockReport_SwitchOn_EnqueueThrows: not resent by the old path", 0, fx.Old.Reports.Count);
	}

	private static void StockDaily_SwitchOn_EnqueueThrows_Returns502Shape()
	{
		var fx = new Fx(NotificationModules.StockReconciliation);
		fx.Notifications.Throw = new InvalidOperationException("queue is down");
		var result = SendDaily(fx.StockController(), new DailyCombinedStockMailRequest { To = "a@x.com" });
		Check.Equal("StockDaily_SwitchOn_EnqueueThrows: 502", 502, Code(result));
		Check.Equal("StockDaily_SwitchOn_EnqueueThrows: text", "Could not send daily stock email: queue is down", Outcome(result)?.Message);
		Check.That("StockDaily_SwitchOn_EnqueueThrows: Attempted, not Sent", Outcome(result) is { Attempted: true, Sent: false });
	}

	private static void SendStockAndCompare(string testName, string to, string? cc, string expectedTo)
	{
		var off = new Fx();
		SendEmail(off.StockController(), SendRequest(to, cc));
		var o = off.Old.Reports.Single();
		var oldMessage = ContactUsMailService.BuildReportMessage(off.Mail, o.To, o.Cc, o.Subject, o.Html, o.FileName, o.Content, o.ContentType);

		var on = new Fx(NotificationModules.StockReconciliation);
		var result = SendEmail(on.StockController(), SendRequest(to, cc));
		Check.Equal($"{testName}: queued, answers 200", 200, Code(result));
		Check.Equal($"{testName}: queued, old service not used", 0, on.Old.Reports.Count);
		Check.Equal($"{testName}: one request", 1, on.Notifications.Requests.Count);
		var neu = Deliver(on.Notifications.Requests.Single(), on.Email);
		Check.Equal($"{testName}: To header shows the mailbox(es) in lower case, once", expectedTo, string.Join("|", neu.To.Mailboxes.Select(m => m.Address)));
		SameMessage(testName, oldMessage, neu, withAttachment: true);
	}

	private static void StockReport_SwitchOn_UpperCaseTo_Queued_SameMailbox() =>
		SendStockAndCompare("StockReport_SwitchOn_UpperCaseTo_Queued_SameMailbox", "Boss@X.com; b@x.com", null, "boss@x.com|b@x.com");

	private static void StockReport_SwitchOn_RepeatedTo_Queued_OnceOnHeader() =>
		SendStockAndCompare("StockReport_SwitchOn_RepeatedTo_Queued_OnceOnHeader", "a@x.com; b@x.com, A@x.com;a@x.com", null, "a@x.com|b@x.com");

	private static void StockReport_SwitchOn_DisplayNameTo_UsesOldPath()
	{
		var fx = new Fx(NotificationModules.StockReconciliation);
		SendEmail(fx.StockController(), SendRequest("Boss <a@x.com>"));
		Check.That("StockReport_SwitchOn_DisplayNameTo_UsesOldPath: old path, nothing queued", fx.Old.Reports.Count == 1 && fx.Notifications.Requests.Count == 0);
	}

	private static void ContactUs_SwitchOn_UpperCaseConfiguredTo_Queued()
	{
		var off = new Fx();
		off.Mail.To = new() { "Ops@Spic.test", "team@spic.test", "OPS@spic.test" };
		Enquire(off.ContactUs(), Enquiry());
		var o = off.Old.Enquiries.Single();
		var oldMessage = ContactUsMailService.BuildContactUsMessage(off.Mail, o.ReplyToEmail, o.ReplyToName, o.Subject, o.Html);

		var on = new Fx(NotificationModules.ContactUs);
		on.Mail.To = off.Mail.To;
		var result = Enquire(on.ContactUs(), Enquiry());
		Check.Equal("ContactUs_SwitchOn_UpperCaseConfiguredTo: answers 200", 200, Code(result));
		Check.Equal("ContactUs_SwitchOn_UpperCaseConfiguredTo: queued, old service not used", 0, on.Old.Enquiries.Count);
		var neu = Deliver(on.Notifications.Requests.Single(), on.Email);
		Check.Equal("ContactUs_SwitchOn_UpperCaseConfiguredTo: To header lower case, once", "ops@spic.test|team@spic.test", string.Join("|", neu.To.Mailboxes.Select(m => m.Address)));
		SameMessage("ContactUs_SwitchOn_UpperCaseConfiguredTo_Queued", oldMessage, neu, withAttachment: false);
	}

	private static void StockReport_SwitchOn_CcCaseRepeatAndToCcOverlap_Unchanged()
	{
		// The channel keeps Cc as typed (no case change, no de-duplication) and keeps an address that is also in To: same as the old path.
		var off = new Fx();
		SendEmail(off.StockController(), SendRequest("a@x.com", "A@x.com; c@x.com, C@X.com"));
		var o = off.Old.Reports.Single();
		var oldMessage = ContactUsMailService.BuildReportMessage(off.Mail, o.To, o.Cc, o.Subject, o.Html, o.FileName, o.Content, o.ContentType);
		var on = new Fx(NotificationModules.StockReconciliation);
		SendEmail(on.StockController(), SendRequest("a@x.com", "A@x.com; c@x.com, C@X.com"));
		Check.Equal("Cc case/repeat/overlap: queued", 1, on.Notifications.Requests.Count);
		var neu = Deliver(on.Notifications.Requests.Single(), on.Email);
		Check.Equal("Cc case/repeat/overlap: Cc identical to the old message, as typed", Mailboxes(oldMessage.Cc), Mailboxes(neu.Cc));
		Check.Equal("Cc case/repeat/overlap: all three Cc entries kept", 3, neu.Cc.Count);
	}

	private static void StockReport_SwitchOn_BadAddress_UsesOldPath()
	{
		// An address the channel would drop silently but the old path fails on: the caller must keep seeing the old failure.
		foreach (var (to, cc) in new[] { ("a@x.com; not-an-address", (string?)null), ("a@x.com", "d@x.com; bad cc"), ("a@x.com, b@@x.com", null) })
		{
			var fx = new Fx(NotificationModules.StockReconciliation);
			fx.Old.Throw = new FormatException("Invalid address");
			var result = SendEmail(fx.StockController(), SendRequest(to, cc));
			Check.Equal($"StockReport_SwitchOn_BadAddress ({to} / {cc}): old path was used", 1, fx.Old.Reports.Count);
			Check.Equal($"StockReport_SwitchOn_BadAddress ({to} / {cc}): nothing queued", 0, fx.Notifications.Requests.Count);
			Check.Equal($"StockReport_SwitchOn_BadAddress ({to} / {cc}): the old failure is what the caller sees", 502, Code(result));
			Check.Equal($"StockReport_SwitchOn_BadAddress ({to} / {cc}): old failure text", "The reconciliation was generated, but the email could not be sent: Invalid address", Outcome(result)?.Message);
		}
		Check.That("StockReport_SwitchOn_BadAddress: ModuleEmail returns null for a bad To", ModuleEmail.StockReport("a@x.com;nope", null, "S", "<p>b</p>", "f.xlsx", new byte[] { 1 }, XlsxType, 100) == null);
		Check.That("StockReport_SwitchOn_BadAddress: ModuleEmail returns null for a bad Cc", ModuleEmail.StockReport("a@x.com", "nope", "S", "<p>b</p>", "f.xlsx", new byte[] { 1 }, XlsxType, 100) == null);
	}

	private static void StockReport_SwitchOn_EmptyTo_UsesOldPath()
	{
		foreach (var to in new[] { ";", " , ;\n" })
		{
			var fx = new Fx(NotificationModules.StockReconciliation);
			var result = SendEmail(fx.StockController(), SendRequest(to));
			Check.Equal($"StockReport_SwitchOn_EmptyTo ('{to.Trim()}'): old path was used", 1, fx.Old.Reports.Count);
			Check.Equal($"StockReport_SwitchOn_EmptyTo ('{to.Trim()}'): nothing queued", 0, fx.Notifications.Requests.Count);
			Check.Equal($"StockReport_SwitchOn_EmptyTo ('{to.Trim()}'): answers as the old path does", 200, Code(result));
		}
		Check.That("StockReport_SwitchOn_EmptyTo: ModuleEmail returns null", ModuleEmail.StockReport(" ; ", null, "S", "<p>b</p>", "f.xlsx", new byte[] { 1 }, XlsxType, 100) == null);
	}

	private static void ContactUs_SwitchOn_BadConfiguredAddress_UsesOldPath()
	{
		var fx = new Fx(NotificationModules.ContactUs);
		fx.Mail.To = new() { "ops@spic.test", "broken address" };
		var result = Enquire(fx.ContactUs(), Enquiry());
		Check.Equal("ContactUs_SwitchOn_BadConfiguredAddress: old path was used", 1, fx.Old.Enquiries.Count);
		Check.Equal("ContactUs_SwitchOn_BadConfiguredAddress: nothing queued", 0, fx.Notifications.Requests.Count);
		Check.Equal("ContactUs_SwitchOn_BadConfiguredAddress: answers 200 as the fake old service does", 200, Code(result));
		Check.That("ContactUs_SwitchOn_BadConfiguredAddress: ModuleEmail returns null", ModuleEmail.ContactUs(fx.Mail, "r@x.com", "R", "S", "<p>b</p>") == null);
	}

	private static void ModuleEmail_FallsBackWhenTheLibraryWouldChangeTheMessage()
	{
		NotificationRequest? Report(string to, string? cc = null, string subject = "S", string html = "<p>b</p>", string name = "f.xlsx", byte[]? content = null, string type = XlsxType) =>
			ModuleEmail.StockReport(to, cc, subject, html, name, content ?? new byte[] { 1, 2 }, type, 100);

		Check.That("ModuleEmail: a plain request is representable", Report("a@x.com") != null);
		Check.That("ModuleEmail: an upper-case To is queued", Report("Boss@x.com") != null);
		Check.That("ModuleEmail: a repeated To is queued", Report("a@x.com; A@x.com") != null);
		Check.That("ModuleEmail: a display-name To uses the old path", Report("Boss <a@x.com>") == null);
		Check.That("ModuleEmail: a Cc with a display name is kept (the library keeps it)", Report("a@x.com", "Boss <b@x.com>") != null);
		Check.That("ModuleEmail: a 201-character To uses the old path", Report(new string('a', 195) + "@x.com") == null);
		Check.That("ModuleEmail: a subject with trailing space uses the old path", Report("a@x.com", subject: "S ") == null);
		Check.That("ModuleEmail: an empty subject uses the old path", Report("a@x.com", subject: " ") == null);
		Check.That("ModuleEmail: an empty HTML body uses the old path", Report("a@x.com", html: " ") == null);
		Check.That("ModuleEmail: an empty attachment uses the old path (the old path then sends none)", Report("a@x.com", content: Array.Empty<byte>()) == null);
		Check.That("ModuleEmail: a nameless attachment uses the old path", Report("a@x.com", name: " ") == null);
		Check.That("ModuleEmail: an attachment over the limit uses the old path", Report("a@x.com", content: new byte[101]) == null);
		Check.That("ModuleEmail: a content type with parameters uses the old path", Report("a@x.com", type: "application/pdf; charset=x") == null);
		Check.That("ModuleEmail: a content type without a slash uses the old path", Report("a@x.com", type: "pdf") == null);
		Check.That("ModuleEmail: a blank content type is octet-stream on both paths", Report("a@x.com", type: " ")!.Attachments[0].ContentType == "application/octet-stream");
		Check.Equal("ModuleEmail: a 200-character subject fits", true, Report("a@x.com", subject: new string('s', 200)) != null);
		Check.Equal("ModuleEmail: a 201-character subject does not", true, Report("a@x.com", subject: new string('s', 201)) == null);

		Check.That("ModuleEmail.ContactUs: a plain request is representable", ModuleEmail.ContactUs(MailOptions(), "r@x.com", "R", "S", "<p>b</p>") != null);
		Check.That("ModuleEmail.ContactUs: no configured Host uses the old path", ModuleEmail.ContactUs(new ContactUsMailOptions { To = new() { "a@x.com" } }, "r@x.com", "R", "S", "<p>b</p>") == null);
		Check.That("ModuleEmail.ContactUs: no configured To uses the old path", ModuleEmail.ContactUs(MailOptions("", " "), "r@x.com", "R", "S", "<p>b</p>") == null);
		Check.That("ModuleEmail.ContactUs: an unparsable reply-to uses the old path", ModuleEmail.ContactUs(MailOptions(), "not an address", "R", "S", "<p>b</p>") == null);
		Check.That("ModuleEmail.ContactUs: an upper-case configured To is queued", ModuleEmail.ContactUs(MailOptions("Ops@Spic.test"), "r@x.com", "R", "S", "<p>b</p>") != null);
		Check.That("ModuleEmail.ContactUs: a configured To with a trailing space is trimmed as the old path does", ModuleEmail.ContactUs(MailOptions(" a@x.com "), "r@x.com", "R", "S", "<p>b</p>")?.EmailAddresses.SequenceEqual(new[] { "a@x.com" }) == true);
	}

	private static void ModuleEmail_SenderMatches()
	{
		var mail = MailOptions();
		Check.That("SenderMatches: same settings", ModuleEmail.SenderMatches(mail, EmailFor(mail)));
		var otherName = EmailFor(mail); otherName.FromName = "Different";
		Check.That("SenderMatches: a different From name uses the old path", !ModuleEmail.SenderMatches(mail, otherName));
		// ContactUsMailOptions defaults FromName to "SPIC IFMS Automation", EmailOptions to "SPIC": with the key absent they differ.
		var unset = new ContactUsMailOptions { Host = "h", FromAddress = "f@x.com" };
		Check.That("SenderMatches: a missing FromName (different defaults) uses the old path", !ModuleEmail.SenderMatches(unset, new EmailOptions { Host = "h", FromAddress = "f@x.com" }));
		Check.That("SenderMatches: blank on both is 'SPIC' on both", ModuleEmail.SenderMatches(new ContactUsMailOptions { Host = "h", FromAddress = "f@x.com", FromName = "" }, new EmailOptions { Host = "h", FromAddress = "f@x.com", FromName = " " }));
		Check.That("SenderMatches: no Host uses the old path", !ModuleEmail.SenderMatches(new ContactUsMailOptions { FromAddress = "f@x.com" }, new EmailOptions { FromAddress = "f@x.com" }));

		var fx = new Fx(NotificationModules.StockReconciliation);
		fx.Email.FromName = "Different";
		SendEmail(fx.StockController(), SendRequest());
		Check.That("SenderMatches: controller uses the old path when the From would differ", fx.Old.Reports.Count == 1 && fx.Notifications.Requests.Count == 0);
	}

	private static void SwitchOn_OtherModuleSwitchDoesNotCount()
	{
		var fx = new Fx(NotificationModules.ContactUs);
		SendEmail(fx.StockController(), SendRequest());
		Check.That("Stock report ignores the Contact Us switch", fx.Old.Reports.Count == 1 && fx.Notifications.Requests.Count == 0);
		var fx2 = new Fx(NotificationModules.StockReconciliation);
		Enquire(fx2.ContactUs(), Enquiry());
		Check.That("Contact Us ignores the Stock Reconciliation switch", fx2.Old.Enquiries.Count == 1 && fx2.Notifications.Requests.Count == 0);
	}
}
