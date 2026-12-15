using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SPIC.Core.Entities;
using SPIC.Notifications;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Dispatch;
using SPIC.Notifications.Recipients;
using SPIC.WhatsApp.Models;
using SPIC.WhatsApp.Services;
using Spic.Infrastructure.Data;

namespace SPIC.RegressionHarness;

/// <summary>
/// Notification enqueue: fan-out, idempotency, requeue, sensitive handling, caller-owned context, validation, phone
/// normalisation and audiences, over an InMemory <see cref="AppDbContext"/>. Nothing is sent.
/// Not covered here: the unique-index race (the InMemory provider does not enforce unique indexes); the retry path in
/// <c>NotificationService.EnqueueAsync</c> that handles it is verified by reading only.
/// </summary>
internal static class NotificationEnqueueTests
{
	public static void Run()
	{
		Console.WriteLine("Notification enqueue");

		Enqueue_CreatesOneRowPerChannelAndRecipient();
		Enqueue_SameSourceKeyTwice_OneRow();
		Enqueue_RequeuesFailedRow();
		Enqueue_RequeuesNotSentSkippedExpired();
		Enqueue_RepeatOfFailedRowStoresAttachmentAgain();
		Enqueue_DoesNotRequeueSentOrUnknown();
		Enqueue_NormalisesPhoneForIdempotency();
		Enqueue_PushFansOutToActiveDevices();
		Enqueue_AudienceResolvedToUsers();
		Enqueue_UserWithoutAddressGetsNoRowForThatChannel();
		Enqueue_SensitiveIsRejected();
		Enqueue_EmailCaseDoesNotDuplicate();
		Enqueue_WithCallerDb_DoesNotSave();
		Enqueue_WithCallerDb_SeesUnsavedRowsForIdempotency();
		Enqueue_DoesNotTouchAnyChannel();
		Enqueue_RejectsInvalidRequests();
		Enqueue_EmailAsOneMessage_OneRowWithAlsoTo();
		Enqueue_EmailAsOneMessage_RejectsUserIds();
		PhoneNumbers_Normalize_Table();
		PhoneFormat_Indian_Unchanged();
		PhoneFormat_International_MatchesWhatsAppLibrary();
		Audience_RoleHqAndPermission();
	}

	// ---- fixture ----------------------------------------------------------------------------------

	private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
	{
		public T CurrentValue { get; } = value;
		public T Get(string? name) => CurrentValue;
		public IDisposable? OnChange(Action<T, string?> listener) => null;
	}

	private sealed class FakeResolver(params string[] ids) : INotificationAudienceResolver
	{
		public Task<IReadOnlyList<string>> ResolveUserIdsAsync(NotificationAudience audience, AppDbContext db, CancellationToken ct) =>
			Task.FromResult<IReadOnlyList<string>>(ids);
	}

	private sealed class ThrowingChannel : INotificationChannel
	{
		public NotificationChannelKind Kind => NotificationChannelKind.Email;
		public bool IsConfigured => true;
		public bool ResendAfterCrash => true;
		public Task<ChannelSendResult> SendAsync(NotificationDelivery delivery, CancellationToken ct) => throw new InvalidOperationException("provider is down");
	}

	private sealed class Fx : IDisposable
	{
		private readonly ServiceProvider _provider;
		private readonly string _dbName = Guid.NewGuid().ToString();
		public readonly NotificationService Service;

		public Fx(INotificationAudienceResolver? resolver = null, NotificationOptions? options = null, bool withThrowingChannel = false)
		{
			var services = new ServiceCollection();
			services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(_dbName).ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
			if (withThrowingChannel) services.AddSingleton<INotificationChannel, ThrowingChannel>();
			_provider = services.BuildServiceProvider();
			Service = new NotificationService(_provider.GetRequiredService<IServiceScopeFactory>(), resolver ?? new FakeResolver(),
				new NotificationContactResolver(new Monitor<WhatsAppOptions>(new WhatsAppOptions())), new Monitor<WhatsAppOptions>(new WhatsAppOptions()),
				new Monitor<NotificationOptions>(options ?? new NotificationOptions()), new NotificationSignal(), NullLogger<NotificationService>.Instance);
		}

		public AppDbContext NewDb() => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_dbName)
			.ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);

		public List<NotificationMessage> Rows() { using var db = NewDb(); return db.NotificationMessages.AsNoTracking().ToList(); }

		public void Seed(Action<AppDbContext> seed) { using var db = NewDb(); seed(db); db.SaveChanges(); }

		public void Dispose() => _provider.Dispose();
	}

	private static UserInfo User(string id, string? email = null, string? phone = null, bool active = true, AppRole role = AppRole.MDO, int? designation = null) =>
		new() { Id = id, UserName = id, Name = id, Email = email, PhoneNumber = phone, Password = "x", UpdatedBy = "t", IsActive = active, Role = role, DesignationId = designation };

	private static NotificationRequest Req(params NotificationChannelKind[] channels) => new()
	{
		Title = "Hello", Body = "Body", SourceModule = "Test", Channels = channels.ToList(),
	};

	private static NotificationReceipt Enqueue(Fx fx, NotificationRequest r, AppDbContext? db = null) =>
		fx.Service.EnqueueAsync(r, db).GetAwaiter().GetResult();

	// ---- tests ------------------------------------------------------------------------------------

	private static void Enqueue_CreatesOneRowPerChannelAndRecipient()
	{
		using var fx = new Fx();
		var r = Req(NotificationChannelKind.Email, NotificationChannelKind.Sms, NotificationChannelKind.WhatsApp);
		r.EmailAddresses = new() { "a@x.com", "b@x.com" };
		r.PhoneNumbers = new() { "9876543210" };
		r.WhatsAppTemplate = new WhatsAppTemplateInput("t", "en", new());
		var receipt = Enqueue(fx, r);
		var rows = fx.Rows();
		Check.Equal("rows: 2 emails x Email + 1 phone x (Sms, WhatsApp)", 4, rows.Count);
		Check.That("all Queued", rows.All(x => x.Status == NotificationStatus.Queued));
		Check.Equal("receipt Created", 4, receipt.Created);
		Check.Equal("receipt carries all ids", 4, receipt.MessageIds.Count);
		Check.Equal("Sms row", 1, rows.Count(x => x.Channel == NotificationChannelKind.Sms && x.Recipient == "919876543210"));
		Check.That("row carries module, title, body", rows.All(x => x.SourceModule == "Test" && x.Title == "Hello" && x.Body == "Body"));
		Check.That("WhatsApp template kept in the payload", rows.Where(x => x.Channel == NotificationChannelKind.WhatsApp).All(x => x.PayloadJson!.Contains("\"t\"")));
	}

	private static void Enqueue_SameSourceKeyTwice_OneRow()
	{
		using var fx = new Fx();
		NotificationRequest Make() { var r = Req(NotificationChannelKind.Email); r.EmailAddresses = new() { "a@x.com" }; r.SourceKey = "K1"; return r; }
		Enqueue(fx, Make());
		var second = Enqueue(fx, Make());
		Check.Equal("second receipt Created", 0, second.Created);
		Check.Equal("second receipt AlreadyPresent", 1, second.AlreadyPresent);
		Check.Equal("one row", 1, fx.Rows().Count);
		Check.Equal("second receipt still names the row", 1, second.MessageIds.Count);
	}

	private static NotificationRequest KeyedEmail() { var r = Req(NotificationChannelKind.Email); r.EmailAddresses = new() { "a@x.com" }; r.SourceKey = "K"; return r; }

	private static void Enqueue_RequeuesFailedRow()
	{
		using var fx = new Fx();
		Enqueue(fx, KeyedEmail());
		var id = fx.Rows().Single().Id;
		fx.Seed(db =>
		{
			var m = db.NotificationMessages.Single();
			m.Status = NotificationStatus.Failed; m.AttemptCount = 5; m.ErrorCode = "x"; m.ErrorMessage = "boom"; m.NextAttemptAt = DateTime.UtcNow.AddDays(1);
		});
		var receipt = Enqueue(fx, KeyedEmail());
		var row = fx.Rows().Single();
		Check.Equal("requeued: status", NotificationStatus.Queued, row.Status);
		Check.Equal("requeued: AttemptCount", 0, row.AttemptCount);
		Check.Equal("requeued: RequeueCount", 1, row.RequeueCount);
		Check.Equal("requeued: same Id", id, row.Id);
		Check.That("requeued: errors cleared", row.ErrorCode == null && row.ErrorMessage == null);
		Check.That("requeued: NextAttemptAt is now, not tomorrow", row.NextAttemptAt <= DateTime.UtcNow.AddMinutes(1));
		Check.Equal("receipt Requeued", 1, receipt.Requeued);
		Check.Equal("receipt Created", 0, receipt.Created);
	}

	private static void Enqueue_RequeuesNotSentSkippedExpired()
	{
		foreach (var status in new[] { NotificationStatus.NotSent, NotificationStatus.Skipped, NotificationStatus.Expired })
		{
			using var fx = new Fx();
			Enqueue(fx, KeyedEmail());
			fx.Seed(db => { var m = db.NotificationMessages.Single(); m.Status = status; m.AttemptCount = 3; });
			var receipt = Enqueue(fx, KeyedEmail());
			var row = fx.Rows().Single();
			Check.That($"{status}: requeued", row.Status == NotificationStatus.Queued && row.AttemptCount == 0 && row.RequeueCount == 1 && receipt.Requeued == 1);
		}
	}

	private static void Enqueue_RepeatOfFailedRowStoresAttachmentAgain()
	{
		foreach (var status in new[] { NotificationStatus.Failed, NotificationStatus.NotSent, NotificationStatus.Skipped, NotificationStatus.Expired })
		{
			using var fx = new Fx();
			NotificationRequest WithBytes(byte[] bytes, int count = 1)
			{
				var r = KeyedEmail();
				r.Attachments = Enumerable.Range(0, count).Select(i => new NotificationAttachmentInput($"f{i}.bin", "application/octet-stream", bytes)).ToList();
				return r;
			}
			Enqueue(fx, WithBytes(new byte[] { 1, 2, 3 }));
			// The dispatcher emptied the bytes when the row reached its final status.
			fx.Seed(db =>
			{
				var m = db.NotificationMessages.Include(x => x.Attachments).Single();
				m.Status = status; m.AttemptCount = 5;
				foreach (var a in m.Attachments) a.Content = Array.Empty<byte>();
			});
			var id = fx.Rows().Single().Id;

			var receipt = Enqueue(fx, WithBytes(new byte[] { 9, 8, 7, 6 }));
			using var db = fx.NewDb();
			var row = db.NotificationMessages.Include(x => x.Attachments).AsNoTracking().Single();
			Check.That($"{status}: requeued, same row", receipt.Requeued == 1 && row.Id == id && row.Status == NotificationStatus.Queued && row.RequeueCount == 1);
			Check.Equal($"{status}: one attachment row, not two", 1, row.Attachments.Count);
			Check.That($"{status}: content equals the new bytes", row.Attachments.Single().Content.SequenceEqual(new byte[] { 9, 8, 7, 6 }));
			Check.Equal($"{status}: no orphan attachment rows", 1, db.NotificationAttachments.Count());

			// A repeat with a different number of attachments leaves exactly that many.
			fx.Seed(d => d.NotificationMessages.Single().Status = status);
			Enqueue(fx, WithBytes(new byte[] { 5 }, count: 2));
			using var db2 = fx.NewDb();
			Check.Equal($"{status}: second repeat has two attachment rows", 2, db2.NotificationAttachments.Count());
			Check.That($"{status}: second repeat bytes", db2.NotificationAttachments.AsEnumerable().All(a => a.Content.SequenceEqual(new byte[] { 5 })));
		}

		// A requeue by a request without attachments leaves none (nothing stale to resend).
		using var fx2 = new Fx();
		var withFile = KeyedEmail(); withFile.Attachments = new() { new NotificationAttachmentInput("a.bin", "x/y", new byte[] { 1 }) };
		Enqueue(fx2, withFile);
		fx2.Seed(db => db.NotificationMessages.Single().Status = NotificationStatus.Failed);
		Enqueue(fx2, KeyedEmail());
		using var db3 = fx2.NewDb();
		Check.Equal("repeat without attachments: none stored", 0, db3.NotificationAttachments.Count());
	}

	private static void Enqueue_DoesNotRequeueSentOrUnknown()
	{
		foreach (var status in new[] { NotificationStatus.Sent, NotificationStatus.Unknown, NotificationStatus.Delivered, NotificationStatus.Read, NotificationStatus.Queued, NotificationStatus.Sending })
		{
			using var fx = new Fx();
			Enqueue(fx, KeyedEmail());
			fx.Seed(db => db.NotificationMessages.Single().Status = status);
			var receipt = Enqueue(fx, KeyedEmail());
			var row = fx.Rows().Single();
			Check.That($"{status}: left alone", row.Status == status && row.RequeueCount == 0 && receipt.AlreadyPresent == 1 && receipt.Requeued == 0);
		}
	}

	private static void Enqueue_NormalisesPhoneForIdempotency()
	{
		using var fx = new Fx();
		var r = Req(NotificationChannelKind.Sms);
		r.PhoneNumbers = new() { "9876543210", "+91 98765 43210", "09876543210" };
		r.SourceKey = "P";
		var receipt = Enqueue(fx, r);
		var rows = fx.Rows();
		Check.Equal("one row for three spellings", 1, rows.Count);
		Check.Equal("normalised recipient", "919876543210", rows[0].Recipient);
		Check.Equal("receipt Created", 1, receipt.Created);
		var again = Req(NotificationChannelKind.Sms); again.PhoneNumbers = new() { "098765 43210" }; again.SourceKey = "P";
		Check.Equal("a later spelling is AlreadyPresent", 1, Enqueue(fx, again).AlreadyPresent);
	}

	private static void Enqueue_PushFansOutToActiveDevices()
	{
		using var fx = new Fx();
		fx.Seed(db =>
		{
			db.Users.Add(User("u1"));
			db.NotificationDevices.AddRange(
				new NotificationDevice { Id = 1, UserId = "u1", Platform = NotificationDevicePlatform.Android, Token = "t1", TokenHash = "h1", IsActive = true },
				new NotificationDevice { Id = 2, UserId = "u1", Platform = NotificationDevicePlatform.Web, Token = "t2", TokenHash = "h2", IsActive = true },
				new NotificationDevice { Id = 3, UserId = "u1", Platform = NotificationDevicePlatform.iOS, Token = "t3", TokenHash = "h3", IsActive = false });
		});
		var r = new NotificationRequest { Title = "T", SourceModule = "Test", UserIds = new() { "u1" }, AllPushChannels = true };
		Enqueue(fx, r);
		var rows = fx.Rows().OrderBy(x => x.Channel).ToList();
		Check.Equal("Fcm + WebPush only", 2, rows.Count);
		Check.That("Fcm row targets device 1", rows.Any(x => x.Channel == NotificationChannelKind.Fcm && x.Recipient == "device:1" && x.DeviceId == 1 && x.TargetUserId == "u1"));
		Check.That("WebPush row targets device 2", rows.Any(x => x.Channel == NotificationChannelKind.WebPush && x.Recipient == "device:2" && x.DeviceId == 2));
		Check.That("no Apns row for the inactive device", rows.All(x => x.Channel != NotificationChannelKind.Apns));

		fx.Seed(db =>
		{
			db.NotificationDevices.AddRange(
				new NotificationDevice { Id = 4, UserId = "u1", Platform = NotificationDevicePlatform.MacCatalyst, Token = "t4", TokenHash = "h4", IsActive = true },
				new NotificationDevice { Id = 5, UserId = "u1", Platform = NotificationDevicePlatform.Windows, Token = "t5", TokenHash = "h5", IsActive = true });
		});
		Enqueue(fx, new NotificationRequest { Title = "T2", SourceModule = "Test2", UserIds = new() { "u1" }, AllPushChannels = true });
		var second = fx.Rows().Where(x => x.SourceModule == "Test2").ToList();
		Check.That("MacCatalyst maps to Apns and Windows to Windows", second.Any(x => x.Channel == NotificationChannelKind.Apns && x.DeviceId == 4) && second.Any(x => x.Channel == NotificationChannelKind.Windows && x.DeviceId == 5));
	}

	private static void Enqueue_AudienceResolvedToUsers()
	{
		using var fx = new Fx(new FakeResolver("a", "b", "c"));
		fx.Seed(db =>
		{
			db.Users.AddRange(User("a", "a@x.com"), User("b", "b@x.com"), User("c", "c@x.com"), User("d", "d@x.com"));
		});
		var r = Req(NotificationChannelKind.Email);
		r.Audience = new NotificationAudience("MDO", null, null);
		Enqueue(fx, r);
		var rows = fx.Rows();
		Check.Equal("rows for the 3 resolved users", 3, rows.Count);
		Check.That("those three, and not the fourth", rows.Select(x => x.TargetUserId).OrderBy(x => x).SequenceEqual(new[] { "a", "b", "c" }));
		Check.That("recipient is the user's email", rows.Single(x => x.TargetUserId == "a").Recipient == "a@x.com");
	}

	private static void Enqueue_UserWithoutAddressGetsNoRowForThatChannel()
	{
		using var fx = new Fx();
		fx.Seed(db =>
		{
			db.Users.AddRange(User("noemail"), User("withphone", phone: "9876543210"));
			db.EmployeeInformation.Add(new EmployeeRegistration.EmployeeInformation { Id = 1, EmployeeCode = "E1", Name = "N", OfficialPhoneNumber = "9123456780", Email = "", PersonalPhoneNumber = "", CreatedBy = "t" });
			db.Employeelogins.Add(new EmployeeRegistration.Employeelogin { Id = 1, UserId = "noemail", Role = AppRole.MDO, IsActive = true, EmployeeInformationID = 1 });
		});
		var r = Req(NotificationChannelKind.Email, NotificationChannelKind.Sms);
		r.UserIds = new() { "noemail", "withphone" };
		Enqueue(fx, r);
		var rows = fx.Rows();
		Check.Equal("no Email rows (neither user has an email)", 0, rows.Count(x => x.Channel == NotificationChannelKind.Email));
		Check.That("official phone used for the employee", rows.Any(x => x.Channel == NotificationChannelKind.Sms && x.TargetUserId == "noemail" && x.Recipient == "919123456780"));
		Check.That("Identity phone used when there is no employee record", rows.Any(x => x.Channel == NotificationChannelKind.Sms && x.TargetUserId == "withphone" && x.Recipient == "919876543210"));
	}

	private static void Enqueue_SensitiveIsRejected()
	{
		using var fx = new Fx();
		var r = Req(NotificationChannelKind.Sms);
		r.PhoneNumbers = new() { "9876543210" };
		r.Sensitive = true;
		Check.Throws<ArgumentException>("sensitive request is rejected", () => Enqueue(fx, r));
		Check.Equal("nothing queued", 0, fx.Rows().Count);
	}

	private static void Enqueue_EmailCaseDoesNotDuplicate()
	{
		using var fx = new Fx();
		NotificationRequest Make(string email) { var r = Req(NotificationChannelKind.Email); r.EmailAddresses = new() { email }; r.SourceKey = "C"; return r; }
		Enqueue(fx, Make(" A@x.com "));
		var second = Enqueue(fx, Make("a@x.com"));
		Check.Equal("one row", 1, fx.Rows().Count);
		Check.Equal("stored lower-cased and trimmed", "a@x.com", fx.Rows().Single().Recipient);
		Check.Equal("second AlreadyPresent", 1, second.AlreadyPresent);
	}

	private static void Enqueue_WithCallerDb_DoesNotSave()
	{
		using var fx = new Fx();
		using var callerDb = fx.NewDb();
		var r = Req(NotificationChannelKind.Email); r.EmailAddresses = new() { "a@x.com" };
		var receipt = Enqueue(fx, r, callerDb);
		Check.Equal("receipt Created", 1, receipt.Created);
		Check.Equal("row is Added in the caller's tracker", 1, callerDb.ChangeTracker.Entries<NotificationMessage>().Count(e => e.State == EntityState.Added));
		Check.Equal("a fresh context sees nothing", 0, fx.Rows().Count);
		callerDb.SaveChanges();
		Check.Equal("after the caller commits, the row exists", 1, fx.Rows().Count);
	}

	private static void Enqueue_WithCallerDb_SeesUnsavedRowsForIdempotency()
	{
		using var fx = new Fx();
		using var callerDb = fx.NewDb();
		var first = Enqueue(fx, KeyedEmail(), callerDb);
		var second = Enqueue(fx, KeyedEmail(), callerDb);
		Check.Equal("first Created", 1, first.Created);
		Check.That("second sees the unsaved row", second.Created == 0 && second.AlreadyPresent == 1);
		Check.Equal("only one row tracked", 1, callerDb.ChangeTracker.Entries<NotificationMessage>().Count());
	}

	private static void Enqueue_DoesNotTouchAnyChannel()
	{
		using var fx = new Fx(withThrowingChannel: true);
		var r = Req(NotificationChannelKind.Email); r.EmailAddresses = new() { "a@x.com" };
		var receipt = Enqueue(fx, r);
		Check.Equal("enqueue succeeds while the provider is down", 1, receipt.Created);
	}

	private static void Enqueue_RejectsInvalidRequests()
	{
		using var fx = new Fx();
		NotificationRequest Ok() { var r = Req(NotificationChannelKind.Email); r.EmailAddresses = new() { "a@x.com" }; return r; }
		void Reject(string name, Action<NotificationRequest> mutate)
		{
			var r = Ok(); mutate(r);
			Check.Throws<ArgumentException>(name, () => Enqueue(fx, r));
		}

		Reject("oversized attachments (10 MB + 1)", r => r.Attachments = new() { new NotificationAttachmentInput("a.bin", "application/octet-stream", new byte[10 * 1024 * 1024 + 1]) });
		Reject("WhatsApp without a template", r => { r.Channels = new() { NotificationChannelKind.WhatsApp }; r.PhoneNumbers = new() { "9876543210" }; });
		Reject("missing title", r => r.Title = " ");
		Reject("missing source module", r => r.SourceModule = "");
		Reject("no channel", r => r.Channels = new());
		Reject("no recipient and no audience", r => r.EmailAddresses = new());

		var wa = Req(NotificationChannelKind.WhatsApp); wa.PhoneNumbers = new() { "9876543210" }; wa.AllowWhatsAppFreeText = true;
		Check.Equal("WhatsApp free text allowed when flagged", 1, Enqueue(fx, wa).Created);
		var exact = Ok(); exact.Attachments = new() { new NotificationAttachmentInput("a.bin", "application/octet-stream", new byte[10 * 1024 * 1024]) };
		Check.Equal("exactly 10 MB is accepted", 1, Enqueue(fx, exact).Created);
		Check.Equal("only the two accepted requests were queued", 2, fx.Rows().Count);
	}

	private static void Enqueue_EmailAsOneMessage_OneRowWithAlsoTo()
	{
		using var fx = new Fx();
		var r = Req(NotificationChannelKind.Email);
		r.EmailAsOneMessage = true;
		r.EmailAddresses = new() { "First@x.com", "second@x.com", " FIRST@x.com ", "Third@x.com", "SECOND@x.com" };
		r.Cc = new() { "cc@x.com" };
		r.SourceKey = "ONE";
		var receipt = Enqueue(fx, r);
		var rows = fx.Rows();
		Check.Equal("EmailAsOneMessage: exactly one row", 1, rows.Count);
		Check.Equal("EmailAsOneMessage: receipt Created 1", 1, receipt.Created);
		Check.Equal("EmailAsOneMessage: Recipient is the first address", "first@x.com", rows[0].Recipient);
		var payload = System.Text.Json.JsonSerializer.Deserialize<NotificationPayload>(rows[0].PayloadJson!)!;
		Check.Equal("EmailAsOneMessage: AlsoTo holds the others in order, de-duplicated ignoring case", "second@x.com,third@x.com", string.Join(",", payload.AlsoTo));
		Check.Equal("EmailAsOneMessage: Cc kept", "cc@x.com", string.Join(",", payload.Cc));

		// A single address: no AlsoTo, and without the option the same list still gives one row per address.
		using var fx2 = new Fx();
		var single = Req(NotificationChannelKind.Email); single.EmailAsOneMessage = true; single.EmailAddresses = new() { "only@x.com" };
		Enqueue(fx2, single);
		Check.That("EmailAsOneMessage: one address gives an empty AlsoTo", fx2.Rows().Count == 1 && (fx2.Rows()[0].PayloadJson == null
			|| System.Text.Json.JsonSerializer.Deserialize<NotificationPayload>(fx2.Rows()[0].PayloadJson!)!.AlsoTo.Count == 0));
		using var fx3 = new Fx();
		var plain = Req(NotificationChannelKind.Email); plain.EmailAddresses = new() { "a@x.com", "b@x.com" };
		Enqueue(fx3, plain);
		Check.Equal("without the option: one row per address, as before", 2, fx3.Rows().Count);
		Check.That("without the option: no AlsoTo stored", fx3.Rows().All(x => x.PayloadJson == null || !x.PayloadJson.Contains("AlsoTo\":[\"")));
	}

	private static void Enqueue_EmailAsOneMessage_RejectsUserIds()
	{
		using var fx = new Fx();
		NotificationRequest Ok() { var r = Req(NotificationChannelKind.Email); r.EmailAsOneMessage = true; r.EmailAddresses = new() { "a@x.com", "b@x.com" }; return r; }
		var withUser = Ok(); withUser.UserIds = new() { "u1" };
		Check.Throws<ArgumentException>("EmailAsOneMessage with UserIds", () => Enqueue(fx, withUser));
		var withAudience = Ok(); withAudience.Audience = new NotificationAudience("Admin", null, null);
		Check.Throws<ArgumentException>("EmailAsOneMessage with an Audience", () => Enqueue(fx, withAudience));
		var noAddress = Ok(); noAddress.EmailAddresses = new() { " ", "" }; noAddress.PhoneNumbers = new() { "9876543210" };
		Check.Throws<ArgumentException>("EmailAsOneMessage with no address", () => Enqueue(fx, noAddress));
		var notEmail = Ok(); notEmail.Channels = new() { NotificationChannelKind.Sms };
		Check.Throws<ArgumentException>("EmailAsOneMessage on a non-email channel", () => Enqueue(fx, notEmail));
		Check.Equal("nothing was queued by the rejected requests", 0, fx.Rows().Count);
	}

	private static void PhoneNumbers_Normalize_Table()
	{
		foreach (var raw in new[] { "9876543210", "+91 98765 43210", "09876543210", "91 98765-43210", "(98765) 43210" })
			Check.Equal($"Normalize(\"{raw}\")", "919876543210", PhoneNumbers.Normalize(raw));
		foreach (var raw in new[] { "12345", "abcd", "", "   ", "98765432101234" })
			Check.That($"Normalize(\"{raw}\") is null", PhoneNumbers.Normalize(raw) == null);
		Check.That("Normalize(null) is null", PhoneNumbers.Normalize(null) == null);
		Check.Equal("other country code", "449876543210", PhoneNumbers.Normalize("9876543210", "44"));
		Check.Equal("Mask", "********3210", PhoneNumbers.Mask("919876543210"));
	}

	private static void PhoneFormat_Indian_Unchanged()
	{
		// The default format is the library's own Indian-only rule, whatever the request does not say.
		Check.That("default PhoneFormat is Indian", new NotificationRequest().PhoneFormat == NotificationPhoneFormat.Indian);
		Check.That("default ContactRule is the library default", new NotificationRequest().ContactRule == NotificationContactRule.Default);
		foreach (var raw in new[] { "9876543210", "+91 98765 43210", "09876543210", "91 98765-43210", "(98765) 43210" })
		{
			using var fx = new Fx();
			var r = Req(NotificationChannelKind.Sms); r.PhoneNumbers = new() { raw };
			Enqueue(fx, r);
			Check.Equal($"Indian format: row recipient for \"{raw}\"", "919876543210", fx.Rows().Single().Recipient);
		}
		foreach (var raw in new[] { "12345678", "1234567", "00447911123456", "+1 415 555 2671", "" })
		{
			using var fx = new Fx();
			var r = Req(NotificationChannelKind.Sms); r.PhoneNumbers = new() { raw, "9876543210" };
			Enqueue(fx, r);
			Check.Equal($"Indian format: \"{raw}\" gives no row (only the valid number is queued)", 1, fx.Rows().Count);
		}
	}

	private static void PhoneFormat_International_MatchesWhatsAppLibrary()
	{
		foreach (var raw in new[] { "9876543210", "+91 98765 43210", "09876543210", "00447911123456", "+1 415 555 2671", "12345678", "1234567", "" })
		{
			var expected = WhatsAppService.NormalizePhoneNumber(raw, "91");
			using var fx = new Fx();
			var r = Req(NotificationChannelKind.WhatsApp); r.PhoneNumbers = new() { raw };
			r.PhoneFormat = NotificationPhoneFormat.International;
			r.WhatsAppTemplate = new WhatsAppTemplateInput("t", "en", new());
			// A valid recipient next to it keeps the request valid when the listed number is dropped.
			r.PhoneNumbers.Add("919000000000");
			Enqueue(fx, r);
			var rows = fx.Rows().Where(x => x.Recipient != "919000000000").ToList();
			if (expected == null) Check.Equal($"International: \"{raw}\" gives no row (library returns null)", 0, rows.Count);
			else Check.Equal($"International: \"{raw}\" gives the library's digits", expected, rows.Single().Recipient);
		}

		// Looked-up numbers follow the same format (and a request's own format, not a global one).
		using var fx2 = new Fx(new FakeResolver("u1"));
		fx2.Seed(db =>
		{
			db.Users.Add(User("u1", phone: "00447911123456"));
		});
		var q = Req(NotificationChannelKind.Sms); q.UserIds = new() { "u1" }; q.PhoneFormat = NotificationPhoneFormat.International;
		Enqueue(fx2, q);
		Check.Equal("International: a user's Identity phone is normalised by the library rule", "447911123456", fx2.Rows().Single().Recipient);
		using var fx3 = new Fx();
		fx3.Seed(db => db.Users.Add(User("u1", phone: "00447911123456")));
		var q3 = Req(NotificationChannelKind.Sms); q3.UserIds = new() { "u1" };
		Enqueue(fx3, q3);
		Check.Equal("Indian (default): the same Identity phone gives no row", 0, fx3.Rows().Count);
	}

	private static void Audience_RoleHqAndPermission()
	{
		using var fx = new Fx();
		fx.Seed(db =>
		{
			db.Designations.AddRange(
				new Designation { Id = 1, Name = "Approver", RoleAccess = "PublicityReview.View,PublicityReview.Approve", IsActive = true },
				new Designation { Id = 2, Name = "Other", RoleAccess = "Dashboard.View", IsActive = true },
				new Designation { Id = 3, Name = "OldApprover", RoleAccess = "PublicityReview.View", IsActive = false });
			db.Users.AddRange(
				User("mdo1", role: AppRole.MDO, designation: 1), User("mdo2", role: AppRole.MDO, designation: 2),
				User("mdoOff", role: AppRole.MDO, active: false, designation: 1), User("rm1", role: AppRole.RM, designation: 1),
				User("mdoOldDes", role: AppRole.MDO, designation: 3));
			db.Employeelogins.AddRange(
				new EmployeeRegistration.Employeelogin { Id = 1, UserId = "mdo1", Role = AppRole.MDO, HeadquartersId = 10, IsActive = true },
				new EmployeeRegistration.Employeelogin { Id = 2, UserId = "mdo2", Role = AppRole.MDO, HeadquartersId = 99, HeadquartersIds = new[] { 10, 11 }, IsActive = true },
				new EmployeeRegistration.Employeelogin { Id = 3, UserId = "rm1", Role = AppRole.RM, HeadquartersId = 10, IsActive = true },
				// An old login at HQ 10 superseded by the current one at HQ 20: only the current row counts.
				new EmployeeRegistration.Employeelogin { Id = 4, UserId = "mdoOldDes", Role = AppRole.MDO, HeadquartersId = 10, IsActive = true },
				new EmployeeRegistration.Employeelogin { Id = 5, UserId = "mdoOldDes", Role = AppRole.MDO, HeadquartersId = 20, IsActive = true });
		});
		var resolver = new NotificationAudienceResolver();
		using var db = fx.NewDb();
		List<string> Resolve(string? role, int? hq, string? permission) =>
			resolver.ResolveUserIdsAsync(new NotificationAudience(role, hq, permission), db, default).GetAwaiter().GetResult().ToList();

		Check.That("role only (active users)", Resolve("MDO", null, null).SequenceEqual(new[] { "mdo1", "mdo2", "mdoOldDes" }));
		Check.That("role is case-insensitive", Resolve("mdo", null, null).Count == 3);
		Check.That("unknown role selects nobody", Resolve("NoSuchRole", null, null).Count == 0);
		Check.That("HQ only (HeadquartersId, HeadquartersIds, current login only)", Resolve(null, 10, null).OrderBy(x => x).SequenceEqual(new[] { "mdo1", "mdo2", "rm1" }));
		Check.That("role AND HQ", Resolve("MDO", 10, null).OrderBy(x => x).SequenceEqual(new[] { "mdo1", "mdo2" }));
		Check.That("permission only (active designation, active user)", Resolve(null, null, "PublicityReview").OrderBy(x => x).SequenceEqual(new[] { "mdo1", "rm1" }));
		Check.That("Page.Action permission", Resolve(null, null, "PublicityReview.Approve").OrderBy(x => x).SequenceEqual(new[] { "mdo1", "rm1" }));
		Check.That("an action the designation lacks", Resolve(null, null, "Dashboard.Approve").Count == 0);
		Check.That("role AND HQ AND permission", Resolve("MDO", 10, "PublicityReview").SequenceEqual(new[] { "mdo1" }));
		Check.That("an empty audience selects nobody", Resolve(null, null, null).Count == 0);
	}
}
