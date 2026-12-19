using SPIC.Core.Entities;
using SpicAPI.Services;

namespace SPIC.RegressionHarness;

/// <summary>
/// Focused verification for SDWA Generate Bill invoice presentation:
/// - Room description cleanup ("Domentry - Room Charge" -> "Domentry")
/// - Late Check-Out Charge display consolidation (equal &amp; different rates, multi-room, multi-day)
/// - Discount display &amp; reconciliation
/// - Column order consistency across Preview, Print, and PDF
/// - Historical persisted line items remain immutable
/// </summary>
internal static class GuestHouseInvoiceConsolidationTests
{
    public static void Run()
    {
        Console.WriteLine("GuestHouseInvoiceConsolidation");
        TestDescriptionCleanupAndNormalStay();
        TestLateCheckoutEqualRateMerged();
        TestLateCheckoutMultipleDaysAndMultiRoom();
        TestLateCheckoutDifferentRatePreservesAmountAndAddsBreakdown();
        TestMultiRoomTypeFallbackKeepsSeparate();
        TestDiscountAndPdfBuild();
        TestUiColumnOrderAndDiscountFormat();
    }

    private static void TestDescriptionCleanupAndNormalStay()
    {
        var bill = new GuestHouseBill
        {
            Id = 1,
            GuestHouseBookingId = 10,
            RoomType = "Domentry",
            TotalAmount = 1660m,
            BalanceAmount = 1660m,
            LineItems = new List<GuestHouseBillLineItem>
            {
                new() { Id = 1, Description = "Domentry - Room Charge", Quantity = 1, Rate = 1000m, Amount = 1000m, CgstPercent = 6, SgstPercent = 6, CgstAmount = 60m, SgstAmount = 60m, LineTotal = 1120m },
                new() { Id = 2, Description = "Extra Bed Charge", Quantity = 1, Rate = 300m, Amount = 300m, CgstPercent = 6, SgstPercent = 6, CgstAmount = 18m, SgstAmount = 18m, LineTotal = 336m },
                new() { Id = 3, Description = "Food Bill", Quantity = 1, Rate = 200m, Amount = 200m, CgstPercent = 2.5m, SgstPercent = 2.5m, CgstAmount = 5m, SgstAmount = 5m, LineTotal = 210m }
            }
        };

        var dto = GuestHouseBillPdfHelper.ToBillViewDto(bill);
        Check.Equal("Normal stay keeps 3 lines", 3, dto.LineItems.Count);
        Check.Equal("Room description simplified", "Domentry", dto.LineItems[0].Description);
        Check.Equal("Extra Bed Charge unchanged", "Extra Bed Charge", dto.LineItems[1].Description);
        Check.Equal("Food Bill unchanged", "Food Bill", dto.LineItems[2].Description);
        Check.Equal("Persisted DB description remains untouched", "Domentry - Room Charge", bill.LineItems.First().Description);
    }

    private static void TestLateCheckoutEqualRateMerged()
    {
        var bill = new GuestHouseBill
        {
            Id = 2,
            GuestHouseBookingId = 11,
            RoomType = "Conference Room",
            NumberOfNights = 1,
            NumberOfRooms = 1,
            TotalAmount = 2240m,
            BalanceAmount = 2240m,
            LineItems = new List<GuestHouseBillLineItem>
            {
                new() { Id = 1, Description = "Conference Room - Room Charge", Quantity = 1, Rate = 1000m, Amount = 1000m, CgstPercent = 6, SgstPercent = 6, CgstAmount = 60m, SgstAmount = 60m, LineTotal = 1120m },
                new() { Id = 2, Description = "Late Check-Out Charge", Quantity = 1, Rate = 1000m, Amount = 1000m, CgstPercent = 6, SgstPercent = 6, CgstAmount = 60m, SgstAmount = 60m, LineTotal = 1120m },
                new() { Id = 3, Description = "Food Bill", Quantity = 1, Rate = 200m, Amount = 200m, CgstPercent = 2.5m, SgstPercent = 2.5m, CgstAmount = 5m, SgstAmount = 5m, LineTotal = 210m }
            }
        };

        var dto = GuestHouseBillPdfHelper.ToBillViewDto(bill);
        Check.Equal("Late checkout merged -> 2 lines (Room + Food)", 2, dto.LineItems.Count);
        Check.Equal("Merged room description", "Conference Room", dto.LineItems[0].Description);
        Check.Equal("Merged days = 2", 2m, dto.LineItems[0].Quantity);
        Check.Equal("Equal rate preserved", 1000m, dto.LineItems[0].Rate);
        Check.That("Equal rate has no RateNote", dto.LineItems[0].RateNote is null);
        Check.Equal("Merged taxable amount = 2000", 2000m, dto.LineItems[0].Amount);
        Check.Equal("Merged CGST = 120", 120m, dto.LineItems[0].CgstAmount);
        Check.Equal("Merged SGST = 120", 120m, dto.LineItems[0].SgstAmount);
        Check.Equal("Merged LineTotal = 2240", 2240m, dto.LineItems[0].LineTotal);
        Check.Equal("Persisted bill still has 3 immutable rows", 3, bill.LineItems.Count);
    }

    private static void TestLateCheckoutMultipleDaysAndMultiRoom()
    {
        // 2 rooms, 1 night + 2 late days = 2 + 4 = 6 room-days
        var bill = new GuestHouseBill
        {
            Id = 3,
            GuestHouseBookingId = 12,
            RoomType = "AC Room",
            NumberOfNights = 1,
            NumberOfRooms = 2,
            TotalAmount = 6720m,
            BalanceAmount = 6720m,
            LineItems = new List<GuestHouseBillLineItem>
            {
                new() { Id = 1, Description = "AC Room - Room Charge", Quantity = 2, Rate = 1000m, Amount = 2000m, CgstPercent = 6, SgstPercent = 6, CgstAmount = 120m, SgstAmount = 120m, LineTotal = 2240m },
                new() { Id = 2, Description = "Late Check-Out Charge", Quantity = 4, Rate = 1000m, Amount = 4000m, CgstPercent = 6, SgstPercent = 6, CgstAmount = 240m, SgstAmount = 240m, LineTotal = 4480m }
            }
        };

        var dto = GuestHouseBillPdfHelper.ToBillViewDto(bill);
        Check.Equal("Multi-room merged -> 1 line", 1, dto.LineItems.Count);
        Check.Equal("Multi-room combined days = 6", 6m, dto.LineItems[0].Quantity);
        Check.Equal("Multi-room combined amount = 6000", 6000m, dto.LineItems[0].Amount);
        Check.Equal("Multi-room combined total = 6720", 6720m, dto.LineItems[0].LineTotal);
    }

    private static void TestLateCheckoutDifferentRatePreservesAmountAndAddsBreakdown()
    {
        var bill = new GuestHouseBill
        {
            Id = 4,
            GuestHouseBookingId = 13,
            RoomType = "NON ac",
            TotalAmount = 2800m,
            BalanceAmount = 2800m,
            LineItems = new List<GuestHouseBillLineItem>
            {
                new() { Id = 1, Description = "NON ac - Room Charge", Quantity = 1, Rate = 1000m, Amount = 1000m, CgstPercent = 6, SgstPercent = 6, CgstAmount = 60m, SgstAmount = 60m, LineTotal = 1120m },
                new() { Id = 2, Description = "Late Check-Out Charge", Quantity = 1, Rate = 1500m, Amount = 1500m, CgstPercent = 6, SgstPercent = 6, CgstAmount = 90m, SgstAmount = 90m, LineTotal = 1680m }
            }
        };

        var dto = GuestHouseBillPdfHelper.ToBillViewDto(bill);
        Check.Equal("Different-rate merged -> 1 line", 1, dto.LineItems.Count);
        Check.Equal("Different-rate days = 2", 2m, dto.LineItems[0].Quantity);
        Check.Equal("Original room rate kept (not blended)", 1000m, dto.LineItems[0].Rate);
        Check.That("RateNote shows compact breakdown", dto.LineItems[0].RateNote == "1000.00 x 1d + 1500.00 x 1d");
        Check.Equal("Exact combined taxable amount = 2500", 2500m, dto.LineItems[0].Amount);
        Check.Equal("Exact combined total = 2800", 2800m, dto.LineItems[0].LineTotal);
    }

    private static void TestMultiRoomTypeFallbackKeepsSeparate()
    {
        var bill = new GuestHouseBill
        {
            Id = 5,
            GuestHouseBookingId = 14,
            RoomType = "Mixed",
            LineItems = new List<GuestHouseBillLineItem>
            {
                new() { Id = 1, Description = "AC - Room Charge", Quantity = 1, Rate = 1200m, Amount = 1200m, CgstPercent = 6, SgstPercent = 6, CgstAmount = 72m, SgstAmount = 72m, LineTotal = 1344m },
                new() { Id = 2, Description = "NON ac - Room Charge", Quantity = 1, Rate = 800m, Amount = 800m, CgstPercent = 6, SgstPercent = 6, CgstAmount = 48m, SgstAmount = 48m, LineTotal = 896m },
                new() { Id = 3, Description = "Late Check-Out Charge", Quantity = 1, Rate = 800m, Amount = 800m, CgstPercent = 6, SgstPercent = 6, CgstAmount = 48m, SgstAmount = 48m, LineTotal = 896m }
            }
        };

        var dto = GuestHouseBillPdfHelper.ToBillViewDto(bill);
        Check.Equal("Multi-room-type retains 3 lines (safe fallback)", 3, dto.LineItems.Count);
        Check.Equal("Room 1 simplified", "AC", dto.LineItems[0].Description);
        Check.Equal("Room 2 simplified", "NON ac", dto.LineItems[1].Description);
        Check.Equal("Late Check-Out preserved separately", "Late Check-Out Charge", dto.LineItems[2].Description);
    }

    private static void TestDiscountAndPdfBuild()
    {
        var bill = new GuestHouseBill
        {
            Id = 6,
            BillNumber = "BILL-2026-0006",
            GuestHouseBookingId = 15,
            GuestHouseName = "T nagar",
            GuestName = "Test Guest",
            RoomType = "Domentry",
            TotalAmount = 2240m,
            Discount = 240m,
            RoundOff = 0m,
            BalanceAmount = 2000m,
            LineItems = new List<GuestHouseBillLineItem>
            {
                new() { Id = 1, Description = "Domentry - Room Charge", Quantity = 1, Rate = 1000m, Amount = 1000m, CgstPercent = 6, SgstPercent = 6, CgstAmount = 60m, SgstAmount = 60m, LineTotal = 1120m },
                new() { Id = 2, Description = "Late Check-Out Charge", Quantity = 1, Rate = 1000m, Amount = 1000m, CgstPercent = 6, SgstPercent = 6, CgstAmount = 60m, SgstAmount = 60m, LineTotal = 1120m }
            }
        };

        var dto = GuestHouseBillPdfHelper.ToBillViewDto(bill);
        Check.Equal("Discount preserved", 240m, dto.Discount);
        Check.Equal("Balance reconciled", 2000m, dto.BalanceAmount);

        var pdf = GuestHouseInvoicePdfBuilder.Build(dto);
        Check.That("PDF generated non-empty bytes", pdf.Length > 1000);
        Check.That("PDF starts with %PDF-", pdf[0] == 0x25 && pdf[1] == 0x50 && pdf[2] == 0x44 && pdf[3] == 0x46);
    }

    private static void TestUiColumnOrderAndDiscountFormat()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var genBill = File.ReadAllText(Path.Combine(root, "SPIC.MauiBlazorApp", "SPIC.MauiBlazorApp.Shared", "Pages", "GenerateBill.razor"));
        var billList = File.ReadAllText(Path.Combine(root, "SPIC.MauiBlazorApp", "SPIC.MauiBlazorApp.Shared", "Pages", "BillList.razor"));

        foreach (var (name, src) in new[] { ("GenerateBill.razor", genBill), ("BillList.razor", billList) })
        {
            var idxDesc = src.IndexOf(">Description</th>", StringComparison.Ordinal);
            var idxChg = src.IndexOf(">Charges<br/>(in Rs.)</th>", StringComparison.Ordinal);
            var idxSac = src.IndexOf(">SAC<br/>Code</th>", StringComparison.Ordinal);
            var idxDays = src.IndexOf(">Days</th>", StringComparison.Ordinal);
            var idxAmt = src.IndexOf(">Amount<br/>(in Rs.)</th>", StringComparison.Ordinal);
            var idxTax = src.IndexOf(">Tax<br/>(in Rs.)</th>", StringComparison.Ordinal);
            var idxTot = src.IndexOf(">Total<br/>(in Rs.)</th>", StringComparison.Ordinal);
            Check.That($"{name} has exact 7-column order",
                idxDesc > 0 && idxDesc < idxChg && idxChg < idxSac && idxSac < idxDays && idxDays < idxAmt && idxAmt < idxTax && idxTax < idxTot);
            Check.That($"{name} formats discount as -₹", src.Contains("\"-₹\" + InvAmt(_viewBill.Discount)"));
        }
    }
}
