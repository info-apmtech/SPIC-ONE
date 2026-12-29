using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Spic.Infrastructure.Data;
using Spic.Infrastructure.Services.Payments;
using SpicAPI.Services;
using SPIC.Core.Entities;
using System.Data;
using System.IO;
using System.Security.Claims;
using System.Text.Json;

namespace SpicAPI.Controllers
{
	/// <summary>
	/// Customer-facing guest house booking flow (GuestHouse -> GuestHouseBooking -> Rooms).
	///
	/// Unlike GuestHouseMasterController (admin-only Settings management), this controller is
	/// intentionally not restricted to admin roles so any logged-in dealer/employee can browse
	/// guest houses and check room availability.
	///
	/// Availability is computed from the existing GuestHouseRoomAvailability records for the
	/// selected stay period; per-date availability overrides the master inventory when present.
	/// </summary>
	[Authorize]
	[ApiController]
	[Route("api/[controller]")]
	public class GuestHouseBookingController : ControllerBase
	{
		private readonly AppDbContext _db;
		private readonly IWebHostEnvironment _env;
		private readonly IRazorpayService _razorpay;
		private readonly RazorpayOptions _razorpayOptions;
		private readonly GuestHouseBookingOptions _bookingOptions;
		private readonly ILogger<GuestHouseBookingController> _logger;
		private readonly IGuestHouseWhatsAppNotifier? _whatsAppNotifier;

		// One booking = one room = one bill (see CreateBooking).
		private const int MaxRoomsPerBooking = 1;
		// An identical booking by the same user inside this window is treated as a duplicate submit.
		private const int DuplicateSubmitWindowSeconds = 10;

		public GuestHouseBookingController(
			AppDbContext db,
			IWebHostEnvironment env,
			IRazorpayService razorpay,
			IOptions<RazorpayOptions> razorpayOptions,
			IOptions<GuestHouseBookingOptions> bookingOptions,
			ILogger<GuestHouseBookingController> logger,
			IGuestHouseWhatsAppNotifier? whatsAppNotifier = null)
		{
			_db = db;
			_env = env;
			_razorpay = razorpay;
			_razorpayOptions = razorpayOptions.Value;
			_bookingOptions = bookingOptions.Value;
			_whatsAppNotifier = whatsAppNotifier;
			_logger = logger;
		}

		// The API container runs on UTC; "today" for the past-date gate below must be India's own day,
		// same fallback chain as JMDOAttendanceController.IndiaNow() / FarmReportController.IndiaNow().
		private static DateTime IndiaNow() => GuestHouseRoomInventory.IndiaNow();

		// Server-side backstop for the booking-window rules (never rely on the frontend alone):
		// check-in cannot be in the past, check-out must be after check-in, and - for Dealer bookings
		// only (SDWA corrections #9; other authorized roles keep their existing, uncapped stay length) -
		// the full date+time interval cannot exceed 48 hours (2 days). Time-aware so e.g. 10 Dec 10:00 ->
		// 12 Dec 12:00 (50h) is correctly rejected even though it is only 2 calendar days apart.
		private bool TryValidateStayWindow(DateTime checkIn, DateTime checkOut, out string? error)
		{
			if (checkIn.Date < IndiaNow().Date)
			{
				error = "Check-in date cannot be in the past.";
				return false;
			}
			if (checkOut <= checkIn)
			{
				error = "Check-out must be after check-in.";
				return false;
			}
			if (IsActingDealer() && checkOut - checkIn > TimeSpan.FromHours(48))
			{
				error = "Booking duration cannot exceed 2 days (48 hours) for Dealer bookings.";
				return false;
			}
			error = null;
			return true;
		}

		// Role is read from the authenticated JWT's own claim - never the URL or request body - same
		// pattern already used for the employee-pay-after-stay decision below.
		private bool IsActingDealer() =>
			User.Identity?.IsAuthenticated == true
			&& Enum.TryParse<AppRole>(User.FindFirstValue(ClaimTypes.Role), out var role)
			&& role == AppRole.Dealer;

		// True unless the signed-in user is a Receptionist and the guest house is outside their state
		// (GuestHouseReceptionistScope: null = unrestricted, so every other role is unaffected).
		private async Task<bool> IsGuestHouseInScopeAsync(int guestHouseId)
		{
			var scope = await GuestHouseReceptionistScope.GetAllowedGuestHouseIdsAsync(_db, User);
			return scope == null || scope.Contains(guestHouseId);
		}

		// GET /api/GuestHouseBooking/houses
		// Active guest houses shown on the GuestHouse selection page.
		[GuestHouseBookingAccess(PagePermission.GuestHouseBooking)]
		[HttpGet("houses")]
		public async Task<ActionResult<List<GuestHouseCardDto>>> GetHouses()
		{
			// Receptionist state scope (null = unrestricted): same rule as the Front Office.
			var scope = await GuestHouseReceptionistScope.GetAllowedGuestHouseIdsAsync(_db, User);

			var items = await _db.GuestHouses
				.AsNoTracking()
				.Where(h => h.IsActive)
				.Where(h => scope == null || scope.Contains(h.Id))
				.OrderBy(h => h.Name)
				.Select(h => new GuestHouseCardDto
				{
					Id = h.Id,
					Name = h.Name,
					Address = h.Address,
					PhoneNumber = h.PhoneNumber,
					ImagePath = h.Images
						.Where(i => i.IsActive)
						.OrderBy(i => i.IsPrimary ? 0 : 1)
						.ThenBy(i => i.DisplayOrder)
						.Select(i => i.FilePath)
						.FirstOrDefault()
				})
				.ToListAsync();

			return Ok(items);
		}

		// GET /api/GuestHouseBooking/image/{*filePath}
		// Serves an uploaded guest house image with path-traversal protection.
		//
		// The stored FilePath has historically been an uploads-root relative path
		// (e.g. "/uploads/guesthouse/1/cover_....jpg") whose file physically lives
		// under the web root (wwwroot/uploads/...), while newer uploads are stored
		// as a ContentRoot-relative path (e.g. "GuestHouse/1/cover_....jpg") under
		// the ContentRoot Uploads folder. Resolve against BOTH real storage roots so
		// every historically stored value and every new upload is served correctly.
		private bool TryResolveImagePhysicalPath(string? filePath, out string? fullPath)
		{
			fullPath = null;
			if (string.IsNullOrWhiteSpace(filePath) ||
				filePath.Contains("..", StringComparison.Ordinal) ||
				filePath.IndexOf(':') >= 0)
			{
				return false;
			}

			var clean = filePath.Trim().Replace('\\', '/').TrimStart('~', '/');
			if (string.IsNullOrWhiteSpace(clean))
				return false;

			var candidates = new List<(string Root, string Relative)>
			{
				(GetUploadsRoot(), clean),
				(GetWebRoot(), clean)
			};

			if (clean.StartsWith("Uploads/", StringComparison.OrdinalIgnoreCase))
				candidates.Add((GetUploadsRoot(), clean["Uploads/".Length..]));
			if (clean.StartsWith("wwwroot/", StringComparison.OrdinalIgnoreCase))
				candidates.Add((GetWebRoot(), clean["wwwroot/".Length..]));

			foreach (var (root, rel) in candidates)
			{
				var osRelative = rel.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
				if (string.IsNullOrWhiteSpace(osRelative))
					continue;

				var resolved = Path.GetFullPath(Path.Combine(root, osRelative));
				var rootWithSep = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
					+ Path.DirectorySeparatorChar;
				if (!resolved.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
					continue;

				if (System.IO.File.Exists(resolved))
				{
					fullPath = resolved;
					return true;
				}
			}

			return false;
		}

		private string? PickBestCoverImage(
			IEnumerable<(string FilePath, bool IsPrimary, int DisplayOrder, int Id)> candidates)
		{
			var ordered = candidates
				.Where(c => !string.IsNullOrWhiteSpace(c.FilePath))
				.OrderBy(c => c.IsPrimary ? 0 : 1)
				.ThenBy(c => c.DisplayOrder)
				.ThenBy(c => c.Id)
				.Select(c => c.FilePath.Trim())
				.ToList();

			if (ordered.Count == 0)
				return null;

			foreach (var path in ordered)
			{
				if (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
					|| path.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
					|| path.StartsWith("_content/", StringComparison.OrdinalIgnoreCase)
					|| path.StartsWith("/_content/", StringComparison.OrdinalIgnoreCase)
					|| TryResolveImagePhysicalPath(path, out _))
				{
					return path;
				}
			}

			return ordered[0];
		}

		private string? ResolveBookingCoverImage(
			int guestHouseRoomId,
			int guestHouseId,
			IReadOnlyDictionary<int, List<GuestHouseRoomImage>> roomImagesByRoomId,
			IReadOnlyDictionary<int, List<GuestHouseImage>> houseImagesByHouseId)
		{
			if (roomImagesByRoomId.TryGetValue(guestHouseRoomId, out var roomImgs))
			{
				var roomCover = PickBestCoverImage(roomImgs.Select(i => (i.FilePath, i.IsPrimary, i.DisplayOrder, i.Id)));
				if (!string.IsNullOrWhiteSpace(roomCover))
					return roomCover;
			}

			if (houseImagesByHouseId.TryGetValue(guestHouseId, out var houseImgs))
			{
				var houseCover = PickBestCoverImage(houseImgs.Select(i => (i.FilePath, i.IsPrimary, i.DisplayOrder, i.Id)));
				if (!string.IsNullOrWhiteSpace(houseCover))
					return houseCover;
			}

			return null;
		}

		[Authorize]
		[HttpGet("image/{*filePath}")]
		public IActionResult ViewImage(string filePath)
		{
			if (!TryResolveImagePhysicalPath(filePath, out var fullPath) || string.IsNullOrEmpty(fullPath))
				return NotFound("Image not found.");

			var ext = Path.GetExtension(fullPath).ToLowerInvariant();
			var contentType = ext switch
			{
				".jpg" or ".jpeg" => "image/jpeg",
				".png" => "image/png",
				".webp" => "image/webp",
				_ => "application/octet-stream"
			};

			return PhysicalFile(fullPath, contentType);
		}

		// POST /api/GuestHouseBooking/documents/upload-temp
		// Stage 1 of the ID Proof upload flow: the customer selects a file on the Guest
		// Details page, BEFORE a booking exists. The file is validated and stored under a
		// temporary holding folder (same Uploads root used by every other upload in the
		// app - no new storage architecture); a TempToken is returned so it can be linked
		// to the real booking once CreateBooking succeeds. No database row is created yet
		// (GuestHouseBookingDocument.GuestHouseBookingId is a required FK - there is no
		// booking to point at until the booking is actually created).
		[Authorize]
		[GuestHouseBookingAccess(PagePermission.GuestHouseBooking)]
		[HttpPost("documents/upload-temp")]
		[RequestSizeLimit(6 * 1024 * 1024)]
		public async Task<IActionResult> UploadTempDocument(IFormFile? file)
		{
			if (file == null || file.Length == 0)
				return BadRequest(new { Success = false, Message = "No file uploaded." });

			var validationError = ValidateIdProofFile(file);
			if (validationError != null)
				return BadRequest(new { Success = false, Message = validationError });

			try
			{
				var tempRoot = Path.Combine(GetUploadsRoot(), "GuestHouseBookingDocuments", "_temp");
				Directory.CreateDirectory(tempRoot);
				CleanupOldTempFiles(tempRoot);

				var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
				var token = Guid.NewGuid().ToString("N");
				var physicalPath = Path.Combine(tempRoot, token + ext);

				await using (var stream = new FileStream(physicalPath, FileMode.Create))
				{
					await file.CopyToAsync(stream);
				}

				return Ok(new
				{
					Success = true,
					TempToken = token,
					FileName = Path.GetFileName(file.FileName),
					ContentType = ResolveContentType(ext),
					FileSize = file.Length
				});
			}
			catch (Exception)
			{
				return StatusCode(500, new { Success = false, Message = "The file could not be uploaded. Please try again." });
			}
		}

		// DELETE /api/GuestHouseBooking/documents/upload-temp/{token}
		// Lets the customer remove a not-yet-submitted ID Proof from the Guest Details page
		// before continuing. Safe no-op if the token does not resolve to a temp file.
		[Authorize]
		[GuestHouseBookingAccess(PagePermission.GuestHouseBooking)]
		[HttpDelete("documents/upload-temp/{token}")]
		public IActionResult RemoveTempDocument(string token)
		{
			if (!IsValidToken(token))
				return BadRequest(new { Success = false, Message = "Invalid document reference." });

			var tempRoot = Path.Combine(GetUploadsRoot(), "GuestHouseBookingDocuments", "_temp");
			if (Directory.Exists(tempRoot))
			{
				foreach (var f in Directory.GetFiles(tempRoot, token + ".*"))
				{
					try { System.IO.File.Delete(f); } catch (Exception) { /* best effort */ }
				}
			}

			return Ok(new { Success = true });
		}

		// GET /api/GuestHouseBooking/documents/{documentId}/view
		// Opens the document inline (PDF viewer / image) - no Content-Disposition header.
		[Authorize]
		[HttpGet("documents/{documentId:int}/view")]
		public async Task<IActionResult> ViewDocument(int documentId) => await ServeDocumentAsync(documentId, download: false);

		// GET /api/GuestHouseBooking/documents/{documentId}/download
		// Forces a download of the actual stored file (never Base64-in-JSON).
		[Authorize]
		[HttpGet("documents/{documentId:int}/download")]
		public async Task<IActionResult> DownloadDocument(int documentId) => await ServeDocumentAsync(documentId, download: true);

		// Front Office staff who may open a guest's documents:
		//  - Admin / CorporateAdmin (as before) and SuperAdmin (matching the Front Office role bypass);
		//  - a designation granting the View action on GHAdmin / SDWAAdmin;
		//  - a designation granting the View action on FrontOffice, ONLY inside a state scope (a
		//    Receptionist, own state's guest houses). A FrontOffice grant alone does not open documents
		//    across states.
		// A state-scoped user is always held to their scope, whatever else the designation grants.
		private async Task<bool> CanFrontOfficeReadBookingAsync(int guestHouseId)
		{
			if (User.IsInRole(nameof(AppRole.Admin))
				|| User.IsInRole(nameof(AppRole.CorporateAdmin))
				|| User.IsInRole(nameof(AppRole.SuperAdmin)))
				return true;

			var designation = await GuestHouseReceptionistScope.GetDesignationAsync(_db, User);
			var isGuestHouseAdmin = GuestHouseReceptionistScope.HasGuestHouseAdminAction(designation, "View");
			var isFrontOffice = GuestHouseReceptionistScope.HasAction(designation, PagePermission.FrontOffice, "View");
			if (!isGuestHouseAdmin && !isFrontOffice)
				return false;

			var allowedGuestHouseIds = await GuestHouseReceptionistScope.GetAllowedGuestHouseIdsAsync(_db, User);
			if (allowedGuestHouseIds != null)
				return allowedGuestHouseIds.Contains(guestHouseId);

			return isGuestHouseAdmin;
		}

		// The authenticated user's AspNetUsers.Id (the NameIdentifier claim the login issues). This is the
		// actor stored in CreatedBy / UpdatedBy / AssignedBy / UploadedBy. Never User.Identity.Name and
		// never anything from the request body.
		private string? ActorId()
		{
			var id = User.FindFirstValue(ClaimTypes.NameIdentifier);
			return string.IsNullOrWhiteSpace(id) ? null : id;
		}

		// Booking ownership. CreatedBy holds the booker's AspNetUsers.Id for bookings made now, and the
		// login username (User.Identity.Name) for bookings made before audit ids were introduced, so a
		// legacy booking stays reachable by its owner without rewriting any stored value.
		private bool IsBookingOwner(string? createdBy)
		{
			if (string.IsNullOrWhiteSpace(createdBy))
				return false;

			var id = ActorId();
			if (id != null && string.Equals(createdBy, id, StringComparison.OrdinalIgnoreCase))
				return true;

			var legacyName = User.Identity?.Name;
			return !string.IsNullOrWhiteSpace(legacyName)
				&& string.Equals(createdBy, legacyName, StringComparison.OrdinalIgnoreCase);
		}

		// Shared authorization + file-serving for both View and Download.
		// Authorization: the booking's owner (CreatedBy) OR Front Office staff (CanFrontOfficeReadBookingAsync).
		// A mismatch returns 404 (not 403) so a guessed BookingId/DocumentId cannot even
		// reveal that the document exists - the same anti-enumeration pattern already used
		// by GetBookingDetails/DownloadInvoice.
		private async Task<IActionResult> ServeDocumentAsync(int documentId, bool download)
		{
			var userName = User.Identity?.Name;
			if (string.IsNullOrWhiteSpace(userName) || ActorId() is null)
				return Unauthorized(new { Success = false, Message = "Authentication required." });

			var doc = await _db.Set<GuestHouseBookingDocument>()
				.AsNoTracking()
				.Include(d => d.GuestHouseBooking)
				.FirstOrDefaultAsync(d => d.Id == documentId);

			if (doc?.GuestHouseBooking == null || string.IsNullOrWhiteSpace(doc.FilePath))
				return NotFound(new { Success = false, Message = "Document not found." });

			var isOwner = IsBookingOwner(doc.GuestHouseBooking.CreatedBy);
			if (!isOwner && !await CanFrontOfficeReadBookingAsync(doc.GuestHouseBooking.GuestHouseId))
				return NotFound(new { Success = false, Message = "Document not found." });

			var root = GetUploadsRoot();
			var normalized = doc.FilePath.TrimStart('\\', '/').Replace('/', Path.DirectorySeparatorChar);
			var fullPath = Path.GetFullPath(Path.Combine(root, normalized));
			var rootWithSep = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

			if (!fullPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase) || !System.IO.File.Exists(fullPath))
				return NotFound(new { Success = false, Message = "Document not found." });

			var contentType = string.IsNullOrWhiteSpace(doc.ContentType) ? "application/octet-stream" : doc.ContentType;

			return download
				? PhysicalFile(fullPath, contentType, string.IsNullOrWhiteSpace(doc.FileName) ? "document" : doc.FileName)
				: PhysicalFile(fullPath, contentType);
		}

		// GET /api/GuestHouseBooking/booker-identity
		// The Employee ID / Dealer Code the Guest Details page pre-fills and locks for the signed-in
		// user (see GuestHouseBookerIdentity for the data source). Bound = false means the role keeps the
		// manual field. Bound = true with no Code means the code could not be found; Message says so.
		// Read-only; CreateBooking resolves the same value itself and never trusts the page.
		[GuestHouseBookingAccess(PagePermission.GuestHouseBooking)]
		[HttpGet("booker-identity")]
		public async Task<IActionResult> GetBookerIdentity()
		{
			var booker = await GuestHouseBookerIdentity.ResolveAsync(_db, User);
			return Ok(new
			{
				Success = true,
				Bound = booker.IsBound,
				Kind = booker.Kind.ToString(),
				Code = booker.Code,
				Message = booker.Error
			});
		}

		// GET /api/GuestHouseBooking/availability?guestHouseId=1&checkIn=2026-09-10T14:00&checkOut=2026-09-12T12:00
		// Returns the rooms of the selected guest house that are available for the whole stay.
		[GuestHouseBookingAccess(PagePermission.GuestHouseBooking)]
		[HttpGet("availability")]
		public async Task<IActionResult> GetAvailability([FromQuery] int guestHouseId, [FromQuery] DateTime checkIn, [FromQuery] DateTime checkOut)
		{
			if (!TryValidateStayWindow(checkIn, checkOut, out var stayError))
				return BadRequest(new { Success = false, Message = stayError });

			// A Receptionist's other-state guest house is "not found" (Front Office pattern).
			if (!await IsGuestHouseInScopeAsync(guestHouseId))
				return NotFound(new { Success = false, Message = "Guest House not found." });

			var house = await _db.GuestHouses
				.AsNoTracking()
				.FirstOrDefaultAsync(h => h.Id == guestHouseId && h.IsActive);
			if (house == null)
				return NotFound(new { Success = false, Message = "Guest House not found." });

			// Nights of the stay: every calendar date from check-in until (but not including) check-out.
			var nights = Enumerable
				.Range(0, (checkOut.Date - checkIn.Date).Days)
				.Select(i => checkIn.Date.AddDays(i))
				.ToList();

			var rooms = await _db.GuestHouseRooms
				.AsNoTracking()
				.Include(r => r.RoomTypeMaster)
				.Where(r => r.GuestHouseId == guestHouseId && r.IsActive)
				.OrderBy(r => r.RoomType)
				.ToListAsync();

			var roomIds = rooms.Select(r => r.Id).ToList();

			// Per-date availability rows covering the requested stay.
			var availabilityRows = await _db.GuestHouseRoomAvailabilities
				.AsNoTracking()
				.Where(a => roomIds.Contains(a.GuestHouseRoomId) && a.Date >= checkIn.Date && a.Date < checkOut.Date)
				.ToListAsync();

			// Rooms already committed (Draft/PendingPayment/Confirmed/CheckedIn) by an existing
			// booking whose stay window overlaps the requested period. The master inventory rows
			// above are only ever the capacity ceiling (admin-maintained); this is what actually
			// tracks live demand against that ceiling.
			var committedByRoom = await GetCommittedRoomsByRoomAsync(roomIds, checkIn.Date, checkOut.Date);

			// The cover image saved on each room's Room Type Master.
			var roomTypeIds = rooms.Where(r => r.RoomTypeId.HasValue).Select(r => r.RoomTypeId!.Value).Distinct().ToList();
			var typeImages = await _db.GuestHouseRoomTypeImages
				.AsNoTracking()
				.Where(i => roomTypeIds.Contains(i.GuestHouseRoomTypeId) && i.IsActive && i.FilePath != null)
				.ToListAsync();
			var coverByRoomType = typeImages
				.GroupBy(i => i.GuestHouseRoomTypeId)
				.ToDictionary(
					g => g.Key,
					g => PickBestCoverImage(g.Select(i => (i.FilePath!, i.IsPrimary, i.DisplayOrder, i.Id))));

			var availableRooms = new List<AvailableRoomDto>();

			foreach (var room in rooms)
			{
				// Default to the master inventory for nights without availability records.
				var periodAvailability = room.AvailableQuantity;
				bool hasAnyRows = false;

				foreach (var night in nights)
				{
					var rowsForNight = availabilityRows
						.Where(a => a.GuestHouseRoomId == room.Id && a.Date.Date == night)
						.ToList();
					if (rowsForNight.Count == 0)
						continue;

					hasAnyRows = true;
					if (rowsForNight.Any(a => a.IsBlocked))
					{
						periodAvailability = 0;
						break;
					}

					var nightAvailable = Math.Max(0, rowsForNight.Min(a => a.AvailableRooms));
					periodAvailability = Math.Min(periodAvailability, nightAvailable);
					if (periodAvailability <= 0)
						break;
				}

				// Subtract rooms already held by overlapping bookings for this room type.
				var committed = committedByRoom.TryGetValue(room.Id, out var committedCount) ? committedCount : 0;
				periodAvailability = Math.Max(0, periodAvailability - committed);

				// Only include the room when it is available on every night of the stay.
				if (hasAnyRows && periodAvailability <= 0)
					continue;

				availableRooms.Add(new AvailableRoomDto
				{
					RoomId = room.Id,
					RoomTypeId = room.Id,
					MasterRoomTypeId = room.RoomTypeId,
					RoomType = room.RoomType ?? "Room",
					RoomNumber = room.RoomNumber,
					Description = room.Description,
					PricePerNight = room.PricePerNight,
					ExtraCotPrice = room.ExtraCotPrice,
					Capacity = room.Capacity,
					NumberOfAdults = room.NumberOfAdults,
					EffectiveCapacity = GuestHouseRoomInventory.ResolveEffectiveCapacity(room),
					AvailableQuantity = periodAvailability > 0 ? periodAvailability : 0,
					RoomTypeImagePath = room.RoomTypeId.HasValue ? coverByRoomType.GetValueOrDefault(room.RoomTypeId.Value) : null
				});
			}

			return Ok(new AvailabilityResultDto
			{
				GuestHouseId = house.Id,
				GuestHouseName = house.Name,
				CheckIn = checkIn,
				CheckOut = checkOut,
				Rooms = availableRooms
			});
		}

		// GET /api/GuestHouseBooking/rooms/{roomId}
		// Canonical room + guest house details used by the GuestDetails booking summary.
		[GuestHouseBookingAccess(PagePermission.GuestHouseBooking)]
		[HttpGet("rooms/{roomId:int}")]
		public async Task<IActionResult> GetRoom(int roomId)
		{
			var room = await _db.GuestHouseRooms
				.AsNoTracking()
				.Include(r => r.GuestHouse)
				.Include(r => r.RoomTypeMaster)
				.FirstOrDefaultAsync(r => r.Id == roomId && r.IsActive);
			if (room == null || !await IsGuestHouseInScopeAsync(room.GuestHouseId))
				return NotFound(new { Success = false, Message = "Room not found." });

			return Ok(new RoomDetailDto
			{
				RoomId = room.Id,
				RoomTypeId = room.Id,
				GuestHouseId = room.GuestHouseId,
				GuestHouseName = room.GuestHouse?.Name ?? "",
				RoomType = room.RoomType ?? "Room",
				RoomNumber = room.RoomNumber,
				Description = room.Description,
				PricePerNight = room.PricePerNight,
				ExtraCotPrice = room.ExtraCotPrice,
				Capacity = room.Capacity,
				NumberOfAdults = room.NumberOfAdults,
				EffectiveCapacity = GuestHouseRoomInventory.ResolveEffectiveCapacity(room)
			});
		}

        // POST /api/GuestHouseBooking/book
        // Creates a guest house booking (save to DB). Re-checks room availability for the
        // selected period before saving so a room that became unavailable cannot be booked.
        [GuestHouseBookingAccess(PagePermission.GuestHouseBooking)]
        [HttpPost("book")]
        public async Task<IActionResult> CreateBooking([FromBody] CreateBookingRequest request)
        {
            if (request == null)
                return BadRequest(new { Success = false, Message = "Invalid request." });

            // The actor (booker) is the authenticated AspNetUsers.Id from the validated JWT - never the
            // request. EmployeeOrDealerCode stays the guest's own business field (a Dealer books on behalf
            // of employees / sub dealers who have no login), saved separately on the guest row below.
            var userId = ActorId();
            if (userId is null)
                return Unauthorized(new { Success = false, Message = "Authentication required." });

            // Validate guest house and room.
            if (request.GuestHouseId <= 0 || request.RoomTypeId <= 0)
                return BadRequest(new { Success = false, Message = "Guest House and Room are required." });

            // Receptionist state scope: another state's guest house is "not found".
            if (!await IsGuestHouseInScopeAsync(request.GuestHouseId))
                return NotFound(new { Success = false, Message = "Guest House not found." });

            var house = await _db.GuestHouses.AsNoTracking().FirstOrDefaultAsync(h => h.Id == request.GuestHouseId && h.IsActive);
            if (house == null)
                return NotFound(new { Success = false, Message = "Guest House not found." });

            var room = await _db.GuestHouseRooms.AsNoTracking().Include(r => r.RoomTypeMaster).FirstOrDefaultAsync(r => r.Id == request.RoomTypeId && r.GuestHouseId == request.GuestHouseId && r.IsActive);
            if (room == null)
                return NotFound(new { Success = false, Message = "Room not found." });

            // Validate check-in / check-out.
            if (!request.CheckInDate.HasValue || !request.CheckOutDate.HasValue)
                return BadRequest(new { Success = false, Message = "Check-in and Check-out are required." });

            var checkIn = request.CheckInDate.Value.Date.Add(request.CheckInTime ?? TimeSpan.FromHours(14));
            var checkOut = request.CheckOutDate.Value.Date.Add(request.CheckOutTime ?? TimeSpan.FromHours(12));
            if (!TryValidateStayWindow(checkIn, checkOut, out var stayError))
                return BadRequest(new { Success = false, Message = stayError });

            var numberOfNights = (checkOut.Date - checkIn.Date).Days;
            if (numberOfNights < 1)
                return BadRequest(new { Success = false, Message = "Invalid stay duration." });

            // Business rule: ONE booking = ONE room = ONE bill. Enforced here on the server (the UI
            // also fixes the quantity at 1, but a client can send anything). An absent quantity means
            // 1 (older clients); anything else is rejected rather than silently clamped, so a
            // tampered request can never create a multi-room booking. Historical multi-room bookings
            // already in the database are untouched - every read/payment/billing path still handles them.
            var numberOfRooms = request.NumberOfRooms ?? 1;
            if (numberOfRooms != MaxRoomsPerBooking)
                return BadRequest(new
                {
                    Success = false,
                    Message = "Only one room can be booked at a time. To book another room, please complete a separate booking."
                });

            // At most one additional bed per room.
            var extraCotQuantity = request.ExtraBeds ?? 0;
            if (extraCotQuantity < 0 || extraCotQuantity > numberOfRooms)
                return BadRequest(new { Success = false, Message = "Invalid additional bed quantity." });

            // Guest counts: persons and adults are required, adults + children must not exceed persons.
            // The same rule the Guest Details page applies (GuestHouseGuestCounts) - enforced here too
            // because the API can be called without the page.
            var guestCountError = GuestHouseGuestCounts.Validate(request.NumberOfPersons, request.NumberOfAdults, request.NumberOfChildren);
            if (guestCountError != null)
                return BadRequest(new { Success = false, Message = guestCountError });

            // Guests must fit the selected room (plus any additional bed). Authoritative capacity is
            // resolved server-side (room override, else the mapped Room Type's configured MaxPersons,
            // else the legacy NumberOfAdults convention) - never trusted from the request. A room with
            // no capacity configured anywhere is not limited (legacy behaviour preserved). Since a
            // booking is always exactly one room (MaxRoomsPerBooking, enforced above), the allowed
            // total is this one room's capacity plus any additional bed.
            var roomCapacity = GuestHouseRoomInventory.ResolveEffectiveCapacity(room);
            if (roomCapacity is > 0)
            {
                var guestCount = request.NumberOfPersons!.Value;
                var allowedGuests = roomCapacity.Value + extraCotQuantity;
                if (guestCount > allowedGuests)
                    return BadRequest(new
                    {
                        Success = false,
                        Message = $"This room allows up to {allowedGuests} guest(s). Please reduce the number of guests, or book an additional room separately."
                    });
            }

            // Validate required guest details.
            if (string.IsNullOrWhiteSpace(request.GuestName))
                return BadRequest(new { Success = false, Message = "Guest Name is required." });
            if (string.IsNullOrWhiteSpace(request.PhoneNumber))
                return BadRequest(new { Success = false, Message = "Phone Number is required." });
            if (!System.Text.RegularExpressions.Regex.IsMatch(request.PhoneNumber.Trim(), "^[0-9]{10}$"))
                return BadRequest(new { Success = false, Message = "Please enter a valid 10-digit phone number." });

            // Employee ID / Dealer Code: for a Dealer and for the employee roles the signed-in
            // user's OWN code must still exist in the masters (otherwise the booking is refused, as before).
            // The Guest Details page pre-fills that code and lets the booker edit it for THIS booking's guest
            // only, so the guest row stores the submitted value (falling back to the own code when blank).
            // It is a guest detail only: identity, ownership (CreatedBy), employee eligibility and
            // authorization all come from the authenticated user, never from this value, and the invoice
            // never resolves a Dealer-master GSTIN from an edited code (GuestHouseBillPdfHelper).
            var booker = await GuestHouseBookerIdentity.ResolveAsync(_db, User);
            if (booker.IsBound && booker.Code is null)
                return BadRequest(new { Success = false, Message = booker.Error });
            var submittedCode = string.IsNullOrWhiteSpace(request.EmployeeOrDealerCode) ? null : request.EmployeeOrDealerCode.Trim();
            // Dealer Code is never editable, even as "this booking's guest detail": the page hides its
            // edit icon entirely, and this is the server-side backstop - a Dealer's submitted value is
            // always ignored in favour of their own resolved code. Complimentary employee roles keep the
            // existing per-booking edit allowance (submittedCode overrides); NotBound roles are unaffected.
            var employeeOrDealerCode = booker.Kind == BookerCodeKind.Dealer
                ? booker.Code
                : booker.IsBound ? (submittedCode ?? booker.Code) : request.EmployeeOrDealerCode;

            // Pricing (5% GST per the Guest House requirement).
            var roomPrice = room.PricePerNight;
            var extraCotPrice = room.ExtraCotPrice ?? 0m;
            var roomCost = roomPrice * numberOfRooms * numberOfNights;
            var extraBedCost = extraCotPrice * extraCotQuantity * numberOfNights;
            var subtotal = roomCost + extraBedCost;
            var tax = Math.Round(subtotal * 0.05m, 2, MidpointRounding.AwayFromZero);
            var total = subtotal + tax;

            // Employee bookings are decided ONLY from the authenticated user's AppRole claim
            // (signed JWT) - never from anything the client sends. Employees are priced exactly
            // like Dealers and book as Pay After Stay; anonymous / no-role users and the paid
            // roles (Admin, Dealer, SuperAdmin, Farmer) keep the requested method.
            var isEmployeePayAfterStay = User.Identity?.IsAuthenticated == true
                && Enum.TryParse<AppRole>(User.FindFirstValue(ClaimTypes.Role), out var actorRole)
                && GuestHouseBookingPolicy.IsEmployeePayAfterStayBooking(actorRole);

            if (request.PaymentMethod == GuestHousePaymentMethod.Complimentary)
            {
                // Complimentary is only ever assigned to historical bookings - a client cannot request it.
                return BadRequest(new { Success = false, Message = "Invalid payment method." });
            }

            // Payment method & status.
            var paymentMethod = isEmployeePayAfterStay ? GuestHousePaymentMethod.PayAfterStay : request.PaymentMethod;
            var isPayAfterStay = paymentMethod == GuestHousePaymentMethod.PayAfterStay;
            // PayAfterStay is confirmed immediately (settled later at the Front Office).
            // Every online method is PendingPayment until Razorpay verification succeeds
            // (see POST bookings/{id}/payment/verify) - the room itself is already held
            // from this point on, since GetCommittedRoomsByRoomAsync counts every status
            // except Cancelled/Completed, so this does not change availability at all.
            var bookingStatus = isPayAfterStay ? GuestHouseBookingStatus.Confirmed : GuestHouseBookingStatus.PendingPayment;
            var paymentStatus = GuestHousePaymentStatus.Pending;

            // Duplicate-submit guard (double click / network retry): an identical booking by the same
            // user - same room, dates, guest, payment method - created moments ago is returned as-is
            // instead of creating (and holding inventory for) a second booking. The window is short
            // on purpose: a customer deliberately booking a second room fills in the whole form again,
            // which always takes longer, and that remains a separate booking.
            var duplicateCutoff = DateTime.Now.AddSeconds(-DuplicateSubmitWindowSeconds);
            var recentDuplicate = await _db.GuestHouseBookings.AsNoTracking()
                .Include(b => b.Payments)
                .Where(b => b.CreatedBy == userId
                    && b.GuestHouseRoomId == room.Id
                    && b.CheckInDate == checkIn.Date
                    && b.CheckOutDate == checkOut.Date
                    && b.CreatedAt >= duplicateCutoff
                    && (b.BookingStatus == GuestHouseBookingStatus.PendingPayment || b.BookingStatus == GuestHouseBookingStatus.Confirmed)
                    && b.Guests.Any(g => g.GuestName == request.GuestName && g.PhoneNumber == request.PhoneNumber)
                    && b.Payments.Any(p => p.PaymentMethod == paymentMethod))
                .OrderByDescending(b => b.Id)
                .FirstOrDefaultAsync();
            if (recentDuplicate != null)
            {
                return Ok(new BookingResultDto
                {
                    Success = true,
                    BookingId = recentDuplicate.Id,
                    BookingReference = recentDuplicate.BookingReference,
                    GuestHouseId = house.Id,
                    GuestHouseName = house.Name,
                    RoomType = room.RoomType ?? "Room",
                    CheckIn = checkIn,
                    CheckOut = checkOut,
                    NumberOfNights = recentDuplicate.NumberOfNights ?? numberOfNights,
                    NumberOfRooms = recentDuplicate.NumberOfRooms ?? 1,
                    ExtraBeds = recentDuplicate.ExtraCotQuantity ?? 0,
                    SubTotal = recentDuplicate.SubTotal ?? 0m,
                    TaxAmount = recentDuplicate.TaxAmount ?? 0m,
                    TotalAmount = recentDuplicate.TotalAmount ?? 0m,
                    PaymentMethod = paymentMethod,
                    PaymentStatus = recentDuplicate.PaymentStatus,
                    BookingStatus = recentDuplicate.BookingStatus,
                    IsFreeBooking = false
                });
            }

            // The availability re-check and the insert must happen atomically: without this,
            // two nearly-simultaneous requests for the same room/overlapping dates could both
            // read "room available" before either has saved, and both would then be allowed to
            // book it. Serializable isolation makes Postgres detect that race at commit time
            // (the second commit fails with SqlState 40001) instead of silently double-booking.
            await using var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable);

            // Rooms to reserve per inventory record. When the selected record covers the whole
            // quantity this is that record alone - the single-record booking, unchanged. Otherwise
            // the rest comes from compatible sibling records (Rooms page grouping) and the booking
            // becomes a multi-record booking holding one GuestHouseRoomAllocation row per room.
            List<(GuestHouseRoom Record, int Quantity)> plan;
            List<GuestHouseRoomAllocation> reservedRows;
            try
            {
                plan = await PlanRoomReservationAsync(room, numberOfRooms, checkIn.Date, checkOut.Date);
                reservedRows = plan.Count > 1
                    ? await PickReservedRoomNumbersAsync(plan, house.Id, checkIn.Date, checkOut.Date, userId)
                    : new List<GuestHouseRoomAllocation>();
            }
            catch (Exception ex) when (GuestHouseRoomInventory.IsSerializationFailure(ex))
            {
                await GuestHouseRoomInventory.SafeRollbackAsync(transaction);
                return Conflict(new
                {
                    Success = false,
                    Message = "This room was just booked by someone else for the selected dates. Please try again."
                });
            }

            var available = plan.Sum(p => p.Quantity);
            if (available < numberOfRooms)
            {
                await transaction.RollbackAsync();
                return Conflict(new
                {
                    Success = false,
                    Message = "This room is no longer available for the selected dates. Please choose another room or different dates."
                });
            }

            // A booking holds exactly one room on exactly one inventory record - never a
            // multi-record booking with allocation rows (those exist only historically).
            if (plan.Count != 1 || plan[0].Quantity != 1 || reservedRows.Count != 0)
            {
                await transaction.RollbackAsync();
                return Conflict(new
                {
                    Success = false,
                    Message = "This room was just booked by someone else for the selected dates. Please try again."
                });
            }

            if (plan.Count > 1 && reservedRows.Count != numberOfRooms)
            {
                await transaction.RollbackAsync();
                return Conflict(new
                {
                    Success = false,
                    Message = "This room was just booked by someone else for the selected dates. Please try again."
                });
            }

            var booking = new GuestHouseBooking
            {
                BookingReference = GenerateBookingReference(),
                GuestHouseId = house.Id,
                // The first record holding rooms (the selected record whenever it has any).
                GuestHouseRoomId = plan[0].Record.Id,
                CheckInDate = checkIn.Date,
                CheckInTime = request.CheckInTime,
                CheckOutDate = checkOut.Date,
                CheckOutTime = request.CheckOutTime,
                NumberOfNights = numberOfNights,
                NumberOfRooms = numberOfRooms,
                NumberOfPersons = request.NumberOfPersons,
                NumberOfAdults = request.NumberOfAdults,
                NumberOfChildren = request.NumberOfChildren ?? 0, // empty means none
                ExtraCotQuantity = extraCotQuantity,
                RoomPrice = roomPrice,
                ExtraCotPrice = extraCotPrice > 0 ? extraCotPrice : null,
                SubTotal = subtotal,
                TaxAmount = tax,
                TotalAmount = total,
                BookingStatus = bookingStatus,
                PaymentStatus = paymentStatus,
                CreatedBy = userId,
                CreatedAt = DateTime.Now,
                UpdatedBy = userId,
                UpdatedAt = DateTime.Now,
                Guests = new List<GuestHouseBookingGuest>
                {
                    new GuestHouseBookingGuest
                    {
                        EmployeeOrDealerCode = employeeOrDealerCode,
                        GuestName = request.GuestName,
                        CompanyName = request.CompanyName,
                        SdwaCompanyId = request.SdwaCompanyId,
                        GstinNumber = request.GstinNumber,
                        PhoneNumber = request.PhoneNumber,
                        Email = request.Email,
                        AadhaarOrPassportNumber = request.AadhaarOrPassportNumber,
                        Nationality = request.Nationality,
                        NumberOfPersons = request.NumberOfPersons,
                        NumberOfAdults = request.NumberOfAdults,
                        NumberOfChildren = request.NumberOfChildren ?? 0, // empty means none
                        Address = request.Address
                    }
                },
                Payments = new List<GuestHouseBookingPayment>
                {
                    new GuestHouseBookingPayment
                    {
                        PaymentMethod = paymentMethod,
                        PaymentStatus = paymentStatus,
                        Amount = total,
                        // No payment has happened yet for ANY method at this point (PayAfterStay
                        // is settled later at the Front Office; online payment is settled by
                        // POST bookings/{id}/payment/verify). PaymentDate is only ever set when
                        // a payment actually completes.
                        PaymentDate = null,
                        TransactionId = null,
                        CreatedAt = DateTime.Now,
                        UpdatedAt = DateTime.Now
                    }
                }
            };

            // Multi-record booking: its reservation rows, saved with the booking in this transaction.
            foreach (var row in reservedRows)
                booking.RoomAllocations.Add(row);

            _db.GuestHouseBookings.Add(booking);

            try
            {
                await _db.SaveChangesAsync();
                if (request.WhatsAppConsentGiven)
                {
                    // GuestDetails.razor's "Receive booking updates & reminders on WhatsApp" checkbox
                    // (checked by default, but the guest can uncheck it) is the actual consent action -
                    // this only ever records true when that was genuinely the checkbox's final state at
                    // submission, never a hardcoded value regardless of what the guest chose.
                    _db.GuestHouseWhatsAppConsents.Add(new GuestHouseWhatsAppConsent
                    {
                        GuestHouseBookingId = booking.Id,
                        ConsentGiven = true,
                        ConsentedAt = DateTime.Now,
                        ConsentSource = "BookingForm"
                    });
                    await _db.SaveChangesAsync();
                }
                await transaction.CommitAsync();
            }
            catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UndefinedTable })
            {
                await GuestHouseRoomInventory.SafeRollbackAsync(transaction);
                return StatusCode(503, new
                {
                    Success = false,
                    Message = "WhatsApp consent storage is not migrated yet (missing GuestHouseWhatsAppConsents). Apply pending database migrations before opting into WhatsApp notifications."
                });
            }
            catch (Exception ex) when (GuestHouseRoomInventory.IsSerializationFailure(ex))
            {
                await GuestHouseRoomInventory.SafeRollbackAsync(transaction);
                return Conflict(new
                {
                    Success = false,
                    Message = "This room was just booked by someone else for the selected dates. Please try again."
                });
            }

            // Pay After Stay is Confirmed immediately and is committed above: send the booking confirmation
            // WhatsApp (once per booking; online-payment bookings are still PendingPayment here and wait for
            // payment/verify). A WhatsApp failure can never affect the booking.
            if (bookingStatus == GuestHouseBookingStatus.Confirmed && _whatsAppNotifier != null)
                await _whatsAppNotifier.NotifyBookingConfirmedAsync(booking.Id);

            // Best-effort, additive: the booking itself is already fully committed above.
            // Linking the previously-uploaded ID Proof (if any) happens AFTER commit so a
            // problem here can never roll back or corrupt the booking that was just created.
            string? documentWarning = null;
            if (!string.IsNullOrWhiteSpace(request.IdProofTempToken))
            {
                documentWarning = await LinkIdProofDocumentAsync(booking.Id, request.IdProofTempToken, request.IdProofFileName, userId);
            }

            return Ok(new BookingResultDto
            {
                Success = true,
                BookingId = booking.Id,
                BookingReference = booking.BookingReference,
                GuestHouseId = house.Id,
                GuestHouseName = house.Name,
                RoomType = room.RoomType ?? "Room",
                CheckIn = checkIn,
                CheckOut = checkOut,
                NumberOfNights = numberOfNights,
                NumberOfRooms = numberOfRooms,
                ExtraBeds = extraCotQuantity,
                SubTotal = subtotal,
                TaxAmount = tax,
                TotalAmount = total,
                PaymentMethod = paymentMethod,
                PaymentStatus = paymentStatus,
                BookingStatus = bookingStatus,
                IsFreeBooking = false,
                DocumentWarning = documentWarning
            });
        }

        // POST /api/GuestHouseBooking/bookings/{id}/payment/create-order
        //
        // Creates (or, if one is already pending, reuses) a Razorpay Order for an existing
        // booking's own server-computed TotalAmount - the browser never supplies an amount.
        // Idempotent by design: reopening the Payment page or retrying after a dropped
        // connection returns the SAME order instead of creating a new one every time.
        [GuestHouseBookingAccess(PagePermission.GuestHouseBooking)]
        [HttpPost("bookings/{id:int}/payment/create-order")]
        public async Task<IActionResult> CreatePaymentOrder(int id)
        {
            var booking = await _db.GuestHouseBookings
                .Include(b => b.Payments)
                .FirstOrDefaultAsync(b => b.Id == id);

            if (booking == null)
                return NotFound(new { Success = false, Message = "Booking not found." });

            // Only the booking's owner may create an order / verify / fail its payment. The caller
            // must be authenticated with a user id; a booking with no recorded owner is not payable.
            var actorId = ActorId();
            if (actorId is null)
                return Unauthorized(new { Success = false, Message = "Authentication required." });
            if (!IsBookingOwner(booking.CreatedBy))
                return Forbid();

            if (booking.PaymentStatus == GuestHousePaymentStatus.Paid)
                return BadRequest(new { Success = false, Message = "This booking has already been paid for." });

            if (booking.PaymentStatus == GuestHousePaymentStatus.Failed)
                return BadRequest(new { Success = false, Message = "This booking's payment attempt has already failed. Please start a new booking." });

            var payment = booking.Payments.FirstOrDefault();
            if (payment == null)
                return BadRequest(new { Success = false, Message = "No payment record exists for this booking." });

            var amount = booking.TotalAmount ?? payment.Amount;
            var amountInPaise = (long)Math.Round(amount * 100m, MidpointRounding.AwayFromZero);

            // Reuse the existing order instead of asking Razorpay for a new one every time
            // the customer reopens/retries the payment step for the same pending booking.
            if (!string.IsNullOrWhiteSpace(payment.PaymentReference))
            {
                return Ok(new
                {
                    Success = true,
                    OrderId = payment.PaymentReference,
                    AmountInPaise = amountInPaise,
                    Currency = "INR",
                    KeyId = _razorpayOptions.KeyId
                });
            }

            var order = await _razorpay.CreateOrderAsync(amountInPaise, booking.BookingReference ?? $"GHB-{booking.Id}");
            if (!order.Success || string.IsNullOrWhiteSpace(order.OrderId))
            {
                _logger.LogWarning("Razorpay order creation failed for booking {BookingId}: {Error}", booking.Id, order.ErrorMessage);
                return StatusCode(502, new { Success = false, Message = order.ErrorMessage ?? "Could not start the online payment. Please try again." });
            }

            payment.PaymentMethod = GuestHousePaymentMethod.Razorpay;
            payment.PaymentReference = order.OrderId;
            payment.GatewayResponse = order.RawResponse;
            payment.UpdatedAt = DateTime.Now;
            await _db.SaveChangesAsync();

            return Ok(new
            {
                Success = true,
                OrderId = order.OrderId,
                AmountInPaise = amountInPaise,
                Currency = "INR",
                KeyId = _razorpayOptions.KeyId
            });
        }

        // POST /api/GuestHouseBooking/bookings/{id}/payment/verify
        //
        // Verifies the Razorpay Checkout callback signature server-side before ever marking
        // a booking Paid - per Razorpay's documented Orders API approach:
        //   signature == HMAC_SHA256(order_id + "|" + payment_id, key_secret)
        // A booking is NEVER marked Paid from the client-side success callback alone.
        //
        // Idempotent: if Razorpay/the client calls this more than once for an already-paid
        // booking (duplicate callback, retry, double-submit), it returns success without
        // re-verifying or re-confirming anything - the same guard shape as the existing
        [GuestHouseBookingAccess(PagePermission.GuestHouseBooking)]
        [HttpPost("bookings/{id:int}/whatsapp-opt-out")]
        public async Task<IActionResult> WithdrawWhatsAppConsent(int id)
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

            var booking = await _db.GuestHouseBookings.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id);
            if (booking == null) return NotFound();

            var isAdmin = User.IsInRole("Admin") || User.IsInRole("CorporateAdmin");
            if (!isAdmin && !string.Equals(booking.CreatedBy, userId, StringComparison.Ordinal))
                return Forbid();

            try
            {
                var consent = await _db.GuestHouseWhatsAppConsents.FirstOrDefaultAsync(c => c.GuestHouseBookingId == id);
                if (consent == null)
                {
                    consent = new GuestHouseWhatsAppConsent
                    {
                        GuestHouseBookingId = id,
                        ConsentGiven = false,
                        OptedOutAt = DateTime.Now
                    };
                    _db.GuestHouseWhatsAppConsents.Add(consent);
                }
                else if (!consent.OptedOutAt.HasValue)
                {
                    consent.OptedOutAt = DateTime.Now;
                }

                await _db.SaveChangesAsync();
                return Ok(new { bookingId = id, optedOutAt = consent.OptedOutAt });
            }
            catch (Npgsql.PostgresException ex) when (ex.SqlState == Npgsql.PostgresErrorCodes.UndefinedTable)
            {
                return StatusCode(503, new { message = "WhatsApp consent storage is not migrated yet (missing GuestHouseWhatsAppConsents)." });
            }
            catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UndefinedTable })
            {
                return StatusCode(503, new { message = "WhatsApp consent storage is not migrated yet (missing GuestHouseWhatsAppConsents)." });
            }
        }

        // Front Office POST pay endpoint.
        [GuestHouseBookingAccess(PagePermission.GuestHouseBooking)]
        [HttpPost("bookings/{id:int}/payment/verify")]
        public async Task<IActionResult> VerifyPayment(int id, [FromBody] VerifyPaymentRequest request)
        {
            if (request == null
                || string.IsNullOrWhiteSpace(request.RazorpayOrderId)
                || string.IsNullOrWhiteSpace(request.RazorpayPaymentId)
                || string.IsNullOrWhiteSpace(request.RazorpaySignature))
            {
                return BadRequest(new { Success = false, Message = "Invalid payment verification request." });
            }

            var booking = await _db.GuestHouseBookings
                .Include(b => b.Payments)
                .FirstOrDefaultAsync(b => b.Id == id);

            if (booking == null)
                return NotFound(new { Success = false, Message = "Booking not found." });

            // Only the booking's owner may create an order / verify / fail its payment. The caller
            // must be authenticated with a user id; a booking with no recorded owner is not payable.
            var actorId = ActorId();
            if (actorId is null)
                return Unauthorized(new { Success = false, Message = "Authentication required." });
            if (!IsBookingOwner(booking.CreatedBy))
                return Forbid();

            var payment = booking.Payments.FirstOrDefault();
            if (payment == null || !string.Equals(payment.PaymentReference, request.RazorpayOrderId, StringComparison.Ordinal))
                return BadRequest(new { Success = false, Message = "This payment does not match an order created for this booking." });

            // Duplicate-callback guard: once Paid, never re-verify or re-confirm.
            if (booking.PaymentStatus == GuestHousePaymentStatus.Paid)
            {
                return Ok(new
                {
                    Success = true,
                    AlreadyProcessed = true,
                    BookingStatus = booking.BookingStatus,
                    PaymentStatus = booking.PaymentStatus
                });
            }

            // The PendingPayment hold created at booking time only reserves the room for the
            // configured window (GuestHouseBookingOptions.PendingPaymentHoldMinutes - see
            // GetCommittedRoomsByRoomAsync). Re-check, inside the same kind of serializable
            // transaction booking creation itself uses, that the room is still available FOR
            // THIS BOOKING (excluding its own row from the committed count) before ever marking
            // it Paid/Confirmed - otherwise a customer completing payment after the hold lapsed,
            // once someone else has already taken the room, would double-book it.
            await using var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable);

            // Handle race condition: Razorpay already captured payment before or during cancellation.
            // If the booking was already cancelled, we verify the signature, record the payment as Paid,
            // queue the captured amount for manual refund, but DO NOT revive the booking to Confirmed.
            if (booking.BookingStatus == GuestHouseBookingStatus.Cancelled)
            {
                var verifiedCancelled = _razorpay.VerifySignature(request.RazorpayOrderId, request.RazorpayPaymentId, request.RazorpaySignature);
                if (!verifiedCancelled)
                {
                    await transaction.RollbackAsync();
                    _logger.LogWarning("Razorpay signature verification failed for cancelled booking {BookingId}, order {OrderId}.", booking.Id, request.RazorpayOrderId);
                    return BadRequest(new { Success = false, Message = "Payment verification failed." });
                }

                payment.PaymentStatus = GuestHousePaymentStatus.Paid;
                payment.TransactionId = request.RazorpayPaymentId;
                payment.PaymentDate = DateTime.Now;
                payment.GatewayResponse = JsonSerializer.Serialize(new
                {
                    verified = true,
                    orderId = request.RazorpayOrderId,
                    paymentId = request.RazorpayPaymentId,
                    at = DateTime.Now,
                    capturedAfterCancellation = true
                });
                payment.UpdatedAt = DateTime.Now;

                booking.PaymentStatus = GuestHousePaymentStatus.Paid;
                booking.UpdatedAt = DateTime.Now;
                booking.UpdatedBy = actorId;

                // Ensure captured payment is included in manual refund tracking
                var existingCancellation = await _db.Set<GuestHouseBookingCancellation>()
                    .FirstOrDefaultAsync(c => c.GuestHouseBookingId == booking.Id);
                if (existingCancellation == null)
                {
                    existingCancellation = new GuestHouseBookingCancellation
                    {
                        CancellationReference = GenerateCancellationReference(),
                        GuestHouseBookingId = booking.Id,
                        CancellationReason = "Payment captured after/during cancellation",
                        CancelledBy = actorId,
                        CancelledAt = DateTime.Now,
                        CancellationCharge = 0m,
                        TaxAdjustment = 0m,
                        RefundAmount = payment.Amount,
                        RefundMethod = "Original Payment Method",
                        RefundStatus = GuestHouseRefundStatus.Pending,
                        ApprovalStatus = GuestHouseCancellationApprovalStatus.Approved,
                        EstimatedRefundDate = GuestHouseRefundStatusSync.AddWorkingDays(DateTime.Now, 2),
                        Remarks = $"Payment of Rs. {payment.Amount:0.00} captured on Razorpay for cancelled booking. Pending manual refund."
                    };
                    _db.Set<GuestHouseBookingCancellation>().Add(existingCancellation);
                }
                else
                {
                    existingCancellation.RefundAmount = payment.Amount;
                    existingCancellation.RefundStatus = GuestHouseRefundStatus.Pending;
                    existingCancellation.EstimatedRefundDate = GuestHouseRefundStatusSync.AddWorkingDays(DateTime.Now, 2);
                    existingCancellation.Remarks = $"Payment of Rs. {payment.Amount:0.00} captured on Razorpay for cancelled booking. Pending manual refund.";
                }

                var existingRefund = await _db.Set<GuestHouseBookingRefund>()
                    .FirstOrDefaultAsync(r => r.GuestHouseBookingId == booking.Id);
                if (existingRefund == null)
                {
                    existingRefund = new GuestHouseBookingRefund
                    {
                        GuestHouseBookingId = booking.Id,
                        GuestHouseBookingCancellation = existingCancellation,
                        CreatedAt = DateTime.Now
                    };
                    _db.Set<GuestHouseBookingRefund>().Add(existingRefund);
                }
                existingRefund.OriginalAmount = payment.Amount;
                existingRefund.CancellationCharge = existingCancellation.CancellationCharge ?? 0m;
                existingRefund.TaxAdjustment = existingCancellation.TaxAdjustment ?? 0m;
                existingRefund.RefundAmount = payment.Amount;
                existingRefund.RefundMethod = "Manual (processed outside the application)";
                existingRefund.RefundStatus = GuestHouseRefundStatus.Pending;
                existingRefund.ProcessedAt = null;
                existingRefund.UpdatedAt = DateTime.Now;

                await _db.SaveChangesAsync();
                await transaction.CommitAsync();

                return Ok(new
                {
                    Success = true,
                    AlreadyProcessed = false,
                    BookingStatus = booking.BookingStatus,
                    PaymentStatus = booking.PaymentStatus,
                    Message = "Payment was captured by Razorpay, but this booking was cancelled. A manual refund of Rs. " + payment.Amount.ToString("0.00") + " has been queued."
                });
            }

            bool stillAvailable;
            try
            {
                stillAvailable = await IsStillAvailableForBookingAsync(booking);
            }
            catch (Exception ex) when (GuestHouseRoomInventory.IsSerializationFailure(ex))
            {
                await GuestHouseRoomInventory.SafeRollbackAsync(transaction);
                return Conflict(new { Success = false, Message = "Could not confirm this booking right now. Please try again." });
            }

            if (!stillAvailable)
            {
                await transaction.RollbackAsync();
                _logger.LogWarning("Razorpay verify rejected for booking {BookingId}: the room hold expired and the room is no longer available.", booking.Id);
                return Conflict(new
                {
                    Success = false,
                    HoldExpired = true,
                    Message = "Your room hold has expired and this room is no longer available for the selected dates. Your payment could not be completed for this booking; if an amount was debited it will be refunded automatically. Please start a new booking."
                });
            }

            var verified = _razorpay.VerifySignature(request.RazorpayOrderId, request.RazorpayPaymentId, request.RazorpaySignature);
            if (!verified)
            {
                _logger.LogWarning("Razorpay signature verification failed for booking {BookingId}, order {OrderId}.", booking.Id, request.RazorpayOrderId);

                payment.GatewayResponse = JsonSerializer.Serialize(new
                {
                    verified = false,
                    orderId = request.RazorpayOrderId,
                    paymentId = request.RazorpayPaymentId,
                    at = DateTime.Now
                });

                try
                {
                    await _db.SaveChangesAsync();
                    await transaction.CommitAsync();
                }
                catch (DbUpdateException) { await transaction.RollbackAsync(); }
                catch (PostgresException) { await transaction.RollbackAsync(); }

                return BadRequest(new { Success = false, Message = "Payment verification failed. If an amount was debited, it will be refunded automatically by Razorpay." });
            }

            payment.PaymentStatus = GuestHousePaymentStatus.Paid;
            payment.TransactionId = request.RazorpayPaymentId;
            payment.PaymentDate = DateTime.Now;
            payment.GatewayResponse = JsonSerializer.Serialize(new
            {
                verified = true,
                orderId = request.RazorpayOrderId,
                paymentId = request.RazorpayPaymentId,
                at = DateTime.Now
            });
            payment.UpdatedAt = DateTime.Now;

            booking.PaymentStatus = GuestHousePaymentStatus.Paid;
            // Prevent reviving Cancelled bookings: only Draft or PendingPayment move to Confirmed
            if (booking.BookingStatus == GuestHouseBookingStatus.Draft
                || booking.BookingStatus == GuestHouseBookingStatus.PendingPayment)
            {
                booking.BookingStatus = GuestHouseBookingStatus.Confirmed;
            }
            booking.UpdatedAt = DateTime.Now;
            booking.UpdatedBy = actorId;

            try
            {
                await _db.SaveChangesAsync();
                await transaction.CommitAsync();
            }
            catch (Exception ex) when (GuestHouseRoomInventory.IsSerializationFailure(ex))
            {
                await GuestHouseRoomInventory.SafeRollbackAsync(transaction);
                return Conflict(new { Success = false, Message = "Could not confirm this booking right now. Please try again." });
            }

            // Payment verified and the Confirmed status is committed: send the booking confirmation WhatsApp
            // (once per booking; a WhatsApp failure can never undo the confirmed booking or the payment).
            if (_whatsAppNotifier != null)
                await _whatsAppNotifier.NotifyBookingConfirmedAsync(booking.Id);

            return Ok(new
            {
                Success = true,
                AlreadyProcessed = false,
                BookingStatus = booking.BookingStatus,
                PaymentStatus = booking.PaymentStatus
            });
        }

        // POST /api/GuestHouseBooking/bookings/{id}/payment/failed
        //
        // Called when Razorpay Checkout is closed/dismissed without a completed payment, reports
        // an explicit payment.failed event, or the customer leaves the Payment page (Back / any
        // navigation away) before paying (see OnRazorpayDismiss/OnRazorpayFailed/Dispose in
        // Payment.razor). Marks the attempt Failed using the EXISTING GuestHousePaymentStatus.Failed
        // value (no new status/enum), and moves the booking to the EXISTING Cancelled status so it
        // stops holding room inventory immediately via the availability query's existing Cancelled
        // exclusion. Any physical room allocation of THIS booking is removed as well.
        //
        // Safety:
        //   - Only a Draft/PendingPayment booking that is not Paid is ever changed - Paid,
        //     Confirmed (incl. Pay After Stay), CheckedIn, Completed or already-Failed bookings
        //     are a no-op, so duplicate/late calls are harmless.
        //   - Before failing it, Razorpay is asked whether the order already has an authorized/
        //     captured payment; if so (or if that cannot be determined) the booking is left
        //     PendingPayment for the verify callback / existing hold window to resolve.
        //   - The final change is a conditional UPDATE, so it can never overwrite a payment that
        //     VerifyPayment marked Paid in the meantime.
        [GuestHouseBookingAccess(PagePermission.GuestHouseBooking)]
        [HttpPost("bookings/{id:int}/payment/failed")]
        public async Task<IActionResult> MarkPaymentFailed(int id, [FromBody] MarkPaymentFailedRequest? request)
        {
            var booking = await _db.GuestHouseBookings
                .AsNoTracking()
                .Include(b => b.Payments)
                .FirstOrDefaultAsync(b => b.Id == id);

            if (booking == null)
                return NotFound(new { Success = false, Message = "Booking not found." });

            // Only the booking's owner may create an order / verify / fail its payment. The caller
            // must be authenticated with a user id; a booking with no recorded owner is not payable.
            var actorId = ActorId();
            if (actorId is null)
                return Unauthorized(new { Success = false, Message = "Authentication required." });
            if (!IsBookingOwner(booking.CreatedBy))
                return Forbid();

            var isAwaitingPayment = booking.BookingStatus is GuestHouseBookingStatus.Draft or GuestHouseBookingStatus.PendingPayment;
            if (!isAwaitingPayment || booking.PaymentStatus == GuestHousePaymentStatus.Paid)
            {
                // Paid / Confirmed / CheckedIn / Completed / already Failed: nothing to do.
                return Ok(new
                {
                    Success = true,
                    AlreadyProcessed = true,
                    BookingStatus = booking.BookingStatus,
                    PaymentStatus = booking.PaymentStatus
                });
            }

            // A valid payment may still be completing at Razorpay (e.g. the customer paid and left
            // before the verify callback arrived) - never fail the booking in that case.
            var orderId = booking.Payments.FirstOrDefault()?.PaymentReference;
            if (!string.IsNullOrWhiteSpace(orderId))
            {
                var gateway = await _razorpay.GetOrderPaymentsAsync(orderId);
                if (!gateway.Success || gateway.HasSuccessfulPayment)
                {
                    _logger.LogInformation("Booking {BookingId} not marked Failed: Razorpay order {OrderId} {State}.",
                        booking.Id, orderId, gateway.Success ? "has an authorized/captured payment" : "state could not be determined");
                    return Ok(new
                    {
                        Success = true,
                        AlreadyProcessed = false,
                        PaymentInProgress = true,
                        BookingStatus = booking.BookingStatus,
                        PaymentStatus = booking.PaymentStatus
                    });
                }
            }

            var now = DateTime.Now;
            var gatewayNote = JsonSerializer.Serialize(new
            {
                failed = true,
                reason = string.IsNullOrWhiteSpace(request?.Reason) ? "dismissed" : request!.Reason,
                at = now
            });

            await using var transaction = await _db.Database.BeginTransactionAsync();

            var failed = await _db.GuestHouseBookings
                .Where(b => b.Id == id
                    && (b.BookingStatus == GuestHouseBookingStatus.Draft || b.BookingStatus == GuestHouseBookingStatus.PendingPayment)
                    && b.PaymentStatus != GuestHousePaymentStatus.Paid)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(b => b.BookingStatus, GuestHouseBookingStatus.Cancelled)
                    .SetProperty(b => b.PaymentStatus, GuestHousePaymentStatus.Failed)
                    .SetProperty(b => b.UpdatedAt, now)
                    .SetProperty(b => b.UpdatedBy, actorId));

            if (failed == 0)
            {
                // VerifyPayment (or another call) changed it first - leave it as it is.
                await transaction.RollbackAsync();
                var current = await _db.GuestHouseBookings.AsNoTracking().FirstAsync(b => b.Id == id);
                return Ok(new
                {
                    Success = true,
                    AlreadyProcessed = true,
                    BookingStatus = current.BookingStatus,
                    PaymentStatus = current.PaymentStatus
                });
            }

            await _db.Set<GuestHouseBookingPayment>()
                .Where(p => p.GuestHouseBookingId == id && p.PaymentStatus != GuestHousePaymentStatus.Paid)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.PaymentStatus, GuestHousePaymentStatus.Failed)
                    .SetProperty(p => p.GatewayResponse, gatewayNote)
                    .SetProperty(p => p.UpdatedAt, now));

            // Release any physical room allocation held by THIS booking only.
            await _db.GuestHouseRoomAllocations
                .Where(a => a.GuestHouseBookingId == id)
                .ExecuteDeleteAsync();

            await transaction.CommitAsync();

            return Ok(new
            {
                Success = true,
                AlreadyProcessed = false,
                BookingStatus = GuestHouseBookingStatus.Cancelled,
                PaymentStatus = GuestHousePaymentStatus.Failed
            });
        }

        // GET /api/GuestHouseBooking/my-bookings
		// Bookings belonging to the currently logged-in user (server-enforced via the JWT name claim).
		[Authorize]
		[GuestHouseBookingAccess(PagePermission.MyBookings)]
		[HttpGet("my-bookings")]
		public async Task<IActionResult> GetMyBookings()
		{
			var userName = User.Identity?.Name;
			if (string.IsNullOrWhiteSpace(userName) || ActorId() is null)
				return Unauthorized(new { Success = false, Message = "Authentication required." });

			// New bookings store the booker's AspNetUsers.Id in CreatedBy; bookings created before that
			// store the login username, so both identities of the caller match.
			var actorId = ActorId();
			var bookings = await _db.GuestHouseBookings
				.AsNoTracking()
				.Where(b => b.CreatedBy == actorId || b.CreatedBy == userName)
				.Include(b => b.GuestHouse)
				.Include(b => b.GuestHouseRoom)
				.Include(b => b.RoomAllocations)
				.Include(b => b.Guests)
				.Include(b => b.Payments)
				.OrderByDescending(b => b.CreatedAt)
				.ToListAsync();

			var houseIds = bookings.Select(b => b.GuestHouseId).Distinct().ToList();
			var imagesByHouse = houseIds.Count > 0
				? (await _db.GuestHouseImages
					.AsNoTracking()
					.Where(i => houseIds.Contains(i.GuestHouseId) && i.IsActive)
					.ToListAsync())
					.GroupBy(i => i.GuestHouseId)
					.ToDictionary(g => g.Key, g => g.ToList())
				: new Dictionary<int, List<GuestHouseImage>>();

			var roomIds = bookings.Select(b => b.GuestHouseRoomId).Where(id => id > 0).Distinct().ToList();
			var imagesByRoom = roomIds.Count > 0
				? (await _db.Set<GuestHouseRoomImage>()
					.AsNoTracking()
					.Where(i => roomIds.Contains(i.GuestHouseRoomId) && i.IsActive)
					.ToListAsync())
					.GroupBy(i => i.GuestHouseRoomId)
					.ToDictionary(g => g.Key, g => g.ToList())
				: new Dictionary<int, List<GuestHouseRoomImage>>();

			// Bookings whose bill has been generated (a GuestHouseBill exists) - same fact Booking Details reports
			// as HasInvoice. Display only: an Employee Stay badge turns Paid once its bill exists.
			var bookingIds = bookings.Select(b => b.Id).ToList();
			var billedBookingIds = bookingIds.Count > 0
				? (await _db.GuestHouseBills
					.AsNoTracking()
					.Where(bill => bookingIds.Contains(bill.GuestHouseBookingId))
					.Select(bill => bill.GuestHouseBookingId)
					.ToListAsync()).ToHashSet()
				: new HashSet<int>();

			var today = GuestHouseRoomInventory.IndiaToday();
			var summary = new BookingSummaryDto
			{
				Total = bookings.Count
			};

			foreach (var b in bookings)
			{
				if (b.BookingStatus == GuestHouseBookingStatus.Cancelled) summary.Cancelled++;
				else if (b.BookingStatus == GuestHouseBookingStatus.Completed) summary.Completed++;
				else if (b.CheckInDate.HasValue && b.CheckInDate.Value.Date >= today) summary.Upcoming++;
			}

			var items = bookings.Select(b =>
			{
				var cover = ResolveBookingCoverImage(b.GuestHouseRoomId, b.GuestHouseId, imagesByRoom, imagesByHouse);

				var guest = b.Guests.FirstOrDefault();
				var numberOfGuests = b.NumberOfPersons
					?? guest?.NumberOfPersons
					?? (b.NumberOfAdults ?? 0) + (b.NumberOfChildren ?? 0);

				return new MyBookingDto
				{
					BookingId = b.Id,
					BookingReference = b.BookingReference ?? $"BK{b.Id}",
					GuestHouseId = b.GuestHouseId,
					GuestHouseName = b.GuestHouse?.Name ?? "",
					RoomImagePath = cover,
					RoomType = b.GuestHouseRoom?.RoomType ?? "Room",
					RoomNumber = CustomerRoomNumber(b),
					BookingStatus = BookingStatusName(b.BookingStatus),
					PaymentStatus = PaymentStatusName(b.PaymentStatus),
					// The booking's original payment row (same one Booking Details shows); lets the page tell an
					// Employee Stay (Complimentary) from a paid / pay-after-stay booking. Display only.
					PaymentMethod = b.Payments.OrderBy(p => p.Id).FirstOrDefault() is { } firstPayment ? PaymentMethodName(firstPayment.PaymentMethod) : "",
					HasInvoice = billedBookingIds.Contains(b.Id),
					CheckInDate = b.CheckInDate,
					CheckInTime = b.CheckInTime,
					CheckOutDate = b.CheckOutDate,
					CheckOutTime = b.CheckOutTime,
					NumberOfNights = b.NumberOfNights,
					NumberOfRooms = b.NumberOfRooms,
					NumberOfGuests = numberOfGuests,
					TotalAmount = b.TotalAmount,
					CreatedAt = b.CreatedAt
				};
			}).ToList();

			return Ok(new MyBookingsResponse
			{
				Bookings = items,
				Summary = summary
			});
		}

		// GET /api/GuestHouseBooking/bookings/{id}
		// Full booking summary. Ownership is enforced server-side: a booking can only be read
		// by the same logged-in user that created it.
		[Authorize]
		[GuestHouseBookingAccess(PagePermission.MyBookings)]
		[HttpGet("bookings/{id:int}")]
		public async Task<IActionResult> GetBookingDetails(int id)
		{
			var userName = User.Identity?.Name;
			if (string.IsNullOrWhiteSpace(userName) || ActorId() is null)
				return Unauthorized(new { Success = false, Message = "Authentication required." });

			var booking = await _db.GuestHouseBookings
				.AsNoTracking()
				.Include(b => b.GuestHouse)
				.ThenInclude(h => h.Images.Where(i => i.IsActive))
				.Include(b => b.GuestHouseRoom)
				.Include(b => b.RoomAllocations)
				.Include(b => b.Guests)
				.Include(b => b.Payments)
				.Include(b => b.Documents)
				.FirstOrDefaultAsync(b => b.Id == id);

			if (booking == null || !IsBookingOwner(booking.CreatedBy))
				return NotFound(new { Success = false, Message = "Booking not found." });

			var roomImages = booking.GuestHouseRoomId > 0
				? await _db.Set<GuestHouseRoomImage>()
					.AsNoTracking()
					.Where(i => i.GuestHouseRoomId == booking.GuestHouseRoomId && i.IsActive)
					.ToListAsync()
				: new List<GuestHouseRoomImage>();
			var houseImages = booking.GuestHouse?.Images?.ToList() ?? new List<GuestHouseImage>();
			var cover = ResolveBookingCoverImage(
				booking.GuestHouseRoomId,
				booking.GuestHouseId,
				roomImages.Count > 0 ? new Dictionary<int, List<GuestHouseRoomImage>> { [booking.GuestHouseRoomId] = roomImages } : new Dictionary<int, List<GuestHouseRoomImage>>(),
				houseImages.Count > 0 ? new Dictionary<int, List<GuestHouseImage>> { [booking.GuestHouseId] = houseImages } : new Dictionary<int, List<GuestHouseImage>>());

			var guest = booking.Guests.FirstOrDefault();
			var payment = booking.Payments.FirstOrDefault();

			var numberOfRooms = booking.NumberOfRooms ?? 1;
			var numberOfNights = booking.NumberOfNights ?? 1;
			var roomCost = booking.RoomPrice * numberOfRooms * numberOfNights;
			var extraBedCharges = (booking.ExtraCotPrice ?? 0m) * (booking.ExtraCotQuantity ?? 0) * numberOfNights;
			var hasInvoice = await _db.GuestHouseBills.AnyAsync(b => b.GuestHouseBookingId == id);

			return Ok(new BookingDetailsDto
			{
				BookingId = booking.Id,
				BookingReference = booking.BookingReference ?? $"BK{booking.Id}",
				GuestHouseName = booking.GuestHouse?.Name ?? "",
				RoomImagePath = cover,
				RoomType = booking.GuestHouseRoom?.RoomType ?? "Room",
				RoomNumber = CustomerRoomNumber(booking),
				HasInvoice = hasInvoice,
				CheckInDate = booking.CheckInDate,
				CheckInTime = booking.CheckInTime,
				CheckOutDate = booking.CheckOutDate,
				CheckOutTime = booking.CheckOutTime,
				NumberOfNights = booking.NumberOfNights,
				NumberOfRooms = booking.NumberOfRooms,
				NumberOfPersons = booking.NumberOfPersons,
				NumberOfAdults = booking.NumberOfAdults,
				NumberOfChildren = booking.NumberOfChildren,
				ExtraBeds = booking.ExtraCotQuantity,
				RoomPrice = booking.RoomPrice,
				ExtraCotPrice = booking.ExtraCotPrice,
				RoomCost = roomCost,
				ExtraBedCharges = extraBedCharges,
				SubTotal = booking.SubTotal,
				TaxAmount = booking.TaxAmount,
				TotalAmount = booking.TotalAmount,
				BookingStatus = BookingStatusName(booking.BookingStatus),
				PaymentStatus = PaymentStatusName(booking.PaymentStatus),
				PaymentMethod = payment != null ? PaymentMethodName(payment.PaymentMethod) : "",
				PaymentDate = payment?.PaymentDate,
				CreatedAt = booking.CreatedAt,
				CancellationStatus = booking.BookingStatus == GuestHouseBookingStatus.Cancelled ? "Cancelled" : null,
				EmployeeOrDealerCode = guest?.EmployeeOrDealerCode,
				GuestName = guest?.GuestName,
				CompanyName = guest?.CompanyName,
				PhoneNumber = guest?.PhoneNumber,
				Email = guest?.Email,
				AadhaarOrPassportNumber = guest?.AadhaarOrPassportNumber,
				Nationality = guest?.Nationality,
				Address = guest?.Address,
				Documents = booking.Documents
					.Select(d => new BookingDocumentDto
					{
						DocumentId = d.Id,
						DocumentType = d.DocumentType,
						FileName = d.FileName,
						ContentType = d.ContentType,
						FileSize = d.FileSize,
						UploadedAt = d.UploadedAt
					})
					.ToList()
			});
		}

		// GET /api/GuestHouseBooking/bookings/{id}/invoice
		// Customer-side Download Invoice. Reuses the SAME generated GuestHouseBill data and the
		// SAME Tax Invoice PDF builder (GuestHouseInvoicePdfBuilder) as the Front Office / Admin
		// download, so the customer's invoice is byte-identical to the admin invoice. It is a thin
		// authorization wrapper ONLY: it does NOT create a bill, does NOT recalculate GST/billing,
		// and does NOT change the existing Generate Bill flow.
		//
		// Server-side authorization chain:
		//   authenticated customer -> owns/has access to booking -> payment is Paid ->
		//   existing bill belongs to booking -> allow PDF download
		[Authorize]
		[GuestHouseBookingAccess(PagePermission.MyBookings)]
		[HttpGet("bookings/{id:int}/invoice")]
		public async Task<IActionResult> DownloadInvoice(int id)
		{
			var userName = User.Identity?.Name;
			if (string.IsNullOrWhiteSpace(userName) || ActorId() is null)
				return Unauthorized(new { Success = false, Message = "Authentication required." });

			var booking = await _db.GuestHouseBookings
				.AsNoTracking()
				.FirstOrDefaultAsync(b => b.Id == id);

			// Ownership: only the user who created the booking may download its invoice. We
			// return NotFound (same as GetBookingDetails) so a bookingId belonging to another
			// customer never reveals that the booking/invoice exists.
			if (booking == null || !IsBookingOwner(booking.CreatedBy))
				return NotFound(new { Success = false, Message = "Booking not found." });

			// Payment: a final Tax Invoice is only downloadable once the payment is actually
			// completed (existing backend PaymentStatus).
			if (booking.PaymentStatus != GuestHousePaymentStatus.Paid)
				return BadRequest(new { Success = false, Message = "The invoice is available only after payment has been completed." });

			// Bill: reuse the existing generated bill for this booking. We never create one here.
			var bill = await _db.GuestHouseBills
				.AsNoTracking()
				.Include(b => b.LineItems)
				.FirstOrDefaultAsync(b => b.GuestHouseBookingId == id);
			if (bill == null)
				return NotFound(new { Success = false, Message = "No invoice has been generated for this booking yet." });

			try
			{
				var (companyName, gstNumber) = await GuestHouseBillPdfHelper.ResolveGuestCompanyAndGstAsync(_db, bill.GuestHouseBookingId);
				var bytes = GuestHouseInvoicePdfBuilder.Build(GuestHouseBillPdfHelper.ToBillViewDto(bill, companyName, gstNumber));
				var fileName = $"{bill.BillNumber ?? $"BILL-{bill.Id:000000}"}.pdf";
				return File(bytes, "application/pdf", fileName);
			}
			catch (Exception)
			{
				return StatusCode(500, new { Success = false, Message = "Failed to generate the invoice PDF. Please try again." });
			}
		}

		// =====================================================================
		//  CANCELLATION / REFUND (Dealer side)
		// =====================================================================

		// The reasons offered on the existing CancelBooking dropdown - kept here as the
		// single source so the dealer's submitted reason always matches one of the
		// options the (already designed) page shows.
		private static readonly string[] CancellationReasons =
		{
			"Change in travel plans",
			"Health / Medical reasons",
			"Found better accommodation",
			"Other"
		};

		// GET /api/GuestHouseBooking/bookings/{id}/cancellation-preview
		// Data needed by the existing CancelBooking page: booking/guest summary and the
		// refund calculation from the Guest House's own GuestHouseCancellationPolicy -
		// never a hard-coded percentage. Does not create anything.
		[Authorize]
		[GuestHouseBookingAccess(PagePermission.MyBookings)]
		[HttpGet("bookings/{id:int}/cancellation-preview")]
		public async Task<IActionResult> GetCancellationPreview(int id)
		{
			var userName = User.Identity?.Name;
			if (string.IsNullOrWhiteSpace(userName) || ActorId() is null)
				return Unauthorized(new { Success = false, Message = "Authentication required." });

			var booking = await _db.GuestHouseBookings
				.AsNoTracking()
				.Include(b => b.GuestHouse)
				.ThenInclude(h => h!.Images.Where(i => i.IsActive))
				.Include(b => b.GuestHouseRoom)
				.Include(b => b.Guests)
				.Include(b => b.Payments)
				.FirstOrDefaultAsync(b => b.Id == id);

			if (booking == null || !IsBookingOwner(booking.CreatedBy))
				return NotFound(new { Success = false, Message = "Booking not found." });

			if (booking.BookingStatus == GuestHouseBookingStatus.Cancelled)
				return BadRequest(new { Success = false, Message = "This booking has already been cancelled." });
			if (booking.BookingStatus == GuestHouseBookingStatus.Completed)
				return BadRequest(new { Success = false, Message = "A completed stay cannot be cancelled." });
			if (booking.BookingStatus == GuestHouseBookingStatus.CheckedIn)
				return BadRequest(new { Success = false, Message = "This booking is already checked in and cannot be cancelled online. Please contact the Front Office." });

			var existing = await _db.Set<GuestHouseBookingCancellation>()
				.AsNoTracking()
				.FirstOrDefaultAsync(c => c.GuestHouseBookingId == id);

			var calc = await GuestHouseCancellationHelper.CalculateAsync(_db, booking);
			var guest = booking.Guests.FirstOrDefault();
			var roomImages = booking.GuestHouseRoomId > 0
				? await _db.Set<GuestHouseRoomImage>()
					.AsNoTracking()
					.Where(i => i.GuestHouseRoomId == booking.GuestHouseRoomId && i.IsActive)
					.ToListAsync()
				: new List<GuestHouseRoomImage>();
			var houseImages = booking.GuestHouse?.Images?.ToList() ?? new List<GuestHouseImage>();
			var cover = ResolveBookingCoverImage(
				booking.GuestHouseRoomId,
				booking.GuestHouseId,
				roomImages.Count > 0 ? new Dictionary<int, List<GuestHouseRoomImage>> { [booking.GuestHouseRoomId] = roomImages } : new Dictionary<int, List<GuestHouseRoomImage>>(),
				houseImages.Count > 0 ? new Dictionary<int, List<GuestHouseImage>> { [booking.GuestHouseId] = houseImages } : new Dictionary<int, List<GuestHouseImage>>());

			return Ok(new CancellationPreviewDto
			{
				BookingId = booking.Id,
				BookingReference = booking.BookingReference ?? $"BK{booking.Id}",
				GuestHouseName = booking.GuestHouse?.Name ?? "",
				RoomType = booking.GuestHouseRoom?.RoomType ?? "Room",
				RoomImagePath = cover,
				BookingStatus = BookingStatusName(booking.BookingStatus),
				CheckInDate = booking.CheckInDate,
				CheckOutDate = booking.CheckOutDate,
				TotalAmount = booking.TotalAmount ?? 0,
				CancellationChargePercent = calc.CancellationChargePercentage,
				RefundPercent = calc.RefundPercentage,
				CancellationCharge = calc.CancellationCharge,
				TaxAdjustment = calc.TaxAdjustment,
				RefundAmount = calc.RefundAmount,
				RefundMethod = "Original Payment Method",
				EstimatedRefundWindow = "Within 2 working days after Admin approval",
				PolicyConfigured = calc.PolicyConfigured,
				AlreadyRequested = existing != null,
				ExistingCancellationId = existing?.Id,
				ExistingApprovalStatus = existing?.ApprovalStatus.ToString(),
				CancellationReasons = CancellationReasons.ToList(),
				EmployeeOrDealerCode = guest?.EmployeeOrDealerCode,
				GuestName = guest?.GuestName,
				CompanyName = guest?.CompanyName,
				PhoneNumber = guest?.PhoneNumber,
				Email = guest?.Email,
				NumberOfPersons = booking.NumberOfPersons ?? guest?.NumberOfPersons,
				Nationality = guest?.Nationality,
				AadhaarOrPassportNumber = guest?.AadhaarOrPassportNumber,
				Address = guest?.Address
			});
		}

		// POST /api/GuestHouseBooking/bookings/{id}/cancel
		//
		// Creates a cancellation REQUEST only - per the required business flow this must
		// NEVER cancel the booking, release the room or touch Razorpay. It only records
		// the request as Pending Admin Approval; GuestHouseFrontOfficeController's
		// Approve/Reject endpoints are the only place that ever changes booking/room/refund
		// state from here on.
		//
		// Idempotent: GuestHouseBookingCancellation has a unique index on
		// GuestHouseBookingId, so a duplicate submit (double-click, retry) returns the
		// SAME existing request instead of creating a second one.
		[Authorize]
		[GuestHouseBookingAccess(PagePermission.MyBookings)]
		[HttpPost("bookings/{id:int}/cancel")]
		public async Task<IActionResult> RequestCancellation(int id, [FromBody] CreateCancellationRequest? request)
		{
			var userName = User.Identity?.Name;
			var actorId = ActorId();
			if (string.IsNullOrWhiteSpace(userName) || actorId is null)
				return Unauthorized(new { Success = false, Message = "Authentication required." });

			var booking = await _db.GuestHouseBookings
				.Include(b => b.Payments)
				.FirstOrDefaultAsync(b => b.Id == id);
			if (booking == null || !IsBookingOwner(booking.CreatedBy))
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
				return BadRequest(new { Success = false, Message = "This booking is already checked in and cannot be cancelled online. Please contact the Front Office." });

			if (string.IsNullOrWhiteSpace(request?.Reason))
				return BadRequest(new { Success = false, Message = "Please select a reason for cancellation." });

			await using var tx = await _db.Database.BeginTransactionAsync();

			var now = DateTime.Now;

			// 1. Immediately cancel the booking and release physical allocations in the same transaction
			booking.BookingStatus = GuestHouseBookingStatus.Cancelled;
			booking.UpdatedAt = now;
			booking.UpdatedBy = actorId;

			var allocations = await _db.GuestHouseRoomAllocations
				.Where(a => a.GuestHouseBookingId == booking.Id)
				.ToListAsync();
			if (allocations.Count > 0)
			{
				_db.GuestHouseRoomAllocations.RemoveRange(allocations);
			}

			// 2. Check actual payments received (do not rely solely on PaymentStatus)
			var isEmployeeComplimentary = booking.Payments.Any(p => p.PaymentMethod == GuestHousePaymentMethod.Complimentary);
			var successfulPayments = booking.Payments
				.Where(p => p.PaymentStatus == GuestHousePaymentStatus.Paid)
				.ToList();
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
					CancellationReason = request.Reason,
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
						? $"Refund of Rs. {refundAmount:0.00} to be processed manually outside the application."
						: "No refund due under the cancellation policy."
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
				// Bookings with no payment received: Employee Complimentary, Dealer Pay After Stay, or unpaid
				cancellation = new GuestHouseBookingCancellation
				{
					CancellationReference = GenerateCancellationReference(),
					GuestHouseBookingId = booking.Id,
					CancellationReason = request.Reason,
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
						? "Employee complimentary booking; no payment was captured."
						: "No payment was captured for this booking; no refund due."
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
				// Unique-index race: someone else's concurrent request won - return that one.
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

			// The customer's cancellation (My Bookings -> Cancel Booking) is committed. Send the Tirupathi / T-Nagar
			// cancellation message to the booking's guest phone - once per booking, and never able to fail or undo
			// the cancellation (the notifier swallows and logs every error).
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
					? "Booking cancelled immediately and room released. Refund will be processed manually."
					: "Booking cancelled immediately and room released. No refund due."
			});
		}

		// GET /api/GuestHouseBooking/bookings/{id}/refund-status
		// Data needed by the existing RefundStatus page. Ownership-enforced the same way
		// as every other customer-facing booking endpoint.
		[Authorize]
		[GuestHouseBookingAccess(PagePermission.MyBookings)]
		[HttpGet("bookings/{id:int}/refund-status")]
		public async Task<IActionResult> GetRefundStatus(int id)
		{
			var userName = User.Identity?.Name;
			if (string.IsNullOrWhiteSpace(userName) || ActorId() is null)
				return Unauthorized(new { Success = false, Message = "Authentication required." });

			var booking = await _db.GuestHouseBookings
				.AsNoTracking()
				.Include(b => b.GuestHouse)
				.Include(b => b.GuestHouseRoom)
				.Include(b => b.Payments)
				.FirstOrDefaultAsync(b => b.Id == id);

			if (booking == null || !IsBookingOwner(booking.CreatedBy))
				return NotFound(new { Success = false, Message = "Booking not found." });

			var cancellation = await _db.Set<GuestHouseBookingCancellation>()
				.AsNoTracking()
				.FirstOrDefaultAsync(c => c.GuestHouseBookingId == id);
			if (cancellation == null)
				return NotFound(new { Success = false, Message = "No cancellation request found for this booking." });

			var refund = await _db.Set<GuestHouseBookingRefund>()
				.AsNoTracking()
				.FirstOrDefaultAsync(r => r.GuestHouseBookingId == id);
			var payment = booking.Payments.FirstOrDefault();

			return Ok(new RefundStatusDto
			{
				BookingId = booking.Id,
				BookingReference = booking.BookingReference ?? $"BK{booking.Id}",
				GuestHouseName = booking.GuestHouse?.Name ?? "",
				RoomType = booking.GuestHouseRoom?.RoomType ?? "Room",
				CancellationId = cancellation.Id,
				CancellationReference = cancellation.CancellationReference,
				CancellationReason = cancellation.CancellationReason,
				ApprovalStatus = cancellation.ApprovalStatus.ToString(),
				RefundStatus = cancellation.RefundStatus.ToString(),
				RequestedAt = cancellation.CancelledAt,
				DecidedAt = cancellation.AdminDecisionAt,
				RejectionReason = cancellation.RejectionReason,
				TotalPaid = booking.TotalAmount ?? 0,
				CancellationCharge = cancellation.CancellationCharge ?? 0,
				TaxAdjustment = cancellation.TaxAdjustment ?? 0,
				RefundAmount = cancellation.RefundAmount ?? 0,
				RefundMethod = cancellation.RefundMethod,
				EstimatedRefundDate = cancellation.EstimatedRefundDate,
				RefundReference = refund?.RefundReference,
				RefundProcessedAt = refund?.ProcessedAt,
				PaymentMethod = payment != null ? PaymentMethodName(payment.PaymentMethod) : "",
				RefundTimelineMessage = GuestHouseRefundStatusSync.RefundTimelineMessage
			});
		}

		private static string GenerateCancellationReference()
		{
			return $"CAN-{DateTime.Now:yyyy}-{Random.Shared.Next(1000, 9999)}";
		}

		// Room No shown to the customer (My Bookings / Booking Details). A single-record booking
		// shows its record's RoomNumber, exactly as before. A multi-record booking shows every room
		// it holds: its reservation / allocation rows while active, the Check-Out snapshot after.
		//
		// A physical room is only assigned at Front Office Check-In. Before that, GuestHouseRoom.RoomNumber
		// is merely the first number of the room-type record, not this guest's room, so a booking that is
		// not yet CheckedIn / Completed shows no room number (null). Once in the stay, the actual
		// allocation rows win, then the Check-Out snapshot; the record's base number is only a last
		// fallback for legacy stays that have neither.
		internal static string? CustomerRoomNumber(GuestHouseBooking booking)
		{
			if (GuestHouseRoomInventory.IsMultiRecordBooking(booking.GuestHouseRoomId, booking.RoomAllocations))
			{
				return string.Join(", ", booking.RoomAllocations
					.Select(a => a.RoomNumber)
					.Distinct(StringComparer.OrdinalIgnoreCase)
					.OrderBy(n => n));
			}

			if (booking.BookingStatus != GuestHouseBookingStatus.CheckedIn
				&& booking.BookingStatus != GuestHouseBookingStatus.Completed)
				return null;

			var allocated = booking.RoomAllocations?
				.Select(a => a.RoomNumber)
				.Where(n => !string.IsNullOrWhiteSpace(n))
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.OrderBy(n => n)
				.ToList();
			if (allocated is { Count: > 0 })
				return string.Join(", ", allocated);

			if (!string.IsNullOrWhiteSpace(booking.AllocatedRoomNumber))
				return booking.AllocatedRoomNumber;

			return booking.GuestHouseRoom?.RoomNumber;
		}

		private static string BookingStatusName(GuestHouseBookingStatus status)
		{
			return status switch
			{
				GuestHouseBookingStatus.Draft => "Draft",
				GuestHouseBookingStatus.PendingPayment => "Pending Payment",
				GuestHouseBookingStatus.Confirmed => "Confirmed",
				GuestHouseBookingStatus.Cancelled => "Cancelled",
				GuestHouseBookingStatus.Completed => "Completed",
				_ => status.ToString()
			};
		}

		private static string PaymentStatusName(GuestHousePaymentStatus status)
		{
			return status switch
			{
				GuestHousePaymentStatus.Pending => "Pending",
				GuestHousePaymentStatus.Paid => "Paid",
				GuestHousePaymentStatus.Failed => "Failed",
				GuestHousePaymentStatus.Refunded => "Refunded",
				GuestHousePaymentStatus.PartiallyRefunded => "Partially Refunded",
				_ => status.ToString()
			};
		}

		private static string PaymentMethodName(GuestHousePaymentMethod method)
		{
			return method switch
			{
				GuestHousePaymentMethod.Razorpay => "Razorpay",
				GuestHousePaymentMethod.UPI => "UPI",
				GuestHousePaymentMethod.Card => "Card",
				GuestHousePaymentMethod.NetBanking => "Net Banking",
				GuestHousePaymentMethod.PayAfterStay => "Pay After Stay",
				GuestHousePaymentMethod.Complimentary => "Employee Stay",
				GuestHousePaymentMethod.Cash => "Cash",
				GuestHousePaymentMethod.Credit => "Credit",
				_ => method.ToString()
			};
		}

        // Computes the minimum number of available rooms for this room type across every night
        // of the stay, reusing the same logic as the availability endpoint, and then subtracts
        // whatever is already committed by overlapping bookings so the check reflects real demand.
        //
        // excludeBookingId: pass the booking's own id when re-checking availability FOR that
        // same booking (e.g. at payment verification time) so it never counts against itself.
        // Payment verification re-check, excluding the booking's own hold: every inventory record the
        // booking holds must still have the rooms it holds there. A single-record booking checks its
        // GuestHouseRoomId for NumberOfRooms, exactly as before. For a multi-record booking, a
        // reserved room number that was taken while an expired hold was not counting is moved to
        // another free number of the same record (tracked rows, saved with the confirmation);
        // with no free number left the booking is not available.
        private async Task<bool> IsStillAvailableForBookingAsync(GuestHouseBooking booking)
        {
            if (!booking.CheckInDate.HasValue || !booking.CheckOutDate.HasValue)
                return false;

            var checkInDate = booking.CheckInDate.Value.Date;
            var checkOutDate = booking.CheckOutDate.Value.Date;

            var rows = await _db.GuestHouseRoomAllocations
                .Where(a => a.GuestHouseBookingId == booking.Id)
                .ToListAsync();

            if (!GuestHouseRoomInventory.IsMultiRecordBooking(booking.GuestHouseRoomId, rows))
            {
                var available = await GetAvailableQuantityForPeriodAsync(
                    booking.GuestHouseRoomId, checkInDate, checkOutDate, excludeBookingId: booking.Id);
                return available >= (booking.NumberOfRooms ?? 1);
            }

            foreach (var recordRows in rows.GroupBy(r => r.GuestHouseRoomId))
            {
                var available = await GetAvailableQuantityForPeriodAsync(
                    recordRows.Key, checkInDate, checkOutDate, excludeBookingId: booking.Id);
                if (available < recordRows.Count())
                    return false;

                var free = await GuestHouseRoomInventory.GetFreePhysicalRoomsAsync(
                    _db, recordRows.Key, checkInDate, checkOutDate, PendingPaymentHoldCutoff, booking.Id);
                var spare = free.Free
                    .Where(n => !rows.Any(r => string.Equals(r.RoomNumber, n, StringComparison.OrdinalIgnoreCase)))
                    .ToList();

                foreach (var row in recordRows)
                {
                    if (GuestHouseRoomInventory.ContainsNumber(free.Free, row.RoomNumber))
                        continue;
                    if (spare.Count == 0)
                        return false;
                    row.RoomNumber = spare[0];
                    spare.RemoveAt(0);
                }
            }
            return true;
        }

        // How many rooms to reserve on which inventory record. The selected record first: when it
        // covers the whole quantity it is the only entry (single-record booking, exactly as before).
        // Otherwise compatible sibling records (GuestHouseRoomInventory.AreCompatible - the Rooms
        // page grouping) fill the rest, most available first. The sum is less than the quantity
        // when the group cannot cover it. Runs inside the caller's serializable transaction.
        private async Task<List<(GuestHouseRoom Record, int Quantity)>> PlanRoomReservationAsync(
            GuestHouseRoom selected, int numberOfRooms, DateTime checkInDate, DateTime checkOutDate)
        {
            var plan = new List<(GuestHouseRoom Record, int Quantity)>();

            var selectedAvailable = await GetAvailableQuantityForPeriodAsync(selected.Id, checkInDate, checkOutDate);
            if (selectedAvailable >= numberOfRooms)
            {
                plan.Add((selected, numberOfRooms));
                return plan;
            }
            if (selectedAvailable > 0)
                plan.Add((selected, selectedAvailable));

            var remaining = numberOfRooms - Math.Max(0, selectedAvailable);

            var siblings = (await _db.GuestHouseRooms
                    .AsNoTracking()
                    .Where(r => r.GuestHouseId == selected.GuestHouseId && r.IsActive && r.Id != selected.Id)
                    .ToListAsync())
                .Where(r => GuestHouseRoomInventory.AreCompatible(selected, r))
                .ToList();

            var siblingAvailability = new List<(GuestHouseRoom Record, int Available)>();
            foreach (var sibling in siblings)
            {
                var siblingAvailable = await GetAvailableQuantityForPeriodAsync(sibling.Id, checkInDate, checkOutDate);
                if (siblingAvailable > 0)
                    siblingAvailability.Add((sibling, siblingAvailable));
            }

            foreach (var (record, siblingAvailable) in siblingAvailability
                         .OrderByDescending(s => s.Available)
                         .ThenBy(s => s.Record.Id))
            {
                if (remaining <= 0) break;
                var take = Math.Min(siblingAvailable, remaining);
                plan.Add((record, take));
                remaining -= take;
            }

            return plan;
        }

        // Multi-record booking: one reservation row per room, each on its own record, using that
        // record's currently free physical room numbers (the same numbers check-in offers). A number
        // that another record of the booking also derives is skipped, so every row maps to exactly
        // one record at check-in. Returns fewer rows than planned when numbers ran out.
        private async Task<List<GuestHouseRoomAllocation>> PickReservedRoomNumbersAsync(
            List<(GuestHouseRoom Record, int Quantity)> plan, int guestHouseId,
            DateTime checkInDate, DateTime checkOutDate, string? reservedBy)
        {
            var numbersByRecord = plan.ToDictionary(
                p => p.Record.Id,
                p => GuestHouseRoomInventory.EnumeratePhysicalRoomNumbers(p.Record, p.Record.AvailableQuantity));

            var rows = new List<GuestHouseRoomAllocation>();
            var now = DateTime.Now;
            foreach (var (record, quantity) in plan)
            {
                var free = await GuestHouseRoomInventory.GetFreePhysicalRoomsAsync(
                    _db, record.Id, checkInDate, checkOutDate, PendingPaymentHoldCutoff);

                var picked = free.Free
                    .Where(n => !numbersByRecord.Any(kv => kv.Key != record.Id && GuestHouseRoomInventory.ContainsNumber(kv.Value, n)))
                    .Take(quantity)
                    .ToList();

                rows.AddRange(picked.Select(number => new GuestHouseRoomAllocation
                {
                    GuestHouseId = guestHouseId,
                    GuestHouseRoomId = record.Id,
                    RoomNumber = number,
                    CheckInDate = checkInDate,
                    CheckOutDate = checkOutDate,
                    AssignedBy = reservedBy,
                    AssignedAt = now
                }));
            }
            return rows;
        }

        private async Task<int> GetAvailableQuantityForPeriodAsync(int roomId, DateTime checkInDate, DateTime checkOutDate, int? excludeBookingId = null)
        {
            var room = await _db.GuestHouseRooms.AsNoTracking().FirstOrDefaultAsync(r => r.Id == roomId);
            if (room == null) return 0;

            var nights = Enumerable
                .Range(0, (checkOutDate - checkInDate).Days)
                .Select(i => checkInDate.AddDays(i))
                .ToList();

            var availabilityRows = await _db.GuestHouseRoomAvailabilities
                .AsNoTracking()
                .Where(a => a.GuestHouseRoomId == roomId && a.Date >= checkInDate && a.Date < checkOutDate)
                .ToListAsync();

            var periodAvailability = room.AvailableQuantity;
            bool hasAnyRows = false;

            foreach (var night in nights)
            {
                var rowsForNight = availabilityRows.Where(a => a.Date.Date == night).ToList();
                if (rowsForNight.Count == 0) continue;

                hasAnyRows = true;
                if (rowsForNight.Any(a => a.IsBlocked))
                {
                    periodAvailability = 0;
                    break;
                }

                var nightAvailable = Math.Max(0, rowsForNight.Min(a => a.AvailableRooms));
                periodAvailability = Math.Min(periodAvailability, nightAvailable);
                if (periodAvailability <= 0) break;
            }

            periodAvailability = periodAvailability > 0 ? periodAvailability : 0;

            var committedByRoom = await GetCommittedRoomsByRoomAsync(new[] { roomId }, checkInDate, checkOutDate, excludeBookingId);
            var committed = committedByRoom.TryGetValue(roomId, out var committedCount) ? committedCount : 0;

            var remaining = periodAvailability - committed;
            return remaining > 0 ? remaining : 0;
        }

        // Rooms already held by bookings of the given room(s) whose stay window
        // overlaps [checkInDate, checkOutDate):
        //   - Cancelled/Completed never hold inventory.
        //   - Confirmed/CheckedIn (and any legacy Draft row) always hold inventory unconditionally.
        //   - PendingPayment holds inventory ONLY within GuestHouseBookingOptions.PendingPaymentHoldMinutes
        //     of its own CreatedAt - a customer who reaches the Payment page reserves the room for a
        //     limited window while Razorpay Checkout is open; once that window lapses without a
        //     verified payment, it stops counting here so the room becomes bookable again.
        //
        // This is the single, authoritative source of "how much of a room type's inventory is
        // currently spoken for" by real bookings. GuestHouseRoom.AvailableQuantity and
        // GuestHouseRoomAvailability remain exactly what they were: an admin-maintained capacity
        // ceiling. Neither is written here or anywhere in the booking lifecycle - only read.
        //
        // excludeBookingId: excludes that one booking's own row so it never counts against itself
        // (used when re-validating availability FOR that same booking at payment verification time).
        //
        // A multi-record booking holds its rooms through GuestHouseRoomAllocation rows (one per
        // reserved room, on the record that owns it) instead of NumberOfRooms on GuestHouseRoomId;
        // GuestHouseRoomInventory applies both rules and counts every booking once.
        private Task<Dictionary<int, int>> GetCommittedRoomsByRoomAsync(IReadOnlyCollection<int> roomIds, DateTime checkInDate, DateTime checkOutDate, int? excludeBookingId = null) =>
            GuestHouseRoomInventory.GetCommittedRoomsByRoomAsync(
                _db, roomIds, checkInDate, checkOutDate, PendingPaymentHoldCutoff, excludeBookingId);

        private DateTime PendingPaymentHoldCutoff => DateTime.Now.AddMinutes(-_bookingOptions.PendingPaymentHoldMinutes);

        private static string GenerateBookingReference()
        {
            const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
            var random = new Random();
            var code = new char[8];
            for (int i = 0; i < code.Length; i++)
                code[i] = chars[random.Next(chars.Length)];
            return "BK" + new string(code);
        }

        private string GetUploadsRoot()
		{
			return Path.Combine(_env.ContentRootPath, "Uploads");
		}

		private string GetWebRoot()
		{
			var webRoot = _env.WebRootPath;
			if (string.IsNullOrWhiteSpace(webRoot))
				webRoot = Path.Combine(_env.ContentRootPath, "wwwroot");
			return webRoot;
		}

		// ---- ID Proof document helpers ----

		private static readonly string[] AllowedIdProofExtensions = { ".pdf", ".jpg", ".jpeg", ".png" };

		// Same ad hoc extension + size validation style already used by UploadHouseImage -
		// there is no centralized file-validation service in the project to reuse.
		private static string? ValidateIdProofFile(IFormFile file)
		{
			var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
			if (!AllowedIdProofExtensions.Contains(ext))
				return "Only PDF, JPG, or PNG files are allowed.";

			if (file.Length > 5 * 1024 * 1024)
				return "File must be 5 MB or less.";

			return null;
		}

		private static string ResolveContentType(string ext) => ext switch
		{
			".pdf" => "application/pdf",
			".jpg" or ".jpeg" => "image/jpeg",
			".png" => "image/png",
			_ => "application/octet-stream"
		};

		private static bool IsValidToken(string? token) =>
			!string.IsNullOrWhiteSpace(token) &&
			System.Text.RegularExpressions.Regex.IsMatch(token, "^[0-9a-fA-F]{32}$");

		// Opportunistic cleanup of abandoned temp uploads (customer selected a file but never
		// completed the booking). Runs best-effort on every new temp upload; never throws.
		private static void CleanupOldTempFiles(string tempRoot)
		{
			try
			{
				var cutoff = DateTime.UtcNow.AddHours(-24);
				foreach (var f in Directory.GetFiles(tempRoot))
				{
					if (System.IO.File.GetCreationTimeUtc(f) < cutoff)
					{
						try { System.IO.File.Delete(f); } catch (Exception) { /* best effort */ }
					}
				}
			}
			catch (Exception) { /* best effort */ }
		}

		// Stage 2 of the ID Proof upload flow: moves the temp file into its final
		// per-booking folder and creates the GuestHouseBookingDocument row, now that the
		// booking has a real Id. Reuses the SAME entity the model already defines
		// (SPIC.Core.Entities.GuestHouseBookingDocument / table "GuestHouseBookingDocument"),
		// accessed via _db.Set&lt;T&gt;() since it is already part of the EF model through the
		// GuestHouseBooking.Documents navigation - no schema change, no DbSet needed.
		// Returns a user-facing warning string on failure, or null on success.
		private async Task<string?> LinkIdProofDocumentAsync(int bookingId, string tempToken, string? originalFileName, string? userId)
		{
			try
			{
				if (!IsValidToken(tempToken))
					return "The uploaded ID proof reference was invalid, so it was not attached to this booking.";

				var tempRoot = Path.Combine(GetUploadsRoot(), "GuestHouseBookingDocuments", "_temp");
				var tempFile = Directory.Exists(tempRoot)
					? Directory.GetFiles(tempRoot, tempToken + ".*").FirstOrDefault()
					: null;

				if (tempFile == null)
					return "The uploaded ID proof could not be found, so it was not attached to this booking. You can add it later from My Bookings.";

				var ext = Path.GetExtension(tempFile);
				var finalFolder = Path.Combine(GetUploadsRoot(), "GuestHouseBookingDocuments", bookingId.ToString());
				Directory.CreateDirectory(finalFolder);

				var storedName = $"idproof_{DateTime.UtcNow:yyyyMMddHHmmssfff}{ext}";
				var finalPath = Path.Combine(finalFolder, storedName);
				System.IO.File.Move(tempFile, finalPath);

				var relativePath = $"GuestHouseBookingDocuments/{bookingId}/{storedName}";

				_db.Set<GuestHouseBookingDocument>().Add(new GuestHouseBookingDocument
				{
					GuestHouseBookingId = bookingId,
					DocumentType = "IDProof",
					FileName = string.IsNullOrWhiteSpace(originalFileName) ? storedName : originalFileName,
					FilePath = relativePath,
					ContentType = ResolveContentType(ext),
					FileSize = new FileInfo(finalPath).Length,
					IsVerified = false,
					UploadedBy = userId,
					UploadedAt = DateTime.Now
				});
				await _db.SaveChangesAsync();

				return null;
			}
			catch (Exception)
			{
				return "The booking was created, but the ID proof document could not be attached. You can upload it again from My Bookings.";
			}
		}
	}

	public class GuestHouseCardDto
	{
		public int Id { get; set; }
		public string Name { get; set; } = "";
		public string? Address { get; set; }
		public string? PhoneNumber { get; set; }
		public string? ImagePath { get; set; }
	}

	public class AvailableRoomDto
	{
		public int RoomId { get; set; }
		public int RoomTypeId { get; set; }
		public int? MasterRoomTypeId { get; set; }
		public string RoomType { get; set; } = "";
		public string? RoomNumber { get; set; }
		public string? Description { get; set; }
		public decimal PricePerNight { get; set; }
		public decimal? ExtraCotPrice { get; set; }
		public int? Capacity { get; set; }
		public int? NumberOfAdults { get; set; }
		// Authoritative per-room capacity resolved server-side: Room.Capacity override, else the
		// mapped Room Type's configured MaxPersons, else the legacy NumberOfAdults convention. Null
		// means nothing is configured anywhere - callers must preserve legacy (uncapped) behaviour.
		public int? EffectiveCapacity { get; set; }
		public int AvailableQuantity { get; set; }
		// Saved Room Type cover image; null when none is saved, so the page shows its default.
		public string? RoomTypeImagePath { get; set; }
	}

	public class AvailabilityResultDto
	{
		public int GuestHouseId { get; set; }
		public string GuestHouseName { get; set; } = "";
		public DateTime CheckIn { get; set; }
		public DateTime CheckOut { get; set; }
		public List<AvailableRoomDto> Rooms { get; set; } = new List<AvailableRoomDto>();
	}

	public class RoomDetailDto
	{
		public int RoomId { get; set; }
		public int RoomTypeId { get; set; }
		public int GuestHouseId { get; set; }
		public string GuestHouseName { get; set; } = "";
		public string RoomType { get; set; } = "";
		public string? RoomNumber { get; set; }
		public string? Description { get; set; }
		public decimal PricePerNight { get; set; }
		public decimal? ExtraCotPrice { get; set; }
		public int? Capacity { get; set; }
		public int? NumberOfAdults { get; set; }
		// See AvailableRoomDto.EffectiveCapacity - same resolution, same legacy-preserving null meaning.
		public int? EffectiveCapacity { get; set; }
	}

	public class VerifyPaymentRequest
	{
		public string? RazorpayOrderId { get; set; }
		public string? RazorpayPaymentId { get; set; }
		public string? RazorpaySignature { get; set; }
	}

	public class MarkPaymentFailedRequest
	{
		public string? Reason { get; set; }
	}

	public class CreateBookingRequest
	{
		public int GuestHouseId { get; set; }
		public int RoomTypeId { get; set; }
		public DateTime? CheckInDate { get; set; }
		public TimeSpan? CheckInTime { get; set; }
		public DateTime? CheckOutDate { get; set; }
		public TimeSpan? CheckOutTime { get; set; }
		public int? NumberOfRooms { get; set; }
		public int? ExtraBeds { get; set; }
		public int? NumberOfPersons { get; set; }
		public int? NumberOfAdults { get; set; }
		public int? NumberOfChildren { get; set; }
		public string? EmployeeOrDealerCode { get; set; }
		public string? GuestName { get; set; }
		public string? CompanyName { get; set; }
		public int? SdwaCompanyId { get; set; }
		public string? GstinNumber { get; set; }
		public string? PhoneNumber { get; set; }
		public string? Email { get; set; }
		public string? AadhaarOrPassportNumber { get; set; }
		public string? Nationality { get; set; }
		public string? Address { get; set; }
		public GuestHousePaymentMethod PaymentMethod { get; set; }

		// Optional ID Proof, uploaded to documents/upload-temp on the Guest Details page
		// before the booking existed. When present, it is linked to the booking right
		// after it is created.
		public string? IdProofTempToken { get; set; }
		public string? IdProofFileName { get; set; }
		public bool WhatsAppConsentGiven { get; set; }
	}

	public class BookingResultDto
	{
		public bool Success { get; set; }
		public int BookingId { get; set; }
		public string BookingReference { get; set; } = "";
		public int GuestHouseId { get; set; }
		public string GuestHouseName { get; set; } = "";
		public string RoomType { get; set; } = "";
		public DateTime CheckIn { get; set; }
		public DateTime CheckOut { get; set; }
		public int NumberOfNights { get; set; }
		public int NumberOfRooms { get; set; }
		public int ExtraBeds { get; set; }
		public decimal SubTotal { get; set; }
		public decimal TaxAmount { get; set; }
		public decimal TotalAmount { get; set; }
		public GuestHousePaymentMethod PaymentMethod { get; set; }
		public GuestHousePaymentStatus PaymentStatus { get; set; }
		public GuestHouseBookingStatus BookingStatus { get; set; }

		// True when the server booked this as a free (₹0) employee booking - the client must
		// show the confirmation directly and never open Razorpay. Response-only, not stored.
		public bool IsFreeBooking { get; set; }

		// Non-null only when an ID Proof was supplied but could not be attached; the
		// booking itself is always created successfully regardless of this value.
		public string? DocumentWarning { get; set; }
	}

	public class BookingDocumentDto
	{
		public int DocumentId { get; set; }
		public string? DocumentType { get; set; }
		public string? FileName { get; set; }
		public string? ContentType { get; set; }
		public long? FileSize { get; set; }
		public DateTime UploadedAt { get; set; }
	}

	public class MyBookingsResponse
	{
		public List<MyBookingDto> Bookings { get; set; } = new List<MyBookingDto>();
		public BookingSummaryDto Summary { get; set; } = new BookingSummaryDto();
	}

	public class MyBookingDto
	{
		public int BookingId { get; set; }
		public string BookingReference { get; set; } = "";
		public int GuestHouseId { get; set; }
		public string GuestHouseName { get; set; } = "";
		public string? RoomImagePath { get; set; }
		public string RoomType { get; set; } = "";
		public string? RoomNumber { get; set; }
		public string BookingStatus { get; set; } = "";
		public string PaymentStatus { get; set; } = "";
		public string? PaymentMethod { get; set; }
		public bool HasInvoice { get; set; }
		public DateTime? CheckInDate { get; set; }
		public TimeSpan? CheckInTime { get; set; }
		public DateTime? CheckOutDate { get; set; }
		public TimeSpan? CheckOutTime { get; set; }
		public int? NumberOfNights { get; set; }
		public int? NumberOfRooms { get; set; }
		public int? NumberOfGuests { get; set; }
		public decimal? TotalAmount { get; set; }
		public DateTime CreatedAt { get; set; }
	}

	public class BookingSummaryDto
	{
		public int Total { get; set; }
		public int Upcoming { get; set; }
		public int Completed { get; set; }
		public int Cancelled { get; set; }
	}

	public class BookingDetailsDto
	{
		public int BookingId { get; set; }
		public string BookingReference { get; set; } = "";
		public string GuestHouseName { get; set; } = "";
		public string? RoomImagePath { get; set; }
		public string RoomType { get; set; } = "";
		public string? RoomNumber { get; set; }

		public DateTime? CheckInDate { get; set; }
		public TimeSpan? CheckInTime { get; set; }
		public DateTime? CheckOutDate { get; set; }
		public TimeSpan? CheckOutTime { get; set; }
		public int? NumberOfNights { get; set; }
		public int? NumberOfRooms { get; set; }
		public int? NumberOfPersons { get; set; }
		public int? NumberOfAdults { get; set; }
		public int? NumberOfChildren { get; set; }
		public int? ExtraBeds { get; set; }

		public decimal RoomPrice { get; set; }
		public decimal? ExtraCotPrice { get; set; }
		public decimal RoomCost { get; set; }
		public decimal ExtraBedCharges { get; set; }
		public decimal? SubTotal { get; set; }
		public decimal? TaxAmount { get; set; }
		public decimal? TotalAmount { get; set; }

		// True when a Tax Invoice (GuestHouseBill) has already been generated for this
		// booking, i.e. the customer may download it from Booking Details.
		public bool HasInvoice { get; set; }

		public string BookingStatus { get; set; } = "";
		public string PaymentStatus { get; set; } = "";
		public string PaymentMethod { get; set; } = "";
		public DateTime? PaymentDate { get; set; }
		public DateTime CreatedAt { get; set; }
		public string? CancellationStatus { get; set; }

		public string? EmployeeOrDealerCode { get; set; }
		public string? GuestName { get; set; }
		public string? CompanyName { get; set; }
		public string? PhoneNumber { get; set; }
		public string? Email { get; set; }
		public string? AadhaarOrPassportNumber { get; set; }
		public string? Nationality { get; set; }
		public string? Address { get; set; }

		public List<BookingDocumentDto> Documents { get; set; } = new List<BookingDocumentDto>();
	}

	public class CreateCancellationRequest
	{
		public string? Reason { get; set; }
	}

	public class CancellationPreviewDto
	{
		public int BookingId { get; set; }
		public string BookingReference { get; set; } = "";
		public string GuestHouseName { get; set; } = "";
		public string RoomType { get; set; } = "";
		public string? RoomImagePath { get; set; }
		public string BookingStatus { get; set; } = "";
		public DateTime? CheckInDate { get; set; }
		public DateTime? CheckOutDate { get; set; }
		public decimal TotalAmount { get; set; }

		// Refund calculation from GuestHouseCancellationHelper (policy-driven)
		public decimal CancellationChargePercent { get; set; }
		public decimal RefundPercent { get; set; }
		public decimal CancellationCharge { get; set; }
		public decimal TaxAdjustment { get; set; }
		public decimal RefundAmount { get; set; }
		public string RefundMethod { get; set; } = "";
		public string EstimatedRefundWindow { get; set; } = "";
		public bool PolicyConfigured { get; set; }

		// Set when a cancellation request already exists for this booking
		public bool AlreadyRequested { get; set; }
		public int? ExistingCancellationId { get; set; }
		public string? ExistingApprovalStatus { get; set; }

		public List<string> CancellationReasons { get; set; } = new List<string>();

		public string? EmployeeOrDealerCode { get; set; }
		public string? GuestName { get; set; }
		public string? CompanyName { get; set; }
		public string? PhoneNumber { get; set; }
		public string? Email { get; set; }
		public int? NumberOfPersons { get; set; }
		public string? Nationality { get; set; }
		public string? AadhaarOrPassportNumber { get; set; }
		public string? Address { get; set; }
	}

	public class RefundStatusDto
	{
		public int BookingId { get; set; }
		public string BookingReference { get; set; } = "";
		public string GuestHouseName { get; set; } = "";
		public string RoomType { get; set; } = "";

		public int CancellationId { get; set; }
		public string? CancellationReference { get; set; }
		public string? CancellationReason { get; set; }
		public string ApprovalStatus { get; set; } = "";
		public string RefundStatus { get; set; } = "";
		public DateTime RequestedAt { get; set; }
		public DateTime? DecidedAt { get; set; }
		public string? RejectionReason { get; set; }

		public decimal TotalPaid { get; set; }
		public decimal CancellationCharge { get; set; }
		public decimal TaxAdjustment { get; set; }
		public decimal RefundAmount { get; set; }
		public string? RefundMethod { get; set; }
		public DateTime? EstimatedRefundDate { get; set; }
		public string? RefundReference { get; set; }
		public DateTime? RefundProcessedAt { get; set; }
		public string PaymentMethod { get; set; } = "";

		// Client's refund-credit expectation after Admin approval (not a Razorpay guarantee).
		public string RefundTimelineMessage { get; set; } = "";
	}
}
