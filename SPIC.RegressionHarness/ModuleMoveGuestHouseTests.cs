using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SPIC.Core.Entities;
using SPIC.Notifications;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Channels.WhatsApp;
using SPIC.Notifications.Dispatch;
using SPIC.Notifications.Modules;
using SPIC.Notifications.Recipients;
using SPIC.WhatsApp.Interfaces;
using SPIC.WhatsApp.Models;
using SPIC.WhatsApp.Services;
using Spic.Infrastructure.Data;
using SpicAPI.Notifications.Modules;
using SpicAPI.Services;

namespace SPIC.RegressionHarness;

/// <summary>
/// Task 8 of plan 4: Guest House WhatsApp behind its module switch. The real notifier runs on EF InMemory with a fake
/// <see cref="IWhatsAppService"/>. With the switch on, the real <see cref="NotificationService"/> stores the row on the same
/// database, and the "same message" tests send the STORED row and payload through the real <see cref="WhatsAppChannel"/> to
/// the same kind of fake, so the comparison is made on what was stored, not on the request object. Nothing is sent.
///
/// The fake sits above <see cref="WhatsAppService"/>'s own number normalisation (the old path hands it the raw phone, the
/// new path the already-normalised digits), so "same number" is judged on what Meta would receive:
/// <c>WhatsAppService.NormalizePhoneNumber(To, "91")</c> of both sides. Template name, language and parameters must be equal.
/// </summary>
internal static class ModuleMoveGuestHouseTests
{
	private static readonly DateTime CheckIn = new(2027, 5, 12);
	private const string Phone = "98765 43210";
	private const string Country = "91";

	public static void Run()
	{
		Console.WriteLine("Module move: Guest House WhatsApp");

		Step("WhatsAppMoveGuard_Keys", WhatsAppMoveGuard_Keys);
		Step("WhatsAppMoveGuard_OwnedStatuses", WhatsAppMoveGuard_OwnedStatuses);
		Step("GuestHouse_SwitchOff_OldPathUnchanged", GuestHouse_SwitchOff_OldPathUnchanged);
		Step("GuestHouse_SwitchOn_SameTemplateAndRecipient", GuestHouse_SwitchOn_SameTemplateAndRecipient);
		Step("GuestHouse_SwitchOn_ForeignNumber_SameDigits", GuestHouse_SwitchOn_ForeignNumber_SameDigits);
		Step("GuestHouse_SwitchOn_UnusableNumber_NothingQueued", GuestHouse_SwitchOn_UnusableNumber_NothingQueued);
		Step("GuestHouse_SwitchOn_DoubleZeroNumber_UsesOldPath", GuestHouse_SwitchOn_DoubleZeroNumber_UsesOldPath);
		Step("GuestHouse_SwitchOn_RepeatEvent_OneRow", GuestHouse_SwitchOn_RepeatEvent_OneRow);
		Step("GuestHouse_SwitchOn_AfterFailedRow_Requeued", GuestHouse_SwitchOn_AfterFailedRow_Requeued);
		Step("GuestHouse_OnThenOff_OldPathSkips", GuestHouse_OnThenOff_OldPathSkips);
		Step("GuestHouse_OnThenOff_OutboxFailed_OldPathSends", GuestHouse_OnThenOff_OutboxFailed_OldPathSends);
		Step("GuestHouse_OffThenOn_NewPathSkips", GuestHouse_OffThenOn_NewPathSkips);
		Step("GuestHouse_OffThenOn_OldRowFailed_NewPathSends", GuestHouse_OffThenOn_OldRowFailed_NewPathSends);
		Step("GuestHouse_SwitchOff_OutboxCheckThrows_StillSends", GuestHouse_SwitchOff_OutboxCheckThrows_StillSends);
		Step("GuestHouse_SwitchOn_EnqueueThrows_NotifierDoesNotThrow", GuestHouse_SwitchOn_EnqueueThrows_NotifierDoesNotThrow);
		Step("GuestHouse_SwitchOn_MissingLanguage_SkippedAsToday", GuestHouse_SwitchOn_MissingLanguage_SkippedAsToday);

		var cs = Environment.GetEnvironmentVariable("SPIC_TEST_PG");
		if (string.IsNullOrWhiteSpace(cs)) Console.WriteLine("  SKIP  WhatsAppMoveGuard PostgreSQL test (SPIC_TEST_PG not set)");
		else Step("WhatsAppMoveGuard_Pg_OwnedStatuses", () => WhatsAppMoveGuard_Pg_OwnedStatuses(cs));
	}

	private static void Step(string name, Func<Task> body)
	{
		try { body().GetAwaiter().GetResult(); }
		catch (Exception ex) { Check.That($"{name} ran to completion", false, $"{ex.GetType().Name}: {ex.Message}"); }
	}

	// ---- fakes ------------------------------------------------------------------------------------

	private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
	{
		public T CurrentValue { get; } = value;
		public T Get(string? name) => CurrentValue;
		public IDisposable? OnChange(Action<T, string?> listener) => null;
	}

	private sealed class Switch : INotificationModuleSwitch
	{
		public bool On;
		public bool IsOn(string module) => On && module == NotificationModules.GuestHouse;
	}

	private sealed class FakeWhatsApp : IWhatsAppService
	{
		public readonly List<WhatsAppTemplateMessageRequest> Sent = new();
		public WhatsAppMessageResponse Result = WhatsAppMessageResponse.Ok("wamid.TEST", 200);
		public Task<WhatsAppMessageResponse> SendTextAsync(WhatsAppTextMessageRequest request, CancellationToken cancellationToken = default) =>
			throw new InvalidOperationException("Guest House never sends free text.");
		public Task<WhatsAppMessageResponse> SendTemplateAsync(WhatsAppTemplateMessageRequest request, CancellationToken cancellationToken = default)
		{
			Sent.Add(request);
			return Task.FromResult(Result);
		}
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
			throw new InvalidOperationException("Guest House never calls SendNowAsync.");
	}

	private sealed class NoAudience : INotificationAudienceResolver
	{
		public Task<IReadOnlyList<string>> ResolveUserIdsAsync(NotificationAudience audience, AppDbContext db, CancellationToken ct) =>
			Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
	}

	/// <summary>The database "briefly failing" for the outbox only: any query on NotificationMessages throws.</summary>
	private sealed class OutboxDownDb(DbContextOptions<AppDbContext> options) : AppDbContext(options)
	{
		public override DbSet<TEntity> Set<TEntity>() =>
			typeof(TEntity) == typeof(NotificationMessage) ? throw new InvalidOperationException("outbox table missing") : base.Set<TEntity>();
	}

	private sealed class OneClientFactory : IHttpClientFactory
	{
		public readonly CountingHandler Handler = new();
		public HttpClient CreateClient(string name) => new(Handler, disposeHandler: false);
	}

	private sealed class CountingHandler : HttpMessageHandler
	{
		public int Calls;
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			Calls++;
			return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"messages":[{"id":"wamid.REAL"}]}""") });
		}
	}

	private static GuestHouseWhatsAppOptions FullOptions() => new()
	{
		Enabled = true,
		BookingConfirmation = new GuestHouseWhatsAppTemplate { TemplateName = "room_booking_confirmation", LanguageCode = "en" },
		CancellationTirupathi = new GuestHouseWhatsAppTemplate { TemplateName = "room_cancellation_tirupathi", LanguageCode = "en_US" },
		CancellationTNagar = new GuestHouseWhatsAppTemplate { TemplateName = "room_cancellation_tnagar", LanguageCode = "ta" },
		CheckOutRoom = new GuestHouseWhatsAppTemplate { TemplateName = "checkout_room", LanguageCode = "en" }
	};

	private static WhatsAppOptions MetaOptions() => new() { AccessToken = "tok", PhoneNumberId = "123", ApiVersion = "v21.0", DefaultCountryCode = Country };

	// ---- fixture ----------------------------------------------------------------------------------

	private sealed class Fx : IDisposable
	{
		private readonly string _dbName = Guid.NewGuid().ToString();
		public readonly FakeWhatsApp Meta = new();
		public readonly Switch Switch = new();
		public readonly ServiceProvider Services;
		public readonly AppDbContext Db;
		public readonly INotificationService Notifications;
		public readonly GuestHouseWhatsAppNotifier Notifier;
		public readonly WhatsAppChannel Channel;

		public Fx(bool on, GuestHouseWhatsAppOptions? options = null, IWhatsAppService? oldSender = null, INotificationService? notifications = null, bool outboxDown = false)
		{
			Switch.On = on;
			var services = new ServiceCollection();
			services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(_dbName).ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
			services.AddScoped<IWhatsAppService>(_ => Meta);
			Services = services.BuildServiceProvider();
			var scopes = Services.GetRequiredService<IServiceScopeFactory>();
			var meta = new Monitor<WhatsAppOptions>(MetaOptions());

			var dbOptions = DbOptions();
			Db = outboxDown ? new OutboxDownDb(dbOptions) : new AppDbContext(dbOptions);
			Notifications = notifications ?? new NotificationService(scopes, new NoAudience(), new NotificationContactResolver(meta), meta,
				new Monitor<NotificationOptions>(new NotificationOptions()), new NotificationSignal(), NullLogger<NotificationService>.Instance);
			Notifier = new GuestHouseWhatsAppNotifier(Db, oldSender ?? Meta, new Monitor<GuestHouseWhatsAppOptions>(options ?? FullOptions()),
				NullLogger<GuestHouseWhatsAppNotifier>.Instance, Notifications, Switch, meta);
			Channel = new WhatsAppChannel(scopes, meta, NullLogger<WhatsAppChannel>.Instance);

			Db.GuestHouses.Add(new GuestHouse { Id = 1, Name = "Tirupathi", IsActive = true });
			Db.GuestHouses.Add(new GuestHouse { Id = 2, Name = "T nagar", IsActive = true });
			Db.SaveChanges();
		}

		private DbContextOptions<AppDbContext> DbOptions() => new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_dbName)
			.ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options;

		public AppDbContext NewDb() => new(DbOptions());

		public async Task<int> SeedAsync(GuestHouseBookingStatus status, int house = 1, string phone = Phone, string guest = "  Rajesh \t Kumar  ", string reference = "BK 1001", bool approvedCancellation = false)
		{
			var b = new GuestHouseBooking
			{
				BookingReference = reference, GuestHouseId = house, GuestHouseRoomId = house, CheckInDate = CheckIn, CheckOutDate = CheckIn.AddDays(2),
				NumberOfNights = 2, NumberOfRooms = 1, TotalAmount = 2400m, BookingStatus = status, PaymentStatus = GuestHousePaymentStatus.Pending,
				CreatedBy = "u-user", CreatedAt = DateTime.Now,
				Guests = { new GuestHouseBookingGuest { GuestName = guest, PhoneNumber = phone } },
			};
			using var db = NewDb();
			db.GuestHouseBookings.Add(b);
			await db.SaveChangesAsync();
			// The notifier sends only with a valid opt-in consent row for the booking.
			db.GuestHouseWhatsAppConsents.Add(new GuestHouseWhatsAppConsent { GuestHouseBookingId = b.Id, ConsentGiven = true, ConsentedAt = DateTime.Now, ConsentSource = "TestSeed" });
			await db.SaveChangesAsync();
			if (approvedCancellation)
			{
				db.Set<GuestHouseBookingCancellation>().Add(new GuestHouseBookingCancellation
				{
					GuestHouseBookingId = b.Id, ApprovalStatus = GuestHouseCancellationApprovalStatus.Approved, CancellationReference = "C-" + b.Id, CancelledAt = DateTime.Now
				});
				await db.SaveChangesAsync();
			}
			return b.Id;
		}

		public List<GuestHouseWhatsAppNotification> OldRows() { using var db = NewDb(); return db.GuestHouseWhatsAppNotifications.AsNoTracking().OrderBy(n => n.Id).ToList(); }
		public List<NotificationMessage> Outbox() { using var db = NewDb(); return db.NotificationMessages.AsNoTracking().OrderBy(m => m.CreatedAt).ToList(); }

		public void SetOutboxStatus(NotificationStatus status)
		{
			using var db = NewDb();
			foreach (var m in db.NotificationMessages) m.Status = status;
			db.SaveChanges();
		}

		public void AddOldRow(int bookingId, GuestHouseWhatsAppNotificationType type, GuestHouseWhatsAppNotificationStatus status)
		{
			using var db = NewDb();
			db.GuestHouseWhatsAppNotifications.Add(new GuestHouseWhatsAppNotification
			{
				GuestHouseBookingId = bookingId, NotificationType = type, TemplateName = "t", Status = status, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now
			});
			db.SaveChanges();
		}

		/// <summary>
		/// Sends every Queued WhatsApp row from what was STORED (row and PayloadJson) through the real channel, then records
		/// the outcome as the processor would (Sent, else Failed).
		/// </summary>
		public async Task DispatchAsync()
		{
			using var db = NewDb();
			foreach (var row in db.NotificationMessages.Where(m => m.Status == NotificationStatus.Queued && m.Channel == NotificationChannelKind.WhatsApp).ToList())
			{
				var payload = row.PayloadJson == null ? new NotificationPayload() : JsonSerializer.Deserialize<NotificationPayload>(row.PayloadJson)!;
				var result = await Channel.SendAsync(new NotificationDelivery(row, row.Recipient, payload, new List<NotificationAttachment>(), null), CancellationToken.None);
				row.Status = result.Outcome == ChannelOutcome.Sent ? NotificationStatus.Sent : NotificationStatus.Failed;
				row.ProviderMessageId = result.ProviderMessageId;
			}
			await db.SaveChangesAsync();
		}

		public void Dispose()
		{
			Db.Dispose();
			Services.Dispose();
		}
	}

	private enum Event { Confirmed, CancelledTirupathi, CancelledTNagar, CheckedOut }

	private static async Task<int> SeedFor(Fx fx, Event e, string phone = Phone) => e switch
	{
		Event.Confirmed => await fx.SeedAsync(GuestHouseBookingStatus.Confirmed, phone: phone),
		Event.CancelledTirupathi => await fx.SeedAsync(GuestHouseBookingStatus.Cancelled, house: 1, phone: phone, approvedCancellation: true),
		Event.CancelledTNagar => await fx.SeedAsync(GuestHouseBookingStatus.Cancelled, house: 2, phone: phone, approvedCancellation: true),
		_ => await fx.SeedAsync(GuestHouseBookingStatus.Completed, phone: phone),
	};

	private static Task Fire(Fx fx, Event e, int id) => e switch
	{
		Event.Confirmed => fx.Notifier.NotifyBookingConfirmedAsync(id),
		Event.CancelledTirupathi or Event.CancelledTNagar => fx.Notifier.NotifyBookingCancelledAsync(id),
		_ => fx.Notifier.NotifyCheckedOutAsync(id),
	};

	/// <summary>What Meta would receive from each side: number after the real service's normalisation, template exactly.</summary>
	private static void Same(string name, WhatsAppTemplateMessageRequest old, WhatsAppTemplateMessageRequest neu)
	{
		Check.Equal($"{name}: number Meta receives", WhatsAppService.NormalizePhoneNumber(old.To, Country), WhatsAppService.NormalizePhoneNumber(neu.To, Country));
		Check.That($"{name}: number is a real number", WhatsAppService.NormalizePhoneNumber(neu.To, Country) != null);
		Check.Equal($"{name}: TemplateName", old.TemplateName, neu.TemplateName);
		Check.Equal($"{name}: LanguageCode", old.LanguageCode, neu.LanguageCode);
		Check.Equal($"{name}: BodyParameters", string.Join("|", old.BodyParameters), string.Join("|", neu.BodyParameters));
		Check.Equal($"{name}: parameter count", old.BodyParameters.Count, neu.BodyParameters.Count);
	}

	/// <summary>Runs one event by the old path and (fresh fixture) by the new path and returns both requests Meta's fake saw.</summary>
	private static async Task<(WhatsAppTemplateMessageRequest? Old, WhatsAppTemplateMessageRequest? New, Fx OnFx)> BothPaths(Event e, string phone = Phone)
	{
		using var off = new Fx(on: false);
		await Fire(off, e, await SeedFor(off, e, phone));
		var on = new Fx(on: true);
		await Fire(on, e, await SeedFor(on, e, phone));
		await on.DispatchAsync();
		return (off.Meta.Sent.SingleOrDefault(), on.Meta.Sent.SingleOrDefault(), on);
	}

	// ---- tests ------------------------------------------------------------------------------------

	private static Task WhatsAppMoveGuard_Keys()
	{
		Check.Equal("WhatsAppMoveGuard_Keys: Guest House key", "booking:42:BookingConfirmation", WhatsAppMoveGuard.GuestHouseKey(42, "BookingConfirmation"));
		Check.Equal("WhatsAppMoveGuard_Keys: Welfare key", "app:7:WelfareSubmitted:c2", WhatsAppMoveGuard.WelfareKey(7, "WelfareSubmitted", 2));
		return Task.CompletedTask;
	}

	private static async Task WhatsAppMoveGuard_OwnedStatuses()
	{
		var owned = new[] { NotificationStatus.Queued, NotificationStatus.Sending, NotificationStatus.Sent, NotificationStatus.Delivered, NotificationStatus.Read, NotificationStatus.Unknown };
		foreach (var status in Enum.GetValues<NotificationStatus>())
		{
			using var fx = new Fx(on: false);
			using (var db = fx.NewDb())
			{
				db.NotificationMessages.Add(new NotificationMessage
				{
					Id = Guid.NewGuid(), Channel = NotificationChannelKind.WhatsApp, Recipient = "919876543210", Title = "t", SourceModule = "GuestHouse",
					SourceKey = "booking:1:BookingConfirmation", Status = status, CreatedAt = DateTime.UtcNow, NextAttemptAt = DateTime.UtcNow,
				});
				db.SaveChanges();
			}
			var has = await WhatsAppMoveGuard.OutboxHasAsync(fx.Db, "GuestHouse", "booking:1:BookingConfirmation", null, NullLogger.Instance, CancellationToken.None);
			Check.Equal($"WhatsAppMoveGuard_OwnedStatuses: {status} owns the message", owned.Contains(status), has);
			if (status == NotificationStatus.Sent)
			{
				Check.That("WhatsAppMoveGuard_OwnedStatuses: same recipient matches",
					await WhatsAppMoveGuard.OutboxHasAsync(fx.Db, "GuestHouse", "booking:1:BookingConfirmation", "919876543210", NullLogger.Instance, CancellationToken.None));
				Check.That("WhatsAppMoveGuard_OwnedStatuses: other recipient does not",
					!await WhatsAppMoveGuard.OutboxHasAsync(fx.Db, "GuestHouse", "booking:1:BookingConfirmation", "919000000001", NullLogger.Instance, CancellationToken.None));
				Check.That("WhatsAppMoveGuard_OwnedStatuses: other key does not",
					!await WhatsAppMoveGuard.OutboxHasAsync(fx.Db, "GuestHouse", "booking:2:BookingConfirmation", null, NullLogger.Instance, CancellationToken.None));
				Check.That("WhatsAppMoveGuard_OwnedStatuses: other module does not",
					!await WhatsAppMoveGuard.OutboxHasAsync(fx.Db, "Welfare", "booking:1:BookingConfirmation", null, NullLogger.Instance, CancellationToken.None));
			}
		}
	}

	/// <summary>The guard's query as PostgreSQL runs it (status list, module, key, channel, recipient). Rolled back: no rows remain.</summary>
	private static async Task WhatsAppMoveGuard_Pg_OwnedStatuses(string cs)
	{
		var module = "test-" + Guid.NewGuid().ToString("N");
		var owned = new[] { NotificationStatus.Queued, NotificationStatus.Sending, NotificationStatus.Sent, NotificationStatus.Delivered, NotificationStatus.Read, NotificationStatus.Unknown };
		await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(cs).Options);
		await using var tx = await db.Database.BeginTransactionAsync();
		try
		{
			foreach (var status in Enum.GetValues<NotificationStatus>())
				db.NotificationMessages.Add(new NotificationMessage
				{
					Id = Guid.NewGuid(), Channel = NotificationChannelKind.WhatsApp, Recipient = "919876543210", Title = "t", SourceModule = module,
					SourceKey = "booking:1:" + status, Status = status, CreatedAt = DateTime.UtcNow, NextAttemptAt = DateTime.UtcNow,
				});
			db.NotificationMessages.Add(new NotificationMessage
			{
				Id = Guid.NewGuid(), Channel = NotificationChannelKind.Sms, Recipient = "919876543210", Title = "t", SourceModule = module,
				SourceKey = "booking:2:Sms", Status = NotificationStatus.Sent, CreatedAt = DateTime.UtcNow, NextAttemptAt = DateTime.UtcNow,
			});
			await db.SaveChangesAsync();

			foreach (var status in Enum.GetValues<NotificationStatus>())
				Check.Equal($"WhatsAppMoveGuard_Pg_OwnedStatuses: {status}", owned.Contains(status),
					await WhatsAppMoveGuard.OutboxHasAsync(db, module, "booking:1:" + status, null, NullLogger.Instance, CancellationToken.None));
			Check.That("WhatsAppMoveGuard_Pg: same recipient matches",
				await WhatsAppMoveGuard.OutboxHasAsync(db, module, "booking:1:Sent", "919876543210", NullLogger.Instance, CancellationToken.None));
			Check.That("WhatsAppMoveGuard_Pg: other recipient does not",
				!await WhatsAppMoveGuard.OutboxHasAsync(db, module, "booking:1:Sent", "919000000001", NullLogger.Instance, CancellationToken.None));
			Check.That("WhatsAppMoveGuard_Pg: a row of another channel does not",
				!await WhatsAppMoveGuard.OutboxHasAsync(db, module, "booking:2:Sms", null, NullLogger.Instance, CancellationToken.None));
		}
		finally
		{
			await tx.RollbackAsync();
		}
	}

	private static async Task GuestHouse_SwitchOff_OldPathUnchanged()
	{
		using var fx = new Fx(on: false);
		var id = await fx.SeedAsync(GuestHouseBookingStatus.Confirmed);
		await fx.Notifier.NotifyBookingConfirmedAsync(id);
		Check.Equal("GuestHouse_SwitchOff: one old send", 1, fx.Meta.Sent.Count);
		Check.Equal("GuestHouse_SwitchOff: raw phone handed to the service as today", Phone, fx.Meta.Sent[0].To);
		Check.Equal("GuestHouse_SwitchOff: parameters as today", "Rajesh Kumar|12-05-2027", string.Join("|", fx.Meta.Sent[0].BodyParameters));
		var rows = fx.OldRows();
		Check.That("GuestHouse_SwitchOff: old table row written as Sent", rows.Count == 1 && rows[0].Status == GuestHouseWhatsAppNotificationStatus.Sent && rows[0].MessageId == "wamid.TEST");
		Check.Equal("GuestHouse_SwitchOff: nothing in NotificationMessages", 0, fx.Outbox().Count);
	}

	private static async Task GuestHouse_SwitchOn_SameTemplateAndRecipient()
	{
		foreach (var e in Enum.GetValues<Event>())
		{
			var (old, neu, on) = await BothPaths(e);
			using (on)
			{
				var name = $"GuestHouse_SwitchOn_SameTemplateAndRecipient ({e})";
				Check.That($"{name}: old path sent once", old != null);
				Check.That($"{name}: new path sent once from the stored row", neu != null);
				if (old == null || neu == null) continue;
				Same(name, old, neu);
				var row = on.Outbox().Single();
				int bookingId;
				using (var db = on.NewDb()) bookingId = db.GuestHouseBookings.Single().Id;
				var type = e switch
				{
					Event.Confirmed => GuestHouseWhatsAppNotificationType.BookingConfirmation,
					Event.CheckedOut => GuestHouseWhatsAppNotificationType.CheckOutThankYou,
					_ => GuestHouseWhatsAppNotificationType.CancellationNotice,
				};
				Check.That($"{name}: stored as GuestHouse / WhatsApp", row.SourceModule == "GuestHouse" && row.Channel == NotificationChannelKind.WhatsApp);
				Check.Equal($"{name}: SourceKey", $"booking:{bookingId}:{type}", row.SourceKey);
				Check.Equal($"{name}: title names the type", $"Guest House: {type}", row.Title);
				Check.Equal($"{name}: no TargetUserId (a guest)", null, row.TargetUserId);
				Check.Equal($"{name}: the old table is not written", 0, on.OldRows().Count);
			}
		}
	}

	private static async Task GuestHouse_SwitchOn_ForeignNumber_SameDigits()
	{
		var (old, neu, on) = await BothPaths(Event.Confirmed, "+44 7911 123456");
		using (on)
		{
			Check.That("GuestHouse_SwitchOn_ForeignNumber: both paths sent", old != null && neu != null);
			if (old == null || neu == null) return;
			Same("GuestHouse_SwitchOn_ForeignNumber_SameDigits", old, neu);
			Check.Equal("GuestHouse_SwitchOn_ForeignNumber_SameDigits: the digits Meta receives", "447911123456", WhatsAppService.NormalizePhoneNumber(neu.To, Country));
			Check.Equal("GuestHouse_SwitchOn_ForeignNumber_SameDigits: stored recipient", "447911123456", on.Outbox().Single().Recipient);
		}
	}

	private static async Task GuestHouse_SwitchOn_UnusableNumber_NothingQueued()
	{
		// Old path with the real WhatsAppService: it refuses the number before any HTTP call.
		var http = new OneClientFactory();
		var real = new WhatsAppService(http, new Monitor<WhatsAppOptions>(MetaOptions()), NullLogger<WhatsAppService>.Instance);
		using var off = new Fx(on: false, oldSender: real);
		await off.Notifier.NotifyBookingConfirmedAsync(await off.SeedAsync(GuestHouseBookingStatus.Confirmed, phone: "12345"));
		Check.Equal("GuestHouse_SwitchOn_UnusableNumber: the old path sends nothing to Meta either", 0, http.Handler.Calls);

		using var on = new Fx(on: true);
		await on.Notifier.NotifyBookingConfirmedAsync(await on.SeedAsync(GuestHouseBookingStatus.Confirmed, phone: "12345"));
		await on.DispatchAsync();
		Check.Equal("GuestHouse_SwitchOn_UnusableNumber_NothingQueued: no outbox row", 0, on.Outbox().Count);
		Check.Equal("GuestHouse_SwitchOn_UnusableNumber_NothingQueued: nothing sent", 0, on.Meta.Sent.Count);
		Check.Equal("GuestHouse_SwitchOn_UnusableNumber_NothingQueued: old table not written", 0, on.OldRows().Count);
	}

	private static async Task GuestHouse_SwitchOn_DoubleZeroNumber_UsesOldPath()
	{
		// "0000 44..." is normalised once by the old path ("0044...") but would be normalised twice by the new path
		// (stored, then again by the service), giving different digits: that one message goes by the old path.
		const string odd = "0000 44 7911 123456";
		using var on = new Fx(on: true);
		await on.Notifier.NotifyBookingConfirmedAsync(await on.SeedAsync(GuestHouseBookingStatus.Confirmed, phone: odd));
		Check.Equal("GuestHouse_SwitchOn_DoubleZeroNumber: nothing queued", 0, on.Outbox().Count);
		Check.Equal("GuestHouse_SwitchOn_DoubleZeroNumber: old path sent it", 1, on.Meta.Sent.Count);
		Check.Equal("GuestHouse_SwitchOn_DoubleZeroNumber: raw number as today", odd, on.Meta.Sent.Single().To);
		Check.Equal("GuestHouse_SwitchOn_DoubleZeroNumber: old row Sent", GuestHouseWhatsAppNotificationStatus.Sent, on.OldRows().Single().Status);
	}

	private static async Task GuestHouse_SwitchOn_RepeatEvent_OneRow()
	{
		using var fx = new Fx(on: true);
		var id = await fx.SeedAsync(GuestHouseBookingStatus.Confirmed);
		for (var i = 0; i < 3; i++) await fx.Notifier.NotifyBookingConfirmedAsync(id);
		Check.Equal("GuestHouse_SwitchOn_RepeatEvent_OneRow: one outbox row after three events", 1, fx.Outbox().Count);
		await fx.DispatchAsync();
		await fx.Notifier.NotifyBookingConfirmedAsync(id);
		await fx.DispatchAsync();
		Check.Equal("GuestHouse_SwitchOn_RepeatEvent_OneRow: still one row after it was sent", 1, fx.Outbox().Count);
		Check.Equal("GuestHouse_SwitchOn_RepeatEvent_OneRow: the guest got one message", 1, fx.Meta.Sent.Count);
		Check.Equal("GuestHouse_SwitchOn_RepeatEvent_OneRow: row Sent", NotificationStatus.Sent, fx.Outbox().Single().Status);
	}

	private static async Task GuestHouse_SwitchOn_AfterFailedRow_Requeued()
	{
		foreach (var final in new[] { NotificationStatus.Failed, NotificationStatus.NotSent })
		{
			using var fx = new Fx(on: true);
			var id = await fx.SeedAsync(GuestHouseBookingStatus.Confirmed);
			await fx.Notifier.NotifyBookingConfirmedAsync(id);
			var first = fx.Outbox().Single();
			fx.SetOutboxStatus(final);
			await fx.Notifier.NotifyBookingConfirmedAsync(id);
			var row = fx.Outbox().Single();
			Check.Equal($"GuestHouse_SwitchOn_AfterFailedRow_Requeued ({final}): same row", first.Id, row.Id);
			Check.Equal($"GuestHouse_SwitchOn_AfterFailedRow_Requeued ({final}): Queued again", NotificationStatus.Queued, row.Status);
			Check.Equal($"GuestHouse_SwitchOn_AfterFailedRow_Requeued ({final}): requeue counted", 1, row.RequeueCount);
			await fx.DispatchAsync();
			Check.Equal($"GuestHouse_SwitchOn_AfterFailedRow_Requeued ({final}): sent once", 1, fx.Meta.Sent.Count);
		}
	}

	private static async Task GuestHouse_OnThenOff_OldPathSkips()
	{
		foreach (var e in Enum.GetValues<Event>())
		{
			using var fx = new Fx(on: true);
			var id = await SeedFor(fx, e);
			await Fire(fx, e, id);
			await fx.DispatchAsync();
			Check.Equal($"GuestHouse_OnThenOff_OldPathSkips ({e}): sent once by the new path", 1, fx.Meta.Sent.Count);
			fx.Switch.On = false;
			await Fire(fx, e, id);
			Check.Equal($"GuestHouse_OnThenOff_OldPathSkips ({e}): no second call", 1, fx.Meta.Sent.Count);
			Check.Equal($"GuestHouse_OnThenOff_OldPathSkips ({e}): old table not written", 0, fx.OldRows().Count);
		}

		// Queued (not yet dispatched) also belongs to the outbox.
		using var queued = new Fx(on: true);
		var qid = await queued.SeedAsync(GuestHouseBookingStatus.Confirmed);
		await queued.Notifier.NotifyBookingConfirmedAsync(qid);
		queued.Switch.On = false;
		await queued.Notifier.NotifyBookingConfirmedAsync(qid);
		Check.Equal("GuestHouse_OnThenOff_OldPathSkips (Queued): the old path does not send", 0, queued.Meta.Sent.Count);
	}

	private static async Task GuestHouse_OnThenOff_OutboxFailed_OldPathSends()
	{
		using var fx = new Fx(on: true);
		var id = await fx.SeedAsync(GuestHouseBookingStatus.Confirmed);
		await fx.Notifier.NotifyBookingConfirmedAsync(id);
		fx.SetOutboxStatus(NotificationStatus.Failed);
		fx.Switch.On = false;
		await fx.Notifier.NotifyBookingConfirmedAsync(id);
		Check.Equal("GuestHouse_OnThenOff_OutboxFailed_OldPathSends: the old path sends (as after a failure today)", 1, fx.Meta.Sent.Count);
		Check.Equal("GuestHouse_OnThenOff_OutboxFailed_OldPathSends: old row Sent", GuestHouseWhatsAppNotificationStatus.Sent, fx.OldRows().Single().Status);
	}

	private static async Task GuestHouse_OffThenOn_NewPathSkips()
	{
		using var fx = new Fx(on: false);
		var id = await fx.SeedAsync(GuestHouseBookingStatus.Confirmed);
		await fx.Notifier.NotifyBookingConfirmedAsync(id);
		Check.Equal("GuestHouse_OffThenOn_NewPathSkips: old row Sent", GuestHouseWhatsAppNotificationStatus.Sent, fx.OldRows().Single().Status);
		fx.Switch.On = true;
		await fx.Notifier.NotifyBookingConfirmedAsync(id);
		await fx.DispatchAsync();
		Check.Equal("GuestHouse_OffThenOn_NewPathSkips: nothing queued", 0, fx.Outbox().Count);
		Check.Equal("GuestHouse_OffThenOn_NewPathSkips: no second message", 1, fx.Meta.Sent.Count);

		// A row stuck at Sending in the old table: the old path owns it (as it treats it itself).
		using var stuck = new Fx(on: true);
		var sid = await stuck.SeedAsync(GuestHouseBookingStatus.Completed);
		stuck.AddOldRow(sid, GuestHouseWhatsAppNotificationType.CheckOutThankYou, GuestHouseWhatsAppNotificationStatus.Sending);
		await stuck.Notifier.NotifyCheckedOutAsync(sid);
		Check.Equal("GuestHouse_OffThenOn_NewPathSkips (old row Sending): nothing queued", 0, stuck.Outbox().Count);

		// Another type's old row does not block this type.
		await stuck.Notifier.NotifyBookingConfirmedAsync(await stuck.SeedAsync(GuestHouseBookingStatus.Confirmed));
		Check.Equal("GuestHouse_OffThenOn_NewPathSkips: another booking is queued", 1, stuck.Outbox().Count);
	}

	private static async Task GuestHouse_OffThenOn_OldRowFailed_NewPathSends()
	{
		using var fx = new Fx(on: false);
		fx.Meta.Result = WhatsAppMessageResponse.Fail("down", 400, 132000, "T");
		var id = await fx.SeedAsync(GuestHouseBookingStatus.Confirmed);
		await fx.Notifier.NotifyBookingConfirmedAsync(id);
		Check.Equal("GuestHouse_OffThenOn_OldRowFailed: old row Failed", GuestHouseWhatsAppNotificationStatus.Failed, fx.OldRows().Single().Status);
		fx.Meta.Result = WhatsAppMessageResponse.Ok("wamid.NEW", 200);
		fx.Switch.On = true;
		await fx.Notifier.NotifyBookingConfirmedAsync(id);
		Check.Equal("GuestHouse_OffThenOn_OldRowFailed_NewPathSends: queued", 1, fx.Outbox().Count);
		await fx.DispatchAsync();
		Check.Equal("GuestHouse_OffThenOn_OldRowFailed_NewPathSends: sent by the new path", 2, fx.Meta.Sent.Count);
		Check.Equal("GuestHouse_OffThenOn_OldRowFailed_NewPathSends: old row untouched (still Failed)", GuestHouseWhatsAppNotificationStatus.Failed, fx.OldRows().Single().Status);
		Same("GuestHouse_OffThenOn_OldRowFailed_NewPathSends", fx.Meta.Sent[0], fx.Meta.Sent[1]);
	}

	private static async Task GuestHouse_SwitchOff_OutboxCheckThrows_StillSends()
	{
		using var fx = new Fx(on: false, outboxDown: true);
		var id = await fx.SeedAsync(GuestHouseBookingStatus.Confirmed);
		await fx.Notifier.NotifyBookingConfirmedAsync(id);
		Check.Equal("GuestHouse_SwitchOff_OutboxCheckThrows_StillSends: the old send still happens", 1, fx.Meta.Sent.Count);
		Check.Equal("GuestHouse_SwitchOff_OutboxCheckThrows_StillSends: old row Sent", GuestHouseWhatsAppNotificationStatus.Sent, fx.OldRows().Single().Status);
		var direct = await WhatsAppMoveGuard.OutboxHasAsync(fx.Db, "GuestHouse", "booking:1:BookingConfirmation", null, NullLogger.Instance, CancellationToken.None);
		Check.That("GuestHouse_SwitchOff_OutboxCheckThrows_StillSends: the guard answers false instead of throwing", !direct);
	}

	private static async Task GuestHouse_SwitchOn_EnqueueThrows_NotifierDoesNotThrow()
	{
		var down = new FakeNotifications { Throw = new InvalidOperationException("queue down") };
		using var fx = new Fx(on: true, notifications: down);
		var id = await fx.SeedAsync(GuestHouseBookingStatus.Confirmed);
		Exception? thrown = null;
		try { await fx.Notifier.NotifyBookingConfirmedAsync(id); } catch (Exception ex) { thrown = ex; }
		Check.That("GuestHouse_SwitchOn_EnqueueThrows_NotifierDoesNotThrow: no exception", thrown == null, thrown?.GetType().Name);
		Check.Equal("GuestHouse_SwitchOn_EnqueueThrows: enqueue was tried once", 1, down.Requests.Count);
		Check.Equal("GuestHouse_SwitchOn_EnqueueThrows: not sent again by the old path (it may have been stored)", 0, fx.Meta.Sent.Count);
		Check.Equal("GuestHouse_SwitchOn_EnqueueThrows: old table not written", 0, fx.OldRows().Count);

		// A request the library rejects (ArgumentException) is sent by the old path, as the Global Constraints say.
		var rejects = new FakeNotifications { Throw = new ArgumentException("rejected") };
		using var fx2 = new Fx(on: true, notifications: rejects);
		var id2 = await fx2.SeedAsync(GuestHouseBookingStatus.Confirmed);
		await fx2.Notifier.NotifyBookingConfirmedAsync(id2);
		Check.Equal("GuestHouse_SwitchOn_EnqueueRejected: old path sent it", 1, fx2.Meta.Sent.Count);
		Check.Equal("GuestHouse_SwitchOn_EnqueueRejected: old row Sent", GuestHouseWhatsAppNotificationStatus.Sent, fx2.OldRows().Single().Status);

		// The request itself, as handed to the library.
		var spy = new FakeNotifications();
		using var fx3 = new Fx(on: true, notifications: spy);
		var id3 = await fx3.SeedAsync(GuestHouseBookingStatus.Confirmed);
		await fx3.Notifier.NotifyBookingConfirmedAsync(id3);
		var r = spy.Requests.Single();
		Check.That("GuestHouse_SwitchOn request: raw phone, International, WhatsApp only, module and key",
			r.PhoneNumbers.SequenceEqual(new[] { Phone }) && r.PhoneFormat == NotificationPhoneFormat.International
			&& r.Channels.SequenceEqual(new[] { NotificationChannelKind.WhatsApp }) && r.SourceModule == "GuestHouse"
			&& r.SourceKey == $"booking:{id3}:BookingConfirmation" && r.Title == "Guest House: BookingConfirmation"
			&& r.UserIds.Count == 0 && r.EmailAddresses.Count == 0 && !r.Sensitive);
		Check.That("GuestHouse_SwitchOn request: template name, language, parameters",
			r.WhatsAppTemplate is { TemplateName: "room_booking_confirmation", LanguageCode: "en" } && r.WhatsAppTemplate.BodyParameters.SequenceEqual(new[] { "Rajesh Kumar", "12-05-2027" }));
	}

	private static async Task GuestHouse_SwitchOn_MissingLanguage_SkippedAsToday()
	{
		var options = FullOptions();
		options.BookingConfirmation.LanguageCode = "";
		var spy = new FakeNotifications();
		using var fx = new Fx(on: true, options: options, notifications: spy);
		await fx.Notifier.NotifyBookingConfirmedAsync(await fx.SeedAsync(GuestHouseBookingStatus.Confirmed));
		Check.Equal("GuestHouse_SwitchOn_MissingLanguage_SkippedAsToday: nothing handed to the library", 0, spy.Requests.Count);
		Check.Equal("GuestHouse_SwitchOn_MissingLanguage_SkippedAsToday: nothing sent", 0, fx.Meta.Sent.Count);
		Check.Equal("GuestHouse_SwitchOn_MissingLanguage_SkippedAsToday: no old row", 0, fx.OldRows().Count);
	}
}
