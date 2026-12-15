using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Spic.Infrastructure.Data;
using Spic.Infrastructure.Services.Payments;
using SPIC.Core.Entities;
using SPIC.Notifications;
using SPIC.Notifications.Modules;
using SPIC.WhatsApp.Interfaces;
using SPIC.WhatsApp.Models;
using SPIC.WhatsApp.Services;
using SpicAPI.Controllers;
using SpicAPI.Services;

namespace SPIC.RegressionHarness;

/// <summary>
/// SDWA Guest House WhatsApp notifications: booking confirmation to the guest and cancellation alerts to
/// the guest (Tirupathi / T-Nagar cancellation, to the guest phone only), through the real controllers, the real notifier and (for the
/// delivery-failure cases) the real SPIC.WhatsApp WhatsAppService - against an EF Core InMemory database,
/// with a fake Meta transport. Nothing is ever sent to WhatsApp.
///
/// Limits of the InMemory provider (these need PostgreSQL): the unique-index race itself (the unique
/// (booking, type) index is the atomic claim; here duplicates are covered sequentially), the conditional
/// UPDATE that re-claims a Failed row, and the legacy Admin-approval cancellation path
/// (GuestHouseRefundStatusSync uses ExecuteUpdate).
/// </summary>
internal static class GuestHouseWhatsAppNotificationTests
{
	private static readonly DateTime CheckIn = new(2027, 5, 12);
	private static readonly DateTime CheckOut = new(2027, 5, 14);
	// The only phone a booking in these tests carries; every message must go here and nowhere else.
	private const string GuestPhone = "98765 43210";
	private const string AdminLookalike = "9000000001"; // a number that must never receive anything

	public static void Run()
	{
		Console.WriteLine("GuestHouseWhatsAppNotifications");

		Step("1. Pay After Stay booking -> booking confirmation after the commit", PayAfterStayBooking);
		Step("2. Razorpay: nothing while PendingPayment, one message after verified payment", RazorpayVerified);
		Step("3. no message from failed / already-processed / cancelled-reconciliation / duplicate / invalid paths", NoSendPaths);
		Step("4. Tirupathi cancellation (My Bookings) -> room_cancellation_tirupathi to the guest phone", TirupathiCancellation);
		Step("5. T-Nagar cancellation (My Bookings) -> room_cancellation_tnagar to the guest phone", TNagarCancellation);
		Step("6. duplicates: repeated calls send once", DuplicatesSendOnce);
		Step("7. WhatsApp failures never undo the booking / cancellation", FailuresAreHarmless);
		Step("8. invalid recipient and unconfigured WhatsApp (real WhatsAppService)", RealServiceFailures);
		Step("9. missing template / guest phone configuration is skipped, not guessed", MissingConfiguration);
		Step("9b. admin approval of a cancellation request sends no WhatsApp", AdminApprovalSendsNothing);
		Step("10. notifier refuses states that are not a real confirmation / cancellation", RefusesWrongStates);
		Step("11. wiring (source checks)", Wiring);
		Step("12. Check-Out -> checkout_room to the guest, once, failure-safe", CheckOutNotification);
		Step("13. Check-In sends its own welcome message", CheckInSendsWelcomeMessage);
		Step("14. Check-Out reminder: only CheckedIn, claim-once, unconfigured template skips", CheckOutReminderNotification);
		Step("15. Check-Out reminder sweep eligibility: future-and-within-2h only, never overdue", CheckOutReminderSweepEligibility);
		Step("16. Consent, opt-out, and test-recipient safeguards", ConsentOptOutAndTestRecipientSafeguards);
	}

	private static void Step(string name, Func<Task> body)
	{
		Console.WriteLine($" {name}");
		try { body().GetAwaiter().GetResult(); }
		catch (Exception ex) { Check.That($"{name} ran to completion", false, $"{ex.GetType().Name}: {ex.Message}"); }
	}

	// ---- fixture ----------------------------------------------------------------------------------

	private sealed class FakeWhatsApp : IWhatsAppService
	{
		public readonly List<WhatsAppTemplateMessageRequest> Sent = new();
		public WhatsAppMessageResponse Result = WhatsAppMessageResponse.Ok("wamid.TEST", 200);
		public bool Throw;
		public Func<Task>? OnSend;
		public Task<WhatsAppMessageResponse> SendTextAsync(WhatsAppTextMessageRequest request, CancellationToken cancellationToken = default) =>
			throw new InvalidOperationException("SendTextAsync must never be used for these notifications.");
		public async Task<WhatsAppMessageResponse> SendTemplateAsync(WhatsAppTemplateMessageRequest request, CancellationToken cancellationToken = default)
		{
			Sent.Add(request);
			if (OnSend != null) await OnSend();
			if (Throw) throw new HttpRequestException("boom");
			return Result;
		}
	}

	private sealed class NoNotifications : SPIC.Notifications.Abstractions.INotificationService
	{
		public Task<SPIC.Notifications.Abstractions.NotificationReceipt> EnqueueAsync(SPIC.Notifications.Abstractions.NotificationRequest request, AppDbContext? db = null, CancellationToken ct = default) =>
			throw new InvalidOperationException("The module switch is off in these tests.");
		public Task<SPIC.Notifications.Abstractions.NotificationSendResult> SendNowAsync(SPIC.Notifications.Abstractions.NotificationRequest request, string? secretText = null, CancellationToken ct = default) =>
			throw new InvalidOperationException("The module switch is off in these tests.");
	}

	private sealed class Monitor<T> : IOptionsMonitor<T>
	{
		public Monitor(T value) { CurrentValue = value; }
		public T CurrentValue { get; }
		public T Get(string? name) => CurrentValue;
		public IDisposable? OnChange(Action<T, string?> listener) => null;
	}

	private sealed class StubRazorpay : IRazorpayService
	{
		public Task<RazorpayOrderResult> CreateOrderAsync(long amountInPaise, string receipt, CancellationToken cancellationToken = default) =>
			Task.FromResult(new RazorpayOrderResult { Success = true, OrderId = "order_x", AmountInPaise = amountInPaise, RawResponse = "{}" });
		public bool VerifySignature(string orderId, string paymentId, string signature) => signature == "good-signature";
		public Task<RazorpayOrderPaymentsResult> GetOrderPaymentsAsync(string orderId, CancellationToken cancellationToken = default) =>
			Task.FromResult(new RazorpayOrderPaymentsResult { Success = false });
	}

	private sealed class StubEnv : IWebHostEnvironment
	{
		public string ApplicationName { get; set; } = "test";
		public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
		public string ContentRootPath { get; set; } = Path.GetTempPath();
		public string EnvironmentName { get; set; } = "Test";
		public string WebRootPath { get; set; } = Path.GetTempPath();
		public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
	}

	private static GuestHouseWhatsAppOptions FullOptions() => new()
	{
		Enabled = true,
		BookingConfirmation = new GuestHouseWhatsAppTemplate { TemplateName = "room_booking_confirmation", LanguageCode = "en" },
		CancellationTirupathi = new GuestHouseWhatsAppTemplate { TemplateName = "room_cancellation_tirupathi", LanguageCode = "en" },
		CancellationTNagar = new GuestHouseWhatsAppTemplate { TemplateName = "room_cancellation_tnagar", LanguageCode = "en" },
		CheckOutRoom = new GuestHouseWhatsAppTemplate { TemplateName = "checkout_room", LanguageCode = "en" },
		CheckInWelcome = new GuestHouseWhatsAppTemplate { TemplateName = "checkin_welcome", LanguageCode = "en" },
		// Configured here only so the claim/send path itself can be tested; production appsettings.json
		// deliberately leaves this template's LanguageCode blank until it is approved in WhatsApp Manager.
		CheckOutReminder = new GuestHouseWhatsAppTemplate { TemplateName = "checkout_reminder", LanguageCode = "en" }
	};

	private sealed class Fx : IDisposable
	{
		public readonly AppDbContext Db;
		public readonly FakeWhatsApp Meta = new();
		public readonly GuestHouseWhatsAppNotifier Notifier;

		public Fx(GuestHouseWhatsAppOptions? options = null, IWhatsAppService? sender = null)
		{
			var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
				.UseInMemoryDatabase(Guid.NewGuid().ToString())
				.ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
				.Options;
			Db = new AppDbContext(dbOptions);
			// Notifications:Modules:GuestHouse off (the default): the old path; the library is never called.
			Notifier = new GuestHouseWhatsAppNotifier(Db, sender ?? Meta, new Monitor<GuestHouseWhatsAppOptions>(options ?? FullOptions()), NullLogger<GuestHouseWhatsAppNotifier>.Instance,
				new NoNotifications(), new NotificationModuleSwitch(new Monitor<NotificationOptions>(new NotificationOptions())), new Monitor<WhatsAppOptions>(new WhatsAppOptions()));
			Seed();
		}

		private void Seed()
		{
			Db.GuestHouses.Add(new GuestHouse { Id = 1, Name = "Tirupathi", IsActive = true });
			Db.GuestHouses.Add(new GuestHouse { Id = 2, Name = "T nagar", IsActive = true });
			Db.GuestHouses.Add(new GuestHouse { Id = 3, Name = "Madurai Guest House", IsActive = true });
			Db.GuestHouseRooms.Add(new GuestHouseRoom { Id = 1, GuestHouseId = 1, RoomType = "AC Deluxe", RoomNumber = "101", PricePerNight = 1000m, Capacity = 2, NumberOfAdults = 2, AvailableQuantity = 3, IsActive = true });
			Db.GuestHouseRooms.Add(new GuestHouseRoom { Id = 2, GuestHouseId = 2, RoomType = "AC Deluxe", RoomNumber = "201", PricePerNight = 1000m, Capacity = 2, NumberOfAdults = 2, AvailableQuantity = 3, IsActive = true });
			Db.Designations.Add(new Designation { Id = 1, Name = "Booker", RoleAccess = "GuestHouseBooking.View,MyBookings.View", IsActive = true });
			Db.Users.Add(new UserInfo { Id = "u-user", UserName = "user.one", DesignationId = 1, Name = "User One", Password = "x", UpdatedBy = "test" });
			Db.SaveChanges();
		}

		public static ClaimsPrincipal Principal(string userId, AppRole role) =>
			new(new ClaimsIdentity(new[]
			{
				new Claim(ClaimTypes.NameIdentifier, userId),
				new Claim(ClaimTypes.Name, userId.Replace("u-", "user.")),
				new Claim(ClaimTypes.Role, role.ToString())
			}, "test", ClaimTypes.Name, ClaimTypes.Role));

		public GuestHouseFrontOfficeController FrontOffice()
		{
			var c = new GuestHouseFrontOfficeController(Db, Options.Create(new GuestHouseBookingOptions()), NullLogger<GuestHouseFrontOfficeController>.Instance, Notifier)
			{
				ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = Principal("u-admin", AppRole.Admin) } }
			};
			c.Clock = () => CheckOut.AddHours(10); // before the scheduled check-out time: no late charge
			return c;
		}

		public GuestHouseBookingController Booking() =>
			new(Db, new StubEnv(), new StubRazorpay(), Options.Create(new RazorpayOptions()), Options.Create(new GuestHouseBookingOptions()),
				NullLogger<GuestHouseBookingController>.Instance, Notifier)
			{
				ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = Principal("u-user", AppRole.Admin) } }
			};

		public async Task<GuestHouseBooking> SeedBookingAsync(int guestHouseId, GuestHouseBookingStatus status, string reference, string phone = "9999999999",
			string guest = "Rajesh", GuestHousePaymentMethod method = GuestHousePaymentMethod.Razorpay, string? orderId = null)
		{
			var b = new GuestHouseBooking
			{
				BookingReference = reference,
				GuestHouseId = guestHouseId,
				GuestHouseRoomId = guestHouseId == 2 ? 2 : 1,
				CheckInDate = CheckIn,
				CheckOutDate = CheckOut,
				NumberOfNights = 2,
				NumberOfRooms = 1,
				TotalAmount = 2400m,
				BookingStatus = status,
				PaymentStatus = GuestHousePaymentStatus.Pending,
				CreatedBy = "u-user",
				CreatedAt = DateTime.Now,
				Guests = { new GuestHouseBookingGuest { GuestName = guest, PhoneNumber = phone } },
				Payments = { new GuestHouseBookingPayment { PaymentMethod = method, PaymentReference = orderId, PaymentStatus = GuestHousePaymentStatus.Pending, Amount = 2400m } }
			};
			Db.GuestHouseBookings.Add(b);
			await Db.SaveChangesAsync();
			Db.GuestHouseWhatsAppConsents.Add(new GuestHouseWhatsAppConsent
			{
				GuestHouseBookingId = b.Id,
				ConsentGiven = true,
				ConsentedAt = DateTime.Now,
				ConsentSource = "TestSeed"
			});
			await Db.SaveChangesAsync();
			return b;
		}

		public Task<List<GuestHouseWhatsAppNotification>> Rows() => Db.GuestHouseWhatsAppNotifications.AsNoTracking().OrderBy(n => n.Id).ToListAsync();

		public void Dispose() => Db.Dispose();
	}

	private static int Status(IActionResult r) => r switch
	{
		ObjectResult o => o.StatusCode ?? 200,
		StatusCodeResult s => s.StatusCode,
		ForbidResult => 403,
		_ => -1
	};

	private static CreateBookingRequest Req(int houseId, int roomId, GuestHousePaymentMethod method, string guest = "Rajesh", string phone = "98765 43210") => new()
	{
		GuestHouseId = houseId, RoomTypeId = roomId, NumberOfRooms = 1,
		CheckInDate = CheckIn, CheckInTime = new TimeSpan(12, 0, 0), CheckOutDate = CheckOut, CheckOutTime = new TimeSpan(11, 0, 0),
		ExtraBeds = 0, NumberOfPersons = 2, NumberOfAdults = 2, NumberOfChildren = 0,
		GuestName = guest, PhoneNumber = phone, Email = "g@example.com", Nationality = "Indian", PaymentMethod = method,
		WhatsAppConsentGiven = true
	};

	private static IEnumerable<WhatsAppTemplateMessageRequest> Confirmations(Fx fx) => fx.Meta.Sent.Where(s => s.TemplateName == "room_booking_confirmation");

	// ---- 1 ----------------------------------------------------------------------------------------

	private static async Task PayAfterStayBooking()
	{
		using var fx = new Fx();
		var c = fx.Booking();
		string? statusSeenAtSend = null;
		fx.Meta.OnSend = async () =>
		{
			// At the moment of the Meta call the booking must already be committed as Confirmed.
			statusSeenAtSend = (await fx.Db.GuestHouseBookings.AsNoTracking().OrderByDescending(b => b.Id).FirstAsync()).BookingStatus.ToString();
		};

		var res = await c.CreateBooking(Req(1, 1, GuestHousePaymentMethod.PayAfterStay));
		Check.Equal("booking created", 200, Status(res));
		var booking = await fx.Db.GuestHouseBookings.AsNoTracking().Include(b => b.Guests).SingleAsync();
		Check.Equal("Pay After Stay is Confirmed immediately", GuestHouseBookingStatus.Confirmed, booking.BookingStatus);

		Check.Equal("exactly one WhatsApp message", 1, fx.Meta.Sent.Count);
		var m = fx.Meta.Sent[0];
		Check.Equal("template is room_booking_confirmation", "room_booking_confirmation", m.TemplateName);
		Check.Equal("language code comes from configuration", "en", m.LanguageCode);
		Check.Equal("recipient is the guest's PhoneNumber", "98765 43210", m.To);
		Check.That("parameters: exactly two - {{1}} guest name, {{2}} check-in dd-MM-yyyy",
			m.BodyParameters.SequenceEqual(new[] { "Rajesh", "12-05-2027" }), string.Join("|", m.BodyParameters));
		Check.Equal("exactly two body parameters (no room number, no '-' placeholder)", 2, m.BodyParameters.Count);
		Check.Equal("message sent only after the booking was committed as Confirmed", "Confirmed", statusSeenAtSend ?? "(not sent)");

		var rows = await fx.Rows();
		Check.Equal("one notification row", 1, rows.Count);
		Check.Equal("row is Sent", GuestHouseWhatsAppNotificationStatus.Sent, rows[0].Status);
		Check.Equal("Meta message id recorded", "wamid.TEST", rows[0].MessageId);
		Check.Equal("row type", GuestHouseWhatsAppNotificationType.BookingConfirmation, rows[0].NotificationType);
		Check.That("booking itself untouched (still Confirmed, no room number invented)", booking.AllocatedRoomNumber == null);
	}

	// ---- 2 ----------------------------------------------------------------------------------------

	private static async Task RazorpayVerified()
	{
		using var fx = new Fx();
		var c = fx.Booking();

		var created = await c.CreateBooking(Req(1, 1, GuestHousePaymentMethod.Razorpay, "Dealer Guest", "9123456780"));
		Check.Equal("Razorpay booking created", 200, Status(created));
		var id = ((BookingResultDto)((ObjectResult)created).Value!).BookingId;
		Check.Equal("created as PendingPayment", GuestHouseBookingStatus.PendingPayment, (await fx.Db.GuestHouseBookings.AsNoTracking().SingleAsync(b => b.Id == id)).BookingStatus);
		Check.Equal("no message while PendingPayment", 0, fx.Meta.Sent.Count);

		var payment = await fx.Db.GuestHouseBookingPayments.SingleAsync(p => p.GuestHouseBookingId == id);
		payment.PaymentReference = "order_live_1";
		await fx.Db.SaveChangesAsync();

		string? statusSeenAtSend = null;
		fx.Meta.OnSend = async () => statusSeenAtSend = (await fx.Db.GuestHouseBookings.AsNoTracking().SingleAsync(b => b.Id == id)).BookingStatus.ToString();
		var ok = await c.VerifyPayment(id, new VerifyPaymentRequest { RazorpayOrderId = "order_live_1", RazorpayPaymentId = "pay_1", RazorpaySignature = "good-signature" });
		Check.Equal("verify OK", 200, Status(ok));
		Check.Equal("one confirmation after verified payment", 1, Confirmations(fx).Count());
		Check.That("same two parameters (no room number, no placeholder)", Confirmations(fx).Single().BodyParameters.SequenceEqual(new[] { "Dealer Guest", "12-05-2027" }));
		Check.Equal("recipient is the guest PhoneNumber", "9123456780", Confirmations(fx).Single().To);
		Check.Equal("sent only after Confirmed was committed", "Confirmed", statusSeenAtSend ?? "(not sent)");
		Check.Equal("payment recorded as Paid (payment logic untouched)", GuestHousePaymentStatus.Paid, (await fx.Db.GuestHouseBookings.AsNoTracking().SingleAsync(b => b.Id == id)).PaymentStatus);
	}

	// ---- 3 ----------------------------------------------------------------------------------------

	private static async Task NoSendPaths()
	{
		using var fx = new Fx();
		var c = fx.Booking();

		// Bad signature (verification failed).
		var pending = await fx.SeedBookingAsync(1, GuestHouseBookingStatus.PendingPayment, "BK-BADSIG", orderId: "order_bad");
		var bad = await c.VerifyPayment(pending.Id, new VerifyPaymentRequest { RazorpayOrderId = "order_bad", RazorpayPaymentId = "p", RazorpaySignature = "bad" });
		Check.Equal("bad signature rejected", 400, Status(bad));
		Check.Equal("no message on a failed verification", 0, fx.Meta.Sent.Count);

		// AlreadyProcessed callback: no second message (and none from the early return itself).
		var ok = await fx.SeedBookingAsync(1, GuestHouseBookingStatus.PendingPayment, "BK-PAID", orderId: "order_paid");
		await c.VerifyPayment(ok.Id, new VerifyPaymentRequest { RazorpayOrderId = "order_paid", RazorpayPaymentId = "p", RazorpaySignature = "good-signature" });
		Check.Equal("first verified callback sends once", 1, fx.Meta.Sent.Count);
		var again = await c.VerifyPayment(ok.Id, new VerifyPaymentRequest { RazorpayOrderId = "order_paid", RazorpayPaymentId = "p", RazorpaySignature = "good-signature" });
		Check.Equal("duplicate callback is AlreadyProcessed", true, ((ObjectResult)again).Value!.GetType().GetProperty("AlreadyProcessed")!.GetValue(((ObjectResult)again).Value) as bool? ?? false);
		Check.Equal("duplicate callback sends nothing more", 1, fx.Meta.Sent.Count);

		// Cancelled-booking payment reconciliation: the booking is never revived, so no confirmation.
		var racing = await fx.SeedBookingAsync(1, GuestHouseBookingStatus.PendingPayment, "BK-RACE", orderId: "order_race");
		await c.RequestCancellation(racing.Id, new CreateCancellationRequest { Reason = "changed mind" });
		var before = Confirmations(fx).Count();
		await c.VerifyPayment(racing.Id, new VerifyPaymentRequest { RazorpayOrderId = "order_race", RazorpayPaymentId = "p2", RazorpaySignature = "good-signature" });
		Check.Equal("captured-after-cancellation sends no confirmation", before, Confirmations(fx).Count());
		Check.Equal("booking stays Cancelled", GuestHouseBookingStatus.Cancelled, (await fx.Db.GuestHouseBookings.AsNoTracking().SingleAsync(b => b.Id == racing.Id)).BookingStatus);

		// Rejected request (validation) and duplicate booking early return.
		var fx2 = new Fx();
		var c2 = fx2.Booking();
		var invalid = Req(1, 1, GuestHousePaymentMethod.PayAfterStay); invalid.GuestName = "";
		Check.Equal("invalid booking rejected", 400, Status(await c2.CreateBooking(invalid)));
		Check.Equal("no message for a rejected booking", 0, fx2.Meta.Sent.Count);
		var first = await c2.CreateBooking(Req(1, 1, GuestHousePaymentMethod.PayAfterStay));
		var dup = await c2.CreateBooking(Req(1, 1, GuestHousePaymentMethod.PayAfterStay));
		Check.Equal("duplicate submit returns the same booking", ((BookingResultDto)((ObjectResult)first).Value!).BookingId, ((BookingResultDto)((ObjectResult)dup).Value!).BookingId);
		Check.Equal("duplicate booking early-return sends no second message", 1, fx2.Meta.Sent.Count);
		fx2.Dispose();
	}

	// ---- 4 / 5 ------------------------------------------------------------------------------------

	private static async Task CancellationAlert(int houseId, string expectedTemplate, string reference)
	{
		using var fx = new Fx();
		var c = fx.Booking();
		var b = await fx.SeedBookingAsync(houseId, GuestHouseBookingStatus.Confirmed, reference, phone: GuestPhone, method: GuestHousePaymentMethod.PayAfterStay);

		string? statusSeenAtSend = null;
		fx.Meta.OnSend = async () => statusSeenAtSend = (await fx.Db.GuestHouseBookings.AsNoTracking().SingleAsync(x => x.Id == b.Id)).BookingStatus.ToString();
		var res = await c.RequestCancellation(b.Id, new CreateCancellationRequest { Reason = "Plan changed" });
		Check.Equal("cancellation succeeded", 200, Status(res));

		Check.Equal("one message", 1, fx.Meta.Sent.Count);
		var m = fx.Meta.Sent[0];
		Check.Equal($"template is {expectedTemplate}", expectedTemplate, m.TemplateName);
		Check.Equal("recipient is the booking's guest phone", GuestPhone, m.To);
		Check.That("the admin-style number is never used", fx.Meta.Sent.All(s => s.To != AdminLookalike));
		Check.That("single parameter is the booking id", m.BodyParameters.SequenceEqual(new[] { reference }), string.Join("|", m.BodyParameters));
		Check.Equal("sent only after the cancellation was committed", "Cancelled", statusSeenAtSend ?? "(not sent)");

		var row = (await fx.Rows()).Single();
		Check.Equal("row type", GuestHouseWhatsAppNotificationType.CancellationNotice, row.NotificationType);
		Check.Equal("row Sent with message id", GuestHouseWhatsAppNotificationStatus.Sent, row.Status);

		// Same cancellation requested again: idempotent, no second alert.
		var again = await c.RequestCancellation(b.Id, new CreateCancellationRequest { Reason = "Plan changed" });
		Check.Equal("repeat request is AlreadyRequested (200)", 200, Status(again));
		Check.Equal("repeat request sends nothing more", 1, fx.Meta.Sent.Count);

		// Refund workflow is untouched: nothing was marked completed because of the notification.
		var refunds = await fx.Db.Set<GuestHouseBookingRefund>().AsNoTracking().CountAsync();
		Check.Equal("no refund record created for an unpaid booking (workflow unchanged)", 0, refunds);
	}

	private static Task TirupathiCancellation() => CancellationAlert(1, "room_cancellation_tirupathi", "BK1001");
	private static Task TNagarCancellation() => CancellationAlert(2, "room_cancellation_tnagar", "BK1002");

	// ---- 6 ----------------------------------------------------------------------------------------

	private static async Task DuplicatesSendOnce()
	{
		using var fx = new Fx();
		var b = await fx.SeedBookingAsync(1, GuestHouseBookingStatus.Confirmed, "BK-DUP");
		for (var i = 0; i < 4; i++) await fx.Notifier.NotifyBookingConfirmedAsync(b.Id);
		Check.Equal("four calls, one message", 1, fx.Meta.Sent.Count);
		Check.Equal("one row", 1, (await fx.Rows()).Count);

		// A claim already held by another request (Sending) blocks a second sender.
		var b2 = await fx.SeedBookingAsync(1, GuestHouseBookingStatus.Confirmed, "BK-CLAIMED");
		fx.Db.GuestHouseWhatsAppNotifications.Add(new GuestHouseWhatsAppNotification
		{
			GuestHouseBookingId = b2.Id, NotificationType = GuestHouseWhatsAppNotificationType.BookingConfirmation, Status = GuestHouseWhatsAppNotificationStatus.Sending
		});
		await fx.Db.SaveChangesAsync();
		await fx.Notifier.NotifyBookingConfirmedAsync(b2.Id);
		Check.Equal("an existing claim blocks a second sender", 1, fx.Meta.Sent.Count);

	}

	// ---- 7 ----------------------------------------------------------------------------------------

	private static async Task FailuresAreHarmless()
	{
		using var fx = new Fx();
		fx.Meta.Result = WhatsAppMessageResponse.Fail("Recipient not in allowed list", 400, 131030, "TRACE1");
		var c = fx.Booking();
		var res = await c.CreateBooking(Req(1, 1, GuestHousePaymentMethod.PayAfterStay));
		Check.Equal("booking still succeeds when Meta rejects the message", 200, Status(res));
		Check.Equal("booking stays Confirmed", GuestHouseBookingStatus.Confirmed, (await fx.Db.GuestHouseBookings.AsNoTracking().SingleAsync()).BookingStatus);
		var row = (await fx.Rows()).Single();
		Check.Equal("row is Failed", GuestHouseWhatsAppNotificationStatus.Failed, row.Status);
		Check.Equal("Meta error code recorded", 131030, row.ErrorCode ?? 0);
		Check.That("error text recorded", (row.ErrorMessage ?? "").Contains("not in allowed list"));
		Check.Equal("no message id", true, row.MessageId == null);

		// Transport exception.
		using var fx2 = new Fx();
		fx2.Meta.Throw = true;
		var b = await fx2.SeedBookingAsync(1, GuestHouseBookingStatus.Confirmed, "BK-THROW", method: GuestHousePaymentMethod.PayAfterStay);
		var cancel = await fx2.Booking().RequestCancellation(b.Id, new CreateCancellationRequest { Reason = "x" });
		Check.Equal("cancellation still succeeds when the send throws", 200, Status(cancel));
		Check.Equal("booking Cancelled", GuestHouseBookingStatus.Cancelled, (await fx2.Db.GuestHouseBookings.AsNoTracking().SingleAsync()).BookingStatus);
		Check.Equal("row Failed (retry possible)", GuestHouseWhatsAppNotificationStatus.Failed, (await fx2.Rows()).Single().Status);

		// A failure in the notification store itself must not surface either.
		using var fx3 = new Fx();
		var b3 = await fx3.SeedBookingAsync(1, GuestHouseBookingStatus.Confirmed, "BK-DB");
		fx3.Db.Dispose();
		await fx3.Notifier.NotifyBookingConfirmedAsync(b3.Id);
		Check.That("a database failure inside the notifier never throws", true);
	}

	// ---- 8 ----------------------------------------------------------------------------------------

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

	private static WhatsAppService RealService(OneClientFactory http, string apiVersion) =>
		new(http, new Monitor<WhatsAppOptions>(new WhatsAppOptions { AccessToken = "SECRET-TOKEN", PhoneNumberId = "123", ApiVersion = apiVersion }), NullLogger<WhatsAppService>.Instance);

	private static async Task RealServiceFailures()
	{
		var http = new OneClientFactory();
		using var fx = new Fx(sender: RealService(http, "v99.0"));
		var bad = await fx.SeedBookingAsync(1, GuestHouseBookingStatus.Confirmed, "BK-BADNUM", phone: "not a number");
		await fx.Notifier.NotifyBookingConfirmedAsync(bad.Id);
		var row = (await fx.Rows()).Single();
		Check.Equal("invalid recipient: row Failed", GuestHouseWhatsAppNotificationStatus.Failed, row.Status);
		Check.That("invalid recipient reason recorded", (row.ErrorMessage ?? "").Contains("invalid", StringComparison.OrdinalIgnoreCase));
		Check.Equal("invalid recipient: Meta never called", 0, http.Handler.Calls);

		var good = await fx.SeedBookingAsync(1, GuestHouseBookingStatus.Confirmed, "BK-GOODNUM", phone: "+91 98765-43210");
		await fx.Notifier.NotifyBookingConfirmedAsync(good.Id);
		var goodRow = (await fx.Rows()).Single(r => r.GuestHouseBookingId == good.Id);
		Check.Equal("valid recipient via the real service: Sent", GuestHouseWhatsAppNotificationStatus.Sent, goodRow.Status);
		Check.Equal("real service message id recorded", "wamid.REAL", goodRow.MessageId);

		// WhatsApp:ApiVersion not configured -> the real service refuses; booking untouched.
		var http2 = new OneClientFactory();
		using var fx2 = new Fx(sender: RealService(http2, ""));
		var b = await fx2.SeedBookingAsync(1, GuestHouseBookingStatus.Confirmed, "BK-NOAPI");
		await fx2.Notifier.NotifyBookingConfirmedAsync(b.Id);
		var r2 = (await fx2.Rows()).Single();
		Check.Equal("ApiVersion missing: row Failed", GuestHouseWhatsAppNotificationStatus.Failed, r2.Status);
		Check.That("reason says not configured, no token in it", (r2.ErrorMessage ?? "").Contains("not configured") && !(r2.ErrorMessage ?? "").Contains("SECRET-TOKEN"));
		Check.Equal("ApiVersion missing: no HTTP call", 0, http2.Handler.Calls);
		Check.Equal("booking still Confirmed", GuestHouseBookingStatus.Confirmed, (await fx2.Db.GuestHouseBookings.AsNoTracking().SingleAsync()).BookingStatus);
	}

	// ---- 9 ----------------------------------------------------------------------------------------

	private static async Task MissingConfiguration()
	{
		var noLanguage = FullOptions();
		noLanguage.BookingConfirmation.LanguageCode = "";
		using var fx = new Fx(noLanguage);
		var b = await fx.SeedBookingAsync(1, GuestHouseBookingStatus.Confirmed, "BK-NOLANG");
		await fx.Notifier.NotifyBookingConfirmedAsync(b.Id);
		Check.Equal("no language code: nothing sent", 0, fx.Meta.Sent.Count);
		Check.Equal("no language code: no claim row (a later fix can still send)", 0, (await fx.Rows()).Count);

		// No guest phone on the booking: nobody to message - skipped, the cancellation itself is unaffected.
		using var fx2 = new Fx();
		var b2 = await fx2.SeedBookingAsync(1, GuestHouseBookingStatus.Confirmed, "BK-NOPHONE", phone: "", method: GuestHousePaymentMethod.PayAfterStay);
		var cancel = await fx2.Booking().RequestCancellation(b2.Id, new CreateCancellationRequest { Reason = "x" });
		Check.Equal("no guest phone: cancellation still succeeds", 200, Status(cancel));
		Check.Equal("no guest phone: booking is Cancelled", GuestHouseBookingStatus.Cancelled, (await fx2.Db.GuestHouseBookings.AsNoTracking().SingleAsync(x => x.Id == b2.Id)).BookingStatus);
		Check.Equal("no guest phone: nothing sent", 0, fx2.Meta.Sent.Count);
		Check.Equal("no guest phone: no notification row", 0, (await fx2.Rows()).Count);

		var noTn = FullOptions();
		noTn.CancellationTNagar.LanguageCode = "";
		using var fx3 = new Fx(noTn);
		var b3 = await fx3.SeedBookingAsync(2, GuestHouseBookingStatus.Confirmed, "BK-NOTN", method: GuestHousePaymentMethod.PayAfterStay);
		await fx3.Booking().RequestCancellation(b3.Id, new CreateCancellationRequest { Reason = "x" });
		Check.Equal("T-Nagar template language missing: nothing sent", 0, fx3.Meta.Sent.Count);

		var off = FullOptions();
		off.Enabled = false;
		using var fx4 = new Fx(off);
		var b4 = await fx4.SeedBookingAsync(1, GuestHouseBookingStatus.Confirmed, "BK-OFF");
		await fx4.Notifier.NotifyBookingConfirmedAsync(b4.Id);
		Check.Equal("Enabled=false: nothing sent", 0, fx4.Meta.Sent.Count);

		using var fx5 = new Fx();
		var other = await fx5.SeedBookingAsync(3, GuestHouseBookingStatus.Confirmed, "BK-OTHER", method: GuestHousePaymentMethod.PayAfterStay);
		await fx5.Booking().RequestCancellation(other.Id, new CreateCancellationRequest { Reason = "x" });
		Check.Equal("a guest house that is neither Tirupathi nor T-Nagar sends no cancellation message", 0, fx5.Meta.Sent.Count);
	}

	// ---- 9b ---------------------------------------------------------------------------------------

	private static async Task AdminApprovalSendsNothing()
	{
		using var fx = new Fx();
		var b = await fx.SeedBookingAsync(1, GuestHouseBookingStatus.Confirmed, "BK-LEGACY", phone: GuestPhone, method: GuestHousePaymentMethod.PayAfterStay);
		var request = new GuestHouseBookingCancellation { GuestHouseBookingId = b.Id, ApprovalStatus = GuestHouseCancellationApprovalStatus.PendingApproval, CancellationReference = "C-LEGACY", CancelledAt = DateTime.Now };
		fx.Db.Set<GuestHouseBookingCancellation>().Add(request);
		await fx.Db.SaveChangesAsync();

		// InMemory cannot run the conditional UPDATE the approval uses, so the call may answer 500 here; either way
		// the approval path must not have sent anything.
		try { await fx.FrontOffice().ApproveCancellation(request.Id); } catch { }
		Check.Equal("admin approval sends no WhatsApp message", 0, fx.Meta.Sent.Count);
		Check.Equal("admin approval leaves no notification row", 0, (await fx.Rows()).Count);

		var front = File.ReadAllText(Path.Combine(FindRepoRoot(), "SpicAPI/Controllers/GuestHouseFrontOfficeController.cs"));
		var start = front.IndexOf("public async Task<IActionResult> ApproveCancellation(", StringComparison.Ordinal);
		var end = front.IndexOf("public async Task<IActionResult> RejectCancellation(", start, StringComparison.Ordinal);
		Check.That("ApproveCancellation contains no notifier call", start > 0 && end > start && !front.Substring(start, end - start).Contains("Notify"));
	}

	// ---- 10 ---------------------------------------------------------------------------------------

	private static async Task RefusesWrongStates()
	{
		using var fx = new Fx();
		var pending = await fx.SeedBookingAsync(1, GuestHouseBookingStatus.PendingPayment, "BK-PEND");
		await fx.Notifier.NotifyBookingConfirmedAsync(pending.Id);
		Check.Equal("PendingPayment booking: no confirmation", 0, fx.Meta.Sent.Count);

		var confirmed = await fx.SeedBookingAsync(1, GuestHouseBookingStatus.Confirmed, "BK-CONF");
		await fx.Notifier.NotifyBookingCancelledAsync(confirmed.Id);
		Check.Equal("Confirmed (not cancelled) booking: no cancellation alert", 0, fx.Meta.Sent.Count);

		// A legacy cancellation REQUEST awaiting Admin approval is not a successful cancellation.
		var requested = await fx.SeedBookingAsync(1, GuestHouseBookingStatus.Cancelled, "BK-REQ");
		fx.Db.Set<GuestHouseBookingCancellation>().Add(new GuestHouseBookingCancellation { GuestHouseBookingId = requested.Id, ApprovalStatus = GuestHouseCancellationApprovalStatus.Rejected, CancellationReference = "C1" });
		await fx.Db.SaveChangesAsync();
		await fx.Notifier.NotifyBookingCancelledAsync(requested.Id);
		Check.Equal("rejected cancellation: no alert", 0, fx.Meta.Sent.Count);

		await fx.Notifier.NotifyBookingConfirmedAsync(999999);
		Check.Equal("unknown booking: no message, no exception", 0, fx.Meta.Sent.Count);
	}

	// ---- 11 ---------------------------------------------------------------------------------------

	private static Task Wiring()
	{
		var root = FindRepoRoot();
		string Read(string rel) => File.ReadAllText(Path.Combine(root, rel));
		var booking = Read("SpicAPI/Controllers/GuestHouseBookingController.cs");
		var notifier = Read("SpicAPI/Services/GuestHouseWhatsAppNotifier.cs");
		var program = Read("SpicAPI/Program.cs");
		var settings = Read("SpicAPI/appsettings.json");

		Check.That("notifier uses SendTemplateAsync and never SendTextAsync", notifier.Contains("SendTemplateAsync") && !notifier.Contains("SendTextAsync"));
		Check.That("notifier registered in DI", program.Contains("IGuestHouseWhatsAppNotifier") && program.Contains("GuestHouseWhatsAppOptions"));
		Check.That("the three registered template names are configured", settings.Contains("room_booking_confirmation") && settings.Contains("room_cancellation_tirupathi") && settings.Contains("room_cancellation_tnagar"));

		// The confirmation call sits after the commit in CreateBooking and in VerifyPayment, the cancellation call after the commit in RequestCancellation.
		int Idx(string s, int from = 0) => booking.IndexOf(s, from, StringComparison.Ordinal);
		var create = Idx("public async Task<IActionResult> CreateBooking(");
		var createCommit = Idx("await transaction.CommitAsync();", create);
		var createNotify = Idx("NotifyBookingConfirmedAsync", create);
		Check.That("CreateBooking: confirmation is sent after the commit", createCommit > 0 && createNotify > createCommit);
		var verify = Idx("public async Task<IActionResult> VerifyPayment(");
		var cancelledBranch = Idx("if (booking.BookingStatus == GuestHouseBookingStatus.Cancelled)", verify);
		var verifyNotify = Idx("NotifyBookingConfirmedAsync", verify);
		var lastCommit = booking.LastIndexOf("await transaction.CommitAsync();", verifyNotify, StringComparison.Ordinal);
		Check.That("VerifyPayment: confirmation is after the final commit and after the cancelled-booking branch", lastCommit > cancelledBranch && verifyNotify > lastCommit);
		var cancel = Idx("public async Task<IActionResult> RequestCancellation(");
		var cancelCommit = Idx("await tx.CommitAsync();", cancel);
		var cancelNotify = Idx("NotifyBookingCancelledAsync", cancel);
		Check.That("RequestCancellation: alert is sent after the commit", cancelCommit > 0 && cancelNotify > cancelCommit);
		var front = Read("SpicAPI/Controllers/GuestHouseFrontOfficeController.cs");
		var co = front.IndexOf("public async Task<IActionResult> CheckOut(", StringComparison.Ordinal);
		var coCommit = front.IndexOf("await transaction.CommitAsync();", co, StringComparison.Ordinal);
		var coNotify = front.IndexOf("NotifyCheckedOutAsync", co, StringComparison.Ordinal);
		var checkIn = front.IndexOf("public async Task<IActionResult> CheckIn(", StringComparison.Ordinal);
		var checkInCommit = front.IndexOf("await transaction.CommitAsync();", checkIn, StringComparison.Ordinal);
		var checkInNotify = front.IndexOf("NotifyCheckedInAsync", checkIn, StringComparison.Ordinal);
		Check.That("CheckOut: checkout message is sent after the commit", coCommit > 0 && coNotify > coCommit);
		Check.That("CheckIn: welcome message is sent after the commit", checkInCommit > 0 && checkInNotify > checkInCommit && checkInNotify < co);
		Check.That("checkout_room is configured", settings.Contains("checkout_room"));
		Check.That("checkin_welcome is configured", settings.Contains("checkin_welcome"));
		return Task.CompletedTask;
	}

	// ---- 13 ---------------------------------------------------------------------------------------
	// SDWA corrections #4: Check-In now sends its own "checkin_welcome" message (previously sent nothing).

	private static async Task CheckInSendsWelcomeMessage()
	{
		using var fx = new Fx();
		var res = await fx.Booking().CreateBooking(Req(1, 1, GuestHousePaymentMethod.PayAfterStay));
		var id = ((BookingResultDto)((ObjectResult)res).Value!).BookingId;
		Check.Equal("confirmation sent once at booking time", 1, Confirmations(fx).Count());

		// Check-In is only allowed on the booking's own date: move the (already confirmed) test booking to today.
		var stay = await fx.Db.GuestHouseBookings.SingleAsync(b => b.Id == id);
		stay.CheckInDate = DateTime.Today;
		stay.CheckOutDate = DateTime.Today.AddDays(2);
		await fx.Db.SaveChangesAsync();
		var c = fx.FrontOffice();
		var checkIn = await c.CheckIn(new CheckInRequest { BookingId = id, SelectedRoomNumbers = new List<string> { "101" } });
		Check.Equal("check-in succeeded", 200, Status(checkIn));
		Check.Equal("booking is CheckedIn", GuestHouseBookingStatus.CheckedIn, (await fx.Db.GuestHouseBookings.AsNoTracking().SingleAsync(b => b.Id == id)).BookingStatus);
		Check.Equal("exactly two messages total: confirmation then welcome", 2, fx.Meta.Sent.Count);
		var welcome = fx.Meta.Sent[1];
		Check.Equal("second message template is checkin_welcome", "checkin_welcome", welcome.TemplateName);
		Check.Equal("still two distinct notification rows", 2, (await fx.Rows()).Count);

		// Repeated check-in-style calls to the notifier: no duplicate welcome message.
		await fx.Notifier.NotifyCheckedInAsync(id);
		await fx.Notifier.NotifyCheckedInAsync(id);
		Check.Equal("still two messages: a CheckedIn booking never re-sends the welcome", 2, fx.Meta.Sent.Count);

		await fx.Notifier.NotifyBookingConfirmedAsync(id);
		Check.Equal("a CheckedIn booking never re-sends the confirmation either", 2, fx.Meta.Sent.Count);
	}

	// ---- 12 ---------------------------------------------------------------------------------------

	private static async Task CheckOutNotification()
	{
		using var fx = new Fx();
		var b = await fx.SeedBookingAsync(1, GuestHouseBookingStatus.CheckedIn, "BK-OUT", phone: "98765 43210", guest: "Rajesh", method: GuestHousePaymentMethod.PayAfterStay);
		b = await fx.Db.GuestHouseBookings.Include(x => x.Payments).SingleAsync(x => x.Id == b.Id);
		b.PaymentStatus = GuestHousePaymentStatus.Paid;
		b.Payments.First().PaymentStatus = GuestHousePaymentStatus.Paid;
		await fx.Db.SaveChangesAsync();
		var c = fx.FrontOffice();

		// Check-In style call: refused states and Check-In itself send nothing.
		string? statusSeenAtSend = null;
		fx.Meta.OnSend = async () => statusSeenAtSend = (await fx.Db.GuestHouseBookings.AsNoTracking().SingleAsync(x => x.Id == b.Id)).BookingStatus.ToString();
		await fx.Notifier.NotifyCheckedOutAsync(b.Id);
		Check.Equal("notifier refuses a booking that is still CheckedIn", 0, fx.Meta.Sent.Count);

		var res = await c.CheckOut(new CheckOutRequest { BookingId = b.Id });
		Check.Equal("check-out succeeded", 200, Status(res));
		Check.Equal("booking Completed", GuestHouseBookingStatus.Completed, (await fx.Db.GuestHouseBookings.AsNoTracking().SingleAsync(x => x.Id == b.Id)).BookingStatus);
		Check.Equal("exactly one message", 1, fx.Meta.Sent.Count);
		var m = fx.Meta.Sent[0];
		Check.Equal("template is checkout_room", "checkout_room", m.TemplateName);
		Check.Equal("language from configuration", "en", m.LanguageCode);
		Check.Equal("recipient is the guest PhoneNumber", "98765 43210", m.To);
		Check.That("exactly one parameter: the guest name", m.BodyParameters.SequenceEqual(new[] { "Rajesh" }), string.Join("|", m.BodyParameters));
		Check.Equal("sent only after Completed was committed", "Completed", statusSeenAtSend ?? "(not sent)");
		var row = (await fx.Rows()).Single();
		Check.Equal("distinct notification type", GuestHouseWhatsAppNotificationType.CheckOutThankYou, row.NotificationType);
		Check.Equal("row Sent with message id", "wamid.TEST", row.MessageId);

		// Repeated check-out request and repeated notifier calls: no duplicate.
		Check.Equal("repeat check-out rejected", 400, Status(await c.CheckOut(new CheckOutRequest { BookingId = b.Id })));
		await fx.Notifier.NotifyCheckedOutAsync(b.Id);
		await fx.Notifier.NotifyCheckedOutAsync(b.Id);
		Check.Equal("still one message", 1, fx.Meta.Sent.Count);

		// Independent of the other notification types for the same booking.
		await fx.Notifier.NotifyBookingConfirmedAsync(b.Id);
		Check.Equal("booking confirmation refused for a Completed booking (independent, unaffected)", 1, fx.Meta.Sent.Count);

		// WhatsApp failure does not fail the check-out.
		using var fx2 = new Fx();
		fx2.Meta.Result = WhatsAppMessageResponse.Fail("down", 500, 1, "T");
		var b2 = await fx2.SeedBookingAsync(1, GuestHouseBookingStatus.CheckedIn, "BK-OUT2", method: GuestHousePaymentMethod.PayAfterStay);
		b2 = await fx2.Db.GuestHouseBookings.Include(x => x.Payments).SingleAsync(x => x.Id == b2.Id);
		b2.PaymentStatus = GuestHousePaymentStatus.Paid; b2.Payments.First().PaymentStatus = GuestHousePaymentStatus.Paid;
		await fx2.Db.SaveChangesAsync();
		Check.Equal("check-out succeeds although Meta fails", 200, Status(await fx2.FrontOffice().CheckOut(new CheckOutRequest { BookingId = b2.Id })));
		Check.Equal("booking Completed", GuestHouseBookingStatus.Completed, (await fx2.Db.GuestHouseBookings.AsNoTracking().SingleAsync(x => x.Id == b2.Id)).BookingStatus);
		Check.Equal("row Failed", GuestHouseWhatsAppNotificationStatus.Failed, (await fx2.Rows()).Single().Status);

		// Unpaid check-out is refused: no message.
		using var fx3 = new Fx();
		var b3 = await fx3.SeedBookingAsync(1, GuestHouseBookingStatus.CheckedIn, "BK-OUT3", method: GuestHousePaymentMethod.PayAfterStay);
		Check.Equal("unpaid check-out refused", 400, Status(await fx3.FrontOffice().CheckOut(new CheckOutRequest { BookingId = b3.Id })));
		Check.Equal("no message for a refused check-out", 0, fx3.Meta.Sent.Count);

		// Missing template language: skipped, no row.
		var o = FullOptions(); o.CheckOutRoom.LanguageCode = "";
		using var fx4 = new Fx(o);
		var b4 = await fx4.SeedBookingAsync(1, GuestHouseBookingStatus.Completed, "BK-OUT4");
		await fx4.Notifier.NotifyCheckedOutAsync(b4.Id);
		Check.Equal("no language code: nothing sent, no claim row", 0, fx4.Meta.Sent.Count + (await fx4.Rows()).Count);
	}

	// ---- 14 ---------------------------------------------------------------------------------------

	private static async Task CheckOutReminderNotification()
	{
		using var fx = new Fx();
		var b = await fx.SeedBookingAsync(1, GuestHouseBookingStatus.CheckedIn, "BK-REM", phone: "98765 43210", guest: "Rajesh", method: GuestHousePaymentMethod.PayAfterStay);

		await fx.Notifier.NotifyCheckOutReminderAsync(b.Id);
		Check.Equal("exactly one reminder message", 1, fx.Meta.Sent.Count);
		var m = fx.Meta.Sent[0];
		Check.Equal("template is checkout_reminder", "checkout_reminder", m.TemplateName);
		Check.Equal("recipient is the guest PhoneNumber", "98765 43210", m.To);
		Check.That("exactly one parameter: the guest name", m.BodyParameters.SequenceEqual(new[] { "Rajesh" }));
		var row = (await fx.Rows()).Single();
		Check.Equal("distinct notification type", GuestHouseWhatsAppNotificationType.CheckOutReminder, row.NotificationType);
		Check.Equal("row Sent", GuestHouseWhatsAppNotificationStatus.Sent, row.Status);

		// Claim-once: repeated calls (as the sweep's own re-offering does every tick) send nothing more.
		await fx.Notifier.NotifyCheckOutReminderAsync(b.Id);
		await fx.Notifier.NotifyCheckOutReminderAsync(b.Id);
		Check.Equal("still exactly one reminder: claim-once holds across repeated sweep ticks", 1, fx.Meta.Sent.Count);
		Check.Equal("still exactly one notification row", 1, (await fx.Rows()).Count);

		// Never for a booking that is not actually CheckedIn (already checked out, or cancelled, or
		// still only Confirmed) - the notifier re-checks the committed status itself.
		using var fx2 = new Fx();
		var completed = await fx2.SeedBookingAsync(1, GuestHouseBookingStatus.Completed, "BK-REM-DONE", method: GuestHousePaymentMethod.PayAfterStay);
		await fx2.Notifier.NotifyCheckOutReminderAsync(completed.Id);
		Check.Equal("no reminder for an already Completed (checked-out) booking", 0, fx2.Meta.Sent.Count);
		Check.Equal("no claim row left behind either", 0, (await fx2.Rows()).Count);

		using var fx3 = new Fx();
		var cancelled = await fx3.SeedBookingAsync(1, GuestHouseBookingStatus.Cancelled, "BK-REM-CANC", method: GuestHousePaymentMethod.PayAfterStay);
		await fx3.Notifier.NotifyCheckOutReminderAsync(cancelled.Id);
		Check.Equal("no reminder for a Cancelled booking", 0, fx3.Meta.Sent.Count);

		using var fx4 = new Fx();
		var confirmedOnly = await fx4.SeedBookingAsync(1, GuestHouseBookingStatus.Confirmed, "BK-REM-NOTYET", method: GuestHousePaymentMethod.PayAfterStay);
		await fx4.Notifier.NotifyCheckOutReminderAsync(confirmedOnly.Id);
		Check.Equal("no reminder for a booking that has not even checked in yet", 0, fx4.Meta.Sent.Count);

		// Unconfigured template (production default: blank LanguageCode until Meta-approved) is skipped,
		// never guessed, and claims no row (so a later configuration change can still send it).
		var unconfigured = FullOptions();
		unconfigured.CheckOutReminder.LanguageCode = "";
		using var fx5 = new Fx(unconfigured);
		var b5 = await fx5.SeedBookingAsync(1, GuestHouseBookingStatus.CheckedIn, "BK-REM-NOLANG", method: GuestHousePaymentMethod.PayAfterStay);
		await fx5.Notifier.NotifyCheckOutReminderAsync(b5.Id);
		Check.Equal("unconfigured template: nothing sent, no claim row", 0, fx5.Meta.Sent.Count + (await fx5.Rows()).Count);

		// Enabled=false (master switch): skipped entirely, same as every other Guest House notification.
		var off = FullOptions(); off.Enabled = false;
		using var fx6 = new Fx(off);
		var b6 = await fx6.SeedBookingAsync(1, GuestHouseBookingStatus.CheckedIn, "BK-REM-OFF", method: GuestHousePaymentMethod.PayAfterStay);
		await fx6.Notifier.NotifyCheckOutReminderAsync(b6.Id);
		Check.Equal("Enabled=false: nothing sent", 0, fx6.Meta.Sent.Count);
	}

	// ---- 15 ---------------------------------------------------------------------------------------

	private static Task CheckOutReminderSweepEligibility()
	{
		var now = new DateTime(2027, 6, 1, 15, 0, 0); // 15:00 reference instant

		Check.That("CheckedIn, checkout in 1h (within the 2h window) is eligible",
			SpicAPI.Services.GuestHouseCheckOutReminderSweepService.IsEligible(
				GuestHouseBookingStatus.CheckedIn, now.Date, new TimeSpan(16, 0, 0), now));

		Check.That("CheckedIn, checkout in exactly 2h (boundary) is eligible",
			SpicAPI.Services.GuestHouseCheckOutReminderSweepService.IsEligible(
				GuestHouseBookingStatus.CheckedIn, now.Date, new TimeSpan(17, 0, 0), now));

		Check.That("CheckedIn, checkout in 2h01m (just past the window) is NOT yet eligible",
			!SpicAPI.Services.GuestHouseCheckOutReminderSweepService.IsEligible(
				GuestHouseBookingStatus.CheckedIn, now.Date, new TimeSpan(17, 1, 0), now));

		Check.That("CheckedIn, checkout 1 minute ago (overdue) is NOT eligible - never a misleading upcoming-checkout reminder",
			!SpicAPI.Services.GuestHouseCheckOutReminderSweepService.IsEligible(
				GuestHouseBookingStatus.CheckedIn, now.Date, new TimeSpan(14, 59, 0), now));

		Check.That("CheckedIn, checkout exactly now (remaining = 0) is NOT eligible - remaining must be strictly > 0",
			!SpicAPI.Services.GuestHouseCheckOutReminderSweepService.IsEligible(
				GuestHouseBookingStatus.CheckedIn, now.Date, new TimeSpan(15, 0, 0), now));

		Check.That("Confirmed (not yet checked in) with the same in-window time is NOT eligible",
			!SpicAPI.Services.GuestHouseCheckOutReminderSweepService.IsEligible(
				GuestHouseBookingStatus.Confirmed, now.Date, new TimeSpan(16, 0, 0), now));

		Check.That("Completed (already checked out) is NOT eligible", !SpicAPI.Services.GuestHouseCheckOutReminderSweepService.IsEligible(
			GuestHouseBookingStatus.Completed, now.Date, new TimeSpan(16, 0, 0), now));

		Check.That("Cancelled is NOT eligible", !SpicAPI.Services.GuestHouseCheckOutReminderSweepService.IsEligible(
			GuestHouseBookingStatus.Cancelled, now.Date, new TimeSpan(16, 0, 0), now));

		Check.That("no check-out date at all is NOT eligible (never guessed)", !SpicAPI.Services.GuestHouseCheckOutReminderSweepService.IsEligible(
			GuestHouseBookingStatus.CheckedIn, null, new TimeSpan(16, 0, 0), now));

		return Task.CompletedTask;
	}

	// ---- 16 ---------------------------------------------------------------------------------------

	private static async Task ConsentOptOutAndTestRecipientSafeguards()
	{
		// 1. Booking without explicit consent never sends even when a phone number is present.
		using var fx = new Fx();
		var req = Req(1, 1, GuestHousePaymentMethod.PayAfterStay);
		req.WhatsAppConsentGiven = false;
		var res = await fx.Booking().CreateBooking(req);
		Check.Equal("booking without consent still succeeds", 200, Status(res));
		var id = ((BookingResultDto)((ObjectResult)res).Value!).BookingId;
		Check.Equal("no confirmation sent without consent", 0, fx.Meta.Sent.Count);

		var booking = await fx.Db.GuestHouseBookings.SingleAsync(b => b.Id == id);
		booking.BookingStatus = GuestHouseBookingStatus.CheckedIn;
		await fx.Db.SaveChangesAsync();
		await fx.Notifier.NotifyCheckedInAsync(id);
		await fx.Notifier.NotifyCheckOutReminderAsync(id);
		Check.Equal("no welcome or reminder sent without consent", 0, fx.Meta.Sent.Count);

		// 2. Opt-out / withdrawal stops future notifications.
		using var fx2 = new Fx();
		var b2 = await fx2.SeedBookingAsync(1, GuestHouseBookingStatus.CheckedIn, "BK-OPTOUT", phone: "98765 43210");
		var optOut = await fx2.Booking().WithdrawWhatsAppConsent(b2.Id);
		Check.Equal("opt-out succeeds", 200, Status(optOut));
		await fx2.Notifier.NotifyCheckOutReminderAsync(b2.Id);
		Check.Equal("opted-out booking receives no reminder", 0, fx2.Meta.Sent.Count);

		// 3. Non-Production outbound safeguards in WhatsAppService.
		var httpCalls = 0;
		var handler = new CountingHttpHandler(() => httpCalls++);
		var factory = new SingleHttpClientFactory(new HttpClient(handler));

		var devDisabled = new WhatsAppOptions
		{
			AccessToken = "test-token", PhoneNumberId = "123", ApiVersion = "v25.0",
			EnvironmentName = "Development", AllowSendingInNonProduction = false,
			AllowedTestRecipients = new List<string> { "9876543210" }
		};
		var svcDisabled = new WhatsAppService(factory, new Monitor<WhatsAppOptions>(devDisabled), NullLogger<WhatsAppService>.Instance);
		var r1 = await svcDisabled.SendTemplateAsync(new WhatsAppTemplateMessageRequest { To = "9876543210", TemplateName = "checkout_room", LanguageCode = "en" });
		Check.That("Development disabled by default blocks send", !r1.Success && httpCalls == 0);

		var devAllowlist = new WhatsAppOptions
		{
			AccessToken = "test-token", PhoneNumberId = "123", ApiVersion = "v25.0",
			EnvironmentName = "Development", AllowSendingInNonProduction = true,
			AllowedTestRecipients = new List<string> { "9876543210" }
		};
		var svcAllowlist = new WhatsAppService(factory, new Monitor<WhatsAppOptions>(devAllowlist), NullLogger<WhatsAppService>.Instance);
		var rBlocked = await svcAllowlist.SendTemplateAsync(new WhatsAppTemplateMessageRequest { To = "9999999999", TemplateName = "checkout_room", LanguageCode = "en" });
		Check.That("non-allowlisted recipient blocked in Development", !rBlocked.Success && httpCalls == 0);

		var rAllowed = await svcAllowlist.SendTemplateAsync(new WhatsAppTemplateMessageRequest { To = "98765 43210", TemplateName = "checkout_room", LanguageCode = "en" });
		Check.That("allowlisted test recipient allowed in Development", rAllowed.Success && httpCalls == 1);

		// 4. Default configuration flags remain safe / disabled.
		var defGhOpts = new GuestHouseWhatsAppOptions();
		Check.That("CheckOutReminderSweepEnabled defaults to false", !defGhOpts.CheckOutReminderSweepEnabled);
		Check.That("CheckInWelcome and CheckOutReminder LanguageCode default to empty",
			string.IsNullOrEmpty(defGhOpts.CheckInWelcome.LanguageCode) && string.IsNullOrEmpty(defGhOpts.CheckOutReminder.LanguageCode));
		var defWaOpts = new WhatsAppOptions();
		Check.That("AllowSendingInNonProduction defaults to false", !defWaOpts.AllowSendingInNonProduction);
	}

	private sealed class CountingHttpHandler(Action onSend) : HttpMessageHandler
	{
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			onSend();
			return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
			{
				Content = new StringContent("{\"messages\":[{\"id\":\"wamid.TEST\"}]}")
			});
		}
	}

	private sealed class SingleHttpClientFactory(HttpClient client) : IHttpClientFactory
	{
		public HttpClient CreateClient(string name) => client;
	}

	private static string FindRepoRoot()
	{
		var dir = new DirectoryInfo(AppContext.BaseDirectory);
		while (dir != null && !File.Exists(Path.Combine(dir.FullName, "SpicOne.sln"))) dir = dir.Parent;
		return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
	}
}
