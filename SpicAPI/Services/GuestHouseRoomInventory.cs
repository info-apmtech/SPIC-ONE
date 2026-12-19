using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Spic.Infrastructure.Data;
using SPIC.Core.Entities;

namespace SpicAPI.Services
{
	/// <summary>
	/// Shared Guest House inventory rules used by booking (GuestHouseBookingController) and the
	/// Front Office (GuestHouseFrontOfficeController), so both always agree on which inventory
	/// record (GuestHouseRoom row) a booking holds and which physical room numbers are free.
	///
	/// HOW A BOOKING HOLDS INVENTORY
	/// <list type="bullet">
	/// <item>Single-record booking (every booking made before multi-record booking existed, and
	/// every booking whose quantity fits in one record): holds NumberOfRooms on
	/// GuestHouseBooking.GuestHouseRoomId. Before check-in it has no GuestHouseRoomAllocation
	/// rows; after check-in its rows all point at that same record.</item>
	/// <item>Multi-record booking: created with exactly one GuestHouseRoomAllocation row per
	/// reserved room, each on the record that owns it. At least one row points at a record other
	/// than GuestHouseRoomId, which is how it is recognised. It holds, per record, the number of
	/// its rows on that record. Check-in replaces the rows but keeps the per-record counts.</item>
	/// </list>
	/// A row of a booking that is not CheckedIn is a reservation; a row of a CheckedIn booking is
	/// the final physical room - the booking status tells them apart, as the Front Office grid
	/// already does. Rows are removed at check-out, on payment failure and on cancellation
	/// approval, which is exactly when the booking stops holding inventory.
	/// </summary>
	public static class GuestHouseRoomInventory
	{
		/// <summary>One active booking's hold on inventory.</summary>
		public sealed class RoomHolding
		{
			public int BookingId { get; init; }
			public int PrimaryRoomId { get; init; }
			public int NumberOfRooms { get; init; }
			public GuestHouseBookingStatus BookingStatus { get; init; }
			public DateTime? CheckInDate { get; init; }
			public IReadOnlyList<GuestHouseRoomAllocation> Rows { get; init; } = Array.Empty<GuestHouseRoomAllocation>();

			public bool IsMultiRecord => IsMultiRecordBooking(PrimaryRoomId, Rows);

			/// <summary>Rooms this booking holds on the given inventory record.</summary>
			public int ReservedOn(int roomId) => ReservedOnRecord(PrimaryRoomId, NumberOfRooms, Rows, roomId);

			/// <summary>Inventory records this booking holds rooms on.</summary>
			public IEnumerable<int> RecordIds => IsMultiRecord
				? Rows.Select(r => r.GuestHouseRoomId).Distinct()
				: new[] { PrimaryRoomId };
		}

		/// <summary>
		/// Authoritative per-room-night guest capacity, shared by booking creation and Front Office
		/// Check-In so both enforce the same limit. The Room Type master's configured MaxPersons is
		/// the governing business limit for that room type - a room's own Capacity, when set, can only
		/// narrow it further (a genuine physical-room safety limit, e.g. one numbered room of that type
		/// is smaller than the rest) and can never silently raise or replace it. When the Room Type has
		/// no configured MaxPersons, capacity falls back to the legacy Room.Capacity ?? NumberOfAdults
		/// convention unchanged. Null means nothing is configured anywhere - callers must preserve
		/// legacy (uncapped) behaviour rather than treating null as zero/unlimited.
		/// </summary>
		public static int? ResolveEffectiveCapacity(GuestHouseRoom room)
		{
			var roomTypeMax = room.RoomTypeMaster?.MaxPersons;
			if (roomTypeMax is > 0)
				return room.Capacity is > 0 ? Math.Min(room.Capacity.Value, roomTypeMax.Value) : roomTypeMax;

			return room.Capacity ?? room.NumberOfAdults;
		}

		public sealed record FreeRoomsResult(List<string> Free, List<string> Occupied);

		public sealed record CompatibleFreeRoomsResult(
			List<string> Free,
			List<string> Occupied,
			Dictionary<string, int> RecordByFreeNumber);

		private static readonly IComparer<string> NaturalRoomNumberComparer = Comparer<string>.Create((a, b) =>
		{
			if (int.TryParse(a, out var aNum) && int.TryParse(b, out var bNum))
			{
				var cmp = aNum.CompareTo(bNum);
				if (cmp != 0) return cmp;
			}
			return StringComparer.OrdinalIgnoreCase.Compare(a, b);
		});

		private static readonly TimeZoneInfo? IndiaTimeZone = FindIndiaTimeZone();

		private static TimeZoneInfo? FindIndiaTimeZone()
		{
			foreach (var id in new[] { "Asia/Kolkata", "India Standard Time" })
			{
				try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
				catch (Exception) { /* try the next id */ }
			}
			return null;
		}

		/// <summary>Current date and time in India Standard Time (Asia/Kolkata).</summary>
		public static DateTime IndiaNow()
		{
			var utcNow = DateTime.UtcNow;
			var local = IndiaTimeZone is { } tz
				? TimeZoneInfo.ConvertTimeFromUtc(utcNow, tz)
				: utcNow.AddHours(5.5);
			return DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
		}

		/// <summary>Current calendar date in India Standard Time (Asia/Kolkata).</summary>
		public static DateTime IndiaToday() => IndiaNow().Date;

		/// <summary>
		/// Returns true if the exception or any inner exception is a PostgreSQL serialization
		/// failure (SQLSTATE 40001: could not serialize access due to concurrent read/write dependencies).
		/// </summary>
		public static bool IsSerializationFailure(Exception? ex)
		{
			for (var current = ex; current != null; current = current.InnerException)
			{
				if (current is PostgresException { SqlState: "40001" })
					return true;
			}
			return false;
		}

		/// <summary>
		/// Returns true if the exception is a concurrency or constraint conflict during room
		/// allocation (serialization failure 40001, exclusion constraint 23P01, or unique violation 23505).
		/// </summary>
		public static bool IsAllocationConflict(Exception? ex)
		{
			for (var current = ex; current != null; current = current.InnerException)
			{
				if (current is PostgresException { SqlState: "40001" or "23P01" or "23505" })
					return true;
			}
			return false;
		}

		/// <summary>
		/// Rolls back <paramref name="transaction"/> only if it is still open; PostgreSQL / Npgsql
		/// automatically completes a transaction when a 40001 or constraint error aborts it, causing
		/// a direct RollbackAsync() call to throw InvalidOperationException.
		/// </summary>
		public static async Task SafeRollbackAsync(IDbContextTransaction transaction)
		{
			try
			{
				await transaction.RollbackAsync();
			}
			catch (InvalidOperationException)
			{
				// Transaction already completed/aborted by PostgreSQL.
			}
			catch (PostgresException)
			{
				// Transaction already aborted server-side.
			}
		}

		/// <summary>
		/// Enumerates physical room numbers derived from <paramref name="roomNumber"/> and
		/// <paramref name="quantity"/> and returns any numbers already claimed by active rows in the
		/// same Guest House that specify a non-empty base RoomNumber. Different Guest Houses are
		/// caller-excluded so identical room numbers across distinct Guest Houses remain valid.
		/// </summary>
		public static List<string> FindConflictingPhysicalRoomNumbers(
			string? roomNumber,
			int quantity,
			IEnumerable<GuestHouseRoom> otherRoomsInSameHouse)
		{
			if (string.IsNullOrWhiteSpace(roomNumber))
				return new List<string>();

			var candidateNumbers = EnumeratePhysicalRoomNumbers(
				new GuestHouseRoom { RoomNumber = roomNumber.Trim() },
				Math.Max(1, quantity));

			var existingNumbers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var other in otherRoomsInSameHouse)
			{
				if (!other.IsActive || string.IsNullOrWhiteSpace(other.RoomNumber))
					continue;
				foreach (var num in EnumeratePhysicalRoomNumbers(other, other.AvailableQuantity))
					existingNumbers.Add(num);
			}

			return candidateNumbers
				.Where(n => existingNumbers.Contains(n))
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.OrderBy(n => n, NaturalRoomNumberComparer)
				.ToList();
		}

		public static bool IsMultiRecordBooking(int primaryRoomId, IEnumerable<GuestHouseRoomAllocation>? rows) =>
			rows != null && rows.Any(r => r.GuestHouseRoomId != primaryRoomId);

		public static int ReservedOnRecord(int primaryRoomId, int? numberOfRooms, IEnumerable<GuestHouseRoomAllocation>? rows, int roomId)
		{
			if (IsMultiRecordBooking(primaryRoomId, rows))
				return rows!.Count(r => r.GuestHouseRoomId == roomId);
			return roomId == primaryRoomId ? (numberOfRooms ?? 1) : 0;
		}

		/// <summary>
		/// The same grouping the Rooms page uses (Rooms.razor GetGroupKey): same guest house, same
		/// Master Room Type (or, for legacy rows without one, the same room type name), same rate
		/// and same extra-bed price. Only compatible records may share one booking.
		/// </summary>
		public static bool AreCompatible(GuestHouseRoom a, GuestHouseRoom b)
		{
			if (a.GuestHouseId != b.GuestHouseId) return false;
			if (Math.Round(a.PricePerNight, 2) != Math.Round(b.PricePerNight, 2)) return false;
			if (RoundOrNull(a.ExtraCotPrice) != RoundOrNull(b.ExtraCotPrice)) return false;

			var aMaster = a.RoomTypeId is > 0 ? a.RoomTypeId : null;
			var bMaster = b.RoomTypeId is > 0 ? b.RoomTypeId : null;
			if (aMaster.HasValue || bMaster.HasValue)
				return aMaster == bMaster;

			return string.Equals(LegacyTypeKey(a.RoomType), LegacyTypeKey(b.RoomType), StringComparison.Ordinal);
		}

		private static decimal? RoundOrNull(decimal? value) => value.HasValue ? Math.Round(value.Value, 2) : null;

		private static string LegacyTypeKey(string? roomType) => (roomType ?? "Room").Trim().ToLowerInvariant();

		/// <summary>
		/// Active bookings whose stay overlaps [checkInDate, checkOutDate) and that hold any of the
		/// given records - through GuestHouseRoomId or through allocation rows - each returned ONCE
		/// with all of its allocation rows. Status / PendingPayment hold-window rules are the same
		/// ones availability has always used: Cancelled / Completed never hold; PendingPayment holds
		/// only while CreatedAt &gt;= pendingPaymentHoldCutoff; everything else holds.
		/// </summary>
		public static async Task<List<RoomHolding>> GetHoldingsAsync(
			AppDbContext db,
			IReadOnlyCollection<int> roomIds,
			DateTime checkInDate,
			DateTime checkOutDate,
			DateTime pendingPaymentHoldCutoff,
			int? excludeBookingId = null,
			DateTime? asOfDate = null)
		{
			if (roomIds.Count == 0)
				return new List<RoomHolding>();

			// A CheckedIn guest physically occupies the room until the actual check-out, even past the
			// scheduled check-out date: such an overdue stay still holds today (in IST / Asia/Kolkata),
			// so it blocks any requested window that includes today. (Scheduled-date overlap is
			// unchanged for everyone else.)
			//
			// Date-based protection (both boundaries inclusive, not clock-time based): the scheduled
			// check-out calendar date stays fully protected until the stay is actually Completed -
			// a Confirmed/CheckedIn booking checking out on day X still blocks a new booking checking
			// in on day X, regardless of what time either checkout/check-in is scheduled for. This is
			// why both comparisons below are <= / >= rather than the half-open-interval < / > a normal
			// "same-day turnover is fine" hotel model would use. Once a stay's status becomes Completed
			// (actual check-out performed), it drops out of this query entirely via the BookingStatus
			// filter above - so a room genuinely vacated early is available the same day, same as always;
			// only a still-Confirmed/CheckedIn booking keeps its scheduled check-out date blocked.
			var today = (asOfDate ?? IndiaToday()).Date;
			var query = db.GuestHouseBookings
				.AsNoTracking()
				.Where(b => (roomIds.Contains(b.GuestHouseRoomId)
						|| b.RoomAllocations.Any(a => roomIds.Contains(a.GuestHouseRoomId)))
					&& b.BookingStatus != GuestHouseBookingStatus.Cancelled
					&& b.BookingStatus != GuestHouseBookingStatus.Completed
					&& (b.BookingStatus != GuestHouseBookingStatus.PendingPayment || b.CreatedAt >= pendingPaymentHoldCutoff)
					&& b.CheckInDate.HasValue && b.CheckOutDate.HasValue
					&& b.CheckInDate.Value.Date <= checkOutDate.Date
					&& (b.CheckOutDate.Value.Date >= checkInDate.Date
						|| (b.BookingStatus == GuestHouseBookingStatus.CheckedIn && checkInDate.Date <= today)));

			if (excludeBookingId.HasValue)
				query = query.Where(b => b.Id != excludeBookingId.Value);

			var bookings = await query
				.Select(b => new { b.Id, b.GuestHouseRoomId, b.NumberOfRooms, b.BookingStatus, b.CheckInDate })
				.ToListAsync();
			if (bookings.Count == 0)
				return new List<RoomHolding>();

			var bookingIds = bookings.Select(b => b.Id).ToList();
			var rows = await db.GuestHouseRoomAllocations
				.AsNoTracking()
				.Where(a => bookingIds.Contains(a.GuestHouseBookingId))
				.ToListAsync();
			var rowsByBooking = rows
				.GroupBy(a => a.GuestHouseBookingId)
				.ToDictionary(g => g.Key, g => (IReadOnlyList<GuestHouseRoomAllocation>)g.ToList());

			return bookings
				.Select(b => new RoomHolding
				{
					BookingId = b.Id,
					PrimaryRoomId = b.GuestHouseRoomId,
					NumberOfRooms = b.NumberOfRooms ?? 1,
					BookingStatus = b.BookingStatus,
					CheckInDate = b.CheckInDate,
					Rows = rowsByBooking.TryGetValue(b.Id, out var r) ? r : Array.Empty<GuestHouseRoomAllocation>()
				})
				.ToList();
		}

		/// <summary>Rooms held per record by the overlapping active bookings (each booking counted once).</summary>
		public static async Task<Dictionary<int, int>> GetCommittedRoomsByRoomAsync(
			AppDbContext db,
			IReadOnlyCollection<int> roomIds,
			DateTime checkInDate,
			DateTime checkOutDate,
			DateTime pendingPaymentHoldCutoff,
			int? excludeBookingId = null)
		{
			var holdings = await GetHoldingsAsync(db, roomIds, checkInDate, checkOutDate, pendingPaymentHoldCutoff, excludeBookingId);

			var committed = new Dictionary<int, int>();
			foreach (var roomId in roomIds.Distinct())
			{
				var total = holdings.Sum(h => h.ReservedOn(roomId));
				if (total > 0)
					committed[roomId] = total;
			}
			return committed;
		}

		// ---- Physical room numbers ----
		//
		// GuestHouseRoom.RoomNumber is the FIRST physical room number of the record and
		// GuestHouseRoom.AvailableQuantity is how many such rooms exist. Physical rooms are
		// derived, never stored or hardcoded: a numeric base (e.g. "111" qty 4) yields 111,
		// 112, 113, 114; a non numeric base (e.g. "D1") yields D1-1, D1-2, ...; a missing
		// base yields "Room 1", "Room 2", ...

		public static string DeriveRoomNumber(string? baseNumber, int offset)
		{
			var baseText = (baseNumber ?? string.Empty).Trim();
			if (int.TryParse(baseText, out var baseValue))
			{
				var raw = baseText.TrimStart('-');
				var width = raw.Length > 1 ? raw.Length : 0;
				var number = (baseValue + offset).ToString(System.Globalization.CultureInfo.InvariantCulture);
				return width > number.Length ? number.PadLeft(width, '0') : number;
			}
			return string.IsNullOrWhiteSpace(baseText) ? $"Room {offset + 1}" : $"{baseText}-{offset + 1}";
		}

		public static List<string> EnumeratePhysicalRoomNumbers(GuestHouseRoom room, int quantity)
		{
			var count = Math.Max(1, quantity);
			var numbers = new List<string>(count);
			for (var i = 0; i < count; i++)
				numbers.Add(DeriveRoomNumber(room.RoomNumber, i));
			return numbers;
		}

		public static bool ContainsNumber(IReadOnlyCollection<string> numbers, string roomNumber) =>
			numbers.Contains(roomNumber, StringComparer.OrdinalIgnoreCase);

		/// <summary>
		/// The exact physical room numbers of one record currently free over [checkInDate, checkOutDate).
		///
		/// A room is NOT free when:
		///   1. an active overlapping booking holds that exact number (GuestHouseRoomAllocation), or
		///   2. it falls inside the deterministic lowest-number block still owed by overlapping
		///      bookings that hold rooms of this record without an exact number yet
		///      (rooms held on the record − exact rows on the record).
		/// </summary>
		public static async Task<FreeRoomsResult> GetFreePhysicalRoomsAsync(
			AppDbContext db,
			int roomId,
			DateTime checkInDate,
			DateTime checkOutDate,
			DateTime pendingPaymentHoldCutoff,
			int excludeBookingId = 0,
			DateTime? asOfDate = null)
		{
			var room = await db.GuestHouseRooms
				.AsNoTracking()
				.FirstOrDefaultAsync(r => r.Id == roomId && r.IsActive);
			if (room == null || room.AvailableQuantity <= 0)
				return new FreeRoomsResult(new List<string>(), new List<string>());

			var numbers = EnumeratePhysicalRoomNumbers(room, room.AvailableQuantity);
			var stayStart = checkInDate.Date;
			var stayEnd = checkOutDate.Date;

			// Date-specific blocks or capacity reductions configured in Room Availability Master
			// must exclude blocked physical rooms from Check-In just as they reduce booking inventory.
			var availabilityRows = await db.GuestHouseRoomAvailabilities
				.AsNoTracking()
				.Where(a => a.GuestHouseRoomId == roomId && a.Date >= stayStart && a.Date < stayEnd)
				.ToListAsync();

			var effectiveCapacity = room.AvailableQuantity;
			if (availabilityRows.Count > 0)
			{
				if (availabilityRows.Any(a => a.IsBlocked))
				{
					effectiveCapacity = 0;
				}
				else
				{
					foreach (var nightGroup in availabilityRows.GroupBy(a => a.Date.Date))
					{
						var nightAvailable = Math.Max(0, nightGroup.Min(a => a.AvailableRooms));
						effectiveCapacity = Math.Min(effectiveCapacity, nightAvailable);
						if (effectiveCapacity <= 0)
							break;
					}
				}
			}

			var holdings = await GetHoldingsAsync(
				db, new[] { roomId }, checkInDate, checkOutDate, pendingPaymentHoldCutoff,
				excludeBookingId > 0 ? excludeBookingId : null,
				asOfDate);

			// Exact rows of those bookings on this record.
			var exactRows = holdings
				.SelectMany(h => h.Rows)
				.Where(a => a.GuestHouseRoomId == roomId && ContainsNumber(numbers, a.RoomNumber))
				.ToList();

			// Rooms still owed (held on this record but without an exact number yet).
			var unallocatedCommitted = holdings.Sum(h =>
				Math.Max(0, h.ReservedOn(roomId)
					- h.Rows.Count(a => a.GuestHouseRoomId == roomId && ContainsNumber(numbers, a.RoomNumber))));

			var occupiedExact = exactRows
				.Select(a => a.RoomNumber)
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.ToList();

			var remaining = numbers
				.Where(n => !ContainsNumber(occupiedExact, n))
				.ToList();
			var unallocatedBlocked = Math.Min(Math.Max(0, unallocatedCommitted), remaining.Count);
			var allowedFreeFromEffectiveCap = Math.Max(0, effectiveCapacity - occupiedExact.Count - unallocatedCommitted);
			var countBlocked = Math.Clamp(remaining.Count - allowedFreeFromEffectiveCap, unallocatedBlocked, remaining.Count);

			var occupied = occupiedExact
				.Union(remaining.Take(countBlocked), StringComparer.OrdinalIgnoreCase)
				.ToList();
			var free = remaining.Skip(countBlocked).ToList();

			return new FreeRoomsResult(free, occupied);
		}

		/// <summary>
		/// All physical room numbers free over <paramref name="booking"/>'s stay window across every
		/// active compatible GuestHouseRoom record for the same Guest House and Room Type. Ensures
		/// single-room and multi-room check-in popups see all free compatible rooms (e.g. when a room
		/// type is modeled as separate room rows) while excluding occupied, overlapping-booked, and
		/// date-blocked rooms.
		/// </summary>
		public static async Task<CompatibleFreeRoomsResult> GetCompatibleFreePhysicalRoomsAsync(
			AppDbContext db,
			GuestHouseBooking booking,
			DateTime pendingPaymentHoldCutoff,
			DateTime? asOfDate = null)
		{
			if (booking.GuestHouseRoomId <= 0 || !booking.CheckInDate.HasValue || !booking.CheckOutDate.HasValue)
			{
				return new CompatibleFreeRoomsResult(
					new List<string>(),
					new List<string>(),
					new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase));
			}

			var checkInDate = booking.CheckInDate.Value.Date;
			var checkOutDate = booking.CheckOutDate.Value.Date;

			var primary = await db.GuestHouseRooms
				.AsNoTracking()
				.FirstOrDefaultAsync(r => r.Id == booking.GuestHouseRoomId);
			if (primary == null)
			{
				return new CompatibleFreeRoomsResult(
					new List<string>(),
					new List<string>(),
					new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase));
			}

			var preferredIds = new HashSet<int> { booking.GuestHouseRoomId };
			if (booking.RoomAllocations != null)
			{
				foreach (var alloc in booking.RoomAllocations)
					preferredIds.Add(alloc.GuestHouseRoomId);
			}

			var candidates = (await db.GuestHouseRooms
					.AsNoTracking()
					.Where(r => r.GuestHouseId == booking.GuestHouseId && r.IsActive)
					.ToListAsync())
				.Where(r => AreCompatible(primary, r))
				.OrderBy(r => r.Id == booking.GuestHouseRoomId ? 0 : (preferredIds.Contains(r.Id) ? 1 : 2))
				.ThenBy(r => r.RoomNumber ?? string.Empty, NaturalRoomNumberComparer)
				.ThenBy(r => r.Id)
				.ToList();

			var recordByFreeNumber = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			var occupiedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

			foreach (var candidate in candidates)
			{
				var perRecord = await GetFreePhysicalRoomsAsync(
					db, candidate.Id, checkInDate, checkOutDate, pendingPaymentHoldCutoff, booking.Id, asOfDate);

				foreach (var num in perRecord.Free)
					recordByFreeNumber.TryAdd(num, candidate.Id);

				foreach (var num in perRecord.Occupied)
					occupiedSet.Add(num);
			}

			// If an occupied/blocked physical room number collides with another compatible record in the
			// same room type, remove the ambiguous number from Free so it can never be double-assigned.
			foreach (var ambiguous in occupiedSet)
				recordByFreeNumber.Remove(ambiguous);

			var free = recordByFreeNumber.Keys
				.OrderBy(n => n, NaturalRoomNumberComparer)
				.ToList();
			var occupied = occupiedSet
				.Where(n => !recordByFreeNumber.ContainsKey(n))
				.OrderBy(n => n, NaturalRoomNumberComparer)
				.ToList();

			return new CompatibleFreeRoomsResult(free, occupied, recordByFreeNumber);
		}

		/// <summary>
		/// Revalidates inside an active Check-In transaction whether any selected physical room number
		/// already has a live overlapping allocation on any of the compatible room records.
		/// </summary>
		public static async Task<List<string>> FindOverlappingAllocatedRoomsAsync(
			AppDbContext db,
			IReadOnlyCollection<int> compatibleRoomIds,
			IReadOnlyCollection<string> selectedRoomNumbers,
			DateTime checkInDate,
			DateTime checkOutDate,
			int excludeBookingId,
			DateTime? asOfDate = null)
		{
			if (compatibleRoomIds.Count == 0 || selectedRoomNumbers.Count == 0)
				return new List<string>();

			var today = (asOfDate ?? IndiaToday()).Date;
			var normalizedSelected = selectedRoomNumbers
				.Select(s => s.Trim())
				.Where(s => !string.IsNullOrWhiteSpace(s))
				.ToHashSet(StringComparer.OrdinalIgnoreCase);

			var candidates = await db.GuestHouseRoomAllocations
				.AsNoTracking()
				.Where(a => a.GuestHouseBookingId != excludeBookingId
					&& compatibleRoomIds.Contains(a.GuestHouseRoomId)
					&& a.GuestHouseBooking != null
					&& a.GuestHouseBooking.BookingStatus != GuestHouseBookingStatus.Cancelled
					&& a.GuestHouseBooking.BookingStatus != GuestHouseBookingStatus.Completed
					// Same date-based, both-boundaries-inclusive protection as GetHoldingsAsync above -
					// a still-Confirmed/CheckedIn allocation's scheduled check-out date stays blocked
					// until actual check-out (Completed), not released early by clock time.
					&& a.CheckInDate.Date <= checkOutDate.Date
					&& (a.CheckOutDate.Date >= checkInDate.Date
						|| (a.GuestHouseBooking.BookingStatus == GuestHouseBookingStatus.CheckedIn && a.CheckInDate.Date <= today)))
				.Select(a => a.RoomNumber)
				.ToListAsync();

			return candidates
				.Where(n => !string.IsNullOrWhiteSpace(n) && normalizedSelected.Contains(n.Trim()))
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.ToList();
		}
	}
}
