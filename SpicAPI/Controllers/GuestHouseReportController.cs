using ClosedXML.Excel;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Spic.Infrastructure.Data;
using SpicAPI.Services;
using SPIC.Core.Entities;
using System.Collections.Generic;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SpicAPI.Controllers;

[Authorize]
[ApiController]
[Route("api/[controller]")]
public class GuestHouseReportController : ControllerBase
{
    private readonly AppDbContext _db;
    public GuestHouseReportController(AppDbContext db) => _db = db;

    private static async Task<System.Collections.Generic.List<T>> LoadRelatedAsync<T>(IQueryable<T> query, bool hasRows, CancellationToken ct)
        => hasRows ? await query.ToListAsync(ct) : new System.Collections.Generic.List<T>();

    private static MemoryStream SaveWorkbook(XLWorkbook workbook)
    {
        var stream = new MemoryStream();
        try
        {
            workbook.SaveAs(stream);
            stream.Position = 0;
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    // Admin access is preserved; all other designations require the configured View action.
    // Resolve designation once and apply the existing Receptionist state-scope rule.
    private async Task<(bool Allowed, List<int>? Scope)> ResolveReportAccessAsync(CancellationToken ct)
    {
        if (User.Identity?.IsAuthenticated != true)
            return (false, null);

        if (User.IsInRole(nameof(AppRole.Admin)) || User.IsInRole(nameof(AppRole.CorporateAdmin)))
            return (true, null);

        var designation = await GuestHouseReceptionistScope.GetDesignationAsync(_db, User);
        if (!GuestHouseReceptionistScope.HasAction(designation, PagePermission.RoomBookingReport, "View"))
            return (false, null);

        if (!GuestHouseReceptionistScope.IsReceptionist(designation!.Name))
            return (true, null);

        var stateId = int.TryParse(User.FindFirst("spic:state_id")?.Value, out var parsed) ? parsed : 0;
        if (stateId <= 0)
            return (true, new List<int>());

        var scope = await _db.GuestHouses.AsNoTracking()
            .Where(h => h.StateId == stateId)
            .Select(h => h.Id).ToListAsync(ct);
        return (true, scope);
    }

    [HttpGet("options")]
    public async Task<IActionResult> Options(CancellationToken ct)
    {
        var (allowed, scope) = await ResolveReportAccessAsync(ct);
        if (!allowed) return Forbid();

        var query = _db.GuestHouses.AsNoTracking().AsQueryable();
        if (scope != null) query = scope.Count == 0 ? query.Where(h => false) : query.Where(h => scope.Contains(h.Id));
        return Ok(await query.OrderBy(x => x.Name)
            .Select(x => new { x.Id, x.Name }).ToListAsync(ct));
    }

    public sealed class ReportRequest
    {
        public int GuestHouseId { get; set; }
        public DateTime? FromDate { get; set; }
        public DateTime? ToDate { get; set; }
    }

    [HttpPost("export")]
    public async Task<IActionResult> Export([FromBody] ReportRequest request, CancellationToken ct)
    {
        var (allowed, scope) = await ResolveReportAccessAsync(ct);
        if (!allowed) return Forbid();
        if (scope != null && request.GuestHouseId > 0 && !scope.Contains(request.GuestHouseId))
            return Forbid();
        if (request.GuestHouseId < 0 || (request.FromDate.HasValue && request.ToDate.HasValue && request.FromDate.Value.Date > request.ToDate.Value.Date) || request.ToDate?.Date == DateTime.MaxValue.Date)
            return BadRequest("Invalid report filters.");
        var query = _db.GuestHouseBookings.AsNoTracking().AsQueryable();
        if (scope != null) query = scope.Count == 0 ? query.Where(x => false) : query.Where(x => scope.Contains(x.GuestHouseId));
        if (request.GuestHouseId > 0) query = query.Where(x => x.GuestHouseId == request.GuestHouseId);
        // Booking date is the saved creation date, not the bill date.
        if (request.FromDate is DateTime from) query = query.Where(x => x.CreatedAt >= from.Date);
        if (request.ToDate is DateTime to) { var end = to.Date.AddDays(1); query = query.Where(x => x.CreatedAt < end); }
        var bookings = await query.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Take(1048576).ToListAsync(ct);
        if (bookings.Count > 1048575) return BadRequest("Excel row limit exceeded; narrow the date range.");
        var ids = bookings.Select(x => x.Id).ToArray();
        var roomIds = bookings.Select(x => x.GuestHouseRoomId).Distinct().ToArray();
        var rooms = (await LoadRelatedAsync(_db.GuestHouseRooms.AsNoTracking().Where(x => roomIds.Contains(x.Id)).Select(x => new { x.Id, x.RoomType }), roomIds.Length > 0, ct)).ToDictionary(x => x.Id);
        var guests = (await LoadRelatedAsync(_db.GuestHouseBookingGuests.AsNoTracking().Where(x => ids.Contains(x.GuestHouseBookingId)).Select(x => new { x.GuestHouseBookingId, x.EmployeeOrDealerCode, x.GuestName, x.Address, x.Email, x.PhoneNumber, x.Nationality }), bookings.Count > 0, ct)).ToLookup(x => x.GuestHouseBookingId);
        var bills = (await LoadRelatedAsync(_db.GuestHouseBills.AsNoTracking().Where(x => ids.Contains(x.GuestHouseBookingId)).Select(x => new { x.GuestHouseBookingId, x.BillNumber, x.TotalAmount }), bookings.Count > 0, ct)).ToLookup(x => x.GuestHouseBookingId);
        var payments = (await LoadRelatedAsync(_db.GuestHouseBookingPayments.AsNoTracking().Where(x => ids.Contains(x.GuestHouseBookingId)).Select(x => new { x.GuestHouseBookingId, x.TransactionId, x.PaymentReference }), bookings.Count > 0, ct)).ToLookup(x => x.GuestHouseBookingId);
        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add("Booking Report");
        string[] headers = { "BookingsID", "FBookingsID", "RoomType", "Bills", "DealerCode", "Name", "GuestName", "Address", "EmailID", "PhNumber", "NoOfPersons", "Nationality", "Aadhaar_Passport", "NonAC", "AC", "Dormitory", "Deluxe", "AddlnBeds", "CheckIn", "CheckInTime", "CheckOut", "CheckOutTime", "RoomNo", "Total", "PaymentID", "Status", "PriceNonAC", "PriceAC", "PriceDeluxe", "PriceDormitory", "PriceAddlnBeds", "DaysDiference", "CheckedIn", "CheckedOut", "FPNonAC", "FPAC", "FPDeluxe", "FPDormitory", "FPAddBeds", "FinalTotal", "RemainingPaymentMode", "BalancePaid", "BalanceRefund", "EditedID", "Timestamp" };
        for (int c = 0; c < headers.Length; c++) sheet.Cell(1, c + 1).Value = headers[c];
        int[] priceColumns = { 27, 28, 30, 29 };
        int row = 2;
        foreach (var booking in bookings)
        {
            ct.ThrowIfCancellationRequested();
            void Text(int c, string? v) => sheet.Cell(row, c).Value = v ?? "";
            void Number(int c, decimal? v) { if (v.HasValue) sheet.Cell(row, c).Value = v.Value; }
            void Date(int c, DateTime? v) { if (v.HasValue && v.Value.Year > 1) { sheet.Cell(row, c).Value = v.Value; } }
            void Time(int c, TimeSpan? v) { if (v.HasValue) { sheet.Cell(row, c).Value = v.Value; } }
            string? Unique(System.Collections.Generic.IEnumerable<string?> values) { var distinct = values.Where(v => !string.IsNullOrWhiteSpace(v)).Distinct().ToArray(); return distinct.Length == 1 ? distinct[0] : null; }
            var group = guests[booking.Id];
            rooms.TryGetValue(booking.GuestHouseRoomId, out var room);
            var savedBills = bills[booking.Id];
            Number(1, booking.Id); Text(2, booking.BookingReference); Text(3, room?.RoomType);
            Text(4, string.Join("; ", savedBills.Select(x => x.BillNumber).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct()));
            Text(5, Unique(group.Select(x => x.EmployeeOrDealerCode)));
            // Name (legacy account holder) not verified. GuestName is the saved guest.
            Text(7, Unique(group.Select(x => x.GuestName))); Text(8, Unique(group.Select(x => x.Address)));
            Text(9, Unique(group.Select(x => x.Email))); Text(10, Unique(group.Select(x => x.PhoneNumber)));
            Number(11, booking.NumberOfPersons); Text(12, Unique(group.Select(x => x.Nationality)));
            // Do not export raw Aadhaar/passport identifiers in a bulk report.
            var slot = (room?.RoomType ?? "").Trim().ToLowerInvariant() switch
            { "nonac" or "non ac" or "non-ac" => 0, "ac" or "a/c" => 1, "dormitory" => 2, "deluxe" => 3, _ => -1 };
            if (slot >= 0)
            {
                for (int n = 0; n < 4; n++) Number(14 + n, n == slot ? booking.NumberOfRooms : 0);
                Number(priceColumns[slot], booking.RoomPrice);
            }
            Number(18, booking.ExtraCotQuantity); Date(19, booking.CheckInDate); Time(20, booking.CheckInTime);
            Date(21, booking.CheckOutDate); Time(22, booking.CheckOutTime); Text(23, booking.AllocatedRoomNumber);
            Number(24, booking.TotalAmount); Text(25, Unique(payments[booking.Id].Select(x => string.IsNullOrWhiteSpace(x.TransactionId) ? x.PaymentReference : x.TransactionId)));
            Text(26, booking.BookingStatus.ToString()); Number(31, booking.ExtraCotPrice); Number(32, booking.NumberOfNights);
            Date(33, booking.ActualCheckInAt); Date(34, booking.ActualCheckOutAt);
            if (savedBills.Count() == 1) Number(40, savedBills.Single().TotalAmount);
            // Legacy final-price, remaining payment, paid/refund fields are not inferred from balances.
            Text(44, booking.UpdatedBy); Date(45, booking.CreatedAt);
            row++;
        }
        var header = sheet.Range(1, 1, 1, headers.Length);
        header.Style.Font.Bold = true; header.Style.Font.FontColor = XLColor.White; header.Style.Fill.BackgroundColor = XLColor.FromHtml("#166534");
        sheet.SheetView.FreezeRows(1); sheet.Range(1, 1, Math.Max(1, row - 1), headers.Length).SetAutoFilter();
        for (int c = 1; c <= headers.Length; c++) sheet.Column(c).Width = 20;
        foreach (int c in new[] { 2, 4, 7, 8, 9, 25, 33, 34, 45 }) sheet.Column(c).Width = 32;
        if (row > 2)
        {
            foreach (int c in new[] { 19, 21 }) sheet.Range(2, c, row - 1, c).Style.DateFormat.Format = "dd-MM-yyyy";
            foreach (int c in new[] { 20, 22 }) sheet.Range(2, c, row - 1, c).Style.DateFormat.Format = "hh:mm AM/PM";
            foreach (int c in new[] { 33, 34, 45 }) sheet.Range(2, c, row - 1, c).Style.DateFormat.Format = "dd-MM-yyyy hh:mm AM/PM";
        }
        ct.ThrowIfCancellationRequested();
        var stream = SaveWorkbook(workbook);
        return File(stream, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"Guest_House_Booking_Report_{DateTime.Today:yyyyMMdd}.xlsx");
    }

    [HttpPost("export-bills")]
    public async Task<IActionResult> ExportBills([FromBody] ReportRequest request, CancellationToken ct)
    {
        var (allowed, scope) = await ResolveReportAccessAsync(ct);
        if (!allowed) return Forbid();
        if (scope != null && request.GuestHouseId > 0 && !scope.Contains(request.GuestHouseId))
            return Forbid();
        if (request.GuestHouseId < 0 ||
            (request.FromDate.HasValue && request.ToDate.HasValue && request.FromDate.Value.Date > request.ToDate.Value.Date) ||
            request.ToDate?.Date == DateTime.MaxValue.Date)
            return BadRequest("Invalid report filters.");
        var bills = _db.GuestHouseBills.AsNoTracking().AsQueryable();
        if (scope != null)
            bills = scope.Count == 0 ? bills.Where(b => false)
                : bills.Where(b => _db.GuestHouseBookings.Any(x => x.Id == b.GuestHouseBookingId && scope.Contains(x.GuestHouseId)));
        if (request.FromDate is DateTime from) bills = bills.Where(b => b.BillDate >= from.Date);
        if (request.ToDate is DateTime to) { var end = to.Date.AddDays(1); bills = bills.Where(b => b.BillDate < end); }
        if (request.GuestHouseId > 0)
            bills = bills.Where(b => _db.GuestHouseBookings.Any(x => x.Id == b.GuestHouseBookingId && x.GuestHouseId == request.GuestHouseId));
        var records = await bills.OrderByDescending(b => b.BillDate).ThenByDescending(b => b.Id).Take(1048576).ToListAsync(ct);
        if (records.Count > 1048575) return BadRequest("Excel row limit exceeded; narrow the date range.");
        var bookingIds = records.Select(b => b.GuestHouseBookingId).Distinct().ToArray();
        var billIds = records.Select(b => b.Id).ToArray();
        var guests = (await LoadRelatedAsync(_db.GuestHouseBookingGuests.AsNoTracking().Where(g => bookingIds.Contains(g.GuestHouseBookingId))
            .Select(g => new { g.GuestHouseBookingId, g.EmployeeOrDealerCode }), records.Count > 0, ct)).ToLookup(g => g.GuestHouseBookingId);
        var items = (await LoadRelatedAsync(_db.GuestHouseBillLineItems.AsNoTracking().Where(i => billIds.Contains(i.GuestHouseBillId))
            .OrderBy(i => i.Id).Take(1048576), records.Count > 0, ct)).ToLookup(i => i.GuestHouseBillId);
        // The client layout assigns a fixed slot to each service category.
        string[] categories = { "NonAC", "AC", "Dormitory", "Deluxe", "Food Bill", "Additional Beds", "Laundry/Others" };
        string Normalize(string? value) => string.Concat((value ?? "").Trim().ToLowerInvariant()
            .Where(c => !char.IsWhiteSpace(c) && c != '-' && c != '_'));
        int Slot(string? description, string? roomType)
        {
            var key = Normalize(description);
            if (key == "room" || key == "roomcharge" || key == "roomcharges" || key == "roomrent")
                key = Normalize(roomType);
            else if (key.EndsWith("roomcharge", StringComparison.Ordinal))
                key = key[..^"roomcharge".Length];
            else if (key.EndsWith("roomcharges", StringComparison.Ordinal))
                key = key[..^"roomcharges".Length];
            return key switch
            {
                "nonac" or "nonacstandard" => 0,
                "ac" or "a/c" => 1,
                "dormitory" or "domentry" or "dormentry" => 2,
                "deluxe" => 3,
                "foodbill" or "food" or "dosa" => 4,
                "additionalbeds" or "additionalbed" or "extracot" or "additionalbeds/extracot" => 5,
                "laundry" or "others" or "laundry/others" or "additionalcharge" or "latecheckoutcharge" => 6,
                _ => -1
            };
        }
        if (items.Sum(g => (long)g.Count()) > 1048575)
            return BadRequest("Excel detail row limit exceeded; narrow the date range.");
        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add("Bills Report");
        var detail = workbook.Worksheets.Add("Billing Details");
        string[] detailHeaders = { "BillID", "BillNumber", "LineItemID", "OriginalDescription", "ReportCategory", "MappingStatus", "Quantity", "Rate", "CGSTPercent", "SGSTPercent", "AmountBeforeTax", "CGSTAmount", "SGSTAmount", "LineTotal" };
        for (int c = 0; c < detailHeaders.Length; c++) detail.Cell(1, c + 1).Value = detailHeaders[c];
        int detailRow = 2;

        var headers = new[] { "BillNo", "FinalBillNo", "BookingID", "DealerCode", "GuestName", "RoomNo", "Place", "CompanyName", "CheckIn", "CheckOut", "GSTNo", "TotalDays", "PAX", "RelationShip" }
            .Concat(Enumerable.Range(1, 7).SelectMany(n => new[] { "Description", "RoomsVoucher", "Charges", "CGST", "SGST", "Amount" }.Select(s => s + n)))
            .Concat(new[] { "TotalAmount", "PaymentMethod", "BalanceAmount", "AdvanceAmount", "Discount", "RoundOff", "Remarks", "Timestamp" }).ToArray();
        for (int c = 0; c < headers.Length; c++) sheet.Cell(1, c + 1).Value = headers[c];
        int row = 2;
        foreach (var b in records)
        {
            ct.ThrowIfCancellationRequested();
            void Text(int col, string? value) => sheet.Cell(row, col).Value = value ?? "";
            void Date(int col, DateTime? value) { if (value.HasValue && value.Value.Year > 1) { sheet.Cell(row, col).Value = value.Value; } }
            void Number(int col, decimal? value) { if (value.HasValue) sheet.Cell(row, col).Value = value.Value; }
            // Current database IDs, not reconstructed legacy sequence numbers.
            Number(1, b.Id); Text(2, b.BillNumber); Number(3, b.GuestHouseBookingId);
            var codes = guests[b.GuestHouseBookingId].Select(g => g.EmployeeOrDealerCode).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToArray();
            if (codes.Length == 1) Text(4, codes[0]);
            Text(5, b.GuestName); Text(6, b.RoomNumber); Text(7, b.GuestHouseName); Text(8, b.CompanyName);
            Date(9, b.CheckInAt); Date(10, b.CheckOutAt); Text(11, b.GstinNumber);
            Number(12, b.NumberOfNights); Number(13, b.NumberOfPersons);
            // Relationship has no verified source. Do not infer it.
            for (int slot = 0; slot < categories.Length; slot++) Text(15 + slot * 6, categories[slot]);
            // Every saved line remains visible in Billing Details, including unknown labels.
            // Unknown charges are included in Others for reconciliation, but flagged for review.
            var classified = items[b.Id].Select(i => new { Item = i, Slot = Slot(i.Description, b.RoomType) }).ToList();
            foreach (var entry in classified)
            {
                ct.ThrowIfCancellationRequested();
                var i = entry.Item;
                detail.Cell(detailRow, 1).Value = b.Id;
                detail.Cell(detailRow, 2).Value = b.BillNumber ?? "";
                detail.Cell(detailRow, 3).Value = i.Id;
                detail.Cell(detailRow, 4).Value = i.Description ?? "";
                detail.Cell(detailRow, 5).Value = categories[entry.Slot < 0 ? 6 : entry.Slot];
                detail.Cell(detailRow, 6).Value = entry.Slot < 0 ? "Unmapped - included in Others; review" : "Mapped";
                detail.Cell(detailRow, 7).Value = i.Quantity;
                detail.Cell(detailRow, 8).Value = i.Rate;
                detail.Cell(detailRow, 9).Value = i.CgstPercent;
                detail.Cell(detailRow, 10).Value = i.SgstPercent;
                detail.Cell(detailRow, 11).Value = i.Amount;
                detail.Cell(detailRow, 12).Value = i.CgstAmount;
                detail.Cell(detailRow, 13).Value = i.SgstAmount;
                detail.Cell(detailRow, 14).Value = i.LineTotal;
                detailRow++;
            }
            foreach (var group in classified.GroupBy(x => x.Slot < 0 ? 6 : x.Slot))
            {
                int c = 15 + group.Key * 6;
                var lines = group.Select(x => x.Item).ToList();
                var first = lines[0];
                bool mixed = lines.Any(i => i.Rate != first.Rate || i.CgstPercent != first.CgstPercent || i.SgstPercent != first.SgstPercent);
                bool review = group.Any(x => x.Slot < 0);
                Number(c + 5, lines.Sum(i => i.LineTotal));
                if (!mixed && !review)
                {
                    Number(c + 1, lines.Sum(i => i.Quantity));
                    Number(c + 2, first.Rate);
                    Number(c + 3, first.CgstPercent);
                    Number(c + 4, first.SgstPercent);
                }
                else
                {
                    // A single rate/tax tuple cannot represent these lines faithfully.
                    // Keep their total in the fixed client slot and the exact values in details.
                    sheet.Cell(row, c).Style.Fill.BackgroundColor = XLColor.FromHtml("#FFF2CC");
                }
            }
            Number(57, b.TotalAmount); Text(58, b.PaymentMethod.ToString()); Number(59, b.BalanceAmount);
            Number(60, b.AdvancePayment); Number(61, b.Discount); Number(62, b.RoundOff); Text(63, b.Remarks); Date(64, b.CreatedAt);
            row++;
        }
        var header = sheet.Range(1, 1, 1, headers.Length);
        header.Style.Font.Bold = true; header.Style.Font.FontColor = XLColor.White; header.Style.Fill.BackgroundColor = XLColor.FromHtml("#166534");
        sheet.SheetView.FreezeRows(1); sheet.Range(1, 1, Math.Max(1, row - 1), headers.Length).SetAutoFilter();
        for (int c = 1; c <= headers.Length; c++) sheet.Column(c).Width = 19;
        foreach (int c in new[] { 2, 5, 7, 8, 9, 10, 63, 64 }) sheet.Column(c).Width = 30;
        for (int n = 0; n < 7; n++) sheet.Column(15 + n * 6).Width = 27;
        var detailHeader = detail.Range(1, 1, 1, detailHeaders.Length);
        detailHeader.Style.Font.Bold = true;
        detailHeader.Style.Font.FontColor = XLColor.White;
        detailHeader.Style.Fill.BackgroundColor = XLColor.FromHtml("#166534");
        detail.SheetView.FreezeRows(1);
        detail.Range(1, 1, Math.Max(1, detailRow - 1), detailHeaders.Length).SetAutoFilter();
        for (int c = 1; c <= detailHeaders.Length; c++) detail.Column(c).Width = 20;
        detail.Column(4).Width = 36; detail.Column(6).Width = 45;
        if (row > 2)
            foreach (int c in new[] { 9, 10, 64 }) sheet.Range(2, c, row - 1, c).Style.DateFormat.Format = "dd-MM-yyyy hh:mm AM/PM";
        ct.ThrowIfCancellationRequested();
        var stream = SaveWorkbook(workbook);
        return File(stream, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"Guest_House_Bills_Report_{DateTime.Today:yyyyMMdd}.xlsx");
    }
}
