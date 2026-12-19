using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Spic.Infrastructure.Data;
using Spic.Infrastructure.Services.Payments;
using SpicAPI.Services;
using SPIC.Core.Entities;
using System.Data;
using System.Globalization;
using System.Security.Claims;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("SPIC.RegressionHarness")]

namespace SpicAPI.Controllers
{
	/// <summary>
	/// Front Office / Room Management for the Guest House booking system.
	///
	/// Built entirely on top of the existing Guest House booking data model:
	///   - GuestHouse / GuestHouseRoom (room types, each a display "room" row)
	///   - GuestHouseBooking (booking life-cycle: Confirmed -> CheckedIn -> Completed)
	///   - GuestHouseBookingPayment / GuestHouseBookingGuest
	///
	/// Room availability is NOT hard-coded and is NOT derived from the check-in date
	/// passing. A room's current status is computed dynamically from the actual
	/// booking records for that room type:
	///   - Checked-In: there is a booking with GuestHouseBookingStatus.CheckedIn
	///   - Reserved/Booked: there is a valid (Confirmed) booking not yet checked in
	///   - Available/Completed: no active booking remains (previous stay checked out)
	///
	/// Accessible only to Admin / CorporateAdmin (the existing administrative roles).
	/// </summary>
	/// <remarks>
	/// Reads are additionally open to the Designation permission of the SDWA page that owns them
	/// (FrontOffice / GenerateBill / GuestHouseCancellations); see
	/// <see cref="GuestHouseFrontOfficeAccessAttribute"/> below. The old class-level
	/// [Authorize(Roles = "Admin,CorporateAdmin")] could only read the JWT role claim and therefore
	/// never saw a Designation. Writes are decided by the same attribute (GHAdmin / SDWAAdmin
	/// designations and Receptionists for Front Office / Generate Bill actions; GHAdmin, SDWAAdmin,
	/// and GuestHouseCancellations designations for cancellation approve / reject).
	/// </remarks>
	[ApiController]
	[Route("api/[controller]")]
	[Authorize]
	[GuestHouseFrontOfficeAccess]
	public class GuestHouseFrontOfficeController : ControllerBase
	{
		private readonly AppDbContext _db;
		private readonly GuestHouseBookingOptions _bookingOptions;
		private readonly ILogger<GuestHouseFrontOfficeController> _logger;
		private readonly IGuestHouseWhatsAppNotifier? _whatsAppNotifier;
		private const decimal ExtraBedRatePerNight = 250m;
		private const string ExtraBedBillLineDescription = "Additional Beds / Extra Cot";

		public GuestHouseFrontOfficeController(
			AppDbContext db,
			IOptions<GuestHouseBookingOptions> bookingOptions,
			ILogger<GuestHouseFrontOfficeController> logger,
			IGuestHouseWhatsAppNotifier? whatsAppNotifier = null)
		{
			_db = db;
			_whatsAppNotifier = whatsAppNotifier;
			_bookingOptions = bookingOptions.Value;
			_logger = logger;
		}

		// A PendingPayment booking only holds its room for this long from its own CreatedAt -
		// same rule, same configuration, as GuestHouseBookingController.GetCommittedRoomsByRoomAsync,
		// so Front Office room occupancy never disagrees with the customer-facing availability check.
		private DateTime PendingPaymentHoldCutoff => DateTime.Now.AddMinutes(-_bookingOptions.PendingPaymentHoldMinutes);

		// GET /api/GuestHouseFrontOffice/rooms
		// Returns every active guest house and its rooms with a dynamically computed
		// current status plus the occupying booking's details (if any).
		//
		// A GuestHouseRoom row is a ROOM TYPE with an inventory quantity (e.g. "AC" with
		// AvailableQuantity 4 starting at RoomNumber 111 => physical rooms 111, 112, 113,
		// 114). The grid therefore lists one row PER PHYSICAL ROOM so the Front Office can
		// see exactly which room numbers are Available, Reserved or Checked-In today.
		// A room is treated as occupied while ANY active booking (Draft/PendingPayment/
		// Confirmed/CheckedIn - the same statuses the availability engine counts) with a
		// stay overlapping today holds it, either via an exact GuestHouseRoomAllocation or
		// via the deterministic lowest-free-number assumption for yet-unallocated bookings.
		[HttpGet("rooms")]
		public async Task<IActionResult> GetRooms()
		{
			// Receptionist state scope (null = unrestricted): only the user's state's guest house.
			var scope = await GetGuestHouseScopeAsync();

			var houses = await _db.GuestHouses
				.AsNoTracking()
				.Where(h => h.IsActive)
				.Where(h => scope == null || scope.Contains(h.Id))
				.OrderBy(h => h.Name)
				.Select(h => new FrontOfficeHouseDto
				{
					GuestHouseId = h.Id,
					GuestHouseName = h.Name
				})
				.ToListAsync();

			var rooms = await _db.GuestHouseRooms
				.AsNoTracking()
				.Where(r => r.IsActive)
				.Where(r => scope == null || scope.Contains(r.GuestHouseId))
				.Include(r => r.GuestHouse)
				.OrderBy(r => r.GuestHouseId)
				.ThenBy(r => r.RoomNumber)
				.ToListAsync();

			var todayStart = BusinessDate().Date;
			var todayEnd = todayStart.AddDays(1);

			// Every inventory-holding booking overlapping today: Cancelled/Completed never hold
			// inventory; Confirmed/CheckedIn always do; PendingPayment only within its configured
			// hold window (PendingPaymentHoldCutoff) - matching GuestHouseBookingController's
			// GetCommittedRoomsByRoomAsync exactly, so this view never disagrees with availability.
			var pendingPaymentHoldCutoff = PendingPaymentHoldCutoff;
			var activeBookings = await _db.GuestHouseBookings
				.AsNoTracking()
				// A CheckedIn guest occupies the room until the actual check-out is completed, so an
				// overdue stay (scheduled check-out today or earlier) stays on the grid with its
				// Check-Out action - a room is never released just because the scheduled time passed.
				// CheckOutDate.Date >= todayStart (inclusive, not the old strict >) matches the same
				// date-based protection GetHoldingsAsync now uses: a still-Confirmed/PendingPayment
				// booking scheduled to check out TODAY still shows as occupying today's grid, not
				// Available, until it's actually Completed or CheckedIn.
				.Where(b => b.BookingStatus == GuestHouseBookingStatus.CheckedIn
					|| (b.BookingStatus != GuestHouseBookingStatus.Cancelled
					&& b.BookingStatus != GuestHouseBookingStatus.Completed
					&& (b.BookingStatus != GuestHouseBookingStatus.PendingPayment || b.CreatedAt >= pendingPaymentHoldCutoff)
					&& b.CheckInDate.HasValue && b.CheckOutDate.HasValue
					&& b.CheckInDate.Value.Date < todayEnd
					&& b.CheckOutDate.Value.Date >= todayStart))
				.Where(b => scope == null || scope.Contains(b.GuestHouseId))
				.Include(b => b.Guests)
				.ToListAsync();

			var activeBookingIds = activeBookings.Select(b => b.Id).ToList();
			var allocations = activeBookingIds.Count > 0
				? await _db.GuestHouseRoomAllocations
					.AsNoTracking()
					.Where(a => activeBookingIds.Contains(a.GuestHouseBookingId))
					.ToListAsync()
				: new List<GuestHouseRoomAllocation>();

			var rowsByBooking = allocations
				.GroupBy(a => a.GuestHouseBookingId)
				.ToDictionary(g => g.Key, g => g.ToList());

			// Rooms a booking holds on one record: NumberOfRooms on its GuestHouseRoomId for a
			// single-record booking; its rows on that record for a multi-record booking.
			int ReservedOn(GuestHouseBooking b, int roomId) =>
				GuestHouseRoomInventory.ReservedOnRecord(b.GuestHouseRoomId, b.NumberOfRooms, rowsByBooking.GetValueOrDefault(b.Id), roomId);

			var housesById = houses.ToDictionary(h => h.GuestHouseId);
			foreach (var house in houses)
			{
				house.Rooms ??= new List<FrontOfficeRoomDto>();
			}

			foreach (var room in rooms)
			{
				if (room.GuestHouse == null || !housesById.TryGetValue(room.GuestHouse!.Id, out var house))
					continue;

				var numbers = EnumeratePhysicalRoomNumbers(room, room.AvailableQuantity);
				var roomAllocations = allocations.Where(a => a.GuestHouseRoomId == room.Id).ToList();

				// Build per-booking unallocated room counts for this room type.
				// Each booking's remaining = max(0, rooms held on this record - already-allocated rows).
				var activeForType = activeBookings
					.Where(b => ReservedOn(b, room.Id) > 0)
					.OrderBy(b => b.CheckInDate)
					.ThenBy(b => b.Id)
					.ToList();

				var unallocatedRemaining = new Dictionary<int, int>();
				foreach (var b in activeForType)
				{
					var allocated = roomAllocations
						.Count(a => a.GuestHouseBookingId == b.Id && ContainsNumber(numbers, a.RoomNumber));
					var remaining = Math.Max(0, ReservedOn(b, room.Id) - allocated);
					if (remaining > 0)
						unallocatedRemaining[b.Id] = remaining;
				}

				// Pre-build deterministic room-to-booking assignment for unallocated rooms.
				// Assigns the lowest free room numbers to bookings in CheckInDate then Id order.
				var roomToBooking = new Dictionary<string, GuestHouseBooking>();
				foreach (var b in activeForType)
				{
					if (!unallocatedRemaining.TryGetValue(b.Id, out var slotsNeeded) || slotsNeeded <= 0)
						continue;
					var assigned = 0;
					foreach (var n in numbers)
					{
						if (assigned >= slotsNeeded) break;
						if (roomToBooking.ContainsKey(n)) continue;
						roomToBooking[n] = b;
						assigned++;
					}
				}

				foreach (var number in numbers)
				{
					GuestHouseBooking? occupant = null;
					var isRoomAllocated = false;

					// 1. Exact room already allocated to an active booking.
					var exactBooking = roomAllocations
						.Where(a => string.Equals(a.RoomNumber, number, StringComparison.OrdinalIgnoreCase))
						.Select(a => activeBookings.FirstOrDefault(b => b.Id == a.GuestHouseBookingId))
						.Where(b => b != null)
						.OrderByDescending(b => b!.BookingStatus == GuestHouseBookingStatus.CheckedIn)
						.ThenBy(b => b!.CheckInDate)
						.FirstOrDefault();
					if (exactBooking != null)
					{
						occupant = exactBooking;
						isRoomAllocated = true;
					}
					// 2. Deterministic per-booking assignment: each unallocated booking
					//    gets its own distinct physical room(s), not the same first booking.
					else if (roomToBooking.TryGetValue(number, out var assignedBooking))
					{
						occupant = assignedBooking;
						isRoomAllocated = false;
					}

					var roomDto = new FrontOfficeRoomDto
					{
						RoomId = room.Id,
						RoomNumber = number,
						RoomType = room.RoomType ?? "Room",
						GuestHouseId = room.GuestHouseId,
						GuestHouseName = house.GuestHouseName,
						Capacity = room.Capacity,
						PricePerNight = room.PricePerNight,
						AvailableQuantity = room.AvailableQuantity
					};

					if (occupant != null)
					{
						var status = occupant.BookingStatus == GuestHouseBookingStatus.CheckedIn
							? FrontOfficeRoomStatus.CheckedIn
							: FrontOfficeRoomStatus.Reserved;

						roomDto.RoomStatus = status;
						roomDto.StatusText = StatusText(status);
						roomDto.CurrentBookingId = occupant.Id;
						roomDto.BookingReference = occupant.BookingReference ?? $"BK{occupant.Id}";
						roomDto.GuestName = occupant.Guests.FirstOrDefault()?.GuestName;
						roomDto.CheckInDate = occupant.CheckInDate;
						roomDto.CheckOutDate = occupant.CheckOutDate;
						roomDto.BookingStatus = occupant.BookingStatus;
						roomDto.PaymentStatus = occupant.PaymentStatus;
						roomDto.PaymentMethod = occupant.Payments.FirstOrDefault()?.PaymentMethod;
						roomDto.IsRoomAllocated = isRoomAllocated;
					}
					else
					{
						roomDto.RoomStatus = FrontOfficeRoomStatus.Available;
						roomDto.StatusText = StatusText(FrontOfficeRoomStatus.Available);
					}

					house.Rooms.Add(roomDto);
				}
			}

			return Ok(houses);
		}

		// GET /api/GuestHouseFrontOffice/bookings/active
		// Read-only Booking Details list for the Front Office: ONE ROW PER BOOKING (not per
		// physical room) for every current and future stay. Kept separate from GetRooms, which
		// still drives today's room inventory grid and summary cards unchanged.
		//
		// Included:
		//   - CheckedIn: always (an overdue guest stays until the actual check-out).
		//   - Confirmed: while the scheduled check-out date is after the India business date.
		//     A Confirmed booking whose check-out date has arrived/passed without check-in
		//     (no-show) is left out; its status, payment and billing are not touched.
		// Excluded: Draft, PendingPayment (including live payment holds), Cancelled, Completed.
		//
		// Period ("Today" / "Upcoming") is computed against the India (IST) business date:
		//   Today    = CheckedIn, or check-in date on/before today (and check-out after today)
		//   Upcoming = Confirmed with check-in date after today
		//
		// Room numbers come ONLY from real GuestHouseRoomAllocation rows (assigned at check-in, or
		// reserved at booking time for multi-record bookings). Unallocated bookings return no
		// number - the UI shows "Assigned at check-in"; nothing is guessed.
		[HttpGet("bookings/active")]
		public async Task<IActionResult> GetActiveBookings()
		{
			// Receptionist state scope (null = unrestricted), same rule as GetRooms.
			var scope = await GetGuestHouseScopeAsync();
			var today = BusinessDate();
			var now = Clock();

			var bookings = await _db.GuestHouseBookings
				.AsNoTracking()
				.Where(b => scope == null || scope.Contains(b.GuestHouseId))
				.Where(b => b.BookingStatus == GuestHouseBookingStatus.CheckedIn
					|| (b.BookingStatus == GuestHouseBookingStatus.Confirmed
						&& b.CheckInDate.HasValue && b.CheckOutDate.HasValue
						// >= today (inclusive), not the old strict >: the scheduled check-out calendar
						// date itself still needs front-desk attention, matching GetRooms'/
						// GetHoldingsAsync's same date-based (not clock-time-based) protection.
						&& b.CheckOutDate.Value.Date >= today))
				.Include(b => b.GuestHouse)
				.Include(b => b.GuestHouseRoom)
				.Include(b => b.Guests)
				.Include(b => b.RoomAllocations)
				.Include(b => b.Payments)
				.ToListAsync();

			// Batch-resolved, export-only context: never one query per row (avoids N+1 over the
			// whole active list). Codes/ids are collected first, then each lookup runs exactly once.
			var bookingIds = bookings.Select(b => b.Id).ToList();
			var codes = bookings.Select(b => b.Guests.FirstOrDefault()?.EmployeeOrDealerCode).ToList();
			var locations = await ResolveCodeLocationsAsync(codes);
			var billRows = await _db.GuestHouseBills
				.AsNoTracking()
				.Include(bl => bl.LineItems)
				.Where(bl => bookingIds.Contains(bl.GuestHouseBookingId))
				.ToListAsync();
			var bills = billRows
				.GroupBy(bl => bl.GuestHouseBookingId)
				.ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.Id).First());

			var rows = bookings
				.Select(b =>
				{
					var isUpcoming = b.BookingStatus == GuestHouseBookingStatus.Confirmed
						&& b.CheckInDate.HasValue && b.CheckInDate.Value.Date > today;
					var roomNumber = AllocatedRoomNumber(b);
					var guest = b.Guests.FirstOrDefault();
					var checkInAt = CombineDateTime(b.CheckInDate, b.CheckInTime);
					var checkOutAt = CombineDateTime(b.CheckOutDate, b.CheckOutTime);
					var (priority, actionAt) = ResolveActionPriority(b, now, checkInAt, checkOutAt);

					var verifiedPayment = b.Payments
						.Where(p => p.PaymentStatus == GuestHousePaymentStatus.Paid)
						.OrderByDescending(p => p.PaymentDate ?? p.UpdatedAt)
						.ThenByDescending(p => p.Id)
						.FirstOrDefault();
					bills.TryGetValue(b.Id, out var bill);
					locations.TryGetValue((guest?.EmployeeOrDealerCode ?? "").Trim(), out var location);

					return new FrontOfficeActiveBookingDto
					{
						BookingId = b.Id,
						BookingReference = b.BookingReference ?? $"BK{b.Id}",
						BookingCreatedAt = b.CreatedAt,
						GuestHouseId = b.GuestHouseId,
						GuestHouseName = b.GuestHouse?.Name ?? "",
						GuestHouseLocation = b.GuestHouse?.Address,
						RoomType = b.GuestHouseRoom?.RoomType ?? "Room",
						NumberOfRooms = Math.Max(1, b.NumberOfRooms ?? 1),
						RoomNumber = roomNumber,
						RoomNumbers = b.RoomAllocations
							.Select(a => a.RoomNumber)
							.Where(n => !string.IsNullOrWhiteSpace(n))
							.Distinct(StringComparer.OrdinalIgnoreCase)
							.OrderBy(n => n)
							.ToList(),
						IsRoomAssigned = roomNumber != null,
						GuestName = guest?.GuestName,
						PhoneNumber = guest?.PhoneNumber,
						Email = guest?.Email,
						EmployeeOrDealerCode = guest?.EmployeeOrDealerCode,
						CompanyName = guest?.CompanyName,
						Designation = location.Designation,
						StateName = location.State,
						RegionName = location.Region,
						HeadquartersName = location.Hq,
						NumberOfPersons = b.NumberOfPersons ?? guest?.NumberOfPersons,
						ExtraBeds = b.ExtraCotQuantity ?? 0,
						NumberOfNights = b.NumberOfNights,
						CheckInDate = b.CheckInDate,
						CheckInTime = b.CheckInTime,
						CheckOutDate = b.CheckOutDate,
						CheckOutTime = b.CheckOutTime,
						ActualCheckInAt = b.ActualCheckInAt,
						ActualCheckOutAt = b.ActualCheckOutAt,
						BookingStatus = b.BookingStatus,
						StatusText = b.BookingStatus == GuestHouseBookingStatus.CheckedIn ? "Checked-In" : "Confirmed",
						PaymentStatus = b.PaymentStatus,
						// The booking's original payment method (display only: lets the list show an Employee Stay
						// as "Booked"). Never the signed-in user's role.
						PaymentMethod = MainPayment(b)?.PaymentMethod,
						Period = isUpcoming ? FrontOfficeBookingPeriod.Upcoming : FrontOfficeBookingPeriod.Today,
						ActionPriority = priority,
						ActionDateTime = actionAt,
						RoomCharges = b.SubTotal,
						GstAmount = b.TaxAmount,
						FoodCharges = bill != null
							? Math.Round(bill.LineItems
								.Where(li => (li.Description ?? "").Contains("Food", StringComparison.OrdinalIgnoreCase))
								.Sum(li => li.Amount), 2, MidpointRounding.AwayFromZero)
							: 0m,
						// Discount/Other Charges/Balance only ever exist once a bill has been generated for
						// this booking (rare on this screen - it only lists Confirmed/CheckedIn bookings, and
						// a bill is normally generated at/after Check-Out); null/"N/A" otherwise, never guessed.
						OtherCharges = bill != null ? bill.RoundOff : null,
						Discount = bill?.Discount,
						BalanceAmount = bill?.BalanceAmount,
						TotalAmount = bill?.TotalAmount ?? b.TotalAmount,
						AdvanceAmount = verifiedPayment?.Amount,
						PaymentReference = verifiedPayment?.TransactionId ?? verifiedPayment?.PaymentReference,
						// This endpoint never returns a Cancelled booking (see the WHERE clause above), so
						// every row here is, by definition, not cancelled.
						CancellationStatus = "Not Cancelled"
					};
				})
				// SDWA corrections #11 (superseded by the enhancement below): rows needing action first,
				// then by the relevant scheduled date/time, earliest first.
				//
				// Priority groups (ActionPriority, computed from persisted status + actual IST date/time,
				// never only from StatusText): 0 Action Required/overdue, 1 Pending Check-In, 2 Pending
				// Check-Out, 3 Other. Within a group, ActionDateTime (the one scheduled date/time that
				// matters for that group) breaks the tie, earliest first; BookingId is the final tiebreaker.
				.OrderBy(r => r.ActionPriority)
				.ThenBy(r => r.ActionDateTime)
				.ThenBy(r => r.BookingId)
				.ToList();

			return Ok(rows);
		}

		// Combines a nullable scheduled date with a nullable time-of-day into one DateTime, in the
		// same India business-date space BusinessDate()/Clock() already operate in. Falls back to
		// midnight on the date when no time was recorded (legacy bookings predating CheckInTime/
		// CheckOutTime), and to DateTime.MaxValue when there is no date at all (so an unscheduled row
		// never outranks a genuinely due one in the "earliest first" ordering).
		private static DateTime CombineDateTime(DateTime? date, TimeSpan? time) =>
			date.HasValue ? date.Value.Date.Add(time ?? TimeSpan.Zero) : DateTime.MaxValue;

		// Action-Required/overdue, Pending Check-In, Pending Check-Out, Other - from the booking's own
		// persisted BookingStatus and actual scheduled date/time, never from StatusText alone.
		private static (FrontOfficeActionPriority Priority, DateTime? ActionAt) ResolveActionPriority(
			GuestHouseBooking b, DateTime now, DateTime checkInAt, DateTime checkOutAt)
		{
			if (b.BookingStatus == GuestHouseBookingStatus.CheckedIn)
			{
				return checkOutAt < now
					? (FrontOfficeActionPriority.ActionRequired, checkOutAt)   // overdue check-out
					: (FrontOfficeActionPriority.PendingCheckOut, checkOutAt);
			}
			if (b.BookingStatus == GuestHouseBookingStatus.Confirmed)
			{
				return checkInAt < now
					? (FrontOfficeActionPriority.ActionRequired, checkInAt)    // guest has not arrived yet, overdue
					: (FrontOfficeActionPriority.PendingCheckIn, checkInAt);
			}
			return (FrontOfficeActionPriority.Other, checkInAt != DateTime.MaxValue ? checkInAt : (checkOutAt != DateTime.MaxValue ? checkOutAt : (DateTime?)null));
		}

		// State/Region/Headquarters (+ Designation, employees only) for every distinct Employee/Dealer
		// Code in the current list, resolved in a fixed, small number of batch queries - never one
		// query per booking. Uses exactly the same verified join paths as
		// GuestHouseBookerIdentity/GuestHouseBillPdfHelper.ResolveGuestCompanyAndGstAsync: a Dealer
		// Code matches DealerRegistrations.DealerCode (StateId/Region/HQ live directly on that row); an
		// Employee Code matches EmployeeInformation.EmployeeCode -> EmployeeInformationID ->
		// Employeelogin.StateId/RegionId/HeadquartersId/DesignationId.
		private async Task<Dictionary<string, (string? State, string? Region, string? Hq, string? Designation)>> ResolveCodeLocationsAsync(IEnumerable<string?> codes)
		{
			var result = new Dictionary<string, (string?, string?, string?, string?)>();
			var distinctCodes = codes.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c!.Trim()).Distinct().ToList();
			if (distinctCodes.Count == 0) return result;

			var dealerRows = await _db.DealerRegistrations
				.AsNoTracking()
				.Where(d => d.DealerCode != null && distinctCodes.Contains(d.DealerCode))
				.OrderByDescending(d => d.Id)
				.Select(d => new { d.DealerCode, d.StateId, d.Region, d.HQ })
				.ToListAsync();
			var dealerByCode = dealerRows
				.Where(d => d.DealerCode != null)
				.GroupBy(d => d.DealerCode!)
				.ToDictionary(g => g.Key, g => g.First());

			var employeeInfoRows = await _db.EmployeeInformation
				.AsNoTracking()
				.Where(e => e.EmployeeCode != null && distinctCodes.Contains(e.EmployeeCode))
				.Select(e => new { e.EmployeeCode, e.Id })
				.ToListAsync();
			var infoIdByCode = employeeInfoRows
				.GroupBy(e => e.EmployeeCode)
				.ToDictionary(g => g.Key, g => g.First().Id);
			var infoIds = infoIdByCode.Values.Distinct().ToList();
			var loginRows = infoIds.Count == 0
				? new List<SPIC.Core.Entities.EmployeeRegistration.Employeelogin>()
				: await _db.Employeelogins
					.AsNoTracking()
					.Where(l => infoIds.Contains(l.EmployeeInformationID))
					.ToListAsync();
			var loginByInfoId = loginRows
				.GroupBy(l => l.EmployeeInformationID)
				.ToDictionary(g => g.Key, g => g.First());

			// Designation is not on Employeelogin itself - it lives on the Identity user
			// (UserInfo.DesignationId), reached via Employeelogin.UserId, same join used for the
			// JMDO tracking Team roster (JMDOTrackingController.Team).
			var userIds = loginByInfoId.Values.Select(l => l.UserId).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToList();
			var designationIdByUserId = userIds.Count == 0
				? new Dictionary<string, int?>()
				: await _db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DesignationId);

			var stateIds = new HashSet<int>();
			var regionIds = new HashSet<int>();
			var hqIds = new HashSet<int>();
			var designationIds = new HashSet<int>();
			foreach (var d in dealerByCode.Values) { stateIds.Add(d.StateId); regionIds.Add(d.Region); hqIds.Add(d.HQ); }
			foreach (var l in loginByInfoId.Values)
			{
				stateIds.Add(l.StateId);
				regionIds.Add(l.RegionId);
				hqIds.Add(l.HeadquartersId);
				if (designationIdByUserId.TryGetValue(l.UserId, out var did) && did.HasValue) designationIds.Add(did.Value);
			}

			var stateNames = await _db.States.AsNoTracking().Where(s => stateIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.StateName);
			var regionNames = await _db.Regions.AsNoTracking().Where(r => regionIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.RegionName);
			var hqNames = await _db.Headquarters.AsNoTracking().Where(h => hqIds.Contains(h.Id)).ToDictionaryAsync(h => h.Id, h => h.HeadquarterName);
			var designationNames = designationIds.Count == 0
				? new Dictionary<int, string>()
				: await _db.Designations.AsNoTracking().Where(d => designationIds.Contains(d.Id)).ToDictionaryAsync(d => d.Id, d => d.Name);

			foreach (var code in distinctCodes)
			{
				if (dealerByCode.TryGetValue(code, out var dealer))
				{
					result[code] = (
						stateNames.GetValueOrDefault(dealer.StateId),
						regionNames.GetValueOrDefault(dealer.Region),
						hqNames.GetValueOrDefault(dealer.HQ),
						null); // Dealers have no Designation in this codebase.
				}
				else if (infoIdByCode.TryGetValue(code, out var infoId) && loginByInfoId.TryGetValue(infoId, out var login))
				{
					string? designation = null;
					if (designationIdByUserId.TryGetValue(login.UserId, out var did) && did.HasValue)
						designation = designationNames.GetValueOrDefault(did.Value);

					result[code] = (
						stateNames.GetValueOrDefault(login.StateId),
						regionNames.GetValueOrDefault(login.RegionId),
						hqNames.GetValueOrDefault(login.HeadquartersId),
						designation);
				}
			}
			return result;
		}

		// India (IST) business date used by the Booking Details list. Asia/Kolkata (IANA) then
		// "India Standard Time" (Windows); a fixed +05:30 offset if neither tz database is present.
		// Settable so the regression harness can pin "today".
		internal Func<DateTime> BusinessDate { get; set; } = () => IndiaToday();

		internal static DateTime IndiaToday() => GuestHouseRoomInventory.IndiaToday();

		// GET /api/GuestHouseFrontOffice/bookings/{bookingId}
		// Returns the details needed to display the Check-In form and validates that
		// the booking is currently eligible for check-in.
		[HttpGet("bookings/{bookingId:int}")]
		public async Task<IActionResult> GetBookingForCheckIn(int bookingId)
		{
			var booking = await LoadBookingAsync(bookingId);
			if (booking == null)
				return NotFound(new { Success = false, Message = "Booking not found." });

			var checkInState = CheckInEligibility(booking);
			var guest = booking.Guests.FirstOrDefault();
			var payment = booking.Payments.FirstOrDefault();

			// Advance Paid / Payment ID must reflect an actually verified (Paid) payment, not a
			// Pending row created at booking time (e.g. Pay-After-Stay/Cash/Credit never collect an
			// advance, and a Razorpay/UPI/Card booking's payment only becomes Paid once verified).
			// When a booking has more than one payment attempt, the most recently paid one wins.
			var verifiedPayment = booking.Payments
				.Where(p => p.PaymentStatus == GuestHousePaymentStatus.Paid)
				.OrderByDescending(p => p.PaymentDate ?? p.UpdatedAt)
				.ThenByDescending(p => p.Id)
				.FirstOrDefault();

			// The exact physical room numbers the Front Office may allocate for this stay:
			// everything free for the booked type over the booked dates (excluding any room
			// this same booking holds). "Occupied" are the rooms already taken by other
			// overlapping active stays (allocated or deterministically count-held).
			var eligible = checkInState.CanCheckIn
				&& booking.GuestHouseRoomId > 0
				&& booking.CheckInDate.HasValue && booking.CheckOutDate.HasValue;
			var freeRooms = eligible
				? await GetFreeRoomsForBookingAsync(booking)
				: new GuestHouseRoomInventory.FreeRoomsResult(new List<string>(), new List<string>());

			return Ok(new FrontOfficeBookingDto
			{
				BookingId = booking.Id,
				BookingReference = booking.BookingReference ?? $"BK{booking.Id}",
				GuestHouseName = booking.GuestHouse?.Name ?? "",
				RoomType = booking.GuestHouseRoom?.RoomType ?? "Room",
				RoomNumber = AllocatedRoomNumber(booking),
				GuestName = guest?.GuestName,
				NumberOfPersons = booking.NumberOfPersons ?? guest?.NumberOfPersons,
				ExtraBeds = booking.ExtraCotQuantity ?? 0,
				Capacity = booking.GuestHouseRoom?.Capacity,
				CheckInDate = booking.CheckInDate,
				CheckInTime = booking.CheckInTime,
				CheckOutDate = booking.CheckOutDate,
				CheckOutTime = booking.CheckOutTime,
				BookingStatus = booking.BookingStatus,
				PaymentStatus = booking.PaymentStatus,
				PaymentMethod = payment?.PaymentMethod,
				CanCheckIn = checkInState.CanCheckIn,
				CheckInMessage = checkInState.Message,
				CanCheckOut = booking.BookingStatus == GuestHouseBookingStatus.CheckedIn,
				TotalAmount = booking.TotalAmount,
				ActualCheckInAt = booking.ActualCheckInAt,
				AdvanceAmount = verifiedPayment?.Amount,
				PaymentReference = verifiedPayment?.TransactionId ?? verifiedPayment?.PaymentReference,
				AvailableRoomNumbers = freeRooms.Free,
				AllocatedRoomNumbers = freeRooms.Occupied,
				RequiredRoomNumbers = Math.Max(1, booking.NumberOfRooms ?? 1),
				Documents = booking.Documents
					.Select(d => new FrontOfficeBookingDocumentDto
					{
						DocumentId = d.Id,
						DocumentType = d.DocumentType,
						FileName = d.FileName,
						ContentType = d.ContentType,
						FileSize = d.FileSize
					})
					.ToList()
			});
		}

		// POST /api/GuestHouseFrontOffice/checkin
		// Marks a valid, confirmed booking as Checked-In. Also allows the Front Office
		// to update the number of persons and extra beds on the existing booking record.
		//
		// The Front Office MUST explicitly select the exact physical RoomNumber(s) to
		// assign (SelectedRoomNumbers - one per booked room). The assignment is persistecd
		// as a GuestHouseRoomAllocation row per room and is validated atomically: the final
		// free-room check and the allocation insert run inside a serializable transaction,
		// so two desks can never assign the same physical room to overlapping stays.
		[HttpPost("checkin")]
		public async Task<IActionResult> CheckIn([FromBody] CheckInRequest request)
		{
			// Audit actor: the authenticated user's AspNetUsers.Id, never a name or anything from the request.
			var actorId = GuestHouseReceptionistScope.ActorId(User);
			if (actorId is null)
				return Unauthorized(new { Success = false, Message = "Authentication required." });

			if (request == null || request.BookingId <= 0)
				return BadRequest(new { Success = false, Message = "Invalid request." });

			var booking = await LoadBookingAsync(request.BookingId);
			if (booking == null)
				return NotFound(new { Success = false, Message = "Booking not found." });

			var eligibility = CheckInEligibility(booking);
			if (!eligibility.CanCheckIn)
				return BadRequest(new { Success = false, Message = eligibility.Message });

			// Guard against duplicate check-in (server-enforced even if the UI is stale).
			if (booking.BookingStatus == GuestHouseBookingStatus.CheckedIn)
				return BadRequest(new { Success = false, Message = "This booking has already been checked in." });
			if (booking.ActualCheckInAt.HasValue)
				return BadRequest(new { Success = false, Message = "This booking has already been checked in." });

			if (booking.GuestHouseRoomId <= 0 || !booking.CheckInDate.HasValue || !booking.CheckOutDate.HasValue)
				return BadRequest(new { Success = false, Message = "This booking's stay details are incomplete." });

			// Require one explicit physical room number per booked room.
			var requiredRooms = Math.Max(1, booking.NumberOfRooms ?? 1);
			var selected = (request.SelectedRoomNumbers ?? new List<string>())
				.Select(s => s?.Trim())
				.Where(s => !string.IsNullOrWhiteSpace(s))
				.Select(s => s!)
				.ToList();
			if (selected.Count != requiredRooms)
				return BadRequest(new { Success = false, Message = $"Please select exactly {requiredRooms} free physical room(s) for this booking." });
			if (selected.Distinct(StringComparer.OrdinalIgnoreCase).Count() != selected.Count)
				return BadRequest(new { Success = false, Message = "Duplicate room numbers cannot be assigned." });

			// Guests must still fit the room's authoritative capacity when Check-In increases Number of
			// Persons (or adds beds) beyond what was booked - same rule CreateBooking already enforces,
			// mirrored here so it cannot be bypassed by editing persons only at Check-In.
			if (request.NumberOfPersons.HasValue && request.NumberOfPersons.Value >= 1 && booking.GuestHouseRoom != null)
			{
				var effectiveCapacity = GuestHouseRoomInventory.ResolveEffectiveCapacity(booking.GuestHouseRoom);
				if (effectiveCapacity is > 0)
				{
					var effectiveExtraBeds = request.ExtraBeds.HasValue ? Math.Max(0, request.ExtraBeds.Value) : (booking.ExtraCotQuantity ?? 0);
					var allowedGuests = effectiveCapacity.Value + effectiveExtraBeds;
					if (request.NumberOfPersons.Value > allowedGuests)
						return BadRequest(new { Success = false, Message = $"This room allows up to {allowedGuests} guest(s). Please reduce the number of guests, or select an additional bed." });
				}
			}

			// The free-room re-check and the allocation insert must happen atomically. An
			// EXCLUDE constraint on the allocation table (added with the required schema
			// migration) makes PostgreSQL reject the same physical room number being assigned
			// to two overlapping active stays; serializable isolation turns the resulting
			// race into SqlState 40001 at commit time, which we surface as a friendly message.
			await using var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable);

			// Inventory record each selected room is assigned on across all active compatible room
			// records for this Guest House and Room Type (supports single-room and multi-room check-in
			// choosing any free physical room number of that Room Type).
			var recordByNumber = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			GuestHouseRoomInventory.FreeRoomsResult freeRooms;
			try
			{
				// Re-check latest persisted booking status inside the serializable transaction so
				// duplicate/concurrent Check-In requests for the same booking fail cleanly.
				var latestState = await _db.GuestHouseBookings
					.AsNoTracking()
					.Where(b => b.Id == booking.Id)
					.Select(b => new { b.BookingStatus, b.ActualCheckInAt })
					.FirstOrDefaultAsync();
				if (latestState == null || latestState.BookingStatus != GuestHouseBookingStatus.Confirmed || latestState.ActualCheckInAt.HasValue)
				{
					await transaction.RollbackAsync();
					return Conflict(new { Success = false, Message = "This booking has already been checked in or updated. Please refresh and try again." });
				}

				var todayIst = BusinessDate();
				var compatibleFree = await GuestHouseRoomInventory.GetCompatibleFreePhysicalRoomsAsync(
					_db, booking, PendingPaymentHoldCutoff, todayIst);
				freeRooms = new GuestHouseRoomInventory.FreeRoomsResult(compatibleFree.Free, compatibleFree.Occupied);
				foreach (var number in selected)
				{
					if (compatibleFree.RecordByFreeNumber.TryGetValue(number, out var resolvedRecordId))
						recordByNumber[number] = resolvedRecordId;
				}

				// Explicit allocation overlap revalidation across compatible records right before
				// persisting GuestHouseRoomAllocation rows.
				var targetRecordIds = recordByNumber.Values.Distinct().ToList();
				if (targetRecordIds.Count > 0)
				{
					var conflictingAllocations = await GuestHouseRoomInventory.FindOverlappingAllocatedRoomsAsync(
						_db,
						targetRecordIds,
						selected,
						booking.CheckInDate.Value.Date,
						booking.CheckOutDate.Value.Date,
						booking.Id,
						todayIst);
					if (conflictingAllocations.Count > 0)
					{
						await transaction.RollbackAsync();
						return Conflict(new
						{
							Success = false,
							Message = $"Room(s) {string.Join(", ", conflictingAllocations)} are already allocated to an overlapping active stay. Please choose another room."
						});
					}
				}
			}
			catch (Exception ex) when (GuestHouseRoomInventory.IsAllocationConflict(ex))
			{
				await GuestHouseRoomInventory.SafeRollbackAsync(transaction);
				return Conflict(new { Success = false, Message = "The room list changed. Please refresh and try again." });
			}

			var noLongerFree = selected
				.Where(s => !freeRooms.Free.Contains(s, StringComparer.OrdinalIgnoreCase))
				.ToList();
			if (noLongerFree.Count > 0)
			{
				await transaction.RollbackAsync();
				return Conflict(new
				{
					Success = false,
					Message = $"Room(s) {string.Join(", ", noLongerFree)} are no longer free for the selected dates. Please choose another room."
				});
			}

			// Persist the Front Office updates onto the existing booking record.
			var guest = booking.Guests.FirstOrDefault();
			if (request.NumberOfPersons.HasValue && request.NumberOfPersons.Value >= 1)
			{
				booking.NumberOfPersons = request.NumberOfPersons.Value;
				if (guest != null) guest.NumberOfPersons = request.NumberOfPersons.Value;
			}
			if (request.ExtraBeds.HasValue)
			{
				var extraBeds = Math.Max(0, request.ExtraBeds.Value);
				booking.ExtraCotQuantity = extraBeds;
				booking.ExtraCotPrice = ExtraBedRatePerNight;
				RecalculateStayCharges(booking);
			}

			booking.BookingStatus = GuestHouseBookingStatus.CheckedIn;
			booking.ActualCheckInAt = Clock();
			booking.UpdatedAt = Clock();
			booking.UpdatedBy = actorId;

			// Make the check-in idempotent: replace any earlier allocations of this booking
			// with the freshly selected room numbers.
			var existingAllocations = await _db.GuestHouseRoomAllocations
				.Where(a => a.GuestHouseBookingId == booking.Id)
				.ToListAsync();
			_db.GuestHouseRoomAllocations.RemoveRange(existingAllocations);

			var assignedBy = actorId;
			var checkInDate = booking.CheckInDate.Value.Date;
			var checkOutDate = booking.CheckOutDate.Value.Date;
			foreach (var number in selected)
			{
				_db.GuestHouseRoomAllocations.Add(new GuestHouseRoomAllocation
				{
					GuestHouseBookingId = booking.Id,
					GuestHouseId = booking.GuestHouseId,
					GuestHouseRoomId = recordByNumber[number],
					RoomNumber = number,
					CheckInDate = checkInDate,
					CheckOutDate = checkOutDate,
					AssignedBy = assignedBy,
					AssignedAt = Clock()
				});
			}

			try
			{
				await _db.SaveChangesAsync();
				await transaction.CommitAsync();
			}
			catch (Exception ex) when (GuestHouseRoomInventory.IsAllocationConflict(ex))
			{
				await GuestHouseRoomInventory.SafeRollbackAsync(transaction);
				return Conflict(new { Success = false, Message = "These rooms were just assigned to another overlapping stay. Please refresh and try again." });
			}

			// SDWA corrections #4: WhatsApp welcome message to the guest after Check-In commits.
			// Same never-block/never-throw pattern as NotifyCheckedOutAsync on the Check-Out path below.
			if (_whatsAppNotifier != null)
				await _whatsAppNotifier.NotifyCheckedInAsync(booking.Id);

			return Ok(new
			{
				Success = true,
				BookingId = booking.Id,
				BookingReference = booking.BookingReference,
				RoomNumbers = selected,
				Message = "Guest checked in successfully."
			});
		}

		// GET /api/GuestHouseFrontOffice/checkout/{bookingId}
		// Returns the Check-Out confirmation summary (guest, dates, persons, extra beds,
		// total amount, payment status) for a booking that is currently Checked-In.
		[HttpGet("checkout/{bookingId:int}")]
		public async Task<IActionResult> GetCheckOutSummary(int bookingId)
		{
			var booking = await LoadBookingAsync(bookingId);
			if (booking == null)
				return NotFound(new { Success = false, Message = "Booking not found." });

			if (booking.BookingStatus != GuestHouseBookingStatus.CheckedIn)
				return BadRequest(new { Success = false, Message = "Check-Out is only allowed for a booking that is currently checked in." });

			var guest = booking.Guests.FirstOrDefault();
			var payment = MainPayment(booking);
			var paymentReceived = payment != null && payment.PaymentStatus == GuestHousePaymentStatus.Paid
				|| booking.PaymentStatus == GuestHousePaymentStatus.Paid;

			// Late check-out charge as of NOW (server clock; the client never supplies a time).
			var late = GuestHouseLateCheckOut.Calculate(booking, Clock());
			var lateOutstanding = Math.Max(0m, late.Total - GuestHouseLateCheckOut.Settled(booking));
			var bookingTotal = booking.TotalAmount ?? 0;

			return Ok(new CheckOutSummaryDto
			{
				ScheduledCheckOutAt = late.ScheduledCheckOutAt,
				ActualCheckOutAt = late.ActualCheckOutAt,
				GracePeriodMinutes = (int)late.GracePeriod.TotalMinutes,
				LateDurationMinutes = (long)Math.Floor(late.LateDuration.TotalMinutes),
				WithinGracePeriod = late.WithinGrace,
				AdditionalDaysCharged = late.AdditionalDays,
				DailyRoomRate = late.DailyRate,
				LateCheckOutCharge = late.Amount,
				LateCheckOutGst = late.GstAmount,
				LateCheckOutTotal = late.Total,
				LateChargeOutstanding = lateOutstanding,
				FinalPayableAmount = bookingTotal + late.Total,
				ReadyForCheckOut = paymentReceived && lateOutstanding <= 0m,
				BookingId = booking.Id,
				BookingReference = booking.BookingReference ?? $"BK{booking.Id}",
				GuestHouseName = booking.GuestHouse?.Name ?? "",
				GuestName = guest?.GuestName,
				RoomNumber = AllocatedRoomNumber(booking),
				RoomType = booking.GuestHouseRoom?.RoomType ?? "Room",
				CheckInDate = booking.CheckInDate,
				ActualCheckInAt = booking.ActualCheckInAt,
				CheckOutDate = booking.CheckOutDate,
				NumberOfPersons = booking.NumberOfPersons ?? guest?.NumberOfPersons,
				ExtraBeds = booking.ExtraCotQuantity ?? 0,
				TotalAmount = booking.TotalAmount ?? 0,
				PaymentStatus = booking.PaymentStatus,
				PaymentMethod = payment?.PaymentMethod,
				PaymentReceived = paymentReceived
			});
		}

		// POST /api/GuestHouseFrontOffice/pay
		// Records/confirms payment at check-out for "Pay After Stay" (or any pending)
		// bookings. Idempotent: re-recording a payment for an already paid booking is a no-op.
		[HttpPost("pay")]
		public async Task<IActionResult> RecordPayment([FromBody] RecordPaymentRequest request)
		{
			var actorId = GuestHouseReceptionistScope.ActorId(User);
			if (actorId is null)
				return Unauthorized(new { Success = false, Message = "Authentication required." });

			if (request == null || request.BookingId <= 0)
				return BadRequest(new { Success = false, Message = "Invalid request." });

			var booking = await LoadBookingAsync(request.BookingId);
			if (booking == null)
				return NotFound(new { Success = false, Message = "Booking not found." });

			if (booking.BookingStatus != GuestHouseBookingStatus.CheckedIn)
				return BadRequest(new { Success = false, Message = "Payment can only be recorded for a booking that is currently checked in." });

			// Late check-out charge due as of now. Recorded once on a single settlement row (upserted, never
			// added twice), so a retried / repeated confirmation cannot duplicate the charge.
			var late = GuestHouseLateCheckOut.Calculate(booking, Clock());
			var lateOutstanding = Math.Max(0m, late.Total - GuestHouseLateCheckOut.Settled(booking));

			if (booking.PaymentStatus == GuestHousePaymentStatus.Paid)
			{
				if (lateOutstanding <= 0m)
					return Ok(new { Success = true, Message = "Payment has already been received." });

				RecordLateChargeSettlement(booking, late);
				await _db.SaveChangesAsync();
				return Ok(new { Success = true, Message = "Late check-out charge received and confirmed." });
			}

			booking.PaymentStatus = GuestHousePaymentStatus.Paid;
			booking.UpdatedAt = DateTime.Now;
			booking.UpdatedBy = actorId;

			var payment = MainPayment(booking);
			if (payment != null)
			{
				payment.PaymentStatus = GuestHousePaymentStatus.Paid;
				payment.PaymentDate = DateTime.Now;
				if (!string.IsNullOrWhiteSpace(request.TransactionId))
					payment.TransactionId = request.TransactionId;
				payment.UpdatedAt = DateTime.Now;
			}
			else
			{
				booking.Payments.Add(new GuestHouseBookingPayment
				{
					PaymentMethod = GuestHousePaymentMethod.PayAfterStay,
					PaymentStatus = GuestHousePaymentStatus.Paid,
					Amount = booking.TotalAmount ?? 0,
					TransactionId = request.TransactionId,
					PaymentDate = DateTime.Now,
					CreatedAt = DateTime.Now,
					UpdatedAt = DateTime.Now
				});
			}

			if (lateOutstanding > 0m)
				RecordLateChargeSettlement(booking, late);

			await _db.SaveChangesAsync();

			return Ok(new { Success = true, Message = "Payment received and confirmed." });
		}

		// POST /api/GuestHouseFrontOffice/checkout
		// Completes the stay for a currently Checked-In booking, marking it Completed and
		// making the room available for a new booking. Requires payment to have been received.
		[HttpPost("checkout")]
		public async Task<IActionResult> CheckOut([FromBody] CheckOutRequest request)
		{
			var actorId = GuestHouseReceptionistScope.ActorId(User);
			if (actorId is null)
				return Unauthorized(new { Success = false, Message = "Authentication required." });

			if (request == null || request.BookingId <= 0)
				return BadRequest(new { Success = false, Message = "Invalid request." });

			// Serializable, like check-in: two simultaneous check-out submissions cannot both pass the
			// CheckedIn guard (the loser gets a serialization failure -> friendly conflict).
			await using var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable);

			var booking = await LoadBookingAsync(request.BookingId);
			if (booking == null)
				return NotFound(new { Success = false, Message = "Booking not found." });

			if (booking.BookingStatus != GuestHouseBookingStatus.CheckedIn)
				return BadRequest(new { Success = false, Message = "Check-Out is only allowed for a booking that is currently checked in." });

			var paymentReceived = booking.PaymentStatus == GuestHousePaymentStatus.Paid
				|| booking.Payments.Any(p => GuestHouseLateCheckOut.IsOriginalPayment(p) && p.PaymentStatus == GuestHousePaymentStatus.Paid);
			if (!paymentReceived)
				return BadRequest(new { Success = false, Message = "Payment must be received before check-out." });

			// One server timestamp drives both the late-charge calculation and the recorded check-out
			// time, so the invoice always matches what was charged.
			var now = Clock();
			var late = GuestHouseLateCheckOut.Calculate(booking, now);
			var lateOutstanding = late.Total - GuestHouseLateCheckOut.Settled(booking);
			if (lateOutstanding > 0m)
				return BadRequest(new
				{
					Success = false,
					Message = $"A late check-out charge of {late.Total:N2} (incl. GST) applies and {lateOutstanding:N2} has not been received. Please refresh the summary and confirm payment before check-out."
				});

			booking.BookingStatus = GuestHouseBookingStatus.Completed;
			booking.ActualCheckOutAt = now;
			booking.UpdatedAt = DateTime.Now;
			booking.UpdatedBy = actorId;

			// Snapshot the exact physical room number(s) BEFORE the allocation rows are
			// removed below - this is the only place the true assigned room is recorded,
			// and billing/invoicing (which only runs after check-out) needs it.
			var allocatedRoomNumber = AllocatedRoomNumber(booking);
			if (!string.IsNullOrWhiteSpace(allocatedRoomNumber))
				booking.AllocatedRoomNumber = allocatedRoomNumber;

			// Release the physical room(s) back to the pool so they can be assigned again.
			var allocatedRooms = await _db.GuestHouseRoomAllocations
				.Where(a => a.GuestHouseBookingId == booking.Id)
				.ToListAsync();
			_db.GuestHouseRoomAllocations.RemoveRange(allocatedRooms);

			try
			{
				await _db.SaveChangesAsync();
				await transaction.CommitAsync();
			}
			catch (Exception ex) when (GuestHouseRoomInventory.IsSerializationFailure(ex))
			{
				await GuestHouseRoomInventory.SafeRollbackAsync(transaction);
				return Conflict(new { Success = false, Message = "This check-out was just processed. Please refresh." });
			}

			// Check-Out is committed (Completed). Thank the guest on WhatsApp once; a repeated request never reaches
			// here (the CheckedIn guard above rejects it) and a WhatsApp problem can never undo the check-out.
			if (_whatsAppNotifier != null)
				await _whatsAppNotifier.NotifyCheckedOutAsync(booking.Id);

			return Ok(new
			{
				Success = true,
				BookingId = booking.Id,
				BookingReference = booking.BookingReference,
				LateCheckOutCharge = late.Total,
				Message = "Check-out completed. Room is now available."
			});
		}

		// POST /api/GuestHouseFrontOffice/bookings/{id}/cancel
		// SDWA corrections #13: lets Front Office staff cancel a booking directly (the customer-side
		// RequestCancellation in GuestHouseBookingController is owner-gated and staff cannot act on a
		// customer's behalf there). Reuses the exact same refund/cancellation rules as that endpoint
		// (GuestHouseCancellationHelper) - no new refund policy is introduced. Deliberately does NOT
		// relax the existing CheckedIn/Completed/Cancelled restrictions: a guest already checked in
		// still cannot be cancelled through this action, exactly as today - this is a staff-usable
		// entry point for the SAME pre-check-in cancellation flow, not unrestricted cancellation.
		[HttpPost("bookings/{id:int}/cancel")]
		public async Task<IActionResult> CancelBooking(int id, [FromBody] CreateCancellationRequest? request)
		{
			var actorId = GuestHouseReceptionistScope.ActorId(User);
			if (actorId is null)
				return Unauthorized(new { Success = false, Message = "Authentication required." });

			var scope = await GetGuestHouseScopeAsync();
			var booking = await _db.GuestHouseBookings
				.Include(b => b.Payments)
				.Where(b => scope == null || scope.Contains(b.GuestHouseId))
				.FirstOrDefaultAsync(b => b.Id == id);
			if (booking == null)
				return NotFound(new { Success = false, Message = "Booking not found." });

			var existing = await _db.Set<GuestHouseBookingCancellation>()
				.FirstOrDefaultAsync(c => c.GuestHouseBookingId == id);
			if (existing != null)
			{
				return Ok(new
				{
					Success = true,
					AlreadyRequested = true,
					CancellationId = existing.Id,
					CancellationReference = existing.CancellationReference,
					ApprovalStatus = existing.ApprovalStatus.ToString(),
					RefundStatus = existing.RefundStatus.ToString(),
					RefundAmount = existing.RefundAmount ?? 0m
				});
			}

			if (booking.BookingStatus == GuestHouseBookingStatus.Cancelled)
				return BadRequest(new { Success = false, Message = "This booking has already been cancelled." });
			if (booking.BookingStatus == GuestHouseBookingStatus.Completed)
				return BadRequest(new { Success = false, Message = "A completed stay cannot be cancelled." });
			if (booking.BookingStatus == GuestHouseBookingStatus.CheckedIn)
				return BadRequest(new { Success = false, Message = "This guest is already checked in and cannot be cancelled. Use Check-Out instead." });

			if (string.IsNullOrWhiteSpace(request?.Reason))
				return BadRequest(new { Success = false, Message = "Please select a reason for cancellation." });

			await using var tx = await _db.Database.BeginTransactionAsync();
			var now = DateTime.Now;

			booking.BookingStatus = GuestHouseBookingStatus.Cancelled;
			booking.UpdatedAt = now;
			booking.UpdatedBy = actorId;

			var allocations = await _db.GuestHouseRoomAllocations
				.Where(a => a.GuestHouseBookingId == booking.Id)
				.ToListAsync();
			if (allocations.Count > 0)
				_db.GuestHouseRoomAllocations.RemoveRange(allocations);

			var isEmployeeComplimentary = booking.Payments.Any(p => p.PaymentMethod == GuestHousePaymentMethod.Complimentary);
			var successfulPayments = booking.Payments.Where(p => p.PaymentStatus == GuestHousePaymentStatus.Paid).ToList();
			var actualCollectedAmount = isEmployeeComplimentary ? 0m : successfulPayments.Sum(p => p.Amount);
			var hasPaymentReceived = actualCollectedAmount > 0;

			GuestHouseBookingCancellation cancellation;
			if (hasPaymentReceived)
			{
				var calc = await GuestHouseCancellationHelper.CalculateAsync(_db, booking);
				var refundAmount = Math.Min(Math.Max(0m, calc.RefundAmount), actualCollectedAmount);
				var refundDue = refundAmount > 0;
				var refundStatus = refundDue ? GuestHouseRefundStatus.Pending : GuestHouseRefundStatus.Completed;

				cancellation = new GuestHouseBookingCancellation
				{
					CancellationReference = GenerateCancellationReference(),
					GuestHouseBookingId = booking.Id,
					CancellationReason = request!.Reason,
					CancelledBy = actorId,
					CancelledAt = now,
					CancellationCharge = calc.CancellationCharge,
					TaxAdjustment = calc.TaxAdjustment,
					RefundAmount = refundAmount,
					RefundMethod = "Original Payment Method",
					RefundStatus = refundStatus,
					ApprovalStatus = GuestHouseCancellationApprovalStatus.Approved,
					EstimatedRefundDate = refundDue ? GuestHouseRefundStatusSync.AddWorkingDays(now, 2) : null,
					Remarks = refundDue
						? $"Cancelled by Front Office. Refund of Rs. {refundAmount:0.00} to be processed manually outside the application."
						: "Cancelled by Front Office. No refund due under the cancellation policy."
				};
				_db.Set<GuestHouseBookingCancellation>().Add(cancellation);

				var refund = new GuestHouseBookingRefund
				{
					GuestHouseBookingId = booking.Id,
					GuestHouseBookingCancellation = cancellation,
					OriginalAmount = actualCollectedAmount,
					CancellationCharge = calc.CancellationCharge,
					TaxAdjustment = calc.TaxAdjustment,
					RefundAmount = refundAmount,
					RefundMethod = refundDue ? "Manual (processed outside the application)" : cancellation.RefundMethod,
					RefundStatus = refundStatus,
					ProcessedAt = refundStatus == GuestHouseRefundStatus.Completed ? now : null,
					CreatedAt = now,
					UpdatedAt = now
				};
				_db.Set<GuestHouseBookingRefund>().Add(refund);
			}
			else
			{
				cancellation = new GuestHouseBookingCancellation
				{
					CancellationReference = GenerateCancellationReference(),
					GuestHouseBookingId = booking.Id,
					CancellationReason = request!.Reason,
					CancelledBy = actorId,
					CancelledAt = now,
					CancellationCharge = 0m,
					TaxAdjustment = 0m,
					RefundAmount = 0m,
					RefundMethod = "None",
					RefundStatus = GuestHouseRefundStatus.Completed,
					ApprovalStatus = GuestHouseCancellationApprovalStatus.Approved,
					EstimatedRefundDate = null,
					Remarks = isEmployeeComplimentary
						? "Cancelled by Front Office. Employee complimentary booking; no payment was captured."
						: "Cancelled by Front Office. No payment was captured for this booking; no refund due."
				};
				_db.Set<GuestHouseBookingCancellation>().Add(cancellation);
			}

			try
			{
				await _db.SaveChangesAsync();
				await tx.CommitAsync();
			}
			catch (DbUpdateException)
			{
				await GuestHouseRoomInventory.SafeRollbackAsync(tx);
				var raced = await _db.Set<GuestHouseBookingCancellation>()
					.AsNoTracking()
					.FirstOrDefaultAsync(c => c.GuestHouseBookingId == id);
				if (raced == null) throw;

				return Ok(new
				{
					Success = true,
					AlreadyRequested = true,
					CancellationId = raced.Id,
					CancellationReference = raced.CancellationReference,
					ApprovalStatus = raced.ApprovalStatus.ToString(),
					RefundStatus = raced.RefundStatus.ToString(),
					RefundAmount = raced.RefundAmount ?? 0m
				});
			}

			if (_whatsAppNotifier != null)
				await _whatsAppNotifier.NotifyBookingCancelledAsync(booking.Id);

			return Ok(new
			{
				Success = true,
				AlreadyRequested = false,
				CancellationId = cancellation.Id,
				CancellationReference = cancellation.CancellationReference,
				ApprovalStatus = cancellation.ApprovalStatus.ToString(),
				RefundStatus = cancellation.RefundStatus.ToString(),
				RefundAmount = cancellation.RefundAmount ?? 0m,
				Message = cancellation.RefundStatus == GuestHouseRefundStatus.Pending
					? "Booking cancelled and room released. Refund will be processed manually."
					: "Booking cancelled and room released. No refund due."
			});
		}

		private static string GenerateCancellationReference() => $"CAN-{DateTime.Now:yyyy}-{Random.Shared.Next(1000, 9999)}";

		// =====================================================================
		//  CANCELLATION APPROVAL (Admin side)
		//
		//  Dealer request (GuestHouseBookingController POST bookings/{id}/cancel) only
		//  records a PendingApproval GuestHouseBookingCancellation. These endpoints are the
		//  only place that ever cancels the booking or releases the room. Refunds are NOT
		//  automatic: they are processed manually outside the application (no Razorpay refund).
		//  Approve / reject: Admin / CorporateAdmin / SuperAdmin only - enforced by
		//  GuestHouseFrontOfficeAccessAttribute.
		// =====================================================================

		// GET /api/GuestHouseFrontOffice/cancellations?status=PendingApproval|Approved|Rejected|All
		[HttpGet("cancellations")]
		public async Task<IActionResult> GetCancellationRequests([FromQuery] string? status)
		{
			var query = _db.Set<GuestHouseBookingCancellation>()
				.AsNoTracking()
				.Include(c => c.GuestHouseBooking!).ThenInclude(b => b.GuestHouse)
				.Include(c => c.GuestHouseBooking!).ThenInclude(b => b.GuestHouseRoom)
				.Include(c => c.GuestHouseBooking!).ThenInclude(b => b.Guests)
				.Include(c => c.GuestHouseBooking!).ThenInclude(b => b.Payments)
				.AsQueryable();

			var scope = await GetGuestHouseScopeAsync();
			if (scope != null)
				query = query.Where(c => scope.Contains(c.GuestHouseBooking!.GuestHouseId));

			if (string.IsNullOrWhiteSpace(status) || string.Equals(status, "PendingRefund", StringComparison.OrdinalIgnoreCase))
			{
				query = query.Where(c => c.RefundStatus == GuestHouseRefundStatus.Pending);
			}
			else if (string.Equals(status, "PendingApproval", StringComparison.OrdinalIgnoreCase))
			{
				query = query.Where(c => c.ApprovalStatus == GuestHouseCancellationApprovalStatus.PendingApproval);
			}
			else if (string.Equals(status, "Completed", StringComparison.OrdinalIgnoreCase) || string.Equals(status, "CompletedRefund", StringComparison.OrdinalIgnoreCase))
			{
				query = query.Where(c => c.RefundStatus == GuestHouseRefundStatus.Completed);
			}
			else if (!string.Equals(status, "All", StringComparison.OrdinalIgnoreCase))
			{
				if (!Enum.TryParse<GuestHouseCancellationApprovalStatus>(status, true, out var parsed))
					return BadRequest(new { Success = false, Message = "Invalid status filter." });
				query = query.Where(c => c.ApprovalStatus == parsed);
			}

			var rows = await query.OrderByDescending(c => c.CancelledAt).ToListAsync();

			var bookingIds = rows.Select(c => c.GuestHouseBookingId).ToList();
			var refunds = await _db.Set<GuestHouseBookingRefund>()
				.AsNoTracking()
				.Where(r => bookingIds.Contains(r.GuestHouseBookingId))
				.ToDictionaryAsync(r => r.GuestHouseBookingId);

			// AdminDecisionBy and CancelledBy (the requester) hold the acting user's AspNetUsers.Id for actions made now and the login
			// username for earlier ones. The Cancellations page prints them as stored, so resolve an id to
			// that user's username (what the page has always shown) and pass any other value through.
			var decisionKeys = rows.SelectMany(c => new[] { c.AdminDecisionBy, c.CancelledBy }).Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!).Distinct().ToList();
			var decisionNames = decisionKeys.Count == 0
				? new Dictionary<string, string?>()
				: await _db.Users.AsNoTracking()
					.Where(u => decisionKeys.Contains(u.Id))
					.ToDictionaryAsync(u => u.Id, u => u.UserName);

			var items = rows.Select(c =>
			{
				var b = c.GuestHouseBooking!;
				var guest = b.Guests.FirstOrDefault();
				var payment = b.Payments.FirstOrDefault();
				refunds.TryGetValue(c.GuestHouseBookingId, out var refund);
				var decisionBy = c.AdminDecisionBy != null && decisionNames.TryGetValue(c.AdminDecisionBy, out var decisionUser) && !string.IsNullOrWhiteSpace(decisionUser)
					? decisionUser
					: c.AdminDecisionBy;
				return new CancellationRequestListItemDto
				{
					CancellationId = c.Id,
					CancellationReference = c.CancellationReference,
					BookingId = b.Id,
					BookingReference = b.BookingReference ?? $"BK{b.Id}",
					GuestHouseName = b.GuestHouse?.Name ?? "",
					RoomType = b.GuestHouseRoom?.RoomType ?? "Room",
					GuestName = guest?.GuestName,
					EmployeeOrDealerCode = guest?.EmployeeOrDealerCode,
					PhoneNumber = guest?.PhoneNumber,
					CheckInDate = b.CheckInDate,
					CheckOutDate = b.CheckOutDate,
					BookingStatus = b.BookingStatus.ToString(),
					PaymentStatus = b.PaymentStatus.ToString(),
					PaymentMethod = payment?.PaymentMethod.ToString() ?? "",
					TotalAmount = b.TotalAmount ?? 0,
					CancellationCharge = c.CancellationCharge ?? 0,
					TaxAdjustment = c.TaxAdjustment ?? 0,
					RefundAmount = c.RefundAmount ?? 0,
					CancellationReason = c.CancellationReason,
					RequestedBy = c.CancelledBy != null && decisionNames.TryGetValue(c.CancelledBy, out var requesterUser) && !string.IsNullOrWhiteSpace(requesterUser) ? requesterUser : c.CancelledBy,
					RequestedAt = c.CancelledAt,
					ApprovalStatus = c.ApprovalStatus.ToString(),
					RefundStatus = c.RefundStatus.ToString(),
					AdminDecisionBy = decisionBy,
					AdminDecisionAt = c.AdminDecisionAt,
					RejectionReason = c.RejectionReason,
					Remarks = c.Remarks,
					RefundReference = refund?.RefundReference,
					EstimatedRefundDate = c.EstimatedRefundDate
				};
			}).ToList();

			return Ok(items);
		}

		// POST /api/GuestHouseFrontOffice/cancellations/{id}/approve
		//
		// Approves the dealer's cancellation request: the booking is cancelled and its room
		// released. No refund is created here - the refund is processed manually outside the
		// application (client requirement), so the request is recorded with RefundStatus Pending
		// when a refund is due.
		//
		// Duplicate safety: an already Approved request returns its current state, and the
		// PendingApproval -> Approved transition is a conditional UPDATE (see
		// GuestHouseRefundStatusSync.FinalizeApprovalAsync), so a concurrent second approve or a
		// reject affects 0 rows.
		[HttpPost("cancellations/{id:int}/approve")]
		public async Task<IActionResult> ApproveCancellation(int id)
		{
			var actorId = GuestHouseReceptionistScope.ActorId(User);
			if (actorId is null)
				return Unauthorized(new { Success = false, Message = "Authentication required." });

			var scope = await GetGuestHouseScopeAsync();
			var cancellation = await _db.Set<GuestHouseBookingCancellation>()
				.AsNoTracking()
				.Include(c => c.GuestHouseBooking!).ThenInclude(b => b.Payments)
				.Where(c => scope == null || scope.Contains(c.GuestHouseBooking!.GuestHouseId))
				.FirstOrDefaultAsync(c => c.Id == id);
			if (cancellation == null || cancellation.GuestHouseBooking == null)
				return NotFound(new { Success = false, Message = "Cancellation request not found." });

			var booking = cancellation.GuestHouseBooking;

			if (cancellation.ApprovalStatus == GuestHouseCancellationApprovalStatus.Approved)
			{
				return Ok(new
				{
					Success = true,
					AlreadyProcessed = true,
					ApprovalStatus = cancellation.ApprovalStatus.ToString(),
					RefundStatus = cancellation.RefundStatus.ToString(),
					Message = "This cancellation has already been approved."
				});
			}
			if (cancellation.ApprovalStatus == GuestHouseCancellationApprovalStatus.Rejected)
				return BadRequest(new { Success = false, Message = "This cancellation request has already been rejected." });

			switch (booking.BookingStatus)
			{
				case GuestHouseBookingStatus.Cancelled:
					return BadRequest(new { Success = false, Message = "This booking is already cancelled." });
				case GuestHouseBookingStatus.Completed:
					return BadRequest(new { Success = false, Message = "A completed stay cannot be cancelled." });
				case GuestHouseBookingStatus.CheckedIn:
					return BadRequest(new { Success = false, Message = "The guest is checked in. Check the guest out instead of cancelling." });
			}

			GuestHouseRefundStatusSync.FinalizeOutcome finalized;
			try
			{
				finalized = await GuestHouseRefundStatusSync.FinalizeApprovalAsync(_db, cancellation.Id, actorId);
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Approving cancellation {CancellationId} (booking {BookingId}) failed.", cancellation.Id, booking.Id);
				return StatusCode(500, new { Success = false, Message = "The approval could not be saved. The booking has NOT been cancelled; please try again." });
			}

			var current = await _db.Set<GuestHouseBookingCancellation>().AsNoTracking().FirstAsync(c => c.Id == cancellation.Id);
			if (finalized == GuestHouseRefundStatusSync.FinalizeOutcome.AlreadyFinalized)
			{
				if (current.ApprovalStatus == GuestHouseCancellationApprovalStatus.Rejected)
					return BadRequest(new { Success = false, Message = "This cancellation request has already been rejected." });
				return Ok(new
				{
					Success = true,
					AlreadyProcessed = true,
					ApprovalStatus = current.ApprovalStatus.ToString(),
					RefundStatus = current.RefundStatus.ToString(),
					Message = "This cancellation has already been approved."
				});
			}

			// Admin approval of a (legacy) cancellation request deliberately sends NO WhatsApp message: the
			// cancellation notification goes only to a customer who cancels through My Bookings.
			var refundAmount = current.RefundAmount ?? 0m;
			return Ok(new
			{
				Success = true,
				AlreadyProcessed = false,
				ApprovalStatus = current.ApprovalStatus.ToString(),
				RefundStatus = current.RefundStatus.ToString(),
				RefundAmount = refundAmount,
				EstimatedRefundDate = current.EstimatedRefundDate,
				Message = refundAmount > 0
					? "Cancellation approved and room released. The refund will be processed manually."
					: "Cancellation approved and room released. No refund was due."
			});
		}

		// POST /api/GuestHouseFrontOffice/cancellations/{id}/reject
		// Records the Admin's rejection only - no refund, the booking stays active and the
		// room stays held.
		[HttpPost("cancellations/{id:int}/reject")]
		public async Task<IActionResult> RejectCancellation(int id, [FromBody] RejectCancellationRequest? request)
		{
			var reason = request?.Reason?.Trim();
			if (string.IsNullOrWhiteSpace(reason))
				return BadRequest(new { Success = false, Message = "Please enter a reason for rejection." });

			var actorId = GuestHouseReceptionistScope.ActorId(User);
			if (actorId is null)
				return Unauthorized(new { Success = false, Message = "Authentication required." });
			var now = DateTime.Now;

			// Receptionist state scope: another state's cancellation is "not found".
			var scope = await GetGuestHouseScopeAsync();
			if (scope != null && !await _db.Set<GuestHouseBookingCancellation>()
					.AnyAsync(c => c.Id == id && scope.Contains(c.GuestHouseBooking!.GuestHouseId)))
				return NotFound(new { Success = false, Message = "Cancellation request not found." });

			// Conditional update so a reject can never race an in-flight approval/refund.
			var updated = await _db.Set<GuestHouseBookingCancellation>()
				.Where(c => c.Id == id
					&& c.ApprovalStatus == GuestHouseCancellationApprovalStatus.PendingApproval
					&& c.RefundStatus != GuestHouseRefundStatus.Processing)
				.ExecuteUpdateAsync(s => s
					.SetProperty(c => c.ApprovalStatus, GuestHouseCancellationApprovalStatus.Rejected)
					.SetProperty(c => c.RejectionReason, reason)
					.SetProperty(c => c.AdminDecisionBy, actorId)
					.SetProperty(c => c.AdminDecisionAt, now));

			if (updated == 1)
				return Ok(new { Success = true, AlreadyProcessed = false, ApprovalStatus = GuestHouseCancellationApprovalStatus.Rejected.ToString(), Message = "Cancellation request rejected." });

			var existing = await _db.Set<GuestHouseBookingCancellation>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == id);
			if (existing == null)
				return NotFound(new { Success = false, Message = "Cancellation request not found." });
			if (existing.ApprovalStatus == GuestHouseCancellationApprovalStatus.Rejected)
				return Ok(new { Success = true, AlreadyProcessed = true, ApprovalStatus = existing.ApprovalStatus.ToString(), Message = "This request has already been rejected." });
			if (existing.ApprovalStatus == GuestHouseCancellationApprovalStatus.Approved)
				return BadRequest(new { Success = false, Message = "This request has already been approved and cannot be rejected." });
			return Conflict(new { Success = false, Message = "A refund for this request is in progress or unconfirmed, so it cannot be rejected now." });
		}

		// POST /api/GuestHouseFrontOffice/cancellations/{id}/complete-refund
		// Marks a manual refund as Completed with UTR / reference number and actual refund date.
		// STRICT: Allowed ONLY for SDWA Admin.
		[HttpPost("cancellations/{id:int}/complete-refund")]
		public async Task<IActionResult> CompleteManualRefund(int id, [FromBody] CompleteManualRefundRequest? request)
		{
			var actorId = GuestHouseReceptionistScope.ActorId(User);
			if (actorId is null)
				return Unauthorized(new { Success = false, Message = "Authentication required." });

			// Strict SDWA Admin authorization
			var designation = await GuestHouseReceptionistScope.GetDesignationAsync(_db, User);
			var isSdwaAdmin = designation != null && (
				string.Equals(designation.Name, "SDWA_Admin", StringComparison.OrdinalIgnoreCase)
				|| RoleAccessPermissions.HasPage(designation.RoleAccess, PagePermission.SDWAAdmin)
			);

			if (!isSdwaAdmin)
			{
				return StatusCode(StatusCodes.Status403Forbidden, new
				{
					Success = false,
					Message = "Only SDWA Admin is permitted to complete manual refunds."
				});
			}

			if (request == null || string.IsNullOrWhiteSpace(request.RefundReference))
				return BadRequest(new { Success = false, Message = "Please provide a refund reference / UTR number." });

			if (request.RefundDate > DateTime.Today.AddDays(1))
				return BadRequest(new { Success = false, Message = "Refund date cannot be in the future." });

			var refundDate = request.RefundDate == default ? DateTime.Now : request.RefundDate;

			var cancellation = await _db.Set<GuestHouseBookingCancellation>()
				.Include(c => c.GuestHouseBooking!)
				.FirstOrDefaultAsync(c => c.Id == id);
			if (cancellation == null || cancellation.GuestHouseBooking == null)
				return NotFound(new { Success = false, Message = "Cancellation request not found." });

			if (cancellation.RefundStatus == GuestHouseRefundStatus.Completed)
			{
				return Ok(new
				{
					Success = true,
					AlreadyProcessed = true,
					RefundStatus = GuestHouseRefundStatus.Completed.ToString(),
					Message = "This refund has already been marked as Completed."
				});
			}

			if (cancellation.RefundStatus != GuestHouseRefundStatus.Pending)
			{
				return BadRequest(new
				{
					Success = false,
					Message = $"Cannot complete refund with status {cancellation.RefundStatus}."
				});
			}

			if (cancellation.GuestHouseBooking.BookingStatus != GuestHouseBookingStatus.Cancelled)
			{
				return BadRequest(new
				{
					Success = false,
					Message = "Only cancelled bookings can have refunds completed."
				});
			}

			await using var tx = await _db.Database.BeginTransactionAsync();

			var now = DateTime.Now;
			cancellation.RefundStatus = GuestHouseRefundStatus.Completed;
			cancellation.AdminDecisionBy = actorId;
			cancellation.AdminDecisionAt = now;
			if (!string.IsNullOrWhiteSpace(request.Remarks))
			{
				cancellation.Remarks = request.Remarks;
			}
			else
			{
				cancellation.Remarks = $"Manual refund completed. Ref/UTR: {request.RefundReference}";
			}

			var refund = await _db.Set<GuestHouseBookingRefund>()
				.FirstOrDefaultAsync(r => r.GuestHouseBookingId == cancellation.GuestHouseBookingId);
			if (refund == null)
			{
				refund = new GuestHouseBookingRefund
				{
					GuestHouseBookingId = cancellation.GuestHouseBookingId,
					GuestHouseBookingCancellationId = cancellation.Id,
					OriginalAmount = cancellation.GuestHouseBooking.TotalAmount ?? cancellation.RefundAmount ?? 0m,
					RefundAmount = cancellation.RefundAmount ?? 0m,
					CreatedAt = now
				};
				_db.Set<GuestHouseBookingRefund>().Add(refund);
			}
			refund.RefundStatus = GuestHouseRefundStatus.Completed;
			refund.RefundReference = request.RefundReference.Trim();
			refund.ProcessedAt = refundDate;
			refund.UpdatedAt = now;

			await _db.SaveChangesAsync();
			await tx.CommitAsync();

			return Ok(new
			{
				Success = true,
				AlreadyProcessed = false,
				RefundStatus = GuestHouseRefundStatus.Completed.ToString(),
				RefundReference = refund.RefundReference,
				ProcessedAt = refundDate,
				Message = "Manual refund marked as Completed successfully."
			});
		}

		// =====================================================================
		//  BILLING (Generate Bill -> Bill List -> Print / Download Invoice)
		// =====================================================================

		// GET /api/GuestHouseFrontOffice/bills/booking/{bookingId}
		// Returns the booking data needed to build the Generate Bill page, pre-filled
		// with default room / additional-bed line items computed from the booking.
		// Also returns whether a bill already exists (to prevent duplicate generation).
		[HttpGet("bills/booking/{bookingId:int}")]
		public async Task<IActionResult> GetBillDraft(int bookingId)
		{
			var booking = await LoadBookingAsync(bookingId);
			if (booking == null)
				return NotFound(new { Success = false, Message = "Booking not found." });

			return await BuildBillDraftAsync(booking);
		}

		// GET /api/GuestHouseFrontOffice/bills/booking/byref/{reference}
		// Same as the numeric draft lookup but resolves the booking by its reference string.
		[HttpGet("bills/booking/byref/{reference}")]
		public async Task<IActionResult> GetBillDraftByReference(string reference)
		{
			if (string.IsNullOrWhiteSpace(reference))
				return BadRequest(new { Success = false, Message = "Booking reference is required." });

			var scope = await GetGuestHouseScopeAsync();
			var booking = await _db.GuestHouseBookings
				.Include(b => b.GuestHouse)
				.Include(b => b.GuestHouseRoom)
				.Include(b => b.Guests)
				.Include(b => b.Payments)
				.Where(b => scope == null || scope.Contains(b.GuestHouseId))
				.FirstOrDefaultAsync(b => b.BookingReference == reference.Trim());

			if (booking == null)
				return NotFound(new { Success = false, Message = "Booking not found for the given reference." });

			return await BuildBillDraftAsync(booking);
		}

		// GET /api/GuestHouseFrontOffice/billing/completed?date=yyyy-MM-dd  (single-day, backward-compatible)
		// GET /api/GuestHouseFrontOffice/billing/completed?from=yyyy-MM-dd&to=yyyy-MM-dd  (date range)
		// Returns the bookings that are eligible for bill generation within the specified
		// date window (matched against the actual check-out / completion date). When no
		// date parameters are supplied, defaults to today. Only COMPLETED bookings whose
		// payment has been received are returned. Each row also reports whether a bill
		// already exists for the booking.
		[HttpGet("billing/completed")]
		public async Task<IActionResult> GetCompletedBookingsForBilling([FromQuery] DateTime? date, [FromQuery] DateTime? from, [FromQuery] DateTime? to)
		{
			DateTime rangeFrom;
			DateTime rangeTo;

			if (from.HasValue || to.HasValue)
			{
				rangeFrom = (from ?? DateTime.Today).Date;
				rangeTo = (to ?? DateTime.Today).Date.AddDays(1);
			}
			else
			{
				var target = date?.Date ?? DateTime.Today;
				rangeFrom = target;
				rangeTo = target.AddDays(1);
			}

			var scope = await GetGuestHouseScopeAsync();
			var bookings = await _db.GuestHouseBookings
				.AsNoTracking()
				.Where(b => scope == null || scope.Contains(b.GuestHouseId))
				.Where(b =>
					b.BookingStatus == GuestHouseBookingStatus.Completed
					&& (b.PaymentStatus == GuestHousePaymentStatus.Paid
						|| b.Payments.Any(p => p.PaymentStatus == GuestHousePaymentStatus.Paid))
					&& b.ActualCheckOutAt != null
					&& b.ActualCheckOutAt.Value >= rangeFrom
					&& b.ActualCheckOutAt.Value < rangeTo)
				.Include(b => b.GuestHouse)
				.Include(b => b.GuestHouseRoom)
				.Include(b => b.Guests)
				.OrderBy(b => b.ActualCheckOutAt)
				.ToListAsync();

			var existingBillBookingIds = await _db.GuestHouseBills
				.AsNoTracking()
				.Select(b => b.GuestHouseBookingId)
				.ToListAsync();

			var list = bookings.Select(b =>
			{
				var guest = b.Guests.FirstOrDefault();
				var hasBill = existingBillBookingIds.Contains(b.Id);
				return new CompletedBookingForBillingDto
				{
					BookingId = b.Id,
					BookingReference = b.BookingReference ?? $"BK{b.Id}",
					GuestName = guest?.GuestName,
					GuestHouseName = b.GuestHouse?.Name ?? "",
					RoomNumber = ResolveBillRoomNumber(b),
					RoomType = b.GuestHouseRoom?.RoomType ?? "Room",
					CheckInDate = b.ActualCheckInAt ?? (b.CheckInDate.HasValue ? b.CheckInDate.Value.Date.Add(b.CheckInTime ?? TimeSpan.Zero) : (DateTime?)null),
					CheckOutDate = b.ActualCheckOutAt,
					Amount = b.TotalAmount ?? 0,
					PaymentStatus = b.PaymentStatus,
					HasBill = hasBill
				};
			}).ToList();

			return Ok(new
			{
				Date = rangeFrom,
				Count = list.Count,
				Bookings = list
			});
		}

		// GET /api/GuestHouseFrontOffice/bills
		// GET /api/GuestHouseFrontOffice/bills?from=yyyy-MM-dd&to=yyyy-MM-dd
		// Returns generated bills (Bill List page), most recent first.
		// Optional from/to filter by BillDate.
		[HttpGet("bills")]
		public async Task<IActionResult> GetBills([FromQuery] DateTime? from, [FromQuery] DateTime? to)
		{
			var scope = await GetGuestHouseScopeAsync();
			var query = _db.GuestHouseBills.AsNoTracking()
				.Where(b => scope == null || scope.Contains(b.GuestHouseBooking!.GuestHouseId))
				.AsQueryable();

			if (from.HasValue)
				query = query.Where(b => b.BillDate >= from.Value.Date);
			if (to.HasValue)
				query = query.Where(b => b.BillDate < to.Value.Date.AddDays(1));

			var bills = await query.OrderByDescending(b => b.BillDate).ToListAsync();
			var creditBookingIds = bills
				.Where(b => b.PaymentMethod == GuestHousePaymentMethod.Credit)
				.Select(b => b.GuestHouseBookingId)
				.Distinct()
				.ToList();
			var creditPayments = creditBookingIds.Count == 0
				? new List<GuestHouseBookingPayment>()
				: await _db.GuestHouseBookingPayments
					.AsNoTracking()
					.Where(p => creditBookingIds.Contains(p.GuestHouseBookingId)
						&& p.PaymentStatus == GuestHousePaymentStatus.Paid
						&& p.PaymentReference != null
						&& p.PaymentReference.StartsWith(GuestHouseCreditSettlement.PaymentReferencePrefix))
					.ToListAsync();

			var items = bills.Select(b =>
			{
				var settled = b.PaymentMethod == GuestHousePaymentMethod.Credit
					? Math.Round(creditPayments.Where(p => GuestHouseCreditSettlement.IsSettlementForBill(p, b.Id)).Sum(p => p.Amount), 2, MidpointRounding.AwayFromZero)
					: (b.PaymentStatus == GuestHousePaymentStatus.Paid ? b.BalanceAmount : 0m);
				var remainingCredit = b.PaymentMethod == GuestHousePaymentMethod.Credit && b.PaymentStatus != GuestHousePaymentStatus.Paid
					? Math.Max(0m, Math.Round(b.BalanceAmount - settled, 2, MidpointRounding.AwayFromZero))
					: 0m;

				return new BillListItemDto
				{
					BillId = b.Id,
					BillNumber = b.BillNumber ?? $"BILL-{b.Id:000000}",
					BookingReference = b.BookingReference ?? $"BK{b.GuestHouseBookingId}",
					BookingId = b.GuestHouseBookingId,
					GuestName = b.GuestName,
					GuestHouseName = b.GuestHouseName,
					RoomNumber = b.RoomNumber,
					BillDate = b.BillDate,
					CheckInDate = b.CheckInAt,
					CheckOutDate = b.CheckOutAt,
					TotalAmount = b.TotalAmount,
					BalanceAmount = b.BalanceAmount,
					SettledAmount = settled,
					RemainingCreditAmount = remainingCredit,
					PaymentStatus = (int)b.PaymentStatus,
					PaymentMethod = (int)b.PaymentMethod
				};
			}).ToList();

			return Ok(items);
		}

		// GET /api/GuestHouseFrontOffice/bill/{billId}
		// Returns a single generated bill with its line items (View Bill).
		[HttpGet("bill/{billId:int}")]
		public async Task<IActionResult> GetBill(int billId)
		{
			var scope = await GetGuestHouseScopeAsync();
			var bill = await _db.GuestHouseBills
				.AsNoTracking()
				.Include(b => b.LineItems)
				.Where(b => scope == null || scope.Contains(b.GuestHouseBooking!.GuestHouseId))
				.FirstOrDefaultAsync(b => b.Id == billId);
			if (bill == null)
				return NotFound(new { Success = false, Message = "Bill not found." });

			var payments = await _db.GuestHouseBookingPayments
				.AsNoTracking()
				.Where(p => p.GuestHouseBookingId == bill.GuestHouseBookingId)
				.ToListAsync();
			var (companyName, gstNumber) = await ResolveGuestCompanyAndGstAsync(bill.GuestHouseBookingId);
			return Ok(ToBillViewDto(bill, companyName, gstNumber, payments));
		}

		// PUT /api/GuestHouseFrontOffice/bill/{billId}/guest-details
		// Updates ONLY Guest Name, Company Name and GSTIN on this individual generated bill.
		// Never updates the booking/guest master record and never recalculates totals or taxes.
		[HttpPut("bill/{billId:int}/guest-details")]
		public async Task<IActionResult> UpdateBillGuestDetails(int billId, [FromBody] UpdateBillGuestDetailsRequest? request)
		{
			var actorId = GuestHouseReceptionistScope.ActorId(User);
			if (actorId is null)
				return Unauthorized(new { Success = false, Message = "Authentication required." });

			if (request == null || string.IsNullOrWhiteSpace(request.GuestName))
				return BadRequest(new { Success = false, Message = "Guest Name is required." });

			var scope = await GetGuestHouseScopeAsync();
			var bill = await _db.GuestHouseBills
				.Include(b => b.LineItems)
				.Where(b => scope == null || scope.Contains(b.GuestHouseBooking!.GuestHouseId))
				.FirstOrDefaultAsync(b => b.Id == billId);
			if (bill == null)
				return NotFound(new { Success = false, Message = "Bill not found." });

			bill.GuestName = request.GuestName.Trim();
			bill.CompanyName = string.IsNullOrWhiteSpace(request.CompanyName) ? "" : request.CompanyName.Trim();
			bill.GstinNumber = string.IsNullOrWhiteSpace(request.GstinNumber) ? "" : request.GstinNumber.Trim();
			bill.UpdatedBy = actorId;
			bill.UpdatedAt = DateTime.Now;

			await _db.SaveChangesAsync();

			var payments = await _db.GuestHouseBookingPayments
				.AsNoTracking()
				.Where(p => p.GuestHouseBookingId == bill.GuestHouseBookingId)
				.ToListAsync();
			var (companyName, gstNumber) = await ResolveGuestCompanyAndGstAsync(bill.GuestHouseBookingId);
			return Ok(ToBillViewDto(bill, companyName, gstNumber, payments));
		}

		// POST /api/GuestHouseFrontOffice/bill/{billId}/settle-credit
		// Records an authorized Front Office collection against an unpaid Credit bill.
		// Preserves pre-stay AdvancePayment accounting and prevents duplicate settlements or overpayments.
		[HttpPost("bill/{billId:int}/settle-credit")]
		public async Task<IActionResult> SettleCreditBill(int billId, [FromBody] SettleCreditBillRequest? request)
		{
			var actorId = GuestHouseReceptionistScope.ActorId(User);
			if (actorId is null)
				return Unauthorized(new { Success = false, Message = "Authentication required." });

			if (request == null || billId <= 0)
				return BadRequest(new { Success = false, Message = "Invalid settlement request." });

			var amount = Math.Round(request.Amount, 2, MidpointRounding.AwayFromZero);
			if (amount <= 0m)
				return BadRequest(new { Success = false, Message = "Collection amount must be greater than zero." });

			if (!Enum.IsDefined(typeof(GuestHousePaymentMethod), request.CollectionMethod))
				return BadRequest(new { Success = false, Message = "Invalid payment collection method." });

			var collectionMethod = (GuestHousePaymentMethod)request.CollectionMethod;
			if (collectionMethod != GuestHousePaymentMethod.Cash
				&& collectionMethod != GuestHousePaymentMethod.UPI
				&& collectionMethod != GuestHousePaymentMethod.Card
				&& collectionMethod != GuestHousePaymentMethod.NetBanking
				&& collectionMethod != GuestHousePaymentMethod.Razorpay)
			{
				return BadRequest(new { Success = false, Message = "Credit settlement must use Cash, UPI, Card, Net Banking or Razorpay." });
			}

			var paymentReference = (request.PaymentReference ?? "").Trim();
			if (string.IsNullOrWhiteSpace(paymentReference))
				return BadRequest(new { Success = false, Message = "Payment reference is required." });
			if (paymentReference.Length > 100)
				return BadRequest(new { Success = false, Message = "Payment reference must be 100 characters or fewer." });

			if (request.SettlementDate == default || request.SettlementDate.Date > Clock().Date.AddDays(1))
				return BadRequest(new { Success = false, Message = "Please enter a valid settlement date." });

			await using var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable);

			var scope = await GetGuestHouseScopeAsync();
			var bill = await _db.GuestHouseBills
				.Include(b => b.GuestHouseBooking!)
				.ThenInclude(bk => bk.Payments)
				.Where(b => scope == null || scope.Contains(b.GuestHouseBooking!.GuestHouseId))
				.FirstOrDefaultAsync(b => b.Id == billId);
			if (bill == null)
				return NotFound(new { Success = false, Message = "Bill not found." });

			if (bill.PaymentMethod != GuestHousePaymentMethod.Credit)
				return BadRequest(new { Success = false, Message = "Only Credit bills can be settled through this action." });

			var booking = bill.GuestHouseBooking!;
			var existingSettlements = booking.Payments
				.Where(p => GuestHouseCreditSettlement.IsSettlementForBill(p, bill.Id)
					&& p.PaymentStatus == GuestHousePaymentStatus.Paid)
				.ToList();
			var alreadySettled = Math.Round(existingSettlements.Sum(p => p.Amount), 2, MidpointRounding.AwayFromZero);
			var remaining = Math.Round(bill.BalanceAmount - alreadySettled, 2, MidpointRounding.AwayFromZero);

			if (bill.PaymentStatus == GuestHousePaymentStatus.Paid || remaining <= 0m)
				return Conflict(new { Success = false, Message = "This credit bill has already been fully settled." });

			if (amount > remaining)
				return BadRequest(new { Success = false, Message = $"Collection amount (₹{amount:0.00}) exceeds the remaining unpaid credit balance (₹{remaining:0.00})." });

			if (existingSettlements.Any(p => string.Equals(p.TransactionId?.Trim(), paymentReference, StringComparison.OrdinalIgnoreCase)))
				return Conflict(new { Success = false, Message = "A settlement with this payment reference has already been recorded for this bill." });

			var now = Clock();
			var seq = existingSettlements.Count + 1;
			var remarks = string.IsNullOrWhiteSpace(request.Remarks) ? null : request.Remarks.Trim();
			var auditNote = $"Bill:{bill.BillNumber};By:{actorId}" + (remarks != null ? $";Remarks:{remarks}" : "");

			booking.Payments.Add(new GuestHouseBookingPayment
			{
				PaymentReference = $"{GuestHouseCreditSettlement.PaymentReferencePrefix}{bill.Id}-{seq}",
				PaymentMethod = collectionMethod,
				PaymentStatus = GuestHousePaymentStatus.Paid,
				Amount = amount,
				TransactionId = paymentReference,
				PaymentDate = request.SettlementDate,
				GatewayResponse = auditNote.Length > 500 ? auditNote[..500] : auditNote,
				CreatedAt = now,
				UpdatedAt = now
			});

			var newSettled = Math.Round(alreadySettled + amount, 2, MidpointRounding.AwayFromZero);
			var newRemaining = Math.Max(0m, Math.Round(bill.BalanceAmount - newSettled, 2, MidpointRounding.AwayFromZero));

			bill.UpdatedBy = actorId;
			bill.UpdatedAt = now;
			if (newRemaining <= 0m)
			{
				bill.PaymentStatus = GuestHousePaymentStatus.Paid;
				if (booking.PaymentStatus != GuestHousePaymentStatus.Paid)
				{
					booking.PaymentStatus = GuestHousePaymentStatus.Paid;
					booking.UpdatedAt = now;
					booking.UpdatedBy = actorId;
				}
			}

			await _db.SaveChangesAsync();
			await transaction.CommitAsync();

			return Ok(new
			{
				Success = true,
				BillId = bill.Id,
				BillNumber = bill.BillNumber,
				SettledAmount = newSettled,
				RemainingCreditAmount = newRemaining,
				PaymentStatus = (int)bill.PaymentStatus,
				Message = newRemaining <= 0m
					? $"Credit bill {bill.BillNumber} has been fully settled."
					: $"Collected ₹{amount:0.00}. Remaining balance: ₹{newRemaining:0.00}."
			});
		}

		// POST /api/GuestHouseFrontOffice/generate-bill
		// Validates and creates a bill against a completed booking. Prevents duplicate bills.
		[HttpPost("generate-bill")]
		public async Task<IActionResult> GenerateBill([FromBody] GenerateBillRequest request)
		{
			var actorId = GuestHouseReceptionistScope.ActorId(User);
			if (actorId is null)
				return Unauthorized(new { Success = false, Message = "Authentication required." });

			if (request == null || request.BookingId <= 0)
				return BadRequest(new { Success = false, Message = "Invalid request." });

			var booking = await LoadBookingAsync(request.BookingId);
			if (booking == null)
				return NotFound(new { Success = false, Message = "Booking not found." });

			if (booking.BookingStatus != GuestHouseBookingStatus.Completed)
				return BadRequest(new { Success = false, Message = "A bill can only be generated for a booking that has been checked out (Completed)." });

			var hasExisting = await _db.GuestHouseBills.AnyAsync(b => b.GuestHouseBookingId == request.BookingId);
			if (hasExisting)
				return BadRequest(new { Success = false, Message = "A bill has already been generated for this booking." });

			if (request.LineItems == null || request.LineItems.Count == 0)
				return BadRequest(new { Success = false, Message = "At least one billing line item is required." });

			if (request.LineItems.Any(i => i.Quantity < 0 || i.Rate < 0 || i.CgstPercent < 0 || i.SgstPercent < 0))
				return BadRequest(new { Success = false, Message = "Quantities, rates and GST percentages must not be negative." });

			if (!Enum.IsDefined(typeof(GuestHousePaymentMethod), request.PaymentMethod))
				return BadRequest(new { Success = false, Message = "Invalid payment method." });

			var requestedMethod = (GuestHousePaymentMethod)request.PaymentMethod;
			var isComplimentaryBooking = booking.Payments.Any(p => p.PaymentMethod == GuestHousePaymentMethod.Complimentary);
			if (isComplimentaryBooking && requestedMethod != GuestHousePaymentMethod.Complimentary)
				return BadRequest(new { Success = false, Message = "Employee Stay bookings must be billed using Employee Stay payment method." });
			if (!isComplimentaryBooking && requestedMethod == GuestHousePaymentMethod.Complimentary)
				return BadRequest(new { Success = false, Message = "Employee Stay payment method is only valid for complimentary employee stays." });

			// The effective GST for the predefined room / additional-beds / food lines is the
			// booking's own persisted tax rate (same derivation as the bill draft), so the
			// server never trusts a client-supplied CGST/SGST percentage for them.
			var subTotalForTax = booking.SubTotal ?? 0m;
			var totalGstPercent = subTotalForTax > 0m
				? Math.Round(((booking.TaxAmount ?? 0m) / subTotalForTax) * 100m, 2)
				: 0m;
			var bookingCgstPercent = Math.Round(totalGstPercent / 2m, 2);
			var bookingSgstPercent = Math.Round(totalGstPercent / 2m, 2);

			// Build line items and compute taxes dynamically per line.
			var lineItems = new List<GuestHouseBillLineItem>();
			decimal subtotal = 0m;
			// Bill-level CGST/SGST are rounded ONCE on the exact (unrounded) sum across every line,
			// not by summing each line's own already-rounded tax - summing per-line roundings can
			// overstate the total (e.g. two Rs.1.00 lines at 2.5% each round 0.025 up to 0.03,
			// giving 0.06 instead of the exact 0.05 for the combined Rs.2.00 taxable amount). Each
			// line's own CgstAmount/SgstAmount below is still independently rounded for row display.
			decimal cgstTotalExact = 0m;
			decimal sgstTotalExact = 0m;

			// Late Check-Out and Extra Beds are always server-owned. User-entered food rows submitted
			// from Generate Bill are accepted cleanly and taxed at the booking's persisted GST rate.
			var requestLines = request.LineItems
				.Where(i => !(i.Description ?? "").Contains("Late Check-Out", StringComparison.OrdinalIgnoreCase)
					&& !IsExtraBedLine(i.Description))
				.ToList();
			var serverExtraBedLine = BuildExtraBedLine(booking, bookingCgstPercent, bookingSgstPercent);
			if (serverExtraBedLine != null)
				requestLines.Add(serverExtraBedLine);
			var serverLateLine = BuildLateChargeLine(booking, bookingCgstPercent, bookingSgstPercent);
			if (serverLateLine != null)
				requestLines.Add(serverLateLine);
			if (requestLines.Count == 0)
				return BadRequest(new { Success = false, Message = "At least one billing line item is required." });

			foreach (var li in requestLines)
			{
				var desc = li.Description ?? "";
				var description = desc;
				var cgstPercent = li.CgstPercent;
				var sgstPercent = li.SgstPercent;

				if (desc.Contains("Room Charge", StringComparison.OrdinalIgnoreCase))
				{
					// System line: description and GST come from the booking, never the client.
					description = $"{booking.GuestHouseRoom?.RoomType ?? "Room"} - Room Charge";
					cgstPercent = bookingCgstPercent;
					sgstPercent = bookingSgstPercent;
				}
				else if (IsExtraBedLine(desc))
				{
					description = ExtraBedBillLineDescription;
					cgstPercent = bookingCgstPercent;
					sgstPercent = bookingSgstPercent;
				}
				else if (li.IsFoodBill || desc.Equals("Food Bill", StringComparison.OrdinalIgnoreCase))
				{
					description = string.IsNullOrWhiteSpace(desc) ? "Food Bill" : desc;
					cgstPercent = bookingCgstPercent;
					sgstPercent = bookingSgstPercent;
				}
				else if (desc.Equals("Laundry / Others", StringComparison.OrdinalIgnoreCase))
				{
					description = "Laundry / Others";
					cgstPercent = 0m;
					sgstPercent = 0m;
				}

				var amount = Math.Round(li.Quantity * li.Rate, 2, MidpointRounding.AwayFromZero);
				var cgst = Math.Round(amount * (cgstPercent / 100m), 2, MidpointRounding.AwayFromZero);
				var sgst = Math.Round(amount * (sgstPercent / 100m), 2, MidpointRounding.AwayFromZero);

				subtotal += amount;
				cgstTotalExact += amount * (cgstPercent / 100m);
				sgstTotalExact += amount * (sgstPercent / 100m);

				lineItems.Add(new GuestHouseBillLineItem
				{
					Description = description,
					Quantity = li.Quantity,
					Rate = li.Rate,
					Amount = amount,
					CgstPercent = cgstPercent,
					SgstPercent = sgstPercent,
					CgstAmount = cgst,
					SgstAmount = sgst,
					LineTotal = amount + cgst + sgst,
					CreatedAt = DateTime.Now
				});
			}

			subtotal = Math.Round(subtotal, 2, MidpointRounding.AwayFromZero);
			var cgstTotal = Math.Round(cgstTotalExact, 2, MidpointRounding.AwayFromZero);
			var sgstTotal = Math.Round(sgstTotalExact, 2, MidpointRounding.AwayFromZero);

			// Advance Payment and Round Off are never taken from the client:
			//  * advance = the verified, recorded payments of this booking (GuestHouseVerifiedAdvance);
			//  * round off = automatic nearest rupee of (gross - discount), computed by GuestHouseBillMath.
			// A posted advance that disagrees with the verified one means a stale or tampered page: reject,
			// never overwrite. (A posted RoundOff is simply ignored - the server value is authoritative.)
			var discount = Math.Max(0, request.Discount ?? 0);
			var advance = GuestHouseVerifiedAdvance.Compute(booking);
			var grossTotal = subtotal + cgstTotal + sgstTotal;

			if (request.AdvancePayment.HasValue && request.AdvancePayment.Value != advance)
				return Conflict(new { Success = false, Message = "The advance payment received for this booking does not match the page. It cannot be edited here - please reload the bill and try again." });

			// Validation: discount cannot exceed the amount, and cannot push the payable below the money already received.
			if (discount > grossTotal)
				return BadRequest(new { Success = false, Message = "Discount cannot exceed the total bill amount." });
			var calc = SPIC.Core.Billing.GuestHouseBillMath.Compute(grossTotal, discount, advance);
			var roundOff = calc.RoundOff;
			var balance = calc.Balance;
			if (balance < 0)
				return BadRequest(new { Success = false, Message = "Payable amount cannot be less than the advance payment already received. Reduce the discount; refunds are handled through the refund process." });

			var guest = booking.Guests.FirstOrDefault();
			var payment = MainPayment(booking);
			var (resolvedCompany, resolvedGst) = await ResolveGuestCompanyAndGstAsync(booking.Id);

			if (requestedMethod == GuestHousePaymentMethod.Credit && balance <= 0m)
				return BadRequest(new { Success = false, Message = "Credit billing is only allowed when the balance payable is greater than zero." });

			// Credit bills always remain unpaid (Pending) until an authorized Front Office settlement
			// collection is recorded; existing pre-stay AdvancePayment accounting is unchanged.
			var billPaymentStatus = requestedMethod == GuestHousePaymentMethod.Credit
				? GuestHousePaymentStatus.Pending
				: (request.PaymentReceived ? GuestHousePaymentStatus.Paid : GuestHousePaymentStatus.Pending);

			var bill = new GuestHouseBill
			{
				BillNumber = await GenerateBillNumberAsync(),
				GuestHouseBookingId = booking.Id,
				BillDate = DateTime.Now,
				BookingReference = booking.BookingReference ?? $"BK{booking.Id}",
				// SDWA corrections #8: an edited value on THIS request overrides the snapshot for this
				// bill only - the booking's own GuestHouseBookingGuest row above is never written to.
				GuestName = !string.IsNullOrWhiteSpace(request.GuestName) ? request.GuestName.Trim() : guest?.GuestName,
				CompanyName = request.CompanyName != null ? request.CompanyName.Trim() : (guest?.CompanyName ?? resolvedCompany),
				GstinNumber = request.GstinNumber != null ? request.GstinNumber.Trim() : (guest?.GstinNumber ?? resolvedGst),
				Address = guest?.Address,
				Email = guest?.Email,
				PhoneNumber = guest?.PhoneNumber,
				GuestHouseName = booking.GuestHouse?.Name ?? "",
				RoomNumber = ResolveBillRoomNumber(booking),
				RoomType = booking.GuestHouseRoom?.RoomType ?? "Room",
				CheckInAt = booking.ActualCheckInAt ?? (booking.CheckInDate.HasValue ? booking.CheckInDate.Value.Date.Add(booking.CheckInTime ?? TimeSpan.Zero) : (DateTime?)null),
				CheckOutAt = booking.ActualCheckOutAt ?? (booking.CheckOutDate.HasValue ? booking.CheckOutDate.Value.Date.Add(booking.CheckOutTime ?? TimeSpan.Zero) : (DateTime?)null),
				NumberOfNights = booking.NumberOfNights ?? request.LineItems.Sum(i => (int)Math.Ceiling(i.Quantity)),
				NumberOfRooms = booking.NumberOfRooms,
				NumberOfPersons = booking.NumberOfPersons ?? guest?.NumberOfPersons,
				ExtraBeds = booking.ExtraCotQuantity,
				Subtotal = subtotal,
				CgstAmount = cgstTotal,
				SgstAmount = sgstTotal,
				TotalAmount = grossTotal,
				Discount = discount,
				AdvancePayment = advance,
				RoundOff = roundOff,
				BalanceAmount = balance,
				Remarks = request.Remarks,
				PaymentMethod = requestedMethod,
				PaymentStatus = billPaymentStatus,
				CreatedBy = actorId,
				CreatedAt = DateTime.Now,
				UpdatedBy = actorId,
				UpdatedAt = DateTime.Now,
				LineItems = lineItems
			};

			// If the bill is settled now (and not Credit), reflect that on the booking's payment too.
			if (billPaymentStatus == GuestHousePaymentStatus.Paid && requestedMethod != GuestHousePaymentMethod.Credit && booking.PaymentStatus != GuestHousePaymentStatus.Paid)
			{
				booking.PaymentStatus = GuestHousePaymentStatus.Paid;
				booking.UpdatedAt = DateTime.Now;
				booking.UpdatedBy = actorId;
				if (payment != null)
				{
					payment.PaymentStatus = GuestHousePaymentStatus.Paid;
					payment.PaymentDate = DateTime.Now;
					payment.UpdatedAt = DateTime.Now;
				}
			}

			_db.GuestHouseBills.Add(bill);
			await _db.SaveChangesAsync();

			return Ok(new
			{
				Success = true,
				BillId = bill.Id,
				BillNumber = bill.BillNumber,
				Message = "Bill generated successfully."
			});
		}

		// GET /api/GuestHouseFrontOffice/bill/{billId}/pdf
		// Generates a print-ready / downloadable Guest House invoice (QuestPDF, reuse of the
		// existing WelfareApplicationPdfBuilder pattern).
		[HttpGet("bill/{billId:int}/pdf")]
		public async Task<IActionResult> GetBillPdf(int billId)
		{
			var scope = await GetGuestHouseScopeAsync();
			var bill = await _db.GuestHouseBills
				.AsNoTracking()
				.Include(b => b.LineItems)
				.Where(b => scope == null || scope.Contains(b.GuestHouseBooking!.GuestHouseId))
				.FirstOrDefaultAsync(b => b.Id == billId);
			if (bill == null)
				return NotFound(new { Success = false, Message = "Bill not found." });

			try
			{
				var (companyName, gstNumber) = await ResolveGuestCompanyAndGstAsync(bill.GuestHouseBookingId);
				var bytes = GuestHouseInvoicePdfBuilder.Build(ToBillViewDto(bill, companyName, gstNumber));
				var fileName = $"{bill.BillNumber ?? $"BILL-{bill.Id:000000}"}.pdf";
				return File(bytes, "application/pdf", fileName);
			}
			catch (Exception)
			{
				return StatusCode(500, new { Success = false, Message = "Failed to generate the invoice PDF. Please try again." });
			}
		}

		private async Task<string> GenerateBillNumberAsync()
		{
			// Monotonic, collision-safe bill reference.
			var datePart = DateTime.Now.ToString("yyyyMMdd");
			var last = await _db.GuestHouseBills
				.AsNoTracking()
				.OrderByDescending(b => b.Id)
				.Select(b => b.Id)
				.FirstOrDefaultAsync();
			return $"BILL-{datePart}-{(last + 1):0000}";
		}

		// The guest's Company Name (captured on the booking's guest record) and GST No
		// (looked up from the Dealer master by the Employee/Dealer Code entered for the
		// stay, when it resolves to a registered dealer) shown on the Tax Invoice. Neither
		// is persisted on GuestHouseBill, so it is resolved live from the still-intact
		// booking/guest/dealer data every time the bill is viewed or printed.
		private async Task<(string? CompanyName, string? GstNumber)> ResolveGuestCompanyAndGstAsync(int guestHouseBookingId) =>
			await GuestHouseBillPdfHelper.ResolveGuestCompanyAndGstAsync(_db, guestHouseBookingId);

		// Single source of truth shared with the customer-side Download Invoice so the PDF
		// is byte-identical to the Front Office / Admin download (see GuestHouseBillPdfHelper).
		private static BillViewDto ToBillViewDto(
			GuestHouseBill bill,
			string? companyName = null,
			string? gstNumber = null,
			IReadOnlyList<GuestHouseBookingPayment>? payments = null) =>
			GuestHouseBillPdfHelper.ToBillViewDto(bill, companyName, gstNumber, payments);

		private async Task<IActionResult> BuildBillDraftAsync(GuestHouseBooking booking)
		{
			if (booking.BookingStatus != GuestHouseBookingStatus.Completed)
				return BadRequest(new { Success = false, Message = "A bill can only be generated for a booking that has been checked out (Completed)." });

			var guest = booking.Guests.FirstOrDefault();

			// A genuine "advance" is money actually paid before/at check-in (e.g. an online
			// payment taken at booking time). It must NOT include payment collected at the
			// Front Office check-out gate (RecordPayment) - that is the final settlement for
			// the stay, not a pre-stay advance, and belongs in "Payment received" at billing time.
			var advancePayment = GuestHouseVerifiedAdvance.Compute(booking);

			var existing = await _db.GuestHouseBills
				.AsNoTracking()
				.FirstOrDefaultAsync(b => b.GuestHouseBookingId == booking.Id);

			var nights = Nights(booking);
			var numberOfRooms = booking.NumberOfRooms ?? 1;
			var extraBeds = booking.ExtraCotQuantity ?? 0;

			// Carry the booking's existing GST (as already calculated and persisted at
			// booking time) into the bill line-item CGST/SGST rates, so the pre-filled
			// Generate Bill form and the resulting Tax Invoice PDF show the same GST the
			// Booking Summary calculated. The effective rate is derived from the booking's
			// own persisted TaxAmount/SubTotal - never recomputed and never hard-coded. A
			// flat total rate (e.g. 5%) is split equally into CGST + SGST to match the
			// existing per-line CGST/SGST billing model.
			var subTotalForTax = booking.SubTotal ?? 0m;
			var totalGstPercent = subTotalForTax > 0m
				? Math.Round(((booking.TaxAmount ?? 0m) / subTotalForTax) * 100m, 2)
				: 0m;
			var cgstPercent = Math.Round(totalGstPercent / 2m, 2);
			var sgstPercent = Math.Round(totalGstPercent / 2m, 2);

			var roomLine = new BillLineItemDto
			{
				Description = $"{booking.GuestHouseRoom?.RoomType ?? "Room"} - Room Charge",
				Quantity = numberOfRooms * nights,
				Rate = booking.RoomPrice,
				CgstPercent = cgstPercent,
				SgstPercent = sgstPercent,
				IsEditable = false
			};

			var lines = new List<BillLineItemDto> { roomLine };

			var extraBedLine = BuildExtraBedLine(booking, cgstPercent, sgstPercent);
			if (extraBedLine != null)
				lines.Add(extraBedLine);

			// Late check-out charge: only for stays on which it was actually assessed and collected at
			// check-out (settlement row present). Older completed bookings never get one retroactively.
			var lateLine = BuildLateChargeLine(booking, cgstPercent, sgstPercent);
			if (lateLine != null)
				lines.Add(lateLine);

			var (resolvedCompany, resolvedGst) = await ResolveGuestCompanyAndGstAsync(booking.Id);

			var draft = new BillDraftDto
			{
				BookingId = booking.Id,
				BookingReference = booking.BookingReference ?? $"BK{booking.Id}",
				GuestName = guest?.GuestName,
				CompanyName = guest?.CompanyName ?? resolvedCompany,
				GstinNumber = guest?.GstinNumber ?? resolvedGst,
				Address = guest?.Address,
				Email = guest?.Email,
				PhoneNumber = guest?.PhoneNumber,
				GuestHouseName = booking.GuestHouse?.Name ?? "",
				RoomNumber = ResolveBillRoomNumber(booking),
				RoomType = booking.GuestHouseRoom?.RoomType ?? "Room",
				CheckInAt = booking.ActualCheckInAt ?? (booking.CheckInDate.HasValue ? booking.CheckInDate.Value.Date.Add(booking.CheckInTime ?? TimeSpan.Zero) : (DateTime?)null),
				CheckOutAt = booking.ActualCheckOutAt ?? (booking.CheckOutDate.HasValue ? booking.CheckOutDate.Value.Date.Add(booking.CheckOutTime ?? TimeSpan.Zero) : (DateTime?)null),
				NumberOfNights = nights,
				NumberOfRooms = numberOfRooms,
				NumberOfPersons = booking.NumberOfPersons ?? guest?.NumberOfPersons,
				ExtraBeds = extraBeds,
				LineItems = lines,
				AdvancePayment = advancePayment,
				ExistingBillId = existing?.Id,
				ExistingBillNumber = existing?.BillNumber,
				IsComplimentary = booking.Payments.Any(p => p.PaymentMethod == GuestHousePaymentMethod.Complimentary)
			};

			return Ok(draft);
		}

		// ---- Helpers ----

		// Server clock used for check-out / late-charge timestamps. A property only so the regression
		// harness can pin the time; production always uses the server's DateTime.Now (same clock the
		// rest of this controller stamps), never anything sent by the client.
		public Func<DateTime> Clock { get; set; } = () => GuestHouseRoomInventory.IndiaNow();

		private static int Nights(GuestHouseBooking booking) =>
			booking.NumberOfNights ?? Math.Max(1, (int)((booking.CheckOutDate?.Date ?? booking.CheckInDate?.Date ?? DateTime.Today) - (booking.CheckInDate?.Date ?? DateTime.Today)).TotalDays);

		private static void RecalculateStayCharges(GuestHouseBooking booking)
		{
			var nights = Nights(booking);
			var rooms = Math.Max(1, booking.NumberOfRooms ?? 1);
			var extraBeds = Math.Max(0, booking.ExtraCotQuantity ?? 0);
			var extraBedRate = booking.ExtraCotPrice ?? 0m;
			var subtotal = booking.RoomPrice * rooms * nights + extraBedRate * extraBeds * nights;
			var tax = Math.Round(subtotal * 0.05m, 2, MidpointRounding.AwayFromZero);
			booking.SubTotal = subtotal;
			booking.TaxAmount = tax;
			booking.TotalAmount = subtotal + tax;
		}

		private static bool IsExtraBedLine(string? description) =>
			(description ?? "").Contains("Additional Beds", StringComparison.OrdinalIgnoreCase)
			|| (description ?? "").Contains("Extra Cot", StringComparison.OrdinalIgnoreCase);

		private static BillLineItemDto? BuildExtraBedLine(GuestHouseBooking booking, decimal cgstPercent, decimal sgstPercent)
		{
			var nights = Nights(booking);
			var extraBeds = Math.Max(0, booking.ExtraCotQuantity ?? 0);
			var rate = booking.ExtraCotPrice ?? 0m;
			if (extraBeds == 0 || rate <= 0m)
				return null;
			return new BillLineItemDto
			{
				Description = ExtraBedBillLineDescription,
				Quantity = extraBeds,
				Rate = rate * nights,
				CgstPercent = cgstPercent,
				SgstPercent = sgstPercent,
				IsEditable = false
			};
		}

		// The server-calculated "Late Check-Out Charge" bill line (rooms x extra days at the booking's
		// snapshotted room rate, booking GST), or null when none was assessed at check-out.
		private static BillLineItemDto? BuildLateChargeLine(GuestHouseBooking booking, decimal cgstPercent, decimal sgstPercent)
		{
			if (GuestHouseLateCheckOut.SettlementRow(booking) == null || !booking.ActualCheckOutAt.HasValue)
				return null;
			var late = GuestHouseLateCheckOut.Calculate(booking, booking.ActualCheckOutAt.Value);
			if (!late.HasCharge)
				return null;
			var rooms = Math.Max(1, booking.NumberOfRooms ?? 1);
			return new BillLineItemDto
			{
				Description = GuestHouseLateCheckOut.BillLineDescription,
				Quantity = rooms * late.AdditionalDays,
				Rate = booking.RoomPrice,
				CgstPercent = cgstPercent,
				SgstPercent = sgstPercent,
				IsEditable = false
			};
		}

		// The booking's original payment row (never the late check-out settlement row).
		private static GuestHouseBookingPayment? MainPayment(GuestHouseBooking booking) =>
			booking.Payments.FirstOrDefault(GuestHouseLateCheckOut.IsOriginalPayment);

		// Records (or tops up) the single Late Check-Out settlement row. Idempotent: the row is keyed by a
		// fixed per-booking reference, so repeating the call never creates a second charge.
		private static void RecordLateChargeSettlement(GuestHouseBooking booking, GuestHouseLateCheckOut.Result late)
		{
			var now = DateTime.Now;
			var row = GuestHouseLateCheckOut.SettlementRow(booking);
			if (row == null)
			{
				booking.Payments.Add(new GuestHouseBookingPayment
				{
					PaymentReference = $"{GuestHouseLateCheckOut.PaymentReferencePrefix}{booking.Id}",
					PaymentMethod = GuestHousePaymentMethod.PayAfterStay, // collected at the guest house desk
					PaymentStatus = GuestHousePaymentStatus.Paid,
					Amount = late.Total,
					PaymentDate = now,
					CreatedAt = now,
					UpdatedAt = now
				});
				return;
			}
			row.Amount = Math.Max(row.Amount, late.Total);
			row.PaymentStatus = GuestHousePaymentStatus.Paid;
			row.PaymentDate = now;
			row.UpdatedAt = now;
		}

		private async Task<GuestHouseBooking?> LoadBookingAsync(int bookingId)		{
			var query = _db.GuestHouseBookings
				.Include(b => b.GuestHouse)
				.Include(b => b.GuestHouseRoom).ThenInclude(r => r!.RoomTypeMaster)
				.Include(b => b.Guests)
				.Include(b => b.Payments)
				.Include(b => b.RoomAllocations)
				.Include(b => b.Documents)
				.AsQueryable();

			// Receptionist state scope: a booking of another state's guest house is "not found".
			var scope = await GetGuestHouseScopeAsync();
			if (scope != null)
				query = query.Where(b => scope.Contains(b.GuestHouseId));

			return await query.FirstOrDefaultAsync(b => b.Id == bookingId);
		}

		// Guest house ids the signed-in user may see/operate on, or null when unrestricted.
		// Resolved once per request - see GuestHouseReceptionistScope.
		private List<int>? _guestHouseScope;
		private bool _guestHouseScopeResolved;

		private async Task<List<int>?> GetGuestHouseScopeAsync()
		{
			if (!_guestHouseScopeResolved)
			{
				_guestHouseScope = await GuestHouseReceptionistScope.GetAllowedGuestHouseIdsAsync(_db, User);
				_guestHouseScopeResolved = true;
			}
			return _guestHouseScope;
		}

		// ---- Physical room helpers ----
		//
		// Shared with GuestHouseBookingController through GuestHouseRoomInventory, so booking
		// and the Front Office always derive the same physical room numbers.

		private static List<string> EnumeratePhysicalRoomNumbers(GuestHouseRoom room, int quantity) =>
			GuestHouseRoomInventory.EnumeratePhysicalRoomNumbers(room, quantity);

		private static bool ContainsNumber(IReadOnlyCollection<string> numbers, string roomNumber) =>
			GuestHouseRoomInventory.ContainsNumber(numbers, roomNumber);

		// The exact physical room number(s) actually allocated to a checked-in booking.
		// Returns null when the stay is not yet allocated (the authoritative room number
		// only exists after the Front Office assigns it at check-in) - except for a
		// multi-record booking, whose reserved room numbers are its rows from booking time.
		private static string? AllocatedRoomNumber(GuestHouseBooking booking)
		{
			var allocated = booking.RoomAllocations?
				.Select(a => a.RoomNumber)
				.Where(n => !string.IsNullOrWhiteSpace(n))
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.OrderBy(n => n)
				.ToList();
			return allocated == null || allocated.Count == 0 ? null : string.Join(", ", allocated);
		}

		// The Room No to print on a bill/invoice: prefer the physical room(s) actually
		// assigned by the Front Office (snapshotted onto the booking at Check-Out, since
		// GuestHouseRoomAllocation rows are released at that point). Falls back to the
		// room type's base RoomNumber only for legacy bookings checked out before this
		// snapshot existed.
		private static string? ResolveBillRoomNumber(GuestHouseBooking booking) =>
			!string.IsNullOrWhiteSpace(booking.AllocatedRoomNumber)
				? booking.AllocatedRoomNumber
				: booking.GuestHouseRoom?.RoomNumber;

		// The exact physical room numbers currently free for one inventory record over
		// [checkInDate, checkOutDate) - the authoritative set shown at check-in. See
		// GuestHouseRoomInventory.GetFreePhysicalRoomsAsync (it also counts multi-record bookings
		// that hold this record through reservation rows).
		private Task<GuestHouseRoomInventory.FreeRoomsResult> GetFreePhysicalRoomsAsync(
			int roomId, DateTime checkInDate, DateTime checkOutDate, int excludeBookingId = 0) =>
			GuestHouseRoomInventory.GetFreePhysicalRoomsAsync(_db, roomId, checkInDate, checkOutDate, PendingPaymentHoldCutoff, excludeBookingId);

		// Free physical rooms the Front Office may assign to this booking (its own holds count as
		// free). A single-record booking: its GuestHouseRoomId, exactly as before. A multi-record
		// booking: every record it holds rooms on, combined.
		private async Task<GuestHouseRoomInventory.FreeRoomsResult> GetFreeRoomsForBookingAsync(GuestHouseBooking booking)
		{
			var compatible = await GuestHouseRoomInventory.GetCompatibleFreePhysicalRoomsAsync(
				_db, booking, PendingPaymentHoldCutoff, BusinessDate());
			return new GuestHouseRoomInventory.FreeRoomsResult(compatible.Free, compatible.Occupied);
		}

		private CheckInEligibilityResult CheckInEligibility(GuestHouseBooking booking)
		{
			if (booking.BookingStatus == GuestHouseBookingStatus.CheckedIn)
				return new CheckInEligibilityResult(false, "This booking has already been checked in.");

			if (booking.BookingStatus == GuestHouseBookingStatus.Cancelled)
				return new CheckInEligibilityResult(false, "This booking has been cancelled and cannot be checked in.");

			if (booking.BookingStatus == GuestHouseBookingStatus.Completed)
				return new CheckInEligibilityResult(false, "This booking is already completed.");

			if (booking.BookingStatus != GuestHouseBookingStatus.Confirmed)
				return new CheckInEligibilityResult(false, "Only a valid, confirmed booking can be checked in.");

			// A booking is valid for check-in while the stay window is active in IST (Asia/Kolkata).
			var todayIst = BusinessDate().Date;
			var checkInDate = booking.CheckInDate?.Date;
			var checkOutDate = booking.CheckOutDate?.Date;

			if (checkInDate.HasValue && todayIst < checkInDate.Value)
				return new CheckInEligibilityResult(false, "This booking's check-in date has not arrived yet.");

			if (checkOutDate.HasValue && todayIst > checkOutDate.Value)
				return new CheckInEligibilityResult(false, "This booking's stay period has passed and it can no longer be checked in.");

			return new CheckInEligibilityResult(true, "This booking is eligible for check-in.");
		}

		private static string StatusText(FrontOfficeRoomStatus status) => status switch
		{
			FrontOfficeRoomStatus.Reserved => "Reserved / Booked",
			FrontOfficeRoomStatus.CheckedIn => "Checked-In",
			_ => "Available"
		};

		private sealed record CheckInEligibilityResult(bool CanCheckIn, string Message);

	}

	public enum FrontOfficeRoomStatus
	{
		Available = 0,
		Reserved = 1,
		CheckedIn = 2
	}

	public class FrontOfficeHouseDto
	{
		public int GuestHouseId { get; set; }
		public string GuestHouseName { get; set; } = "";
		public List<FrontOfficeRoomDto> Rooms { get; set; } = new List<FrontOfficeRoomDto>();
	}

	public class FrontOfficeRoomDto
	{
		public int RoomId { get; set; }
		public string? RoomNumber { get; set; }
		public string RoomType { get; set; } = "";
		public int GuestHouseId { get; set; }
		public string GuestHouseName { get; set; } = "";
		public int? Capacity { get; set; }
		public decimal PricePerNight { get; set; }
		public int AvailableQuantity { get; set; }

		public FrontOfficeRoomStatus RoomStatus { get; set; }
		public string StatusText { get; set; } = "";

		public int? CurrentBookingId { get; set; }
		public string? BookingReference { get; set; }
		public string? GuestName { get; set; }
		public DateTime? CheckInDate { get; set; }
		public DateTime? CheckOutDate { get; set; }
		public GuestHouseBookingStatus? BookingStatus { get; set; }
		public GuestHousePaymentStatus? PaymentStatus { get; set; }
		public GuestHousePaymentMethod? PaymentMethod { get; set; }

		/// <summary>
		/// True when this room's occupant came from a real GuestHouseRoomAllocation row (an exact,
		/// persisted room assignment); false when it came from GetRooms' own deterministic
		/// lowest-free-number display assumption for a Confirmed booking with no room allocated yet.
		/// Both count as "Reserved" for the KPI/status, unchanged - this flag only tells the UI
		/// whether the specific room number shown is a confirmed assignment or a display placeholder,
		/// so it can label the difference instead of presenting a guess as a certainty.
		/// </summary>
		public bool IsRoomAllocated { get; set; }
	}

	public enum FrontOfficeBookingPeriod
	{
		Today = 0,     // CheckedIn, or a Confirmed stay that includes the India business date
		Upcoming = 1   // Confirmed stay whose check-in date is after the India business date
	}

	/// <summary>Default Front Office sort priority (requirement: Action Required first, then Pending
	/// Check-In, then Pending Check-Out, then everything else), computed from the booking's own
	/// persisted status and actual scheduled date/time - never from StatusText alone.</summary>
	public enum FrontOfficeActionPriority
	{
		ActionRequired = 0,   // Overdue: CheckedIn past its scheduled check-out, or Confirmed past its scheduled check-in (no-show risk)
		PendingCheckIn = 1,   // Confirmed, scheduled check-in still ahead
		PendingCheckOut = 2,  // CheckedIn, scheduled check-out still ahead
		Other = 3
	}

	/// <summary>One row per booking for the Front Office Booking Details list (GET bookings/active).
	/// Also the single source for the Front Office export (Copy/CSV/Excel/PDF/Print): fields beyond
	/// what the on-screen table renders are included here so every export covers the same, consistent,
	/// already-authorized/filtered row set with no second endpoint or extra round trip.</summary>
	public class FrontOfficeActiveBookingDto
	{
		public int BookingId { get; set; }
		public string BookingReference { get; set; } = "";
		public DateTime BookingCreatedAt { get; set; }
		public int GuestHouseId { get; set; }
		public string GuestHouseName { get; set; } = "";
		public string? GuestHouseLocation { get; set; }
		public string RoomType { get; set; } = "";
		public int NumberOfRooms { get; set; }
		public string? RoomNumber { get; set; }        // Only real allocations; null = assigned at check-in
		public List<string> RoomNumbers { get; set; } = new();  // Same allocations, one entry per physical room
		public bool IsRoomAssigned { get; set; }
		public string? GuestName { get; set; }
		public string? PhoneNumber { get; set; }
		public string? Email { get; set; }
		public string? EmployeeOrDealerCode { get; set; }
		public string? CompanyName { get; set; }
		public string? Designation { get; set; }
		public string? StateName { get; set; }
		public string? RegionName { get; set; }
		public string? HeadquartersName { get; set; }
		public int? NumberOfPersons { get; set; }
		public int ExtraBeds { get; set; }
		public int? NumberOfNights { get; set; }
		public DateTime? CheckInDate { get; set; }
		public TimeSpan? CheckInTime { get; set; }
		public DateTime? CheckOutDate { get; set; }
		public TimeSpan? CheckOutTime { get; set; }
		public DateTime? ActualCheckInAt { get; set; }
		public DateTime? ActualCheckOutAt { get; set; }
		public GuestHouseBookingStatus BookingStatus { get; set; }
		public string StatusText { get; set; } = "";
		public GuestHousePaymentStatus PaymentStatus { get; set; }
		public GuestHousePaymentMethod? PaymentMethod { get; set; }   // Original payment's method (display only)
		public FrontOfficeBookingPeriod Period { get; set; }
		public FrontOfficeActionPriority ActionPriority { get; set; }
		public DateTime? ActionDateTime { get; set; }   // Scheduled date/time driving ActionPriority ordering
		public decimal? RoomCharges { get; set; }
		public decimal? GstAmount { get; set; }
		public decimal? FoodCharges { get; set; }
		public decimal? OtherCharges { get; set; }      // Bill-level only (round-off); null/"N/A" until a bill exists
		public decimal? Discount { get; set; }          // Bill-level only; null/"N/A" until a bill exists
		public decimal? TotalAmount { get; set; }
		public decimal? BalanceAmount { get; set; }     // Bill-level only; null/"N/A" until a bill exists
		public decimal? AdvanceAmount { get; set; }      // Only ever a verified (Paid) payment's amount
		public string? PaymentReference { get; set; }    // Verified payment's TransactionId, else PaymentReference
		public string CancellationStatus { get; set; } = "Not Cancelled"; // This endpoint never returns a Cancelled booking
	}

	public class FrontOfficeBookingDto
	{
		public int BookingId { get; set; }
		public string BookingReference { get; set; } = "";
		public string GuestHouseName { get; set; } = "";
		public string RoomType { get; set; } = "";
		public string? RoomNumber { get; set; }
		public string? GuestName { get; set; }
		public int? NumberOfPersons { get; set; }
		public int ExtraBeds { get; set; }
		public int? Capacity { get; set; }
		public DateTime? CheckInDate { get; set; }
		public TimeSpan? CheckInTime { get; set; }
		public DateTime? CheckOutDate { get; set; }
		public TimeSpan? CheckOutTime { get; set; }
		public GuestHouseBookingStatus BookingStatus { get; set; }
		public GuestHousePaymentStatus PaymentStatus { get; set; }
		public GuestHousePaymentMethod? PaymentMethod { get; set; }
		public bool CanCheckIn { get; set; }
		public string CheckInMessage { get; set; } = "";
		public bool CanCheckOut { get; set; }
		public decimal? TotalAmount { get; set; }
		public DateTime? ActualCheckInAt { get; set; }

		// SDWA corrections #10: advance amount already paid and its payment ID/reference, shown on the
		// Check-In popup. Null unless a payment on this booking is actually verified as Paid (e.g.
		// never set for Pay-After-Stay/Cash/Credit, or for a Razorpay/UPI/Card payment still Pending).
		public decimal? AdvanceAmount { get; set; }
		public string? PaymentReference { get; set; }

		// Exact physical room numbers for the Front Office to choose at check-in.
		public List<string> AvailableRoomNumbers { get; set; } = new List<string>();
		public List<string> AllocatedRoomNumbers { get; set; } = new List<string>();
		public int RequiredRoomNumbers { get; set; }

		// ID Proof document(s) uploaded by the guest, for Front Office reference only.
		public List<FrontOfficeBookingDocumentDto> Documents { get; set; } = new List<FrontOfficeBookingDocumentDto>();
	}

	public class FrontOfficeBookingDocumentDto
	{
		public int DocumentId { get; set; }
		public string? DocumentType { get; set; }
		public string? FileName { get; set; }
		public string? ContentType { get; set; }
		public long? FileSize { get; set; }
	}

	public class CheckOutSummaryDto
	{
		public int BookingId { get; set; }
		public string BookingReference { get; set; } = "";
		public string GuestHouseName { get; set; } = "";
		public string? GuestName { get; set; }
		public string? RoomNumber { get; set; }
		public string RoomType { get; set; } = "";
		public DateTime? CheckInDate { get; set; }
		public DateTime? ActualCheckInAt { get; set; }
		public DateTime? CheckOutDate { get; set; }
		public int? NumberOfPersons { get; set; }
		public int ExtraBeds { get; set; }
		public decimal TotalAmount { get; set; }
		public GuestHousePaymentStatus PaymentStatus { get; set; }
		public GuestHousePaymentMethod? PaymentMethod { get; set; }
		public bool PaymentReceived { get; set; }

		// Late check-out (server-calculated as of now; see GuestHouseLateCheckOut).
		public DateTime ScheduledCheckOutAt { get; set; }
		public DateTime ActualCheckOutAt { get; set; }
		public int GracePeriodMinutes { get; set; }
		public long LateDurationMinutes { get; set; }
		public bool WithinGracePeriod { get; set; }
		public int AdditionalDaysCharged { get; set; }
		public decimal DailyRoomRate { get; set; }
		public decimal LateCheckOutCharge { get; set; }       // before GST
		public decimal LateCheckOutGst { get; set; }
		public decimal LateCheckOutTotal { get; set; }        // incl. GST
		public decimal LateChargeOutstanding { get; set; }    // not yet collected
		public decimal FinalPayableAmount { get; set; }       // booking total + late charge incl. GST
		public bool ReadyForCheckOut { get; set; }            // original paid AND no late charge outstanding
	}

	public class CheckInRequest
	{
		public int BookingId { get; set; }
		public int? NumberOfPersons { get; set; }
		public int? ExtraBeds { get; set; }
		public List<string>? SelectedRoomNumbers { get; set; }    // Exact physical room numbers assigned at check-in (one per booked room)
	}

	public class RecordPaymentRequest
	{
		public int BookingId { get; set; }
		public string? TransactionId { get; set; }
	}

	public class CheckOutRequest
	{
		public int BookingId { get; set; }
	}

	// -------------------- Billing DTOs --------------------

	public class BillLineItemDto
	{
		public string? Description { get; set; }
		public decimal Quantity { get; set; }
		public decimal Rate { get; set; }
		public decimal CgstPercent { get; set; }
		public decimal SgstPercent { get; set; }
		public bool IsEditable { get; set; } = true;
		public bool IsFoodBill { get; set; }
	}

	public class BillDraftDto
	{
		public int BookingId { get; set; }
		public string BookingReference { get; set; } = "";
		public string? GuestName { get; set; }
		public string? CompanyName { get; set; }
		public string? GstinNumber { get; set; }
		public string? Address { get; set; }
		public string? Email { get; set; }
		public string? PhoneNumber { get; set; }
		public string GuestHouseName { get; set; } = "";
		public string? RoomNumber { get; set; }
		public string RoomType { get; set; } = "";
		public DateTime? CheckInAt { get; set; }
		public DateTime? CheckOutAt { get; set; }
		public int NumberOfNights { get; set; }
		public int? NumberOfRooms { get; set; }
		public int? NumberOfPersons { get; set; }
		public int? ExtraBeds { get; set; }
		public List<BillLineItemDto> LineItems { get; set; } = new List<BillLineItemDto>();
		public decimal? AdvancePayment { get; set; }
		public int? ExistingBillId { get; set; }
		public string? ExistingBillNumber { get; set; }

		// True for a free (₹0) employee booking (payment method Complimentary). Lets the
		// Generate Bill page keep the ₹0 Room line so the bill still has a line item.
		public bool IsComplimentary { get; set; }
	}

	public class BillListItemDto
	{
		public int BillId { get; set; }
		public string BillNumber { get; set; } = "";
		public string BookingReference { get; set; } = "";
		public int BookingId { get; set; }
		public string? GuestName { get; set; }
		public string GuestHouseName { get; set; } = "";
		public string? RoomNumber { get; set; }
		public DateTime BillDate { get; set; }
		public DateTime? CheckInDate { get; set; }
		public DateTime? CheckOutDate { get; set; }
		public decimal TotalAmount { get; set; }
		public decimal BalanceAmount { get; set; }
		public decimal SettledAmount { get; set; }
		public decimal RemainingCreditAmount { get; set; }
		public int PaymentStatus { get; set; }
		public int PaymentMethod { get; set; }
	}

	public class UpdateBillGuestDetailsRequest
	{
		public string? GuestName { get; set; }
		public string? CompanyName { get; set; }
		public string? GstinNumber { get; set; }
	}

	public class SettleCreditBillRequest
	{
		public decimal Amount { get; set; }
		public int CollectionMethod { get; set; }
		public string? PaymentReference { get; set; }
		public DateTime SettlementDate { get; set; }
		public string? Remarks { get; set; }
	}

	public class CreditSettlementRecordDto
	{
		public int PaymentId { get; set; }
		public int CollectionMethod { get; set; }
		public string CollectionMethodName { get; set; } = "";
		public string PaymentReference { get; set; } = "";
		public DateTime SettlementDate { get; set; }
		public decimal Amount { get; set; }
		public string? AuditNote { get; set; }
		public DateTime RecordedAt { get; set; }
	}

	public class GenerateBillRequest
	{
		public int BookingId { get; set; }
		public List<BillLineItemDto> LineItems { get; set; } = new List<BillLineItemDto>();
		public decimal? Discount { get; set; }
		public decimal? AdvancePayment { get; set; }
		public decimal? RoundOff { get; set; }
		public bool PaymentReceived { get; set; }
		public int PaymentMethod { get; set; }
		public string? Remarks { get; set; }

		// SDWA corrections #8: optional overrides for THIS bill only. Blank/omitted means "use the
		// booking's own guest record", exactly as before. Never written back to GuestHouseBookingGuest
		// or GuestHouseBooking - see GenerateBill() below, which only ever assigns these onto the new
		// GuestHouseBill row.
		public string? GuestName { get; set; }
		public string? CompanyName { get; set; }
		public string? GstinNumber { get; set; }
	}

	public class BillViewLineItemDto
	{
		public string? Description { get; set; }
		public decimal Quantity { get; set; }
		public decimal Rate { get; set; }
		public string? RateNote { get; set; }
		public decimal Amount { get; set; }
		public decimal CgstPercent { get; set; }
		public decimal SgstPercent { get; set; }
		public decimal CgstAmount { get; set; }
		public decimal SgstAmount { get; set; }
		public decimal LineTotal { get; set; }
	}

	public class BillViewDto
	{
		public int BillId { get; set; }
		public string BillNumber { get; set; } = "";
		public string BookingReference { get; set; } = "";
		public int BookingId { get; set; }
		public DateTime BillDate { get; set; }
		public string? GuestName { get; set; }
		public string? CompanyName { get; set; }
		public string? GstNumber { get; set; }
		public string? Address { get; set; }
		public string? Email { get; set; }
		public string? PhoneNumber { get; set; }
		public string GuestHouseName { get; set; } = "";
		public string? RoomNumber { get; set; }
		public string RoomType { get; set; } = "";
		public DateTime? CheckInAt { get; set; }
		public DateTime? CheckOutAt { get; set; }
		public int? NumberOfNights { get; set; }
		public int? NumberOfRooms { get; set; }
		public int? NumberOfPersons { get; set; }
		public int? ExtraBeds { get; set; }
		public List<BillViewLineItemDto> LineItems { get; set; } = new List<BillViewLineItemDto>();
		public decimal Subtotal { get; set; }
		public decimal CgstAmount { get; set; }
		public decimal SgstAmount { get; set; }
		public decimal TotalAmount { get; set; }
		public decimal Discount { get; set; }
		public decimal AdvancePayment { get; set; }
		public decimal RoundOff { get; set; }
		public decimal BalanceAmount { get; set; }
		public decimal SettledAmount { get; set; }
		public decimal RemainingCreditAmount { get; set; }
		public List<CreditSettlementRecordDto> CreditSettlements { get; set; } = new List<CreditSettlementRecordDto>();
		public string? Remarks { get; set; }
		public int PaymentStatus { get; set; }
		public int PaymentMethod { get; set; }
	}

	public class CompletedBookingForBillingDto
	{
		public int BookingId { get; set; }
		public string BookingReference { get; set; } = "";
		public string? GuestName { get; set; }
		public string GuestHouseName { get; set; } = "";
		public string? RoomNumber { get; set; }
		public string RoomType { get; set; } = "";
		public DateTime? CheckInDate { get; set; }
		public DateTime? CheckOutDate { get; set; }
		public decimal Amount { get; set; }
		public GuestHousePaymentStatus PaymentStatus { get; set; }
		public bool HasBill { get; set; }
	}

	public class RejectCancellationRequest
	{
		public string? Reason { get; set; }
	}

	public class CompleteManualRefundRequest
	{
		public string RefundReference { get; set; } = string.Empty;
		public DateTime RefundDate { get; set; }
		public string? Remarks { get; set; }
	}

	public class CancellationRequestListItemDto
	{
		public int CancellationId { get; set; }
		public string? CancellationReference { get; set; }
		public int BookingId { get; set; }
		public string BookingReference { get; set; } = "";
		public string GuestHouseName { get; set; } = "";
		public string RoomType { get; set; } = "";
		public string? GuestName { get; set; }
		public string? EmployeeOrDealerCode { get; set; }
		public string? PhoneNumber { get; set; }
		public DateTime? CheckInDate { get; set; }
		public DateTime? CheckOutDate { get; set; }
		public string BookingStatus { get; set; } = "";
		public string PaymentStatus { get; set; } = "";
		public string PaymentMethod { get; set; } = "";
		public decimal TotalAmount { get; set; }
		public decimal CancellationCharge { get; set; }
		public decimal TaxAdjustment { get; set; }
		public decimal RefundAmount { get; set; }
		public string? CancellationReason { get; set; }
		public string? RequestedBy { get; set; }
		public DateTime RequestedAt { get; set; }
		public string ApprovalStatus { get; set; } = "";
		public string RefundStatus { get; set; } = "";
		public string? AdminDecisionBy { get; set; }
		public DateTime? AdminDecisionAt { get; set; }
		public string? RejectionReason { get; set; }
		public string? Remarks { get; set; }
		public string? RefundReference { get; set; }
		public DateTime? EstimatedRefundDate { get; set; } // 2-working-day target (client requirement)
	}

	/// <summary>
	/// Read/write gate for the Front Office cluster (Front Office / Generate Bill / Cancellation Requests).
	///
	/// Admin, CorporateAdmin, and SuperAdmin keep every endpoint unrestricted.
	///
	/// Everything else must be an authenticated request whose route maps to a PagePermission that this
	/// user's Designation (Designation.RoleAccess) actually grants.
	///
	/// Reads: Allowed for designations granting GHAdmin, SDWAAdmin, or the endpoint's specific PagePermission.
	/// Writes: Allowed for designations granting GHAdmin, SDWAAdmin, or the endpoint's specific PagePermission
	/// (Front Office / Generate Bill actions for Receptionists; cancellation approve / reject for GHAdmin, SDWAAdmin,
	/// and GuestHouseCancellations).
	/// </summary>
	[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
	internal sealed class GuestHouseFrontOfficeAccessAttribute : Attribute, IAsyncAuthorizationFilter
	{
		public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
		{
			var user = context.HttpContext.User;
			if (user?.Identity?.IsAuthenticated != true)
			{
				context.Result = new UnauthorizedObjectResult(new { Success = false, Message = "Authentication required." });
				return;
			}

			var path = context.HttpContext.Request.Path.Value ?? string.Empty;
			if (path.EndsWith("/complete-refund", StringComparison.OrdinalIgnoreCase))
			{
				var dbCheck = context.HttpContext.RequestServices.GetRequiredService<AppDbContext>();
				var desigCheck = await GuestHouseReceptionistScope.GetDesignationAsync(dbCheck, user);
				var isSdwa = desigCheck != null && (
					string.Equals(desigCheck.Name, "SDWA_Admin", StringComparison.OrdinalIgnoreCase)
					|| RoleAccessPermissions.HasPage(desigCheck.RoleAccess, PagePermission.SDWAAdmin)
				);
				if (!isSdwa)
				{
					context.Result = Forbidden();
					return;
				}
				return;
			}

			// Existing role rule, verbatim from [Authorize(Roles = "Admin,CorporateAdmin")].
			// SuperAdmin is preserved alongside Admin/CorporateAdmin.
			if (user.IsInRole(nameof(AppRole.Admin))
				|| user.IsInRole(nameof(AppRole.CorporateAdmin))
				|| user.IsInRole(nameof(AppRole.SuperAdmin)))
				return;

			// Reads are opened by the Designation's page permission. Actions stay Admin /
			// CorporateAdmin / SuperAdmin only, EXCEPT the Front Office (check-in / payment / check-out) and
			// Generate Bill actions, which users with GHAdmin or SDWAAdmin page permission, or a Receptionist
			// whose Designation grants that page, may perform.
			var isGet = string.Equals(context.HttpContext.Request.Method, "GET", StringComparison.OrdinalIgnoreCase);
			path = context.HttpContext.Request.Path.Value ?? string.Empty;
			var requiredPermission = isGet ? RequiredReadPermission(path) : RequiredActionPermission(path);
			if (requiredPermission is null)
			{
				context.Result = Forbidden();
				return;
			}

			// Designation rule: does THIS user's Designation.RoleAccess grant that PagePermission?
			var db = context.HttpContext.RequestServices.GetRequiredService<AppDbContext>();
			var designation = await GuestHouseReceptionistScope.GetDesignationAsync(db, user);
			if (designation != null)
			{
				if (isGet)
				{
					var hasAdminPermission = GuestHouseReceptionistScope.HasGuestHouseAdminPermission(designation);
					var hasEndpointPermission = RoleAccessPermissions.HasPage(designation.RoleAccess, requiredPermission.Value);

					if (hasAdminPermission || hasEndpointPermission)
						return;
				}
				else
				{
					var writeActions = RequiredWriteActionsFor(path);
					var hasAdminWrite = writeActions.Any(a => GuestHouseReceptionistScope.HasGuestHouseAdminAction(designation, a));
					var hasEndpointWrite = writeActions.Any(a => GuestHouseReceptionistScope.HasAction(designation, requiredPermission.Value, a));

					var isAllowed = hasAdminWrite
						|| (GuestHouseReceptionistScope.IsReceptionist(designation.Name) && hasEndpointWrite)
						|| (requiredPermission == PagePermission.GuestHouseCancellations && hasEndpointWrite)
						|| hasEndpointWrite;

					if (isAllowed)
						return;
				}
			}

			context.Result = Forbidden();
		}

		// Action route -> the PagePermission needed to perform it. Unmapped actions stay closed.
		private static PagePermission? RequiredActionPermission(string path) =>
			path.EndsWith("/checkin", StringComparison.OrdinalIgnoreCase)
				|| path.EndsWith("/pay", StringComparison.OrdinalIgnoreCase)
				|| path.EndsWith("/checkout", StringComparison.OrdinalIgnoreCase)
				|| path.EndsWith("/cancel", StringComparison.OrdinalIgnoreCase)
				|| path.Contains("/food-bills", StringComparison.OrdinalIgnoreCase) ? PagePermission.FrontOffice
			: path.EndsWith("/generate-bill", StringComparison.OrdinalIgnoreCase)
				|| path.EndsWith("/guest-details", StringComparison.OrdinalIgnoreCase)
				|| path.EndsWith("/settle-credit", StringComparison.OrdinalIgnoreCase) ? PagePermission.GenerateBill
			: (path.Contains("/cancellations/", StringComparison.OrdinalIgnoreCase)
				&& (path.EndsWith("/approve", StringComparison.OrdinalIgnoreCase) || path.EndsWith("/reject", StringComparison.OrdinalIgnoreCase) || path.EndsWith("/complete-refund", StringComparison.OrdinalIgnoreCase)))
				? PagePermission.GuestHouseCancellations
			: null;

		// Action route -> the Designation actions needed to perform it (Update, Entry). View-only grants never write.
		private static string[] RequiredWriteActionsFor(string path) =>
			path.EndsWith("/generate-bill", StringComparison.OrdinalIgnoreCase)
				|| path.EndsWith("/guest-details", StringComparison.OrdinalIgnoreCase)
				|| path.EndsWith("/settle-credit", StringComparison.OrdinalIgnoreCase)
				? new[] { "Entry", "Update" }
			: path.EndsWith("/checkin", StringComparison.OrdinalIgnoreCase)
				|| path.EndsWith("/pay", StringComparison.OrdinalIgnoreCase)
				|| path.Contains("/food-bills", StringComparison.OrdinalIgnoreCase)
				? new[] { "Update", "Entry" }
			: path.EndsWith("/checkout", StringComparison.OrdinalIgnoreCase)
				|| path.EndsWith("/cancel", StringComparison.OrdinalIgnoreCase)
				|| path.EndsWith("/approve", StringComparison.OrdinalIgnoreCase)
				|| path.EndsWith("/reject", StringComparison.OrdinalIgnoreCase)
				? new[] { "Update" }
			: new[] { "Update" };

		// Route -> the PagePermission of the SDWA page that reads it. Unmapped GETs stay closed.
		private static PagePermission? RequiredReadPermission(string path) =>
			path.Contains("/cancellations", StringComparison.OrdinalIgnoreCase) ? PagePermission.GuestHouseCancellations
			: path.Contains("/bill", StringComparison.OrdinalIgnoreCase) ? PagePermission.GenerateBill
			: path.Contains("/rooms", StringComparison.OrdinalIgnoreCase) ? PagePermission.FrontOffice
			: path.Contains("/bookings/", StringComparison.OrdinalIgnoreCase) ? PagePermission.FrontOffice
			: path.Contains("/checkout/", StringComparison.OrdinalIgnoreCase) ? PagePermission.FrontOffice
			: null;

		private static ObjectResult Forbidden() =>
			new(new { Success = false, Message = "You do not have permission to view this data." })
			{
				StatusCode = StatusCodes.Status403Forbidden
			};
	}

	/// <summary>
	/// State scope for Receptionists on the Front Office cluster (Front Office / Generate Bill /
	/// Bill List / Cancellations / Report Dashboard reads).
	///
	/// A user whose Designation is "Receptionist" only sees and operates on the guest house(s)
	/// whose GuestHouse.StateId equals their own state - the existing spic:state_id claim
	/// (Employeelogin.StateId, written at login). The client never supplies the state.
	/// Everyone else (Admin, CorporateAdmin, GM and any other designation) is unrestricted,
	/// exactly as before. Admin / SuperAdmin are never restricted, whatever their designation. A
	/// GHAdmin / SDWAAdmin grant does not lift a Receptionist's state restriction.
	/// A Receptionist with no state (or whose state has no guest house) sees nothing.
	/// </summary>
	internal static class GuestHouseReceptionistScope
	{
		public const string ReceptionistDesignation = "Receptionist";

		public sealed record UserDesignation(string Name, string? RoleAccess);

		// The signed-in user's AspNetUsers.Id: the validated JWT NameIdentifier claim (the same claim
		// GetDesignationAsync below reads), or null when the token carries none. This is the value stored
		// in the Front Office audit columns (UpdatedBy / AssignedBy / bill CreatedBy / AdminDecisionBy);
		// never User.Identity.Name and never a request value.
		public static string? ActorId(ClaimsPrincipal user)
		{
			var id = user.FindFirstValue(ClaimTypes.NameIdentifier);
			return string.IsNullOrWhiteSpace(id) ? null : id;
		}

		// The signed-in user's active Designation (name + RoleAccess), or null when none.
		public static async Task<UserDesignation?> GetDesignationAsync(AppDbContext db, ClaimsPrincipal user)
		{
			var userId = user.FindFirstValue(ClaimTypes.NameIdentifier);
			if (string.IsNullOrWhiteSpace(userId))
				return null;

			var designationId = await db.Users
				.AsNoTracking()
				.Where(u => u.Id == userId)
				.Select(u => u.DesignationId)
				.FirstOrDefaultAsync();
			if (designationId is not > 0)
				return null;

			return await db.Designations
				.AsNoTracking()
				.Where(d => d.Id == designationId && d.IsActive)
				.Select(d => new UserDesignation(d.Name, d.RoleAccess))
				.FirstOrDefaultAsync();
		}

		public static bool IsReceptionist(string? designationName) =>
			string.Equals(designationName?.Trim(), ReceptionistDesignation, StringComparison.OrdinalIgnoreCase);

		// Guest House administrator: the Designation's RoleAccess grants the GHAdmin or SDWAAdmin
		// page permission (RoleAccessPermissions.HasPage - never the Designation name).
		public static bool HasGuestHouseAdminPermission(UserDesignation? designation) =>
			designation != null
			&& (RoleAccessPermissions.HasPage(designation.RoleAccess, PagePermission.GHAdmin)
				|| RoleAccessPermissions.HasPage(designation.RoleAccess, PagePermission.SDWAAdmin));

		// Action-level: does the Designation grant this action ("View" / "Entry" / "Update" / "Delete",
		// the Designation grid's actions) on the page? Same PageAuthorization.CanPerformAction the client's
		// LoginState.Can uses; a bare legacy page token grants every action. Role bypasses are handled by
		// the callers, so no role is passed here.
		public static bool HasAction(UserDesignation? designation, PagePermission page, string action) =>
			designation != null
			&& PageAuthorization.GetEffectivePagePermissions((AppRole?)null, designation.RoleAccess)
				.CanPerformAction(null, page, action);

		// The action on GHAdmin or SDWAAdmin.
		public static bool HasGuestHouseAdminAction(UserDesignation? designation, string action) =>
			HasAction(designation, PagePermission.GHAdmin, action)
			|| HasAction(designation, PagePermission.SDWAAdmin, action);

		// Guest house ids the user may see/operate on, or null when unrestricted.
		public static async Task<List<int>?> GetAllowedGuestHouseIdsAsync(AppDbContext db, ClaimsPrincipal user)
		{
			if (user.IsInRole(nameof(AppRole.Admin)) || user.IsInRole(nameof(AppRole.SuperAdmin)))
				return null;

			var designation = await GetDesignationAsync(db, user);
			if (designation == null)
				return null;

			// Every non-Receptionist designation - including any granting GHAdmin / SDWAAdmin - sees
			// all states. A Receptionist stays scoped to their own state even when their designation
			// also grants GHAdmin / SDWAAdmin: a page grant never lifts the state restriction.
			if (!IsReceptionist(designation.Name))
				return null;

			var stateId = int.TryParse(user.FindFirst("spic:state_id")?.Value, out var parsed) ? parsed : 0;
			if (stateId <= 0)
				return new List<int>();

			return await db.GuestHouses
				.AsNoTracking()
				.Where(h => h.StateId == stateId)
				.Select(h => h.Id)
				.ToListAsync();
		}
	}
}
