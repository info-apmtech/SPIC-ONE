using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Spic.Infrastructure.Data;
using SPIC.Core.Entities;

namespace SpicAPI.Services
{
	/// <summary>
	/// Periodic sweep for the Check-Out customer reminder (SDWA "Front Office Sorting, Checkout Alerts,
	/// Notifications and Detailed Exports" ticket, item 3): every <see cref="Interval"/>, finds every
	/// still-CheckedIn booking whose scheduled Check-Out is strictly in the future and within 2 hours
	/// (see <see cref="IsEligible"/>) and asks <see cref="IGuestHouseWhatsAppNotifier"/> to send the
	/// reminder. An already-overdue booking (scheduled Check-Out in the past) is deliberately EXCLUDED -
	/// "checkout_reminder" is an upcoming-checkout message, and sending it once the window has already
	/// passed would misleadingly tell an overdue guest their checkout is still coming up. Idempotency is
	/// NOT reimplemented here - every tick simply re-offers every eligible booking to
	/// <see cref="IGuestHouseWhatsAppNotifier.NotifyCheckOutReminderAsync"/>, which claims the unique
	/// (booking, CheckOutReminder) row before ever sending, exactly like every other Guest House WhatsApp
	/// notification; a booking that already has a Sent/Sending row for this type is a guaranteed no-op
	/// here, so re-offering it on every tick is always safe and self-healing (a missed tick, an app
	/// restart, or a slow send are never a reason for a second message).
	///
	/// IMPORTANT - NOT ACTIVATED: this class is intentionally NOT registered with
	/// `builder.Services.AddHostedService(...)` in Program.cs. Per the ticket's explicit instruction
	/// ("Do not deploy or activate reminder notifications without my approval"), the sweep never runs
	/// until that one line is added - and even then, the "checkout_reminder" template's LanguageCode is
	/// still deliberately left blank in appsettings.json (GuestHouseWhatsApp:CheckOutReminder), so no real
	/// WhatsApp message can go out until BOTH the hosted-service registration is added AND the template is
	/// approved in WhatsApp Manager and configured. See GuestHouseWhatsAppNotifier.NotifyCheckOutReminderAsync.
	/// </summary>
	public class GuestHouseCheckOutReminderSweepService : BackgroundService
	{
		private readonly IServiceScopeFactory _scopeFactory;
		private readonly ILogger<GuestHouseCheckOutReminderSweepService> _logger;
		private readonly IOptionsMonitor<GuestHouseWhatsAppOptions>? _options;

		private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(1);
		private static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);
		internal static readonly TimeSpan ReminderWindow = TimeSpan.FromHours(2);

		/// <summary>True only when the booking is still Checked-In AND its scheduled Check-Out is
		/// strictly in the future (remaining &gt; 0) AND within <see cref="ReminderWindow"/> (remaining
		/// &lt;= 2h). Exposed statically (internal, visible to the regression harness) so the eligibility
		/// rule itself can be unit-tested without spinning up the hosted service/DI scope.</summary>
		internal static bool IsEligible(GuestHouseBookingStatus status, DateTime? checkOutDate, TimeSpan? checkOutTime, DateTime nowIst)
		{
			if (status != GuestHouseBookingStatus.CheckedIn || !checkOutDate.HasValue) return false;
			var scheduled = checkOutDate.Value.Date.Add(checkOutTime ?? TimeSpan.Zero);
			var remaining = scheduled - nowIst;
			return remaining > TimeSpan.Zero && remaining <= ReminderWindow;
		}

		public GuestHouseCheckOutReminderSweepService(
			IServiceScopeFactory scopeFactory,
			ILogger<GuestHouseCheckOutReminderSweepService> logger,
			IOptionsMonitor<GuestHouseWhatsAppOptions>? options = null)
		{
			_scopeFactory = scopeFactory;
			_logger = logger;
			_options = options;
		}

		protected override async Task ExecuteAsync(CancellationToken stoppingToken)
		{
			try
			{
				await Task.Delay(StartupDelay, stoppingToken);
			}
			catch (TaskCanceledException)
			{
				return;
			}

			using var timer = new PeriodicTimer(Interval);
			do
			{
				try
				{
					await RunOnceAsync(stoppingToken);
				}
				catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
				{
					// Never let one bad sweep crash the host - try again on the next tick.
					_logger.LogError(ex, "Guest House Check-Out reminder sweep failed.");
				}
			}
			while (!stoppingToken.IsCancellationRequested
				&& await timer.WaitForNextTickAsync(stoppingToken));
		}

		private async Task RunOnceAsync(CancellationToken ct)
		{
			if (_options?.CurrentValue is { } opts &&
				(!opts.Enabled || !opts.CheckOutReminderSweepEnabled || string.IsNullOrWhiteSpace(opts.CheckOutReminder.LanguageCode)))
			{
				return;
			}

			using var scope = _scopeFactory.CreateScope();
			var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
			var notifier = scope.ServiceProvider.GetRequiredService<IGuestHouseWhatsAppNotifier>();

			var nowIst = GuestHouseRoomInventory.IndiaNow();

			// Still CheckedIn, with a scheduled check-out date/time. Never anything else: a Confirmed/
			// Completed/Cancelled booking cannot reach NotifyCheckOutReminderAsync's own re-check anyway,
			// but filtering here too keeps the candidate set (and the per-tick query cost) small. The
			// actual 0 < remaining <= 2h eligibility (IsEligible) is evaluated in memory below so it is
			// the exact same, independently testable rule either way.
			var candidates = await db.GuestHouseBookings
				.AsNoTracking()
				.Where(b => b.BookingStatus == GuestHouseBookingStatus.CheckedIn && b.CheckOutDate.HasValue)
				.Select(b => new { b.Id, b.CheckOutDate, b.CheckOutTime })
				.ToListAsync(ct);

			var eligibleIds = candidates
				.Where(b => IsEligible(GuestHouseBookingStatus.CheckedIn, b.CheckOutDate, b.CheckOutTime, nowIst))
				.Select(b => b.Id)
				.ToList();

			if (eligibleIds.Count == 0) return;

			foreach (var bookingId in eligibleIds)
			{
				ct.ThrowIfCancellationRequested();
				await notifier.NotifyCheckOutReminderAsync(bookingId);
			}

			_logger.LogInformation("Guest House Check-Out reminder sweep: offered {Count} eligible booking(s) (claim-once decides which actually send).", eligibleIds.Count);
		}
	}
}
