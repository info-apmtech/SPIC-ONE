using Microsoft.EntityFrameworkCore;
using Spic.Infrastructure.Data;
using SpicAPI.Controllers;
using SPIC.Core.Entities;

namespace SpicAPI.Services
{
    // Shared, single source of truth for turning a generated GuestHouseBill into the
    // BillViewDto used by the Tax Invoice PDF (and the View Bill page). Both the Front
    // Office / Admin download and the customer-side Download Invoice go through this same
    // mapping and the same GuestHouseInvoicePdfBuilder, so the PDF is always byte-identical.
    //
    // Values are only ever read from the persisted bill (no GST / billing recalculation).
    internal static class GuestHouseBillPdfHelper
    {
        public static BillViewDto ToBillViewDto(
            GuestHouseBill bill,
            string? companyName = null,
            string? gstNumber = null,
            IReadOnlyList<GuestHouseBookingPayment>? payments = null)
        {
            var lines = BuildDisplayLines(bill);

            var settlements = (payments ?? Array.Empty<GuestHouseBookingPayment>())
                .Where(p => GuestHouseCreditSettlement.IsSettlementForBill(p, bill.Id)
                    && p.PaymentStatus == GuestHousePaymentStatus.Paid)
                .OrderBy(p => p.PaymentDate ?? p.CreatedAt)
                .ThenBy(p => p.Id)
                .Select(p => new CreditSettlementRecordDto
                {
                    PaymentId = p.Id,
                    CollectionMethod = (int)p.PaymentMethod,
                    CollectionMethodName = p.PaymentMethod switch
                    {
                        GuestHousePaymentMethod.Cash => "Cash",
                        GuestHousePaymentMethod.UPI => "UPI",
                        GuestHousePaymentMethod.Card => "Card",
                        GuestHousePaymentMethod.NetBanking => "Net Banking",
                        GuestHousePaymentMethod.Razorpay => "Razorpay",
                        _ => p.PaymentMethod.ToString()
                    },
                    PaymentReference = p.TransactionId ?? "",
                    SettlementDate = p.PaymentDate ?? p.CreatedAt,
                    Amount = p.Amount,
                    AuditNote = p.GatewayResponse,
                    RecordedAt = p.CreatedAt
                })
                .ToList();

            var settledAmount = bill.PaymentMethod == GuestHousePaymentMethod.Credit
                ? Math.Round(settlements.Sum(s => s.Amount), 2, MidpointRounding.AwayFromZero)
                : (bill.PaymentStatus == GuestHousePaymentStatus.Paid ? bill.BalanceAmount : 0m);
            var remainingCredit = bill.PaymentMethod == GuestHousePaymentMethod.Credit && bill.PaymentStatus != GuestHousePaymentStatus.Paid
                ? Math.Max(0m, Math.Round(bill.BalanceAmount - settledAmount, 2, MidpointRounding.AwayFromZero))
                : 0m;

            return new BillViewDto
            {
                BillId = bill.Id,
                BillNumber = bill.BillNumber ?? $"BILL-{bill.Id:000000}",
                BookingReference = bill.BookingReference ?? $"BK{bill.GuestHouseBookingId}",
                BookingId = bill.GuestHouseBookingId,
                BillDate = bill.BillDate,
                GuestName = bill.GuestName,
                CompanyName = bill.CompanyName ?? companyName,
                GstNumber = bill.GstinNumber ?? gstNumber,
                Address = bill.Address,
                Email = bill.Email,
                PhoneNumber = bill.PhoneNumber,
                GuestHouseName = bill.GuestHouseName,
                RoomNumber = bill.RoomNumber,
                RoomType = bill.RoomType,
                CheckInAt = bill.CheckInAt,
                CheckOutAt = bill.CheckOutAt,
                NumberOfNights = bill.NumberOfNights,
                NumberOfRooms = bill.NumberOfRooms,
                NumberOfPersons = bill.NumberOfPersons,
                ExtraBeds = bill.ExtraBeds,
                LineItems = lines,
                Subtotal = bill.Subtotal,
                CgstAmount = bill.CgstAmount,
                SgstAmount = bill.SgstAmount,
                TotalAmount = bill.TotalAmount,
                Discount = bill.Discount,
                AdvancePayment = bill.AdvancePayment,
                RoundOff = bill.RoundOff,
                BalanceAmount = bill.BalanceAmount,
                SettledAmount = settledAmount,
                RemainingCreditAmount = remainingCredit,
                CreditSettlements = settlements,
                Remarks = bill.Remarks,
                PaymentStatus = (int)bill.PaymentStatus,
                PaymentMethod = (int)bill.PaymentMethod
            };
        }

        // The guest's Company Name (captured on the booking's guest record) and GST No
        // (looked up from the Dealer master by the Employee/Dealer Code entered for the
        // stay, when it resolves to a registered dealer) shown on the Tax Invoice. Neither
        // is persisted on GuestHouseBill, so it is resolved live from the still-intact
        // booking/guest/dealer data every time the bill is viewed or printed.
        public static async Task<(string? CompanyName, string? GstNumber)> ResolveGuestCompanyAndGstAsync(
            AppDbContext db, int guestHouseBookingId)
        {
            var guest = await db.GuestHouseBookingGuests
                .AsNoTracking()
                .Where(g => g.GuestHouseBookingId == guestHouseBookingId)
                .FirstOrDefaultAsync();
            if (guest == null)
                return (null, null);

            // The guest's Company Name is captured on the booking's guest record. The GST No
            // now comes from the SDWA Company master (persisted on the guest at booking time);
            // for legacy bookings that predate the Company Details master we keep the previous
            // behaviour of resolving the GST live from the Dealer master via the Employee/Dealer
            // Code used for the stay.
            string? gstNumber = guest.GstinNumber;
            if (string.IsNullOrWhiteSpace(gstNumber) && !string.IsNullOrWhiteSpace(guest.EmployeeOrDealerCode))
            {
                var dealers = db.DealerRegistrations
                    .AsNoTracking()
                    .Where(d => d.DealerCode == guest.EmployeeOrDealerCode);

                // A Dealer / employee booker's code is pre-filled from their own record but may be edited
                // for the guest on the Guest Details page. For such a booker the Dealer-master GSTIN is
                // only taken from the booker's OWN dealer registration, so an edited guest code can never
                // put another dealer's GSTIN on the invoice. (Before the edit option existed these bookers
                // could only store their own code, so their existing invoices resolve exactly as before.)
                // Bookings made by other roles keep the previous lookup unchanged.
                var createdBy = await db.GuestHouseBookings
                    .AsNoTracking()
                    .Where(b => b.Id == guestHouseBookingId)
                    .Select(b => b.CreatedBy)
                    .FirstOrDefaultAsync();
                if (!string.IsNullOrWhiteSpace(createdBy))
                {
                    var creatorRole = await db.Users
                        .AsNoTracking()
                        .Where(u => u.Id == createdBy)
                        .Select(u => (AppRole?)u.Role)
                        .FirstOrDefaultAsync();
                    if (creatorRole == AppRole.Dealer || GuestHouseBookingPolicy.IsEmployeeFreeBooking(creatorRole))
                        dealers = dealers.Where(d => d.UserTableId == createdBy);
                }

                gstNumber = await dealers
                    .Select(d => d.GSTNumber)
                    .FirstOrDefaultAsync();
            }

            return (guest.CompanyName, gstNumber);
        }

        /// <summary>
        /// Builds the display-only invoice lines from immutable persisted bill line items:
        /// 1. Simplifies room descriptions ("Domentry - Room Charge" -> "Domentry").
        /// 2. Merges Late Check-Out Charge lines into the single matching room line when
        ///    there is one room line with matching GST rates, preserving exact persisted
        ///    tax-exclusive Amount, Tax, and LineTotal without recalculating or modifying DB rows.
        ///    When rates differ, sets a compact RateNote breakdown instead of a misleading blended rate.
        /// </summary>
        internal static List<BillViewLineItemDto> BuildDisplayLines(GuestHouseBill bill)
        {
            var ordered = bill.LineItems.OrderBy(i => i.Id).ToList();

            static bool IsRoomChargeLine(GuestHouseBillLineItem item, string? billRoomType)
            {
                var desc = item.Description ?? string.Empty;
                if (desc.Contains("Room Charge", StringComparison.OrdinalIgnoreCase))
                    return true;
                return !string.IsNullOrWhiteSpace(billRoomType)
                    && string.Equals(desc.Trim(), billRoomType.Trim(), StringComparison.OrdinalIgnoreCase);
            }

            static bool IsLateCheckOutLine(GuestHouseBillLineItem item) =>
                (item.Description ?? string.Empty).Contains("Late Check-Out", StringComparison.OrdinalIgnoreCase);

            var roomLines = ordered.Where(i => IsRoomChargeLine(i, bill.RoomType)).ToList();
            var lateLines = ordered.Where(IsLateCheckOutLine).ToList();

            var canMergeLate = roomLines.Count == 1 && lateLines.Count > 0 &&
                lateLines.All(l => l.CgstPercent == roomLines[0].CgstPercent && l.SgstPercent == roomLines[0].SgstPercent);

            var result = new List<BillViewLineItemDto>(ordered.Count);
            foreach (var item in ordered)
            {
                if (canMergeLate && IsLateCheckOutLine(item))
                    continue;

                if (canMergeLate && ReferenceEquals(item, roomLines[0]))
                {
                    var totalQty = item.Quantity + lateLines.Sum(l => l.Quantity);
                    var totalAmount = item.Amount + lateLines.Sum(l => l.Amount);
                    var totalCgst = item.CgstAmount + lateLines.Sum(l => l.CgstAmount);
                    var totalSgst = item.SgstAmount + lateLines.Sum(l => l.SgstAmount);
                    var totalLine = item.LineTotal + lateLines.Sum(l => l.LineTotal);

                    var hasDifferentRate = lateLines.Any(l => l.Rate != item.Rate);
                    string? rateNote = null;
                    if (hasDifferentRate)
                    {
                        var parts = new List<string> { $"{item.Rate:0.00} x {item.Quantity:0.##}d" };
                        foreach (var l in lateLines)
                            parts.Add($"{l.Rate:0.00} x {l.Quantity:0.##}d");
                        rateNote = string.Join(" + ", parts);
                    }

                    result.Add(new BillViewLineItemDto
                    {
                        Description = SimplifyRoomDescription(item.Description, bill.RoomType),
                        Quantity = totalQty,
                        Rate = item.Rate,
                        RateNote = rateNote,
                        Amount = totalAmount,
                        CgstPercent = item.CgstPercent,
                        SgstPercent = item.SgstPercent,
                        CgstAmount = totalCgst,
                        SgstAmount = totalSgst,
                        LineTotal = totalLine
                    });
                    continue;
                }

                var desc = IsRoomChargeLine(item, bill.RoomType)
                    ? SimplifyRoomDescription(item.Description, bill.RoomType)
                    : item.Description;

                result.Add(new BillViewLineItemDto
                {
                    Description = desc,
                    Quantity = item.Quantity,
                    Rate = item.Rate,
                    Amount = item.Amount,
                    CgstPercent = item.CgstPercent,
                    SgstPercent = item.SgstPercent,
                    CgstAmount = item.CgstAmount,
                    SgstAmount = item.SgstAmount,
                    LineTotal = item.LineTotal
                });
            }

            return result;
        }

        internal static string SimplifyRoomDescription(string? description, string? fallbackRoomType = null)
        {
            var raw = (description ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(raw))
                return string.IsNullOrWhiteSpace(fallbackRoomType) ? "Room" : fallbackRoomType.Trim();

            const string suffix = "- Room Charge";
            var idx = raw.IndexOf(suffix, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                var trimmed = raw.Remove(idx, suffix.Length).Trim();
                return string.IsNullOrWhiteSpace(trimmed)
                    ? (string.IsNullOrWhiteSpace(fallbackRoomType) ? "Room" : fallbackRoomType.Trim())
                    : trimmed;
            }

            if (string.Equals(raw, "Room Charge", StringComparison.OrdinalIgnoreCase))
                return string.IsNullOrWhiteSpace(fallbackRoomType) ? "Room" : fallbackRoomType.Trim();

            return raw;
        }
    }
}
