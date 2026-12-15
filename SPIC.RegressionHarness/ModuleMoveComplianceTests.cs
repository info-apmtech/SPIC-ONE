using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MimeKit;
using SPIC.Core.Compliance;
using SPIC.Core.Entities;
using SPIC.Notifications;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Channels.Email;
using SPIC.Notifications.Dispatch;
using SPIC.Notifications.Modules;
using SPIC.Notifications.Recipients;
using SPIC.WhatsApp.Models;
using Spic.Infrastructure.Data;
using SpicAPI.Notifications.Modules;
using SpicAPI.Services;
using SpicAPI.Services.Compliance;

using static SPIC.Core.Entities.EmployeeRegistration;

namespace SPIC.RegressionHarness;

/// <summary>
/// Task 7 of plan 4: the Compliance email behind its module switch. The real <see cref="ComplianceNotifier"/> runs over an InMemory
/// database (and, for the expiry job, a rolled-back PostgreSQL transaction). The "same email" tests push what the notifier queued
/// through the real <see cref="NotificationService"/> and the real <see cref="EmailChannel"/> (recording transport) and compare each
/// MimeMessage with what <see cref="ComplianceMailService"/> builds for the old path. Nothing is sent and no network is opened.
/// </summary>
internal static class ModuleMoveComplianceTests
{
	public static void Run()
	{
		Console.WriteLine("Module move: Compliance email");

		Compliance_SwitchOff_OldPathOnly();
		Compliance_SwitchOn_EmailDisabled_SendsNothing();
		Compliance_SwitchOn_SameRecipientsSubjectBody();
		Compliance_SwitchOn_EnqueueThrows_DoesNotThrow_InAppRowsStillWritten();
		Compliance_SwitchOn_MalformedEmailEnabled_WarnsOncePerProcess();
		Compliance_SwitchOn_LongSubject_UsesOldPath();
		Compliance_SwitchOn_SenderMismatch_UsesOldPath();
		Compliance_SwitchOn_NoAddresses_SendsNothing();
		Compliance_SwitchOn_AddressTooLong_UsesOldPath();
		ComplianceEmail_FallsBackWhenTheLibraryWouldChangeTheMessage();
		Compliance_Expiry_SwitchOn_GoesThroughService();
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

	/// <summary>Records every message and warning, and keeps the formatted text so a test can look for an address in it.</summary>
	private sealed class ListLogger<T> : ILogger<T>
	{
		public readonly List<(LogLevel Level, string Text)> Entries = new();
		public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
		public bool IsEnabled(LogLevel logLevel) => true;
		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
			Entries.Add((logLevel, formatter(state, exception)));
		public int Warnings => Entries.Count(e => e.Level == LogLevel.Warning);
	}

	/// <summary>The old sender: records what the notifier hands it instead of opening SMTP.</summary>
	private sealed class FakeOldMail(IOptions<ContactUsMailOptions> options, IConfiguration config)
		: ComplianceMailService(options, config, NullLogger<ComplianceMailService>.Instance)
	{
		public readonly List<(List<string> To, string Subject, string Html)> Calls = new();
		public override Task<bool> TrySendAsync(IEnumerable<string> to, string subject, string htmlBody)
		{
			lock (Calls) Calls.Add((to.ToList(), subject, htmlBody));
			return Task.FromResult(true);
		}
		public int Count { get { lock (Calls) return Calls.Count; } }
	}

	/// <summary>The notification service the notifier gets from its own scope: the real one (InMemory) or one that throws.</summary>
	private sealed class Recording(INotificationService inner, List<NotificationRequest> requests, Exception? toThrow) : INotificationService
	{
		public Task<NotificationReceipt> EnqueueAsync(NotificationRequest request, AppDbContext? db = null, CancellationToken ct = default)
		{
			lock (requests) requests.Add(request);
			if (toThrow != null) throw toThrow;
			// The notifier must never hand over its own context: the mail is not part of the event's save.
			if (db != null) throw new InvalidOperationException("The caller's AppDbContext was passed to EnqueueAsync.");
			return inner.EnqueueAsync(request, db, ct);
		}
		public Task<NotificationSendResult> SendNowAsync(NotificationRequest request, string? secretText = null, CancellationToken ct = default) =>
			throw new InvalidOperationException("Compliance never calls SendNowAsync.");
	}

	// ---- fixture ----------------------------------------------------------------------------------

	private static ContactUsMailOptions MailOptions() => new()
	{
		Host = "smtp.test", FromAddress = "from@spic.test", FromName = "SPIC Test", UseStartTls = true,
	};

	private static EmailOptions EmailFor(ContactUsMailOptions m) => new() { Host = m.Host, FromAddress = m.FromAddress, FromName = m.FromName };

	private static void NoWarnings(DbContextOptionsBuilder o) => o.ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning));

	private sealed class Fx : IDisposable
	{
		public const string DocTypeName = "Factory Licence";
		public readonly string DbName = Guid.NewGuid().ToString();
		public readonly List<NotificationRequest> Requests = new();
		public readonly ListLogger<ComplianceNotifier> Log = new();
		public ContactUsMailOptions Mail = MailOptions();
		public EmailOptions Email;
		public readonly FakeOldMail Old;
		public readonly ServiceProvider Provider;
		public readonly IConfiguration Config;
		private readonly string[] _on;

		public Fx(string[] switchedOn, string? emailEnabled = "true", Exception? enqueueThrows = null, string docType = DocTypeName)
		{
			_on = switchedOn;
			Email = EmailFor(Mail);
			Config = new ConfigurationBuilder().AddInMemoryCollection(
				emailEnabled == null ? new Dictionary<string, string?>() : new Dictionary<string, string?> { ["Compliance:EmailEnabled"] = emailEnabled }).Build();
			Old = new FakeOldMail(Microsoft.Extensions.Options.Options.Create(Mail), Config);

			var requests = Requests;
			var services = new ServiceCollection();
			var dbName = DbName;
			services.AddDbContext<AppDbContext>(o => { o.UseInMemoryDatabase(dbName); NoWarnings(o); });
			var whatsApp = new Monitor<WhatsAppOptions>(new WhatsAppOptions());
			services.AddScoped<INotificationService>(sp => new Recording(
				new NotificationService(sp.GetRequiredService<IServiceScopeFactory>(), new NoAudience(), new NotificationContactResolver(whatsApp), whatsApp,
					new Monitor<NotificationOptions>(new NotificationOptions()), new NotificationSignal(), NullLogger<NotificationService>.Instance),
				requests, enqueueThrows));
			Provider = services.BuildServiceProvider();
			Seed(docType);
		}

		public AppDbContext NewDb()
		{
			var o = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(DbName);
			NoWarnings(o);
			return new AppDbContext(o.Options);
		}

		private void Seed(string docType)
		{
			using var db = NewDb();
			db.Designations.Add(new Designation { Id = 1, Name = "State approver", RoleAccess = "", IsActive = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
			db.Designations.Add(new Designation { Id = 2, Name = "Watcher", RoleAccess = "", IsActive = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
			db.ComplianceSettings.Add(new ComplianceSetting { Id = 1, StateApproverDesignationId = 1, WatcherDesignationId = 2 });
			db.ComplianceDocumentTypes.Add(new ComplianceDocumentType { Id = 1, Name = docType, RequiresStateApproval = true });

			User(db, "approver1", 1, "Approver1@x.com");
			User(db, "approver2", 1, "shared@x.com");
			User(db, "approver3", 1, "SHARED@x.com");              // same mailbox as approver2, other letter case
			User(db, "approverEmployeeOnly", 1, "");               // empty Identity email, employee record has one: must get nothing
			User(db, "actor", 1, "actor@x.com");                   // an approver who is the actor: no mail, no row
			User(db, "watcher", 2, "watcher@x.com");
			User(db, "creator", null, "creator@x.com");
			db.EmployeeInformation.Add(new EmployeeInformation
			{
				Id = 500, EmployeeCode = "", Name = "e", PersonalPhoneNumber = "", OfficialPhoneNumber = "", Email = "employee@x.com", CreatedBy = "t",
				CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
			});
			db.Employeelogins.Add(new Employeelogin { UserId = "approverEmployeeOnly", Role = AppRole.MDO, IsActive = true, EmployeeInformationID = 500 });
			db.SaveChanges();
		}

		private static void User(AppDbContext db, string id, int? designationId, string? email) => db.Users.Add(new UserInfo
		{
			Id = id, UserName = id, Name = id, Email = email, Password = "x", UpdatedBy = "t", IsActive = true, Role = AppRole.MDO,
			DesignationId = designationId, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
		});

		public ComplianceCertificate Cert() => new()
		{
			Id = 77, DocumentTypeId = 1, CreatedByUserId = "creator", ReqState = true, Status = ComplianceStatus.PendingState,
		};

		public ComplianceNotifier Notifier(AppDbContext db) =>
			new(db, new ComplianceAccess(db), Old, Provider.GetRequiredService<IServiceScopeFactory>(), new Switch(_on),
				Microsoft.Extensions.Options.Options.Create(Mail), new Monitor<EmailOptions>(Email), Config, Log);

		/// <summary>Runs one ApprovalNeeded event at the State stage, acted by "actor" (a user in the approver designation).</summary>
		public void Event()
		{
			using var db = NewDb();
			Notifier(db).OnEventAsync(Cert(), ComplianceNotificationType.ApprovalNeeded, ComplianceStage.State, "Actor Name", "actor").GetAwaiter().GetResult();
		}

		public List<ComplianceNotification> InAppRows()
		{
			using var db = NewDb();
			return db.ComplianceNotifications.AsNoTracking().OrderBy(n => n.TargetUserId).ToList();
		}

		/// <summary>Every queued row, delivered through the real email channel to a recording transport.</summary>
		public List<(string Recipient, MimeMessage Message)> Deliver()
		{
			using var db = NewDb();
			var rows = db.NotificationMessages.Include(m => m.Attachments).AsNoTracking().ToList();
			var result = new List<(string, MimeMessage)>();
			foreach (var row in rows)
			{
				var payload = row.PayloadJson == null ? new NotificationPayload() : System.Text.Json.JsonSerializer.Deserialize<NotificationPayload>(row.PayloadJson)!;
				var transport = new Transport();
				var outcome = new EmailChannel(new Monitor<EmailOptions>(Email), transport)
					.SendAsync(new NotificationDelivery(row, row.Recipient, payload, row.Attachments.ToList(), null), CancellationToken.None).GetAwaiter().GetResult();
				Check.Equal("a queued Compliance row is accepted by the email channel", ChannelOutcome.Sent, outcome.Outcome);
				result.Add((row.Recipient, transport.Last!));
			}
			return result;
		}

		public int RowCount()
		{
			using var db = NewDb();
			return db.NotificationMessages.Count();
		}

		public void Dispose() => Provider.Dispose();
	}

	private static bool WaitUntil(Func<bool> done, int ms = 3000)
	{
		var until = DateTime.UtcNow.AddMilliseconds(ms);
		while (DateTime.UtcNow < until)
		{
			if (done()) return true;
			Thread.Sleep(20);
		}
		return done();
	}

	/// <summary>Gives a background task time to (wrongly) run before a test asserts that it did not.</summary>
	private static void Settle() => Thread.Sleep(400);

	private static string Mailboxes(InternetAddressList list) => string.Join("|", list.Mailboxes.Select(m => $"{m.Name}<{m.Address}>"));

	/// <summary>What the old service does to the list it is given: trimmed, blanks dropped, repeats ignoring case dropped.</summary>
	private static List<string> OldDistinct(IEnumerable<string> to) =>
		to.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

	// ---- tests ------------------------------------------------------------------------------------

	private static void Compliance_SwitchOff_OldPathOnly()
	{
		using var fx = new Fx(new[] { NotificationModules.ContactUs }); // another module's switch only
		fx.Event();
		Check.That("Compliance_SwitchOff: the old sender is called once", WaitUntil(() => fx.Old.Count == 1));
		Settle();
		Check.Equal("Compliance_SwitchOff: still exactly one old send", 1, fx.Old.Count);
		Check.Equal("Compliance_SwitchOff: zero requests to the notification service", 0, fx.Requests.Count);
		Check.Equal("Compliance_SwitchOff: nothing queued", 0, fx.RowCount());
		var call = fx.Old.Calls.Single();
		Check.That("Compliance_SwitchOff: the old subject is 'SPIC ONE Compliance: {title} — {docType}'", call.Subject == "SPIC ONE Compliance: Approval needed — Factory Licence");
		Check.That("Compliance_SwitchOff: the old body is the paragraph plus the Open SPIC ONE line",
			call.Html.StartsWith("<p>") && call.Html.EndsWith("</p><p>Open SPIC ONE and go to Compliance to view the certificate.</p>"));
		Check.Equal("Compliance_SwitchOff: in-app rows are written (3 approvers with an address or not, plus the watcher)", 5, fx.InAppRows().Count);
		Check.Equal("Compliance_SwitchOff: no warning about the notification library", 0, fx.Log.Warnings);
	}

	private static void Compliance_SwitchOn_EmailDisabled_SendsNothing()
	{
		foreach (var enabled in new string?[] { null, "false", "" })
		{
			var label = enabled ?? "absent";
			using var fx = new Fx(new[] { NotificationModules.Compliance }, emailEnabled: enabled);
			fx.Event();
			Settle();
			Check.Equal($"Compliance_SwitchOn_EmailDisabled ({label}): zero requests", 0, fx.Requests.Count);
			Check.Equal($"Compliance_SwitchOn_EmailDisabled ({label}): the old sender is not called", 0, fx.Old.Count);
			Check.Equal($"Compliance_SwitchOn_EmailDisabled ({label}): nothing queued", 0, fx.RowCount());
			Check.Equal($"Compliance_SwitchOn_EmailDisabled ({label}): in-app rows still written", 5, fx.InAppRows().Count);
		}
	}

	private static void Compliance_SwitchOn_SameRecipientsSubjectBody()
	{
		// The old path first: its address list, subject and body.
		using var off = new Fx(Array.Empty<string>());
		off.Event();
		Check.That("Compliance_SwitchOn_Same: the old path sent", WaitUntil(() => off.Old.Count == 1));
		var oldCall = off.Old.Calls.Single();
		var oldAddresses = OldDistinct(oldCall.To);
		var oldMessages = oldAddresses.ToDictionary(a => a.ToLowerInvariant(), a => ComplianceMailService.BuildMessage(off.Mail, a, oldCall.Subject, oldCall.Html));

		using var on = new Fx(new[] { NotificationModules.Compliance });
		on.Event();
		Settle();
		Check.Equal("Compliance_SwitchOn_Same: the old sender is not used", 0, on.Old.Count);
		var request = on.Requests.Single();
		Check.Equal("Compliance_SwitchOn_Same: source module", "Compliance", request.SourceModule);
		Check.That("Compliance_SwitchOn_Same: no SourceKey, Email only, no push, no one-message flag",
			request.SourceKey == null && request.Channels.SequenceEqual(new[] { NotificationChannelKind.Email }) && !request.AllPushChannels && !request.EmailAsOneMessage);
		Check.That("Compliance_SwitchOn_Same: contact rule is Identity email only",
			request.ContactRule.Email == NotificationEmailSource.IdentityOnly && request.ContactRule.Phone == NotificationPhoneSource.OfficialThenIdentity);
		Check.That("Compliance_SwitchOn_Same: no listed addresses, no audience", request.EmailAddresses.Count == 0 && request.Audience == null && request.Cc.Count == 0);

		// Same users as the in-app rows (the actor is excluded).
		var inApp = on.InAppRows().Select(n => n.TargetUserId).ToHashSet();
		Check.That("Compliance_SwitchOn_Same: UserIds are the in-app recipients (actor excluded)",
			request.UserIds.ToHashSet().SetEquals(inApp) && !request.UserIds.Contains("actor"));
		Check.That("Compliance_SwitchOn_Same: in-app rows equal the old path's",
			off.InAppRows().Select(n => (n.TargetUserId, n.Title, n.Message)).SequenceEqual(on.InAppRows().Select(n => (n.TargetUserId, n.Title, n.Message))));

		var delivered = on.Deliver();
		var newSet = delivered.Select(d => d.Recipient.ToLowerInvariant()).ToList();
		Check.That("Compliance_SwitchOn_Same: one message per distinct address, the same set as the old path (ignoring case)",
			newSet.Count == oldMessages.Count && newSet.ToHashSet().SetEquals(oldMessages.Keys));
		Check.That("Compliance_SwitchOn_Same: the two users sharing an address in different case get one message", newSet.Count(a => a == "shared@x.com") == 1);
		Check.That("Compliance_SwitchOn_Same: the user with an empty Identity email gets nothing, whatever the employee record holds",
			!newSet.Contains("employee@x.com") && oldMessages.Count == 3);
		Check.That("Compliance_SwitchOn_Same: the actor gets nothing", !newSet.Contains("actor@x.com"));

		foreach (var (recipient, neu) in delivered)
		{
			var old = oldMessages[recipient.ToLowerInvariant()];
			var name = "Compliance_SwitchOn_Same (" + (recipient == "shared@x.com" ? "shared" : recipient[..recipient.IndexOf('@')]) + ")";
			Check.Equal($"{name}: From name and address", Mailboxes(old.From), Mailboxes(neu.From));
			Check.Equal($"{name}: To mailbox (letter case aside)", old.To.Mailboxes.Single().Address.ToLowerInvariant(), neu.To.Mailboxes.Single().Address.ToLowerInvariant());
			Check.Equal($"{name}: Subject", old.Subject, neu.Subject);
			Check.Equal($"{name}: HTML body", old.HtmlBody, neu.HtmlBody);
			Check.Equal($"{name}: no plain-text part on either", old.TextBody, neu.TextBody);
			Check.That($"{name}: no Cc, Bcc, Reply-To or attachment", neu.Cc.Count == 0 && neu.Bcc.Count == 0 && neu.ReplyTo.Count == 0 && !neu.Attachments.Any());
		}
	}

	private static void Compliance_SwitchOn_EnqueueThrows_DoesNotThrow_InAppRowsStillWritten()
	{
		using var off = new Fx(Array.Empty<string>());
		off.Event();
		Check.That("Compliance_SwitchOn_EnqueueThrows: the switch-off reference sent", WaitUntil(() => off.Old.Count == 1));
		var reference = off.Old.Calls.Single();

		foreach (var error in new Exception[] { new ArgumentException("rejected a@x.com"), new InvalidOperationException("database down a@x.com") })
		{
			var label = error.GetType().Name;
			using var fx = new Fx(new[] { NotificationModules.Compliance }, enqueueThrows: error);
			Exception? thrown = null;
			try { fx.Event(); } catch (Exception ex) { thrown = ex; }
			Check.That($"Compliance_SwitchOn_EnqueueThrows ({label}): the old sender sends the event", WaitUntil(() => fx.Old.Count == 1));
			Settle();
			Check.That($"Compliance_SwitchOn_EnqueueThrows ({label}): nothing reaches the caller", thrown == null);
			Check.Equal($"Compliance_SwitchOn_EnqueueThrows ({label}): the enqueue was attempted once", 1, fx.Requests.Count);
			Check.Equal($"Compliance_SwitchOn_EnqueueThrows ({label}): in-app rows still written", 5, fx.InAppRows().Count);
			Check.Equal($"Compliance_SwitchOn_EnqueueThrows ({label}): exactly one old send", 1, fx.Old.Count);
			var call = fx.Old.Calls.Single();
			Check.That($"Compliance_SwitchOn_EnqueueThrows ({label}): same addresses, subject and body as a switch-off run",
				call.To.SequenceEqual(reference.To) && call.Subject == reference.Subject && call.Html == reference.Html);
			Check.Equal($"Compliance_SwitchOn_EnqueueThrows ({label}): one warning", 1, fx.Log.Warnings);
			Check.That($"Compliance_SwitchOn_EnqueueThrows ({label}): the warning names no address and only the exception type",
				!fx.Log.Entries.Any(e => e.Text.Contains('@')) && fx.Log.Entries.Any(e => e.Text.Contains(label)));
		}
	}

	private static void Compliance_SwitchOn_MalformedEmailEnabled_WarnsOncePerProcess()
	{
		using var fx = new Fx(new[] { NotificationModules.Compliance }, emailEnabled: "maybe");
		fx.Event();
		fx.Event();
		Settle();
		Check.Equal("Compliance_SwitchOn_MalformedEmailEnabled: nothing sent either way", 0, fx.Requests.Count + fx.Old.Count);
		Check.Equal("Compliance_SwitchOn_MalformedEmailEnabled: one warning for two events", 1, fx.Log.Warnings);
	}

	private static void Compliance_SwitchOn_LongSubject_UsesOldPath()
	{
		var longName = new string('D', 190); // "SPIC ONE Compliance: Approval needed — " + 190 > 200
		using var fx = new Fx(new[] { NotificationModules.Compliance }, docType: longName);
		fx.Event();
		Check.That("Compliance_SwitchOn_LongSubject: the old sender is used", WaitUntil(() => fx.Old.Count == 1));
		Check.Equal("Compliance_SwitchOn_LongSubject: zero requests", 0, fx.Requests.Count);
		Check.That("Compliance_SwitchOn_LongSubject: the old subject is untruncated", fx.Old.Calls.Single().Subject.EndsWith(longName) && fx.Old.Calls.Single().Subject.Length > 200);
		Check.Equal("Compliance_SwitchOn_LongSubject: exactly one warning", 1, fx.Log.Warnings);
		Check.That("Compliance_SwitchOn_LongSubject: the warning names no address", !fx.Log.Entries.Any(e => e.Text.Contains('@')));
		Check.Equal("Compliance_SwitchOn_LongSubject: in-app rows still written", 5, fx.InAppRows().Count);
	}

	private static void Compliance_SwitchOn_SenderMismatch_UsesOldPath()
	{
		using var fx = new Fx(new[] { NotificationModules.Compliance });
		fx.Email = new EmailOptions { Host = "smtp.test", FromAddress = "someone-else@spic.test", FromName = "SPIC Test" };
		fx.Event();
		Check.That("Compliance_SwitchOn_SenderMismatch: the old sender is used", WaitUntil(() => fx.Old.Count == 1));
		Check.Equal("Compliance_SwitchOn_SenderMismatch: zero requests", 0, fx.Requests.Count);
		Check.Equal("Compliance_SwitchOn_SenderMismatch: exactly one warning", 1, fx.Log.Warnings);
		Check.That("Compliance_SwitchOn_SenderMismatch: the warning names no address", !fx.Log.Entries.Any(e => e.Text.Contains('@')));
	}

	private static void Compliance_SwitchOn_NoAddresses_SendsNothing()
	{
		using var fx = new Fx(new[] { NotificationModules.Compliance });
		using (var db = fx.NewDb())
		{
			foreach (var u in db.Users.ToList()) u.Email = "";
			db.SaveChanges();
		}
		fx.Event();
		Settle();
		Check.Equal("Compliance_SwitchOn_NoAddresses: zero requests (as the old path sends nothing)", 0, fx.Requests.Count);
		Check.Equal("Compliance_SwitchOn_NoAddresses: the old sender is not called", 0, fx.Old.Count);
		Check.Equal("Compliance_SwitchOn_NoAddresses: in-app rows still written", 5, fx.InAppRows().Count);
	}

	private static void Compliance_SwitchOn_AddressTooLong_UsesOldPath()
	{
		using var fx = new Fx(new[] { NotificationModules.Compliance });
		using (var db = fx.NewDb())
		{
			db.Users.Single(u => u.Id == "approver1").Email = new string('a', 195) + "@x.com"; // 201 characters: the library drops such an address
			db.SaveChanges();
		}
		fx.Event();
		Check.That("Compliance_SwitchOn_AddressTooLong: the old sender is used", WaitUntil(() => fx.Old.Count == 1));
		Check.Equal("Compliance_SwitchOn_AddressTooLong: zero requests", 0, fx.Requests.Count);
		Check.Equal("Compliance_SwitchOn_AddressTooLong: one warning without an address", 1, fx.Log.Warnings);
		Check.That("Compliance_SwitchOn_AddressTooLong: the warning names no address", !fx.Log.Entries.Any(e => e.Text.Contains('@')));
	}

	private static void ComplianceEmail_FallsBackWhenTheLibraryWouldChangeTheMessage()
	{
		var mail = MailOptions();
		var email = EmailFor(mail);
		var users = new[] { "u1", "u2" };
		var ok = new[] { "a@x.com", "A@X.com", "b@x.com" };
		const string subject = "SPIC ONE Compliance: Approval needed — Licence";
		const string body = "<p>m</p>";

		var request = ComplianceEmail.Build(mail, email, users, ok, subject, body);
		Check.That("ComplianceEmail: a plain message builds", request != null);
		Check.That("ComplianceEmail: the request carries the users, subject, body, module and rule",
			request!.UserIds.SequenceEqual(users) && request.Title == subject && request.HtmlBody == body && request.SourceModule == NotificationModules.Compliance
			&& request.SourceKey == null && request.ContactRule.Email == NotificationEmailSource.IdentityOnly);
		Check.That("ComplianceEmail: the same address in two letter cases is not a reason for the old path", ComplianceEmail.Build(mail, email, users, ok, subject, body) != null);
		Check.That("ComplianceEmail: a subject of exactly 200 characters builds", ComplianceEmail.Build(mail, email, users, ok, new string('s', 200), body) != null);
		Check.That("ComplianceEmail: 201 characters is the old path", ComplianceEmail.Build(mail, email, users, ok, new string('s', 201), body) == null);
		Check.That("ComplianceEmail: a blank subject is the old path", ComplianceEmail.Build(mail, email, users, ok, "  ", body) == null);
		Check.That("ComplianceEmail: a subject with outer spaces is the old path", ComplianceEmail.Build(mail, email, users, ok, subject + " ", body) == null);
		Check.That("ComplianceEmail: an empty body is the old path", ComplianceEmail.Build(mail, email, users, ok, subject, "") == null);
		Check.That("ComplianceEmail: no users is the old path", ComplianceEmail.Build(mail, email, Array.Empty<string>(), ok, subject, body) == null);
		Check.That("ComplianceEmail: an address over 200 characters is the old path",
			ComplianceEmail.Build(mail, email, users, new[] { new string('a', 195) + "@x.com" }, subject, body) == null);
		Check.That("ComplianceEmail: an address with a display name is the old path",
			ComplianceEmail.Build(mail, email, users, new[] { "Ann <ann@x.com>" }, subject, body) == null);
		Check.That("ComplianceEmail: an address the old path would refuse is the old path",
			ComplianceEmail.Build(mail, email, users, new[] { "not-an-address@" }, subject, body) == null);
		Check.That("ComplianceEmail: an address with outer spaces is accepted (both paths trim it)",
			ComplianceEmail.Build(mail, email, users, new[] { " ann@x.com " }, subject, body) != null);
		Check.That("ComplianceEmail: a different From address is the old path",
			ComplianceEmail.Build(mail, new EmailOptions { Host = "smtp.test", FromAddress = "other@spic.test", FromName = "SPIC Test" }, users, ok, subject, body) == null);
		Check.That("ComplianceEmail: a different From name is the old path",
			ComplianceEmail.Build(mail, new EmailOptions { Host = "smtp.test", FromAddress = mail.FromAddress, FromName = "Other" }, users, ok, subject, body) == null);
		Check.That("ComplianceEmail: a missing host is the old path", ComplianceEmail.Build(new ContactUsMailOptions { FromAddress = "from@spic.test" }, email, users, ok, subject, body) == null);
	}

	// ---- the expiry job (PostgreSQL, rolled back) -------------------------------------------------

	private static void Compliance_Expiry_SwitchOn_GoesThroughService()
	{
		var cs = Environment.GetEnvironmentVariable("SPIC_TEST_PG");
		if (string.IsNullOrWhiteSpace(cs))
		{
			Console.WriteLine("  SKIP  Compliance expiry (SPIC_TEST_PG not set)");
			return;
		}

		using var root = new UtcDb(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(cs).Options);
		using var tx = root.Database.BeginTransaction();
		try
		{
			var tag = "t" + Guid.NewGuid().ToString("N")[..12];
			var creator = tag + "-creator";
			var now = DateTime.UtcNow;
			var userNow = DateTime.UtcNow;
			root.Users.Add(new UserInfo
			{
				Id = creator, UserName = creator, Name = "creator", Email = "Creator.Expiry@x.com", Password = "x", UpdatedBy = "test", IsActive = true,
				Role = AppRole.MDO, CreatedAt = userNow, UpdatedAt = userNow,
			});
			var type = new ComplianceDocumentType { Name = tag + " licence", CreatedAt = now };
			root.ComplianceDocumentTypes.Add(type);
			root.SaveChanges();
			var today = ComplianceWorkflow.IndiaToday(DateTime.UtcNow).ToDateTime(TimeOnly.MinValue);
			var cert = new ComplianceCertificate
			{
				CertificateGroupId = Guid.NewGuid(), DocumentTypeId = type.Id, Status = ComplianceStatus.Approved, IsCurrent = true,
				DateOfExpiry = today.AddDays(-5), CreatedByUserId = creator, CreatedAt = now,
			};
			root.ComplianceCertificates.Add(cert);
			root.SaveChanges();

			var requests = new List<NotificationRequest>();
			var dbTx = tx.GetDbTransaction();
			var connection = root.Database.GetDbConnection();
			var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Compliance:EmailEnabled"] = "true" }).Build();
			var mail = MailOptions();
			var old = new FakeOldMail(Microsoft.Extensions.Options.Options.Create(mail), config);
			var services = new ServiceCollection();
			// Every context of the test (the scanner's, the notifier's and the row writer's) shares the one connection and transaction.
			services.AddScoped<AppDbContext>(_ =>
			{
				var c = new UtcDb(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options);
				c.Database.UseTransaction(dbTx);
				return c;
			});
			services.AddScoped<INotificationService>(_ => new Recording(new NullService(), requests, null));
			using var provider = services.BuildServiceProvider();
			using var scope = provider.CreateScope();
			var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
			var notifier = new ComplianceNotifier(db, new ComplianceAccess(db), old, provider.GetRequiredService<IServiceScopeFactory>(),
				new Switch(NotificationModules.Compliance), Microsoft.Extensions.Options.Options.Create(mail), new Monitor<EmailOptions>(EmailFor(mail)), config,
				NullLogger<ComplianceNotifier>.Instance);
			var scanner = new ComplianceExpiryScanner(db, notifier, NullLogger<ComplianceExpiryScanner>.Instance);

			var result = scanner.RunOnceAsync(DateTime.UtcNow).GetAwaiter().GetResult();
			Settle();

			Check.That("Compliance_Expiry_SwitchOn: the scan sent the expired notice", result.ExpiredNotified >= 1);
			var request = requests.FirstOrDefault(r => r.UserIds.Contains(creator));
			Check.That("Compliance_Expiry_SwitchOn: the creator's notice went through the notification service", request != null);
			Check.Equal("Compliance_Expiry_SwitchOn: module", "Compliance", request?.SourceModule);
			Check.Equal("Compliance_Expiry_SwitchOn: subject", $"SPIC ONE Compliance: Certificate expired — {type.Name}", request?.Title);
			Check.That("Compliance_Expiry_SwitchOn: Email only, Identity-only rule, no key",
				request != null && request.Channels.SequenceEqual(new[] { NotificationChannelKind.Email }) && request.SourceKey == null
				&& request.ContactRule.Email == NotificationEmailSource.IdentityOnly);
			Check.Equal("Compliance_Expiry_SwitchOn: the old sender is not used", 0, old.Count);
			Check.That("Compliance_Expiry_SwitchOn: the in-app row for the creator is written",
				root.ComplianceNotifications.AsNoTracking().Any(n => n.CertificateId == cert.Id && n.TargetUserId == creator && n.Type == ComplianceNotificationType.Expired));
		}
		finally
		{
			tx.Rollback();
		}
	}

	/// <summary>
	/// The API turns on Npgsql's legacy timestamp behaviour (SpicAPI/Program.cs); the harness does not, and the notifier and the scanner
	/// write <c>DateTime.Now</c>. This context marks every DateTime it writes as UTC, so the production code runs unchanged.
	/// </summary>
	private sealed class UtcDb(DbContextOptions<AppDbContext> options) : AppDbContext(options)
	{
		protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
		{
			base.ConfigureConventions(configurationBuilder);
			configurationBuilder.Properties<DateTime>().HaveConversion<UtcConverter>();
			configurationBuilder.Properties<DateTime?>().HaveConversion<NullableUtcConverter>();
		}
	}

	private sealed class UtcConverter() : Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTime, DateTime>(
		v => DateTime.SpecifyKind(v, DateTimeKind.Utc), v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

	private sealed class NullableUtcConverter() : Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTime?, DateTime?>(
		v => v == null ? v : DateTime.SpecifyKind(v.Value, DateTimeKind.Utc), v => v == null ? v : DateTime.SpecifyKind(v.Value, DateTimeKind.Utc));

	/// <summary>Stands in for the real service where no database of the notification tables is wanted.</summary>
	private sealed class NullService : INotificationService
	{
		public Task<NotificationReceipt> EnqueueAsync(NotificationRequest request, AppDbContext? db = null, CancellationToken ct = default) =>
			Task.FromResult(new NotificationReceipt(Array.Empty<Guid>(), 0, 0, 0));
		public Task<NotificationSendResult> SendNowAsync(NotificationRequest request, string? secretText = null, CancellationToken ct = default) =>
			throw new InvalidOperationException();
	}
}
