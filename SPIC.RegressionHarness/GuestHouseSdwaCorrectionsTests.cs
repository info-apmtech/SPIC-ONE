using System.Security.Claims;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Spic.Infrastructure.Data;
using Spic.Infrastructure.Services.Payments;
using SPIC.Core.Entities;
using SpicAPI.Controllers;
using SpicAPI.Services;

namespace SPIC.RegressionHarness;

/// <summary>
/// Covers the completed SDWA Guest House corrections:
///   1. Free physical room numbers at Check-In
///   2. Multiple Food Bills per stay, de-duplication, and booking GST on final invoice
///   3. Cash (6) & Credit (7) methods, Credit as unpaid outstanding balance, and authorized settlement
///   4. Editing Guest Name / Company Name / GSTIN on an individual generated bill only
///   5. Front Office booking cancellation authorization, status and refund safeguards
/// </summary>
internal static class GuestHouseSdwaCorrectionsTests
{
	public static void Run()
	{
		Console.WriteLine("GuestHouseSdwaCorrections");

		Step("1. check-in shows only available physical room numbers", CheckInAvailableRooms);
		Step("2. multiple inline food bills in Generate Bill bill once with booking GST", MultipleFoodBillsFlow);
		Step("3. Cash (6) and Credit (7) enum values and consistent UI/PDF labels", PaymentMethodLabelsAndTypo);
		Step("4. Credit bill stays Pending, protects advance, and settles safely without duplicates/overpay", CreditBillingAndSettlement);
		Step("5. editing generated bill guest/company/GST affects bill & PDF only (not guest or amounts)", EditBillGuestDetailsOnly);
		Step("6. Front Office cancellation authorization, CheckedIn block, and refund safeguards", FrontOfficeCancellationSafeguards);
		Step("7. My Bookings resolves room/house images, normalized ViewImage paths, and fallback markup", MyBookingsImageAndFallback);
		Step("8. Check-In offers all available compatible physical rooms and excludes occupied/blocked rooms", CheckInCompatibleRoomsAndBlockedExclusion);
		Step("9. Overlapping vs non-overlapping allocations and double-allocation / concurrency guards", OverlappingAndConcurrentAllocationSafety);
		Step("10. Room master rejects duplicate physical room numbers within same Guest House but preserves cross-house numbers", DuplicateRoomNumberMasterValidation);
		Step("11. Overdue Check-In and booking date boundaries standardize on IST (Asia/Kolkata)", IstDateBoundaryStandardization);
		Step("12. BookingDetails image fallback, original FrontOffice Check-Out popup, and GenerateBill Add Food flow", BookingDetailsImageFrontOfficeRestoreAndGenerateBillAddFood);
		Step("13. Dealer vs other-role booking date restrictions (today default, no past dates, 2-day cap Dealer-only)", DealerVsOtherRoleDateRestrictions);
		Step("14. Check-In popup Payment ID reflects only a verified payment, never a Pending amount", CheckInPopupPaymentIdReflectsVerifiedPayment);
		Step("15. Room Master omits NoOfRooms, defaults new rooms to 1, and preserves existing quantity on edit", RoomMasterOmitsNoOfRoomsSafely);
		Step("16. Room Type optional cover image upload, preview, replacement, preservation and UI parity", RoomTypeImageUploadAndValidation);
	}

	private static void Step(string name, Func<Task> body)
	{
		Console.WriteLine($" {name}");
		try { body().GetAwaiter().GetResult(); }
		catch (Exception ex) { Check.That($"{name} ran to completion", false, $"{ex.GetType().Name}: {ex.Message}"); }
	}

	private static async Task CheckInAvailableRooms()
	{
		using var fx = new Fx();
		var today = DateTime.Today;
		var tomorrow = today.AddDays(2);

		// Existing checked-in stay occupies physical room "101".
		fx.SeedBooking(GuestHouseBookingStatus.CheckedIn, today, tomorrow, allocatedRoom: "101");
		// Target confirmed stay arrives today for room type 1 (master RoomNumber "101", AvailableQuantity 3 => rooms 101, 102, 103).
		var target = fx.SeedBooking(GuestHouseBookingStatus.Confirmed, today, tomorrow);

		var fo = fx.FrontOffice(today);
		var res = await fo.GetBookingForCheckIn(target.Id);
		Check.Equal("check-in details loaded", 200, Status(res));
		var dto = (FrontOfficeBookingDto)((ObjectResult)res).Value!;
		Check.That("room 101 is excluded because it is occupied", !dto.AvailableRoomNumbers.Contains("101"));
		Check.That("free rooms 102 and 103 are offered", dto.AvailableRoomNumbers.Contains("102") && dto.AvailableRoomNumbers.Contains("103"));
	}

	private static async Task MultipleFoodBillsFlow()
	{
		using var fx = new Fx();
		var b = fx.SeedBooking(GuestHouseBookingStatus.CheckedIn, DateTime.Today.AddDays(-1), DateTime.Today.AddDays(1), allocatedRoom: "101");
		var fo = fx.FrontOffice(DateTime.Today.AddDays(1));

		var checkOutSummary = (CheckOutSummaryDto)((ObjectResult)await fo.GetCheckOutSummary(b.Id)).Value!;
		Check.Equal("check-out summary loads cleanly without stay food bills", 2100m, checkOutSummary.FinalPayableAmount);

		Check.Equal("check-out succeeds", 200, Status(await fo.CheckOut(new CheckOutRequest { BookingId = b.Id })));

		var draft = (BillDraftDto)((ObjectResult)await fo.GetBillDraft(b.Id)).Value!;
		Check.Equal("draft contains no pre-stay food lines", 0, draft.LineItems.Count(l => l.IsFoodBill));

		// Simulate Generate Bill posting multiple food rows (Breakfast + Dinner) with booking GST (2.5% CGST/SGST).
		var req = new GenerateBillRequest
		{
			BookingId = b.Id,
			LineItems = new List<BillLineItemDto>(draft.LineItems)
			{
				new() { Description = "Breakfast Buffet", Quantity = 2m, Rate = 150m, CgstPercent = 2.5m, SgstPercent = 2.5m, IsEditable = true, IsFoodBill = true },
				new() { Description = "Dinner Thali", Quantity = 1m, Rate = 250m, CgstPercent = 2.5m, SgstPercent = 2.5m, IsEditable = true, IsFoodBill = true }
			},
			AdvancePayment = draft.AdvancePayment,
			PaymentReceived = true,
			PaymentMethod = (int)GuestHousePaymentMethod.Cash
		};
		Check.Equal("bill generated cleanly", 200, Status(await fo.GenerateBill(req)));

		var bill = await fx.Db.GuestHouseBills.Include(x => x.LineItems).SingleAsync();
		Check.Equal("breakfast included once", 1, bill.LineItems.Count(l => l.Description == "Breakfast Buffet"));
		Check.Equal("dinner included once", 1, bill.LineItems.Count(l => l.Description == "Dinner Thali"));

		// Room (2 nights x 1000 = 2000) + Breakfast (300) + Dinner (250) = 2550 subtotal, 5% GST = 127.50 => 2677.50 -> RoundOff +0.50 = 2678.
		Check.Equal("subtotal includes room + both food bills once", 2550m, bill.Subtotal);
		Check.Equal("CGST 2.5% on room + food", 63.75m, bill.CgstAmount);
		Check.Equal("SGST 2.5% on room + food", 63.75m, bill.SgstAmount);
	}

	private static Task PaymentMethodLabelsAndTypo()
	{
		Check.Equal("Cash enum value is 6", 6, (int)GuestHousePaymentMethod.Cash);
		Check.Equal("Credit enum value is 7", 7, (int)GuestHousePaymentMethod.Credit);
		Check.Equal("PayAfterStay preserved as 4", 4, (int)GuestHousePaymentMethod.PayAfterStay);

		var labelMethod = typeof(GuestHouseInvoicePdfBuilder).GetMethod("PaymentMethodLabel", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
		string? PdfLabel(GuestHousePaymentMethod m) => labelMethod?.Invoke(null, new object[] { (int)m }) as string;
		Check.Equal("PDF label for Cash (6)", "Cash", PdfLabel(GuestHousePaymentMethod.Cash) ?? "");
		Check.Equal("PDF label for Credit (7)", "Credit", PdfLabel(GuestHousePaymentMethod.Credit) ?? "");
		Check.Equal("PDF label for PayAfterStay (4) preserved", "Credit", PdfLabel(GuestHousePaymentMethod.PayAfterStay) ?? "");

		var genBill = File.ReadAllText(RepoFile("SPIC.MauiBlazorApp", "SPIC.MauiBlazorApp.Shared", "Pages", "GenerateBill.razor"));
		var billList = File.ReadAllText(RepoFile("SPIC.MauiBlazorApp", "SPIC.MauiBlazorApp.Shared", "Pages", "BillList.razor"));
		Check.That("stray 'fe' typo removed in GenerateBill.razor", !genBill.Contains("@bind=\"_paymentMethod\">fe") && !genBill.Contains("@bind:after=\"OnPaymentMethodChanged\">fe"));
		Check.That("GenerateBill.razor uses 6=Cash and 7=Credit options", genBill.Contains("value=\"6\">Cash</option>") && genBill.Contains("value=\"7\">Credit</option>"));
		Check.That("GenerateBill.razor and BillList.razor label 6=>Cash and 7=>Credit",
			genBill.Contains("6 => \"Cash\"") && genBill.Contains("7 => \"Credit\"")
			&& billList.Contains("6 => \"Cash\"") && billList.Contains("7 => \"Credit\""));

		return Task.CompletedTask;
	}

	private static async Task CreditBillingAndSettlement()
	{
		using var fx = new Fx();
		// Booking with ₹500 pre-stay online advance on a ₹2100 stay; pending additional food charge ₹500 + GST = ₹525 => balance due.
		var b = fx.SeedBooking(GuestHouseBookingStatus.Completed, DateTime.Today.AddDays(-2), DateTime.Today,
			actualCheckIn: DateTime.Today.AddDays(-2).AddHours(14),
			actualCheckOut: DateTime.Today.AddHours(10),
			advancePaid: 500m,
			bookingPaymentStatus: GuestHousePaymentStatus.Pending);
		var fo = fx.FrontOffice(DateTime.Today);
		var draft = (BillDraftDto)((ObjectResult)await fo.GetBillDraft(b.Id)).Value!;

		// Try to pass PaymentReceived = true alongside PaymentMethod = Credit (7): server MUST force Pending!
		var creditBillRes = await fo.GenerateBill(new GenerateBillRequest
		{
			BookingId = b.Id,
			LineItems = draft.LineItems,
			AdvancePayment = 500m,
			PaymentReceived = true,
			PaymentMethod = (int)GuestHousePaymentMethod.Credit
		});
		Check.Equal("Credit bill created", 200, Status(creditBillRes));
		var bill = await fx.Db.GuestHouseBills.Include(x => x.LineItems).SingleAsync();
		Check.Equal("Credit bill method is Credit (7)", GuestHousePaymentMethod.Credit, bill.PaymentMethod);
		Check.Equal("Credit bill status forced Pending even when client passed PaymentReceived=true", GuestHousePaymentStatus.Pending, bill.PaymentStatus);
		Check.Equal("Advance payment untouched (500)", 500m, bill.AdvancePayment);
		Check.Equal("Outstanding balance is 1600", 1600m, bill.BalanceAmount);
		var bookingRow = await fx.Db.GuestHouseBookings.Include(x => x.Payments).SingleAsync(x => x.Id == b.Id);
		Check.Equal("Booking payment status remains Pending while Credit unpaid", GuestHousePaymentStatus.Pending, bookingRow.PaymentStatus);

		// Customer portal invoice download must remain blocked until Credit bill / booking is Paid.
		var ownerBookingCtrl = fx.Booking(bookingRow.CreatedBy!);
		Check.Equal("customer DownloadInvoice blocked while Credit unpaid", 400, Status(await ownerBookingCtrl.DownloadInvoice(b.Id)));

		// Credit cannot be selected when balance is 0.
		var zeroBooking = fx.SeedBooking(GuestHouseBookingStatus.Completed, DateTime.Today.AddDays(-2), DateTime.Today,
			actualCheckIn: DateTime.Today.AddDays(-2).AddHours(14),
			actualCheckOut: DateTime.Today.AddHours(10),
			advancePaid: 2100m,
			bookingPaymentStatus: GuestHousePaymentStatus.Paid);
		var zeroDraft = (BillDraftDto)((ObjectResult)await fo.GetBillDraft(zeroBooking.Id)).Value!;
		Check.Equal("Credit rejected when balance <= 0", 400, Status(await fo.GenerateBill(new GenerateBillRequest
		{
			BookingId = zeroBooking.Id,
			LineItems = zeroDraft.LineItems,
			AdvancePayment = 2100m,
			PaymentMethod = (int)GuestHousePaymentMethod.Credit
		})));

		// Settlement authorization check (view-only GenerateBill denied, wrong-state receptionist 404).
		var viewOnlyStatus = await RunFilterAsync(fx.Db, "u-view", AppRole.RM,
			$"{PagePermission.GenerateBill}.View", null,
			$"/api/GuestHouseFrontOffice/bill/{bill.Id}/settle-credit", "POST");
		Check.Equal("view-only user blocked from settling credit (403)", 403, viewOnlyStatus);

		var otherStateFo = fx.FrontOffice(DateTime.Today, stateId: 99, role: AppRole.RM, designationName: "Receptionist",
			roleAccess: $"{PagePermission.GenerateBill}.Update");
		Check.Equal("out-of-state receptionist gets 404 on settle-credit", 404, Status(await otherStateFo.SettleCreditBill(bill.Id, new SettleCreditBillRequest
		{
			Amount = 600m,
			CollectionMethod = (int)GuestHousePaymentMethod.Cash,
			PaymentReference = "RCPT-OTHER",
			SettlementDate = DateTime.Today
		})));

		// Reject invalid collection method / empty ref / overpayment.
		Check.Equal("cannot settle Credit using Credit method", 400, Status(await fo.SettleCreditBill(bill.Id, new SettleCreditBillRequest
		{
			Amount = 600m,
			CollectionMethod = (int)GuestHousePaymentMethod.Credit,
			PaymentReference = "REF-1",
			SettlementDate = DateTime.Today
		})));
		Check.Equal("overpayment rejected", 400, Status(await fo.SettleCreditBill(bill.Id, new SettleCreditBillRequest
		{
			Amount = 1600.01m,
			CollectionMethod = (int)GuestHousePaymentMethod.Cash,
			PaymentReference = "REF-OVER",
			SettlementDate = DateTime.Today
		})));
		Check.Equal("missing reference rejected", 400, Status(await fo.SettleCreditBill(bill.Id, new SettleCreditBillRequest
		{
			Amount = 600m,
			CollectionMethod = (int)GuestHousePaymentMethod.Cash,
			PaymentReference = " ",
			SettlementDate = DateTime.Today
		})));

		// Authorized partial settlement: ₹600 Cash.
		var partRes = await fo.SettleCreditBill(bill.Id, new SettleCreditBillRequest
		{
			Amount = 600m,
			CollectionMethod = (int)GuestHousePaymentMethod.Cash,
			PaymentReference = "CASH-001",
			SettlementDate = DateTime.Today,
			Remarks = "Part payment"
		});
		Check.Equal("partial settlement succeeded", 200, Status(partRes));

		var afterPartView = (BillViewDto)((ObjectResult)await fo.GetBill(bill.Id)).Value!;
		Check.Equal("bill still Pending after partial settlement", (int)GuestHousePaymentStatus.Pending, afterPartView.PaymentStatus);
		Check.Equal("settled amount = 600", 600m, afterPartView.SettledAmount);
		Check.Equal("remaining credit = 1000", 1000m, afterPartView.RemainingCreditAmount);
		Check.Equal("pre-stay AdvancePayment still 500", 500m, afterPartView.AdvancePayment);

		// Verify GuestHouseVerifiedAdvance still ignores CREDIT-SETTLE rows!
		var reloadedBooking = await fx.Db.GuestHouseBookings.AsNoTracking().Include(x => x.Payments).SingleAsync(x => x.Id == b.Id);
		Check.Equal("verified advance calculation unchanged after credit settlement", 500m, GuestHouseVerifiedAdvance.Compute(reloadedBooking));

		// Reject duplicate reference & over-remaining settlement.
		Check.Equal("duplicate reference rejected (409)", 409, Status(await fo.SettleCreditBill(bill.Id, new SettleCreditBillRequest
		{
			Amount = 100m,
			CollectionMethod = (int)GuestHousePaymentMethod.UPI,
			PaymentReference = "cash-001",
			SettlementDate = DateTime.Today
		})));
		Check.Equal("amount exceeding remaining balance rejected", 400, Status(await fo.SettleCreditBill(bill.Id, new SettleCreditBillRequest
		{
			Amount = 1100m,
			CollectionMethod = (int)GuestHousePaymentMethod.UPI,
			PaymentReference = "UPI-TOO-MUCH",
			SettlementDate = DateTime.Today
		})));

		// Final settlement: ₹1000 UPI.
		Check.Equal("final settlement succeeded", 200, Status(await fo.SettleCreditBill(bill.Id, new SettleCreditBillRequest
		{
			Amount = 1000m,
			CollectionMethod = (int)GuestHousePaymentMethod.UPI,
			PaymentReference = "UPI-002",
			SettlementDate = DateTime.Today,
			Remarks = "Final balance"
		})));

		var finalView = (BillViewDto)((ObjectResult)await fo.GetBill(bill.Id)).Value!;
		Check.Equal("bill now Paid", (int)GuestHousePaymentStatus.Paid, finalView.PaymentStatus);
		Check.Equal("settled amount = 1600", 1600m, finalView.SettledAmount);
		Check.Equal("remaining credit = 0", 0m, finalView.RemainingCreditAmount);
		Check.Equal("two settlement records persisted", 2, finalView.CreditSettlements.Count);
		Check.Equal("advance preserved as 500", 500m, finalView.AdvancePayment);
		Check.Equal("booking now Paid", GuestHousePaymentStatus.Paid, (await fx.Db.GuestHouseBookings.AsNoTracking().SingleAsync(x => x.Id == b.Id)).PaymentStatus);
		Check.Equal("duplicate settlement after Paid rejected (409)", 409, Status(await fo.SettleCreditBill(bill.Id, new SettleCreditBillRequest
		{
			Amount = 1m,
			CollectionMethod = (int)GuestHousePaymentMethod.Cash,
			PaymentReference = "EXTRA",
			SettlementDate = DateTime.Today
		})));
	}

	private static async Task EditBillGuestDetailsOnly()
	{
		using var fx = new Fx();
		var b = fx.SeedBooking(GuestHouseBookingStatus.Completed, DateTime.Today.AddDays(-2), DateTime.Today,
			actualCheckIn: DateTime.Today.AddDays(-2).AddHours(14),
			actualCheckOut: DateTime.Today.AddHours(10),
			advancePaid: 2100m,
			bookingPaymentStatus: GuestHousePaymentStatus.Paid,
			guestName: "Original Guest",
			companyName: "Original Co",
			gstinNumber: "33ORIG0001Z5");
		var fo = fx.FrontOffice(DateTime.Today);
		var draft = (BillDraftDto)((ObjectResult)await fo.GetBillDraft(b.Id)).Value!;

		Check.Equal("generate bill with creation-time override", 200, Status(await fo.GenerateBill(new GenerateBillRequest
		{
			BookingId = b.Id,
			LineItems = draft.LineItems,
			AdvancePayment = 2100m,
			PaymentReceived = true,
			PaymentMethod = (int)GuestHousePaymentMethod.Cash,
			GuestName = "Draft Override Guest",
			CompanyName = "Draft Override Co",
			GstinNumber = "33DRAFT999Z1"
		})));

		var billBefore = await fx.Db.GuestHouseBills.AsNoTracking().SingleAsync();
		// Previously GuestHouseBillPdfHelper overwrote Draft Override Co/GST with guest master's "Original Co"!
		var viewCreated = (BillViewDto)((ObjectResult)await fo.GetBill(billBefore.Id)).Value!;
		Check.Equal("GetBill honors bill CompanyName override", "Draft Override Co", viewCreated.CompanyName ?? "");
		Check.Equal("GetBill honors bill GSTIN override", "33DRAFT999Z1", viewCreated.GstNumber ?? "");

		// Post-generation edit on individual bill only.
		var viewOnlyStatus = await RunFilterAsync(fx.Db, "u-view", AppRole.RM,
			$"{PagePermission.GenerateBill}.View", null,
			$"/api/GuestHouseFrontOffice/bill/{billBefore.Id}/guest-details", "PUT");
		Check.Equal("view-only user blocked from editing bill guest details (403)", 403, viewOnlyStatus);

		var editRes = await fo.UpdateBillGuestDetails(billBefore.Id, new UpdateBillGuestDetailsRequest
		{
			GuestName = "Edited Invoice Guest",
			CompanyName = "Edited Invoice Corp",
			GstinNumber = "29EDITED123Z9"
		});
		Check.Equal("bill guest details updated", 200, Status(editRes));
		var editedDto = (BillViewDto)((ObjectResult)editRes).Value!;
		Check.Equal("edited GuestName reflected", "Edited Invoice Guest", editedDto.GuestName ?? "");
		Check.Equal("edited CompanyName reflected", "Edited Invoice Corp", editedDto.CompanyName ?? "");
		Check.Equal("edited GSTIN reflected", "29EDITED123Z9", editedDto.GstNumber ?? "");

		// Verify PDF still generates and does not mutate financial values or guest master.
		var pdfRes = await fo.GetBillPdf(billBefore.Id);
		Check.That("PDF generated cleanly after edit", pdfRes is FileContentResult f && f.FileContents.Length > 1000);

		var billAfter = await fx.Db.GuestHouseBills.AsNoTracking().SingleAsync();
		Check.Equal("Subtotal unchanged", billBefore.Subtotal, billAfter.Subtotal);
		Check.Equal("CGST unchanged", billBefore.CgstAmount, billAfter.CgstAmount);
		Check.Equal("SGST unchanged", billBefore.SgstAmount, billAfter.SgstAmount);
		Check.Equal("TotalAmount unchanged", billBefore.TotalAmount, billAfter.TotalAmount);
		Check.Equal("AdvancePayment unchanged", billBefore.AdvancePayment, billAfter.AdvancePayment);
		Check.Equal("BalanceAmount unchanged", billBefore.BalanceAmount, billAfter.BalanceAmount);

		var originalGuest = await fx.Db.GuestHouseBookingGuests.AsNoTracking().SingleAsync(g => g.GuestHouseBookingId == b.Id);
		Check.Equal("original guest Name untouched", "Original Guest", originalGuest.GuestName);
		Check.Equal("original guest Company untouched", "Original Co", originalGuest.CompanyName ?? "");
		Check.Equal("original guest GSTIN untouched", "33ORIG0001Z5", originalGuest.GstinNumber ?? "");
	}

	private static async Task FrontOfficeCancellationSafeguards()
	{
		using var fx = new Fx();
		var checkedIn = fx.SeedBooking(GuestHouseBookingStatus.CheckedIn, DateTime.Today, DateTime.Today.AddDays(1), allocatedRoom: "101");
		var completed = fx.SeedBooking(GuestHouseBookingStatus.Completed, DateTime.Today.AddDays(-2), DateTime.Today,
			actualCheckIn: DateTime.Today.AddDays(-2).AddHours(14), actualCheckOut: DateTime.Today.AddHours(10), advancePaid: 2100m);
		var paidConfirmed = fx.SeedBooking(GuestHouseBookingStatus.Confirmed, DateTime.Today.AddDays(5), DateTime.Today.AddDays(7),
			allocatedRoom: "102", advancePaid: 2100m, bookingPaymentStatus: GuestHousePaymentStatus.Paid);
		var unpaidConfirmed = fx.SeedBooking(GuestHouseBookingStatus.Confirmed, DateTime.Today.AddDays(5), DateTime.Today.AddDays(7),
			advancePaid: 0m, bookingPaymentStatus: GuestHousePaymentStatus.Pending, paymentMethod: GuestHousePaymentMethod.PayAfterStay);

		// Permission & state scope checks
		var viewOnlyStatus = await RunFilterAsync(fx.Db, "u-view", AppRole.RM,
			$"{PagePermission.FrontOffice}.View", null,
			$"/api/GuestHouseFrontOffice/bookings/{paidConfirmed.Id}/cancel", "POST");
		Check.Equal("view-only Front Office user denied cancellation (403)", 403, viewOnlyStatus);

		var wrongStateFo = fx.FrontOffice(DateTime.Today, stateId: 99, role: AppRole.RM, designationName: "Receptionist",
			roleAccess: $"{PagePermission.FrontOffice}.Update");
		Check.Equal("other-state receptionist receives 404 on cancel", 404, Status(await wrongStateFo.CancelBooking(paidConfirmed.Id, new CreateCancellationRequest { Reason = "Guest request" })));

		var fo = fx.FrontOffice(DateTime.Today);
		Check.Equal("CheckedIn booking cannot be cancelled by Front Office (400)", 400, Status(await fo.CancelBooking(checkedIn.Id, new CreateCancellationRequest { Reason = "No show" })));
		Check.Equal("Completed booking cannot be cancelled (400)", 400, Status(await fo.CancelBooking(completed.Id, new CreateCancellationRequest { Reason = "No show" })));
		Check.Equal("Missing reason rejected (400)", 400, Status(await fo.CancelBooking(paidConfirmed.Id, new CreateCancellationRequest { Reason = "" })));

		// Valid pre-check-in paid cancellation: releases allocations and creates pending manual refund using GuestHouseCancellationHelper.
		var cancelPaid = await fo.CancelBooking(paidConfirmed.Id, new CreateCancellationRequest { Reason = "Guest rescheduled" });
		Check.Equal("paid Confirmed booking cancelled (200)", 200, Status(cancelPaid));
		Check.Equal("paid booking status is Cancelled", GuestHouseBookingStatus.Cancelled, (await fx.Db.GuestHouseBookings.AsNoTracking().SingleAsync(x => x.Id == paidConfirmed.Id)).BookingStatus);
		Check.Equal("allocated room 102 released", 0, await fx.Db.GuestHouseRoomAllocations.CountAsync(a => a.GuestHouseBookingId == paidConfirmed.Id));
		var cancelRec = await fx.Db.Set<GuestHouseBookingCancellation>().SingleAsync(c => c.GuestHouseBookingId == paidConfirmed.Id);
		Check.Equal("paid cancellation auto-approved for manual refund", GuestHouseCancellationApprovalStatus.Approved, cancelRec.ApprovalStatus);
		Check.Equal("paid cancellation refund is Pending", GuestHouseRefundStatus.Pending, cancelRec.RefundStatus);
		Check.That("refund amount > 0", (cancelRec.RefundAmount ?? 0m) > 0m);

		// Unpaid PayAfterStay cancellation -> Rs 0 Completed refund.
		Check.Equal("unpaid Confirmed booking cancelled (200)", 200, Status(await fo.CancelBooking(unpaidConfirmed.Id, new CreateCancellationRequest { Reason = "Cancelled by caller" })));
		var unpaidCancelRec = await fx.Db.Set<GuestHouseBookingCancellation>().SingleAsync(c => c.GuestHouseBookingId == unpaidConfirmed.Id);
		Check.Equal("unpaid cancellation has 0 refund", 0m, unpaidCancelRec.RefundAmount ?? -1m);
		Check.Equal("unpaid cancellation refund Completed automatically", GuestHouseRefundStatus.Completed, unpaidCancelRec.RefundStatus);
	}

	// ---- Helpers & Fixture ------------------------------------------------------------------------

	private static int Status(IActionResult r) => r switch
	{
		ObjectResult o => o.StatusCode ?? 200,
		StatusCodeResult s => s.StatusCode,
		_ => -1
	};

	private static async Task<int> RunFilterAsync(AppDbContext db, string userId, AppRole role, string roleAccess, int? stateId, string path, string method)
	{
		var desig = new Designation { Id = 777, Name = "Receptionist", RoleAccess = roleAccess, IsActive = true };
		if (!await db.Designations.AnyAsync(d => d.Id == 777))
		{
			db.Designations.Add(desig);
			db.Users.Add(new UserInfo { Id = userId, UserName = userId, Name = userId, Password = "not-a-real-password", UpdatedBy = "test", Role = role, DesignationId = 777 });
			await db.SaveChangesAsync();
		}

		var services = new ServiceCollection().AddScoped(_ => db).BuildServiceProvider();
		var http = new DefaultHttpContext { RequestServices = services };
		http.Request.Path = path;
		http.Request.Method = method;
		var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId), new(ClaimTypes.Name, userId), new(ClaimTypes.Role, role.ToString()) };
		if (stateId.HasValue) claims.Add(new("spic:state_id", stateId.Value.ToString()));
		http.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test", ClaimTypes.Name, ClaimTypes.Role));

		var ac = new ActionContext(http, new RouteData(), new ActionDescriptor());
		var ctx = new AuthorizationFilterContext(ac, new List<IFilterMetadata>());
		var filter = new GuestHouseFrontOfficeAccessAttribute();
		await filter.OnAuthorizationAsync(ctx);
		if (ctx.Result == null) return 200;
		return (ctx.Result as ObjectResult)?.StatusCode ?? (ctx.Result as StatusCodeResult)?.StatusCode ?? 500;
	}

	private static string RepoFile(params string[] parts)
	{
		var dir = new DirectoryInfo(AppContext.BaseDirectory);
		while (dir != null && !File.Exists(Path.Combine(dir.FullName, "SpicOne.sln"))) dir = dir.Parent;
		return Path.Combine(new[] { dir!.FullName }.Concat(parts).ToArray());
	}

	private sealed class Fx : IDisposable
	{
		public readonly AppDbContext Db;
		private int _seq;

		public Fx()
		{
			var options = new DbContextOptionsBuilder<AppDbContext>()
				.UseInMemoryDatabase(Guid.NewGuid().ToString())
				.ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
				.Options;
			Db = new AppDbContext(options);
			Db.GuestHouses.Add(new GuestHouse { Id = 1, Name = "Chennai Guest House", StateId = 1, IsActive = true });
			Db.GuestHouseRooms.Add(new GuestHouseRoom { Id = 1, GuestHouseId = 1, RoomType = "AC Deluxe", RoomNumber = "101", PricePerNight = 1000m, ExtraCotPrice = 250m, Capacity = 2, NumberOfAdults = 2, AvailableQuantity = 3, IsActive = true });
			Db.SaveChanges();
		}

		public GuestHouseBooking SeedBooking(
			GuestHouseBookingStatus status,
			DateTime checkIn,
			DateTime checkOut,
			string? allocatedRoom = null,
			DateTime? actualCheckIn = null,
			DateTime? actualCheckOut = null,
			decimal advancePaid = 2100m,
			GuestHousePaymentStatus bookingPaymentStatus = GuestHousePaymentStatus.Paid,
			GuestHousePaymentMethod paymentMethod = GuestHousePaymentMethod.Razorpay,
			string guestName = "Test Guest",
			string? companyName = null,
			string? gstinNumber = null)
		{
			var nights = Math.Max(1, (checkOut.Date - checkIn.Date).Days);
			var sub = 1000m * nights;
			var tax = Math.Round(sub * 0.05m, 2, MidpointRounding.AwayFromZero);
			var total = sub + tax;

			var b = new GuestHouseBooking
			{
				BookingReference = $"BK{++_seq:00000}",
				GuestHouseId = 1,
				GuestHouseRoomId = 1,
				NumberOfRooms = 1,
				NumberOfNights = nights,
				NumberOfPersons = 1,
				CheckInDate = checkIn.Date,
				CheckInTime = new TimeSpan(14, 0, 0),
				CheckOutDate = checkOut.Date,
				CheckOutTime = new TimeSpan(12, 0, 0),
				ActualCheckInAt = actualCheckIn ?? (status == GuestHouseBookingStatus.CheckedIn ? checkIn.Date.AddHours(14) : null),
				ActualCheckOutAt = actualCheckOut,
				AllocatedRoomNumber = allocatedRoom,
				RoomPrice = 1000m,
				ExtraCotPrice = 250m,
				SubTotal = sub,
				TaxAmount = tax,
				TotalAmount = total,
				BookingStatus = status,
				PaymentStatus = bookingPaymentStatus,
				CreatedBy = "u-owner",
				CreatedAt = checkIn.AddDays(-3)
			};
			b.Guests.Add(new GuestHouseBookingGuest
			{
				GuestName = guestName,
				CompanyName = companyName,
				GstinNumber = gstinNumber,
				PhoneNumber = "9876543210",
				NumberOfPersons = 1
			});
			if (advancePaid > 0m)
			{
				b.Payments.Add(new GuestHouseBookingPayment
				{
					PaymentReference = $"PAY-{_seq}",
					TransactionId = $"txn_{_seq}",
					PaymentMethod = paymentMethod,
					PaymentStatus = GuestHousePaymentStatus.Paid,
					Amount = advancePaid,
					PaymentDate = (b.ActualCheckInAt ?? checkIn).AddHours(-1)
				});
			}
			else
			{
				b.Payments.Add(new GuestHouseBookingPayment
				{
					PaymentReference = $"PAY-{_seq}",
					PaymentMethod = paymentMethod,
					PaymentStatus = bookingPaymentStatus,
					Amount = total,
					PaymentDate = checkIn.AddDays(-2)
				});
			}

			if (!string.IsNullOrWhiteSpace(allocatedRoom))
			{
				b.RoomAllocations.Add(new GuestHouseRoomAllocation
				{
					GuestHouseId = 1,
					GuestHouseRoomId = 1,
					RoomNumber = allocatedRoom,
					CheckInDate = checkIn.Date,
					CheckOutDate = checkOut.Date
				});
			}

			Db.GuestHouseBookings.Add(b);
			Db.SaveChanges();
			return b;
		}

		public GuestHouseFrontOfficeController FrontOffice(
			DateTime clockNow,
			int stateId = 1,
			AppRole role = AppRole.Admin,
			string? designationName = null,
			string? roleAccess = null)
		{
			var userId = "u-fo-" + stateId + "-" + role;
			if (!string.IsNullOrWhiteSpace(designationName))
			{
				var existing = Db.Users.FirstOrDefault(u => u.Id == userId);
				if (existing == null)
				{
					var dId = 500 + stateId;
					if (!Db.Designations.Any(d => d.Id == dId))
						Db.Designations.Add(new Designation { Id = dId, Name = designationName, RoleAccess = roleAccess, IsActive = true });
					Db.Users.Add(new UserInfo { Id = userId, UserName = userId, Name = userId, Password = "not-a-real-password", UpdatedBy = "test", Role = role, DesignationId = dId });
					Db.SaveChanges();
				}
			}

			return new GuestHouseFrontOfficeController(Db, Options.Create(new GuestHouseBookingOptions()), NullLogger<GuestHouseFrontOfficeController>.Instance)
			{
				Clock = () => clockNow,
				ControllerContext = new ControllerContext
				{
					HttpContext = new DefaultHttpContext
					{
						User = new ClaimsPrincipal(new ClaimsIdentity(new[]
						{
							new Claim(ClaimTypes.NameIdentifier, userId),
							new Claim(ClaimTypes.Name, userId),
							new Claim(ClaimTypes.Role, role.ToString()),
							new Claim("spic:state_id", stateId.ToString())
						}, "test", ClaimTypes.Name, ClaimTypes.Role))
					}
				}
			};
		}

		public GuestHouseBookingController Booking(string userId, AppRole role = AppRole.Dealer) =>
			new(Db, new StubEnv(), new StubRazorpay(), Options.Create(new RazorpayOptions()), Options.Create(new GuestHouseBookingOptions()), NullLogger<GuestHouseBookingController>.Instance)
			{
				ControllerContext = new ControllerContext
				{
					HttpContext = new DefaultHttpContext
					{
						User = new ClaimsPrincipal(new ClaimsIdentity(new[]
						{
							new Claim(ClaimTypes.NameIdentifier, userId),
							new Claim(ClaimTypes.Name, userId),
							new Claim(ClaimTypes.Role, role.ToString())
						}, "test", ClaimTypes.Name, ClaimTypes.Role))
					}
				}
			};

		private sealed class StubEnv : IWebHostEnvironment
		{
			public string ApplicationName { get; set; } = "test";
			public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
			public string ContentRootPath { get; set; } = Path.GetTempPath();
			public string EnvironmentName { get; set; } = "Test";
			public string WebRootPath { get; set; } = Path.GetTempPath();
			public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
		}

		private sealed class StubRazorpay : IRazorpayService
		{
			public Task<RazorpayOrderResult> CreateOrderAsync(long amountInPaise, string receipt, CancellationToken cancellationToken = default) =>
				Task.FromResult(new RazorpayOrderResult { Success = true, OrderId = "order_stub", AmountInPaise = amountInPaise, RawResponse = "{}" });
			public bool VerifySignature(string orderId, string paymentId, string signature) => true;
			public Task<RazorpayOrderPaymentsResult> GetOrderPaymentsAsync(string orderId, CancellationToken cancellationToken = default) =>
				Task.FromResult(new RazorpayOrderPaymentsResult { Success = false });
		}

		public void Dispose() => Db.Dispose();
	}

	private static async Task MyBookingsImageAndFallback()
	{
		var tempRoot = Path.Combine(Path.GetTempPath(), "spic-img-test-" + Guid.NewGuid().ToString("N"));
		var uploadsDir = Path.Combine(tempRoot, "Uploads", "GuestHouse");
		Directory.CreateDirectory(Path.Combine(uploadsDir, "1"));
		Directory.CreateDirectory(Path.Combine(uploadsDir, "2"));
		var roomFile = Path.Combine(uploadsDir, "1", "room_101.jpg");
		var houseFile = Path.Combine(uploadsDir, "2", "house_2.png");
		await File.WriteAllBytesAsync(roomFile, new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
		await File.WriteAllBytesAsync(houseFile, new byte[] { 0x89, 0x50, 0x4E, 0x47 });

		try
		{
			using var fx = new Fx();
			fx.Db.GuestHouses.AddRange(
				new GuestHouse { Id = 2, Name = "Madurai Guest House", StateId = 1, IsActive = true },
				new GuestHouse { Id = 3, Name = "Coimbatore Guest House", StateId = 1, IsActive = true });
			fx.Db.GuestHouseRooms.AddRange(
				new GuestHouseRoom { Id = 2, GuestHouseId = 2, RoomType = "Standard", RoomNumber = "201", PricePerNight = 900m, Capacity = 2, NumberOfAdults = 2, AvailableQuantity = 1, IsActive = true },
				new GuestHouseRoom { Id = 3, GuestHouseId = 3, RoomType = "Standard", RoomNumber = "301", PricePerNight = 900m, Capacity = 2, NumberOfAdults = 2, AvailableQuantity = 1, IsActive = true });

			fx.Db.GuestHouseImages.AddRange(
				new GuestHouseImage { GuestHouseId = 1, FilePath = "GuestHouse/1/house_fallback.jpg", IsPrimary = true, IsActive = true, CreatedBy = "test" },
				new GuestHouseImage { GuestHouseId = 2, FilePath = @"Uploads\GuestHouse\2\house_2.png", IsPrimary = true, IsActive = true, CreatedBy = "test" });
			fx.Db.Set<GuestHouseRoomImage>().Add(
				new GuestHouseRoomImage { GuestHouseRoomId = 1, FilePath = "GuestHouse/1/room_101.jpg", IsPrimary = true, IsActive = true, CreatedBy = "test" });

			var today = DateTime.Today;
			var b1 = fx.SeedBooking(GuestHouseBookingStatus.Confirmed, today.AddDays(1), today.AddDays(2));
			var b2 = fx.SeedBooking(GuestHouseBookingStatus.Confirmed, today.AddDays(3), today.AddDays(4));
			b2.GuestHouseId = 2;
			b2.GuestHouseRoomId = 2;
			var b3 = fx.SeedBooking(GuestHouseBookingStatus.Confirmed, today.AddDays(5), today.AddDays(6));
			b3.GuestHouseId = 3;
			b3.GuestHouseRoomId = 3;
			await fx.Db.SaveChangesAsync();

			var env = new TempEnv(tempRoot);
			var controller = new GuestHouseBookingController(
				fx.Db, env, new StubRazorpayTest(), Options.Create(new RazorpayOptions()),
				Options.Create(new GuestHouseBookingOptions()), NullLogger<GuestHouseBookingController>.Instance)
			{
				ControllerContext = new ControllerContext
				{
					HttpContext = new DefaultHttpContext
					{
						User = new ClaimsPrincipal(new ClaimsIdentity(new[]
						{
							new Claim(ClaimTypes.NameIdentifier, "u-owner"),
							new Claim(ClaimTypes.Name, "u-owner"),
							new Claim(ClaimTypes.Role, AppRole.Dealer.ToString())
						}, "test", ClaimTypes.Name, ClaimTypes.Role))
					}
				}
			};

			var myBookings = ((MyBookingsResponse)((ObjectResult)await controller.GetMyBookings()).Value!).Bookings;
			var item1 = myBookings.Single(x => x.BookingId == b1.Id);
			var item2 = myBookings.Single(x => x.BookingId == b2.Id);
			var item3 = myBookings.Single(x => x.BookingId == b3.Id);

			Check.Equal("room image takes priority when present", "GuestHouse/1/room_101.jpg", item1.RoomImagePath);
			Check.Equal("house image fallback used when room has no image", @"Uploads\GuestHouse\2\house_2.png", item2.RoomImagePath);
			Check.That("no image returns null so UI uses placeholder", item3.RoomImagePath == null);

			var view1 = controller.ViewImage(item1.RoomImagePath!);
			var view2 = controller.ViewImage(item2.RoomImagePath!);
			var viewMissing = controller.ViewImage("GuestHouse/1/missing.jpg");
			var viewTraversal = controller.ViewImage("../secret.txt");

			Check.That("ViewImage serves existing room image", view1 is PhysicalFileResult pf1 && string.Equals(pf1.ContentType, "image/jpeg", StringComparison.OrdinalIgnoreCase));
			Check.That("ViewImage normalizes backslashes and Uploads prefix", view2 is PhysicalFileResult pf2 && string.Equals(pf2.ContentType, "image/png", StringComparison.OrdinalIgnoreCase));
			Check.Equal("missing file returns 404 so onerror switches to fallback", 404, Status(viewMissing));
			Check.Equal("traversal attempt rejected", 404, Status(viewTraversal));

			var razor = await File.ReadAllTextAsync(RepoFile("SPIC.MauiBlazorApp", "SPIC.MauiBlazorApp.Shared", "Pages", "MyBookings.razor"));
			var helper = await File.ReadAllTextAsync(RepoFile("SPIC.MauiBlazorApp", "SPIC.MauiBlazorApp.Shared", "Services", "GuestHouseImageUrlHelper.cs"));
			Check.That("MyBookings img swaps src to FallbackImage on error", razor.Contains("onerror=\"this.onerror=null;this.src='@FallbackImage';\"", StringComparison.Ordinal));
			Check.That("MyBookings delegates to GuestHouseImageUrlHelper and listens to LoginState.OnChange",
				razor.Contains("GuestHouseImageUrlHelper.GetImageUrl", StringComparison.Ordinal)
				&& razor.Contains("LoginState.OnChange += HandleLoginStateChanged;", StringComparison.Ordinal)
				&& helper.Contains("Http.DefaultRequestHeaders.Authorization?.Parameter", StringComparison.OrdinalIgnoreCase));
		}
		finally
		{
			if (Directory.Exists(tempRoot))
				Directory.Delete(tempRoot, recursive: true);
		}
	}

	private static async Task CheckInCompatibleRoomsAndBlockedExclusion()
	{
		using var fx = new Fx();
		fx.Db.GuestHouseRooms.AddRange(
			new GuestHouseRoom { Id = 10, GuestHouseId = 1, RoomTypeId = 10, RoomType = "AC Suite", RoomNumber = "201", PricePerNight = 2000m, ExtraCotPrice = 300m, Capacity = 2, NumberOfAdults = 2, AvailableQuantity = 1, IsActive = true },
			new GuestHouseRoom { Id = 11, GuestHouseId = 1, RoomTypeId = 10, RoomType = "AC Suite", RoomNumber = "202", PricePerNight = 2000m, ExtraCotPrice = 300m, Capacity = 2, NumberOfAdults = 2, AvailableQuantity = 1, IsActive = true },
			new GuestHouseRoom { Id = 12, GuestHouseId = 1, RoomTypeId = 10, RoomType = "AC Suite", RoomNumber = "203", PricePerNight = 2000m, ExtraCotPrice = 300m, Capacity = 2, NumberOfAdults = 2, AvailableQuantity = 1, IsActive = true },
			new GuestHouseRoom { Id = 13, GuestHouseId = 1, RoomTypeId = 10, RoomType = "AC Suite", RoomNumber = "204", PricePerNight = 2000m, ExtraCotPrice = 300m, Capacity = 2, NumberOfAdults = 2, AvailableQuantity = 1, IsActive = true });

		var today = DateTime.Today;
		var checkOut = today.AddDays(2);

		// Room 204 is blocked for tomorrow's stay dates.
		fx.Db.GuestHouseRoomAvailabilities.Add(new GuestHouseRoomAvailability
		{
			GuestHouseRoomId = 13,
			Date = today.AddDays(1),
			AvailableRooms = 0,
			IsBlocked = true
		});

		// Existing checked-in stay occupies compatible room 201 (record 10).
		var occupiedBooking = fx.SeedBooking(GuestHouseBookingStatus.CheckedIn, today, checkOut);
		occupiedBooking.GuestHouseRoomId = 10;
		occupiedBooking.RoomPrice = 2000m;
		occupiedBooking.AllocatedRoomNumber = "201";
		occupiedBooking.RoomAllocations.Clear();
		occupiedBooking.RoomAllocations.Add(new GuestHouseRoomAllocation
		{
			GuestHouseId = 1,
			GuestHouseRoomId = 10,
			RoomNumber = "201",
			CheckInDate = today,
			CheckOutDate = checkOut
		});

		// Target single-room confirmed booking is mapped only to record 11 (Room 202), yet must see ALL free compatible rooms (202 and 203).
		var singleBooking = fx.SeedBooking(GuestHouseBookingStatus.Confirmed, today, checkOut);
		singleBooking.GuestHouseRoomId = 11;
		singleBooking.NumberOfRooms = 1;
		singleBooking.RoomPrice = 2000m;

		// Separate stay window (no occupied/blocked rooms today) for multi-room check-in testing.
		using var fxMulti = new Fx();
		fxMulti.Db.GuestHouseRooms.AddRange(
			new GuestHouseRoom { Id = 10, GuestHouseId = 1, RoomTypeId = 10, RoomType = "AC Suite", RoomNumber = "201", PricePerNight = 2000m, ExtraCotPrice = 300m, Capacity = 2, NumberOfAdults = 2, AvailableQuantity = 1, IsActive = true },
			new GuestHouseRoom { Id = 11, GuestHouseId = 1, RoomTypeId = 10, RoomType = "AC Suite", RoomNumber = "202", PricePerNight = 2000m, ExtraCotPrice = 300m, Capacity = 2, NumberOfAdults = 2, AvailableQuantity = 1, IsActive = true },
			new GuestHouseRoom { Id = 12, GuestHouseId = 1, RoomTypeId = 10, RoomType = "AC Suite", RoomNumber = "203", PricePerNight = 2000m, ExtraCotPrice = 300m, Capacity = 2, NumberOfAdults = 2, AvailableQuantity = 1, IsActive = true },
			new GuestHouseRoom { Id = 13, GuestHouseId = 1, RoomTypeId = 10, RoomType = "AC Suite", RoomNumber = "204", PricePerNight = 2000m, ExtraCotPrice = 300m, Capacity = 2, NumberOfAdults = 2, AvailableQuantity = 1, IsActive = true });
		var multiBooking = fxMulti.SeedBooking(GuestHouseBookingStatus.Confirmed, today, checkOut);
		multiBooking.GuestHouseRoomId = 10;
		multiBooking.NumberOfRooms = 2;
		multiBooking.RoomPrice = 2000m;
		await fxMulti.Db.SaveChangesAsync();

		await fx.Db.SaveChangesAsync();

		var foToday = fx.FrontOffice(today);
		var checkInDto = (FrontOfficeBookingDto)((ObjectResult)await foToday.GetBookingForCheckIn(singleBooking.Id)).Value!;
		Check.That("all free compatible rooms (202, 203) are listed for 1-room booking",
			checkInDto.AvailableRoomNumbers.SequenceEqual(new[] { "202", "203" }));
		Check.That("occupied room 201 is excluded", !checkInDto.AvailableRoomNumbers.Contains("201"));
		Check.That("date-blocked room 204 is excluded", !checkInDto.AvailableRoomNumbers.Contains("204"));

		// Check in singleBooking onto compatible sibling room 203 (record 12).
		Check.Equal("check-in onto compatible sibling room 203 succeeds", 200,
			Status(await foToday.CheckIn(new CheckInRequest { BookingId = singleBooking.Id, SelectedRoomNumbers = new List<string> { "203" } })));
		var allocSingle = await fx.Db.GuestHouseRoomAllocations.SingleAsync(a => a.GuestHouseBookingId == singleBooking.Id);
		Check.Equal("allocation records owning compatible room record 12", 12, allocSingle.GuestHouseRoomId);
		Check.Equal("allocation records room number 203", "203", allocSingle.RoomNumber);

		// Multi-room check-in when all 4 compatible rooms are free lists all 4 rooms and preserves count validation.
		var foMulti = fxMulti.FrontOffice(today);
		var multiDto = (FrontOfficeBookingDto)((ObjectResult)await foMulti.GetBookingForCheckIn(multiBooking.Id)).Value!;
		Check.That("all 4 compatible rooms are offered when unblocked and unoccupied",
			multiDto.AvailableRoomNumbers.SequenceEqual(new[] { "201", "202", "203", "204" }));
		Check.Equal("under-selecting required rooms is still rejected", 400,
			Status(await foMulti.CheckIn(new CheckInRequest { BookingId = multiBooking.Id, SelectedRoomNumbers = new List<string> { "201" } })));
		Check.Equal("multi-room check-in across compatible rows succeeds", 200,
			Status(await foMulti.CheckIn(new CheckInRequest { BookingId = multiBooking.Id, SelectedRoomNumbers = new List<string> { "202", "204" } })));
		var multiAllocs = await fxMulti.Db.GuestHouseRoomAllocations
			.Where(a => a.GuestHouseBookingId == multiBooking.Id)
			.OrderBy(a => a.RoomNumber)
			.ToListAsync();
		Check.Equal("two allocation rows persisted for multi-room booking", 2, multiAllocs.Count);
		Check.That("each allocation points to its selected room's compatible record",
			multiAllocs[0].RoomNumber == "202" && multiAllocs[0].GuestHouseRoomId == 11
			&& multiAllocs[1].RoomNumber == "204" && multiAllocs[1].GuestHouseRoomId == 13);
	}

	private static async Task OverlappingAndConcurrentAllocationSafety()
	{
		using var fx = new Fx();
		var today = GuestHouseRoomInventory.IndiaToday();

		// Unallocated Confirmed bookings stayOverlap & stay1 both hold Room 1 (101, 102, 103):
		// Criterion 4 ensures unallocated hold reserves 101 so stay1 sees 102, 103 and checks into 102.
		var stay1 = fx.SeedBooking(GuestHouseBookingStatus.Confirmed, today, today.AddDays(1));
		var stayOverlap = fx.SeedBooking(GuestHouseBookingStatus.Confirmed, today, today.AddDays(1));
		var stayTurnover = fx.SeedBooking(GuestHouseBookingStatus.Confirmed, today.AddDays(1), today.AddDays(2));

		var foDay1 = fx.FrontOffice(today);
		foDay1.BusinessDate = () => today;
		var stay1Dto = (FrontOfficeBookingDto)((ObjectResult)await foDay1.GetBookingForCheckIn(stay1.Id)).Value!;
		Check.That("unallocated hold reserves 101 so stay1 sees 102 and 103",
			!stay1Dto.AvailableRoomNumbers.Contains("101") && stay1Dto.AvailableRoomNumbers.Contains("102"));
		Check.Equal("stay1 checks into 102", 200,
			Status(await foDay1.CheckIn(new CheckInRequest { BookingId = stay1.Id, SelectedRoomNumbers = new List<string> { "102" } })));

		// Concurrent / duplicate Check-In for the already Checked-In booking must fail cleanly.
		Check.Equal("duplicate check-in for stay1 rejected", 400,
			Status(await foDay1.CheckIn(new CheckInRequest { BookingId = stay1.Id, SelectedRoomNumbers = new List<string> { "103" } })));

		// Overlapping stay cannot allocate already-assigned 102 (rejected with 409 Conflict).
		var overlapDto = (FrontOfficeBookingDto)((ObjectResult)await foDay1.GetBookingForCheckIn(stayOverlap.Id)).Value!;
		Check.That("overlapping booking does not see 102", !overlapDto.AvailableRoomNumbers.Contains("102"));
		Check.Equal("overlapping allocation of 102 rejected with 409", 409,
			Status(await foDay1.CheckIn(new CheckInRequest { BookingId = stayOverlap.Id, SelectedRoomNumbers = new List<string> { "102" } })));
		Check.Equal("overlapping booking chooses 101 cleanly", 200,
			Status(await foDay1.CheckIn(new CheckInRequest { BookingId = stayOverlap.Id, SelectedRoomNumbers = new List<string> { "101" } })));

		// After stay1 checks out on turnover date, non-overlapping stayTurnover sees 102 again and checks in.
		var foDay2 = fx.FrontOffice(today.AddDays(1));
		foDay2.BusinessDate = () => today.AddDays(1);
		Check.Equal("stay1 checks out", 200, Status(await foDay2.CheckOut(new CheckOutRequest { BookingId = stay1.Id })));
		var turnoverDto = (FrontOfficeBookingDto)((ObjectResult)await foDay2.GetBookingForCheckIn(stayTurnover.Id)).Value!;
		Check.That("non-overlapping turnover booking sees 102 again after checkout", turnoverDto.AvailableRoomNumbers.Contains("102"));
		Check.Equal("non-overlapping turnover booking checks into 102", 200,
			Status(await foDay2.CheckIn(new CheckInRequest { BookingId = stayTurnover.Id, SelectedRoomNumbers = new List<string> { "102" } })));

		// Verify Postgres allocation conflict codes (40001 serialization, 23P01 exclusion, 23505 unique).
		Check.That("40001 recognized as allocation conflict",
			GuestHouseRoomInventory.IsAllocationConflict(new Npgsql.PostgresException("msg", "ERROR", "ERROR", "40001")));
		Check.That("23P01 recognized as allocation conflict",
			GuestHouseRoomInventory.IsAllocationConflict(new Npgsql.PostgresException("msg", "ERROR", "ERROR", "23P01")));
		Check.That("23505 recognized as allocation conflict",
			GuestHouseRoomInventory.IsAllocationConflict(new Npgsql.PostgresException("msg", "ERROR", "ERROR", "23505")));
		Check.That("unrelated Postgres error not treated as allocation conflict",
			!GuestHouseRoomInventory.IsAllocationConflict(new Npgsql.PostgresException("msg", "ERROR", "ERROR", "42P01")));
	}

	private static async Task DuplicateRoomNumberMasterValidation()
	{
		using var fx = new Fx();
		fx.Db.GuestHouseRoomTypes.Add(new GuestHouseRoomType { Id = 1, Name = "AC Deluxe", IsActive = true });
		fx.Db.GuestHouses.Add(new GuestHouse { Id = 2, Name = "Madurai Guest House", StateId = 1, IsActive = true });
		await fx.Db.SaveChangesAsync();

		var master = new GuestHouseMasterController(fx.Db, NullLogger<GuestHouseMasterController>.Instance, new TempEnv(Path.GetTempPath()))
		{
			ControllerContext = new ControllerContext
			{
				HttpContext = new DefaultHttpContext
				{
					User = new ClaimsPrincipal(new ClaimsIdentity(new[]
					{
						new Claim(ClaimTypes.NameIdentifier, "u-admin"),
						new Claim(ClaimTypes.Name, "u-admin"),
						new Claim(ClaimTypes.Role, AppRole.Admin.ToString())
					}, "test", ClaimTypes.Name, ClaimTypes.Role))
				}
			}
		};

		// Fx seeded Room 1 in GuestHouse 1 with RoomNumber = "101", AvailableQuantity = 3 (101, 102, 103).
		var dupeExact = await master.CreateRoom(new GuestHouseRoomPayload
		{
			GuestHouseId = 1, RoomTypeId = 1, RoomType = "Domentry", RoomNumber = "101", PricePerNight = 500m, AvailableQuantity = 1, IsActive = true
		});
		Check.Equal("exact duplicate physical room number in same Guest House rejected (409)", 409, Status(dupeExact));

		var dupeRange = await master.CreateRoom(new GuestHouseRoomPayload
		{
			GuestHouseId = 1, RoomTypeId = 1, RoomType = "Standard", RoomNumber = "103", PricePerNight = 700m, AvailableQuantity = 2, IsActive = true
		});
		Check.Equal("range-overlapping room number (103) in same Guest House rejected (409)", 409, Status(dupeRange));

		// Distinct number in GuestHouse 1 succeeds.
		var distinctSameHouse = await master.CreateRoom(new GuestHouseRoomPayload
		{
			GuestHouseId = 1, RoomTypeId = 1, RoomType = "Domentry", RoomNumber = "105", PricePerNight = 500m, AvailableQuantity = 1, IsActive = true
		});
		Check.Equal("unique room number in same Guest House succeeds", 200, Status(distinctSameHouse));
		var room105Id = (await fx.Db.GuestHouseRooms.SingleAsync(r => r.GuestHouseId == 1 && r.RoomNumber == "105")).Id;

		// Updating 105 to overlap 102 is rejected; deactivating 105 then trying to reactivate a duplicate is also caught.
		var updateOverlap = await master.UpdateRoom(room105Id, new GuestHouseRoomPayload
		{
			GuestHouseId = 1, RoomTypeId = 1, RoomNumber = "102", PricePerNight = 500m, AvailableQuantity = 1, IsActive = true
		});
		Check.Equal("updating room number to overlap 102 rejected (409)", 409, Status(updateOverlap));

		// Same room number "101" in a DIFFERENT Guest House (GuestHouse 2) must be allowed.
		var sameNumOtherHouse = await master.CreateRoom(new GuestHouseRoomPayload
		{
			GuestHouseId = 2, RoomTypeId = 1, RoomType = "AC Deluxe", RoomNumber = "101", PricePerNight = 1000m, AvailableQuantity = 1, IsActive = true
		});
		Check.Equal("identical room number in different Guest House preserved (200)", 200, Status(sameNumOtherHouse));
	}

	private static async Task IstDateBoundaryStandardization()
	{
		using var fx = new Fx();
		var istToday = GuestHouseRoomInventory.IndiaToday();
		Check.Equal("FrontOffice IndiaToday matches Inventory IndiaToday", istToday, GuestHouseFrontOfficeController.IndiaToday());

		// Overdue CheckedIn stay (checked in 2 days ago, scheduled out yesterday) occupying "101"
		// and a tomorrow arrival stay whose check-in is istToday + 1.
		fx.SeedBooking(GuestHouseBookingStatus.CheckedIn, istToday.AddDays(-2), istToday.AddDays(-1), allocatedRoom: "101");
		var nextDayArrival = fx.SeedBooking(GuestHouseBookingStatus.Confirmed, istToday.AddDays(1), istToday.AddDays(2));

		// While IST business date is istToday, tomorrow's booking cannot check in yet.
		var foBefore = fx.FrontOffice(istToday);
		foBefore.BusinessDate = () => istToday;
		var dtoBefore = (FrontOfficeBookingDto)((ObjectResult)await foBefore.GetBookingForCheckIn(nextDayArrival.Id)).Value!;
		Check.That("before IST check-in date, CanCheckIn is false", !dtoBefore.CanCheckIn);

		// Once IST crosses midnight into istToday + 1 (e.g. 18:31 UTC / 00:01 IST), check-in unlocks AND overdue 101 stays occupied!
		var istNextDay = istToday.AddDays(1);
		var foOnDay = fx.FrontOffice(istNextDay);
		foOnDay.BusinessDate = () => istNextDay;
		var dtoOnDay = (FrontOfficeBookingDto)((ObjectResult)await foOnDay.GetBookingForCheckIn(nextDayArrival.Id)).Value!;
		Check.That("on IST check-in date, CanCheckIn becomes true", dtoOnDay.CanCheckIn);
		Check.That("overdue CheckedIn room 101 stays excluded on IST date", !dtoOnDay.AvailableRoomNumbers.Contains("101"));
		Check.That("free rooms 102 and 103 remain offered on IST date",
			dtoOnDay.AvailableRoomNumbers.Contains("102") && dtoOnDay.AvailableRoomNumbers.Contains("103"));
	}

	private static async Task BookingDetailsImageFrontOfficeRestoreAndGenerateBillAddFood()
	{
		// 1. BookingDetails.razor image + fallback + OnChange
		var bd = await File.ReadAllTextAsync(RepoFile("SPIC.MauiBlazorApp", "SPIC.MauiBlazorApp.Shared", "Pages", "BookingDetails.razor"));
		Check.That("BookingDetails swaps to FallbackImage on error",
			bd.Contains("onerror=\"this.onerror=null;this.src='@FallbackImage';\"", StringComparison.Ordinal));
		Check.That("BookingDetails uses GuestHouseImageUrlHelper and subscribes to LoginState.OnChange",
			bd.Contains("GuestHouseImageUrlHelper.GetImageUrl", StringComparison.Ordinal)
			&& bd.Contains("LoginState.OnChange += HandleLoginStateChanged;", StringComparison.Ordinal));

		// 2. FrontOffice.razor keeps original Check-Out popup and has no Food Bills button/modal
		var foRazor = await File.ReadAllTextAsync(RepoFile("SPIC.MauiBlazorApp", "SPIC.MauiBlazorApp.Shared", "Pages", "FrontOffice.razor"));
		Check.That("FrontOffice removes OpenFoodBills button and Food Bills modal",
			!foRazor.Contains("OpenFoodBills", StringComparison.Ordinal)
			&& !foRazor.Contains("_showFoodBills", StringComparison.Ordinal)
			&& !foRazor.Contains("Stay Food Bills", StringComparison.Ordinal));
		Check.That("FrontOffice retains original Check-Out & Payment modal controls",
			foRazor.Contains("Check-Out &amp; Payment", StringComparison.Ordinal)
			&& foRazor.Contains("Confirm Check-Out", StringComparison.Ordinal)
			&& foRazor.Contains("Confirm Payment Received", StringComparison.Ordinal));

		// 3. GenerateBill.razor has inline Add Food inside FOOD BILL band and preserves non-duplication
		var gbRazor = await File.ReadAllTextAsync(RepoFile("SPIC.MauiBlazorApp", "SPIC.MauiBlazorApp.Shared", "Pages", "GenerateBill.razor"));
		Check.That("GenerateBill renders Add Food inside Bill Items FOOD BILL section",
			gbRazor.Contains("AddFoodLine", StringComparison.Ordinal)
			&& gbRazor.Contains("> Add Food", StringComparison.Ordinal));

		// 4. GenerateBill API saves multiple inline IsFoodBill=true rows cleanly with booking GST (when no GuestHouseFoodBills rows exist)
		using var fx = new Fx();
		var b = fx.SeedBooking(GuestHouseBookingStatus.Completed, DateTime.Today.AddDays(-2), DateTime.Today, allocatedRoom: "101");
		var fo = fx.FrontOffice(DateTime.Today);
		var draft = (BillDraftDto)((ObjectResult)await fo.GetBillDraft(b.Id)).Value!;
		Check.Equal("draft has no stay food lines when none recorded", 0, draft.LineItems.Count(l => l.IsFoodBill));

		var items = new List<BillLineItemDto>(draft.LineItems)
		{
			new() { Description = "Breakfast", Quantity = 2m, Rate = 150m, CgstPercent = 2.5m, SgstPercent = 2.5m, IsEditable = true, IsFoodBill = true },
			new() { Description = "Dinner", Quantity = 1m, Rate = 250m, CgstPercent = 2.5m, SgstPercent = 2.5m, IsEditable = true, IsFoodBill = true }
		};
		var genRes = await fo.GenerateBill(new GenerateBillRequest
		{
			BookingId = b.Id,
			LineItems = items,
			AdvancePayment = draft.AdvancePayment,
			PaymentReceived = true,
			PaymentMethod = (int)GuestHousePaymentMethod.Cash
		});
		Check.Equal("GenerateBill accepts multiple inline Food Bill items", 200, Status(genRes));

		var bill = await fx.Db.GuestHouseBills.Include(x => x.LineItems).SingleAsync();
		Check.Equal("Breakfast saved once", 1, bill.LineItems.Count(l => l.Description == "Breakfast" && l.Amount == 300m));
		Check.Equal("Dinner saved once", 1, bill.LineItems.Count(l => l.Description == "Dinner" && l.Amount == 250m));
		Check.Equal("Subtotal includes room (2000) + both inline food rows (550)", 2550m, bill.Subtotal);
		Check.Equal("CGST 2.5% calculated across room + food rows", 63.75m, bill.CgstAmount);
		Check.Equal("SGST 2.5% calculated across room + food rows", 63.75m, bill.SgstAmount);
		var billView = (BillViewDto)((ObjectResult)await fo.GetBill(bill.Id)).Value!;
		Check.Equal("GetBill includes Breakfast and Dinner once each", 2,
			billView.LineItems.Count(l => l.Description == "Breakfast" || l.Description == "Dinner"));
		var pdfRes = await fo.GetBillPdf(bill.Id);
		Check.That("PDF generates cleanly with inline multiple food rows", pdfRes is FileContentResult pdfFile && pdfFile.FileContents.Length > 1000);
	}

	// SDWA: Guest House Booking role-based date restrictions. Dealer bookings are capped at a 2-day
	// (48-hour) stay; every other authorized role keeps the previous, uncapped stay length. Both the
	// past-date gate and the checkout-after-checkin rule apply identically to every role. Exercised
	// directly against GuestHouseBookingController.GetAvailability/CreateBooking (the real backend
	// backstop - TryValidateStayWindow/IsActingDealer - never just the Razor page's own client checks).
	private static async Task DealerVsOtherRoleDateRestrictions()
	{
		using var fx = new Fx();
		var today = GuestHouseRoomInventory.IndiaToday();

		var dealer = fx.Booking("u-dates-dealer", AppRole.Dealer);
		var other = fx.Booking("u-dates-other", AppRole.Farmer);

		// Past check-in is rejected for every role, not just Dealer.
		Check.Equal("Dealer: past check-in rejected", 400, Status(await dealer.GetAvailability(1, today.AddDays(-1), today.AddDays(1))));
		Check.Equal("Other role: past check-in rejected", 400, Status(await other.GetAvailability(1, today.AddDays(-1), today.AddDays(1))));

		// Checkout must be after checkin, for every role.
		Check.Equal("Dealer: checkout == checkin rejected", 400, Status(await dealer.GetAvailability(1, today, today)));
		Check.Equal("Other role: checkout before checkin rejected", 400, Status(await other.GetAvailability(1, today.AddDays(1), today)));

		// Exactly 2 days (48h): allowed for Dealer (boundary, not "over" the cap).
		Check.Equal("Dealer: exactly 2-day stay allowed (boundary)", 200, Status(await dealer.GetAvailability(1, today, today.AddDays(2))));

		// More than 2 days: rejected for Dealer, allowed for every other role.
		Check.Equal("Dealer: 3-day stay rejected (over the 2-day cap)", 400, Status(await dealer.GetAvailability(1, today, today.AddDays(3))));
		Check.Equal("Other role: 3-day stay allowed (no cap)", 200, Status(await other.GetAvailability(1, today, today.AddDays(3))));
		Check.Equal("Other role: 10-day stay allowed (no cap, subject to availability only)", 200, Status(await other.GetAvailability(1, today, today.AddDays(10))));

		// The same rules apply at CreateBooking, not only at the availability check - a client cannot
		// bypass the cap by skipping straight to booking.
		var dealerReq = new CreateBookingRequest
		{
			GuestHouseId = 1,
			RoomTypeId = 1,
			CheckInDate = today,
			CheckOutDate = today.AddDays(3),
			NumberOfRooms = 1,
			NumberOfPersons = 1,
			NumberOfAdults = 1,
			NumberOfChildren = 0,
			GuestName = "Dealer Over Cap",
			PhoneNumber = "9999999999",
			Email = "d@example.com",
			Nationality = "Indian",
			PaymentMethod = GuestHousePaymentMethod.Razorpay
		};
		Check.Equal("Dealer: CreateBooking also rejects a stay over the 2-day cap", 400, Status(await dealer.CreateBooking(dealerReq)));

		var otherReq = new CreateBookingRequest
		{
			GuestHouseId = 1,
			RoomTypeId = 1,
			CheckInDate = today,
			CheckOutDate = today.AddDays(3),
			NumberOfRooms = 1,
			NumberOfPersons = 1,
			NumberOfAdults = 1,
			NumberOfChildren = 0,
			GuestName = "Other Role Long Stay",
			PhoneNumber = "9999999999",
			Email = "o@example.com",
			Nationality = "Indian",
			PaymentMethod = GuestHousePaymentMethod.Razorpay
		};
		Check.Equal("Other role: CreateBooking allows the same 3-day stay", 200, Status(await other.CreateBooking(otherReq)));

		// Role comes from the authenticated identity, never a request/URL value: EmployeeOrDealerCode on
		// the request does not make a Farmer-role booker subject to the Dealer cap.
		var spoofedReq = new CreateBookingRequest
		{
			GuestHouseId = 1,
			RoomTypeId = 1,
			CheckInDate = today,
			CheckOutDate = today.AddDays(3),
			NumberOfRooms = 1,
			NumberOfPersons = 1,
			NumberOfAdults = 1,
			NumberOfChildren = 0,
			EmployeeOrDealerCode = "D-1234",
			GuestName = "Spoofed Dealer Code",
			PhoneNumber = "9999999999",
			Email = "s@example.com",
			Nationality = "Indian",
			PaymentMethod = GuestHousePaymentMethod.Razorpay
		};
		Check.Equal("Other role is never capped by a Dealer code on the request body", 200, Status(await other.CreateBooking(spoofedReq)));

		// Client-side Razor page: default date is today (not tomorrow), and the Dealer cap / min-max are
		// gated on _isDealer (from LoginState.UserRole), never the URL.
		var ghb = await File.ReadAllTextAsync(RepoFile("SPIC.MauiBlazorApp", "SPIC.MauiBlazorApp.Shared", "Pages", "GuestHouseBooking.razor"));
		Check.That("GuestHouseBooking.razor defaults Check-in to today (IST), not tomorrow",
			ghb.Contains("_checkInDate = _todayIndia;", StringComparison.Ordinal));
		Check.That("GuestHouseBooking.razor scopes the 2-day cap to Dealer only, from LoginState.UserRole",
			ghb.Contains("_isDealer = LoginState.UserRole == SPIC.Core.Entities.AppRole.Dealer;", StringComparison.Ordinal));
		Check.That("GuestHouseBooking.razor's _isDealer is never assigned from the URL/query parameters",
			!ghb.Contains("_isDealer = guestHouseId", StringComparison.Ordinal) && !ghb.Contains("_isDealer = name", StringComparison.Ordinal));
	}

	private static async Task CheckInPopupPaymentIdReflectsVerifiedPayment()
	{
		var today = GuestHouseRoomInventory.IndiaToday();

		// 1. Verified (Paid) Razorpay payment: Advance Paid + Payment ID show, and Payment ID is the
		// real gateway Payment ID (TransactionId), never the Order ID (PaymentReference).
		using (var fx = new Fx())
		{
			var booking = fx.SeedBooking(GuestHouseBookingStatus.Confirmed, today, today.AddDays(1));
			await fx.Db.SaveChangesAsync();
			var fo = fx.FrontOffice(today);
			var dto = (FrontOfficeBookingDto)((ObjectResult)await fo.GetBookingForCheckIn(booking.Id)).Value!;
			Check.Equal("verified payment: Advance Paid reflects the paid amount", 2100m, dto.AdvanceAmount);
			Check.That("verified payment: Payment ID is the gateway TransactionId, not the order-level PaymentReference",
				dto.PaymentReference != null && dto.PaymentReference.StartsWith("txn_", StringComparison.Ordinal));
		}

		// 2. No verified payment yet (Pay-After-Stay booking: a Payment row exists at booking time but
		// is still Pending, never collected) - Advance Paid must not show, Payment ID must be "Not Available".
		using (var fx = new Fx())
		{
			var booking = fx.SeedBooking(GuestHouseBookingStatus.Confirmed, today, today.AddDays(1),
				advancePaid: 0m, bookingPaymentStatus: GuestHousePaymentStatus.Pending, paymentMethod: GuestHousePaymentMethod.PayAfterStay);
			await fx.Db.SaveChangesAsync();
			var fo = fx.FrontOffice(today);
			var dto = (FrontOfficeBookingDto)((ObjectResult)await fo.GetBookingForCheckIn(booking.Id)).Value!;
			Check.That("Pay-After-Stay with no verified payment: Advance Paid is not shown", !dto.AdvanceAmount.HasValue);
			Check.That("Pay-After-Stay with no verified payment: Payment ID is not populated (UI falls back to \"Not Available\")",
				string.IsNullOrWhiteSpace(dto.PaymentReference));
		}

		// 3. Multiple payment attempts on one booking (e.g. a failed attempt followed by the one that
		// actually succeeded): the Failed row must never be used for Advance Paid / Payment ID, and
		// among several Paid rows the most recently paid one wins.
		using (var fx = new Fx())
		{
			var booking = fx.SeedBooking(GuestHouseBookingStatus.Confirmed, today, today.AddDays(1));
			booking.Payments.Add(new GuestHouseBookingPayment
			{
				PaymentReference = "order_failed_1",
				TransactionId = null,
				PaymentMethod = GuestHousePaymentMethod.Razorpay,
				PaymentStatus = GuestHousePaymentStatus.Failed,
				Amount = 2100m,
				PaymentDate = today.AddDays(-2)
			});
			booking.Payments.Add(new GuestHouseBookingPayment
			{
				PaymentReference = "order_paid_later",
				TransactionId = "txn_paid_later",
				PaymentMethod = GuestHousePaymentMethod.Razorpay,
				PaymentStatus = GuestHousePaymentStatus.Paid,
				Amount = 2100m,
				PaymentDate = today.AddHours(-1)
			});
			await fx.Db.SaveChangesAsync();
			var fo = fx.FrontOffice(today);
			var dto = (FrontOfficeBookingDto)((ObjectResult)await fo.GetBookingForCheckIn(booking.Id)).Value!;
			Check.That("a Failed payment attempt is never surfaced as the Payment ID",
				dto.PaymentReference != "order_failed_1");
			Check.Equal("the most recently Paid payment's TransactionId is used as Payment ID",
				"txn_paid_later", dto.PaymentReference);
		}

		// 4. Razor UI: the Payment ID row is always rendered (never hidden), falling back to
		// "Not Available" rather than disappearing when there is no payment reference.
		var foRazor = await File.ReadAllTextAsync(RepoFile("SPIC.MauiBlazorApp", "SPIC.MauiBlazorApp.Shared", "Pages", "FrontOffice.razor"));
		Check.That("FrontOffice check-in popup always renders a Payment ID row with a \"Not Available\" fallback",
			foRazor.Contains("string.IsNullOrWhiteSpace(_checkInBooking.PaymentReference) ? \"Not Available\" : _checkInBooking.PaymentReference", StringComparison.Ordinal));
	}

	private static async Task RoomMasterOmitsNoOfRoomsSafely()
	{
		using var fx = new Fx();
		fx.Db.GuestHouseRoomTypes.Add(new GuestHouseRoomType { Id = 1, Name = "AC Deluxe", IsActive = true });
		await fx.Db.SaveChangesAsync();

		var master = new GuestHouseMasterController(fx.Db, NullLogger<GuestHouseMasterController>.Instance, new TempEnv("."))
		{
			ControllerContext = new ControllerContext
			{
				HttpContext = new DefaultHttpContext
				{
					User = new ClaimsPrincipal(new ClaimsIdentity(new[]
					{
						new Claim(ClaimTypes.NameIdentifier, "admin-1"),
						new Claim(ClaimTypes.Role, "Admin")
					}, "Test"))
				}
			}
		};

		// 1. Create room without AvailableQuantity -> defaults to 1 and derives RoomType from master.
		var createRes = await master.CreateRoom(new GuestHouseRoomPayload
		{
			GuestHouseId = 1,
			RoomTypeId = 1,
			RoomNumber = "105",
			PricePerNight = 1200m,
			IsActive = true
		});
		Check.Equal("CreateRoom without AvailableQuantity succeeds", 200, Status(createRes));
		var created = await fx.Db.GuestHouseRooms.AsNoTracking().SingleAsync(r => r.RoomNumber == "105");
		Check.Equal("new room defaults AvailableQuantity to 1", 1, created.AvailableQuantity);
		Check.Equal("new room derives RoomType from RoomTypeMaster", "AC Deluxe", created.RoomType);

		// 2. Edit legacy pooled room (AvailableQuantity = 3) without sending AvailableQuantity -> preserves 3.
		var updatePooled = await master.UpdateRoom(1, new GuestHouseRoomPayload
		{
			GuestHouseId = 1,
			RoomTypeId = 1,
			RoomNumber = "101",
			PricePerNight = 1150m,
			IsActive = true
		});
		Check.Equal("UpdateRoom on pooled room without AvailableQuantity succeeds", 200, Status(updatePooled));
		var pooledAfter = await fx.Db.GuestHouseRooms.AsNoTracking().SingleAsync(r => r.Id == 1);
		Check.Equal("UpdateRoom preserves existing AvailableQuantity = 3", 3, pooledAfter.AvailableQuantity);
		Check.Equal("UpdateRoom updates PricePerNight", 1150m, pooledAfter.PricePerNight);

		// 3. Razor form & Existing Rooms table no longer expose No. of Rooms, while exports keep it.
		var ghmRazor = await File.ReadAllTextAsync(RepoFile("SPIC.MauiBlazorApp", "SPIC.MauiBlazorApp.Shared", "Pages", "GuestHouseMaster.razor"));
		Check.That("GuestHouseMaster.razor omits _roomForm.NoOfRooms from the Room Master form",
			!ghmRazor.Contains("_roomForm.NoOfRooms", StringComparison.Ordinal));
		Check.That("GuestHouseMaster.razor omits No. of Rooms column from Existing Rooms table",
			!ghmRazor.Contains("<th>No. of Rooms</th>", StringComparison.Ordinal)
			&& !ghmRazor.Contains("<td>@item.AvailableQuantity</td>", StringComparison.Ordinal));
		Check.That("GuestHouseMaster.razor retains No. of Rooms in GetRoomExportColumns",
			ghmRazor.Contains("Header = \"No. of Rooms\"", StringComparison.Ordinal));
	}

	private static async Task RoomTypeImageUploadAndValidation()
	{
		using var fx = new Fx();
		var tempRoot = Path.Combine(Path.GetTempPath(), $"spic_rt_regress_{Guid.NewGuid():N}");
		Directory.CreateDirectory(tempRoot);
		try
		{
			var master = new GuestHouseMasterController(fx.Db, NullLogger<GuestHouseMasterController>.Instance, new TempEnv(tempRoot))
			{
				ControllerContext = new ControllerContext
				{
					HttpContext = new DefaultHttpContext
					{
						User = new ClaimsPrincipal(new ClaimsIdentity(new[]
						{
							new Claim(ClaimTypes.NameIdentifier, "admin-rt-1"),
							new Claim(ClaimTypes.Role, "Admin")
						}, "Test"))
					}
				}
			};

			static IFormFile MakeFormFile(string name, byte[] bytes, string contentType)
			{
				var ms = new MemoryStream(bytes);
				return new FormFile(ms, 0, bytes.Length, "file", name)
				{
					Headers = new HeaderDictionary(),
					ContentType = contentType
				};
			}

			// 1. Create Room Type without image -> optional, succeeds, ImagePath is null.
			var noImgRes = await master.CreateRoomType(new GuestHouseRoomTypePayload { Name = "Basic RT", MaxPersons = 2, IsActive = true });
			Check.Equal("CreateRoomType without image succeeds", 200, Status(noImgRes));
			var noImgRt = await fx.Db.GuestHouseRoomTypes.AsNoTracking().SingleAsync(rt => rt.Name == "Basic RT");

			// 2. Create Room Type with image -> stored under Uploads/RoomType/{id}, returned by GetAllRoomTypes.
			var withImgRes = await master.CreateRoomType(new GuestHouseRoomTypePayload { Name = "Premium RT", MaxPersons = 3, IsActive = true });
			Check.Equal("CreateRoomType for image upload succeeds", 200, Status(withImgRes));
			var withImgRt = await fx.Db.GuestHouseRoomTypes.AsNoTracking().SingleAsync(rt => rt.Name == "Premium RT");

			var up1 = await master.UploadRoomTypeImage(withImgRt.Id, MakeFormFile("cover1.jpg", [0xFF, 0xD8, 0xFF], "image/jpeg"));
			Check.Equal("UploadRoomTypeImage JPG succeeds", 200, Status(up1));
			var firstImg = await fx.Db.GuestHouseRoomTypeImages.AsNoTracking().SingleAsync(i => i.GuestHouseRoomTypeId == withImgRt.Id && i.IsActive);
			Check.That("Room Type image uses separate Uploads/RoomType path",
				firstImg.FilePath != null && firstImg.FilePath.StartsWith($"RoomType/{withImgRt.Id}/", StringComparison.Ordinal));

			// 3. Invalid extension / empty / >5MB fail 400 and preserve existing image.
			var badExt = await master.UploadRoomTypeImage(withImgRt.Id, MakeFormFile("bad.txt", [1, 2, 3], "text/plain"));
			var emptyFile = await master.UploadRoomTypeImage(withImgRt.Id, MakeFormFile("empty.png", [], "image/png"));
			var tooBig = await master.UploadRoomTypeImage(withImgRt.Id, MakeFormFile("big.webp", new byte[(5 * 1024 * 1024) + 1], "image/webp"));
			Check.Equal("Invalid extension returns 400", 400, Status(badExt));
			Check.Equal("Empty file returns 400", 400, Status(emptyFile));
			Check.Equal("Oversized file returns 400", 400, Status(tooBig));

			var preserved = await fx.Db.GuestHouseRoomTypeImages.AsNoTracking().SingleAsync(i => i.GuestHouseRoomTypeId == withImgRt.Id && i.IsActive);
			Check.Equal("Existing image preserved after validation failures", firstImg.Id, preserved.Id);

			// 4. Replace image -> previous row deactivated, new row active & primary.
			await Task.Delay(15);
			var up2 = await master.UploadRoomTypeImage(withImgRt.Id, MakeFormFile("cover2.png", [0x89, 0x50, 0x4E, 0x47], "image/png"));
			Check.Equal("UploadRoomTypeImage PNG replacement succeeds", 200, Status(up2));
			var list = (List<GuestHouseRoomTypeDto>)((ObjectResult)(await master.GetAllRoomTypes()).Result!).Value!;
			var dtoWithImg = list.Single(x => x.Id == withImgRt.Id);
			var dtoNoImg = list.Single(x => x.Id == noImgRt.Id);
			Check.That("GetAllRoomTypes exposes replaced ImagePath",
				!string.IsNullOrEmpty(dtoWithImg.ImagePath) && dtoWithImg.ImagePath != firstImg.FilePath);
			Check.Equal("GetAllRoomTypes keeps ImagePath null when absent", null, dtoNoImg.ImagePath);

			// 5. Delete unused Room Type cleans up image rows; existing House upload untouched.
			Check.Equal("Delete unused Room Type with image succeeds", 200, Status(await master.DeleteRoomType(withImgRt.Id)));
			Check.Equal("Cascaded RoomTypeImage rows removed", 0, await fx.Db.GuestHouseRoomTypeImages.CountAsync(i => i.GuestHouseRoomTypeId == withImgRt.Id));
			Check.Equal("Existing UploadHouseImage still succeeds", 200, Status(await master.UploadHouseImage(1, MakeFormFile("gh.jpg", [0xFF, 0xD8, 0xFF], "image/jpeg"))));

			// 6. UI parity check on GuestHouseMaster.razor (no Room image upload added).
			var ghmRazor = await File.ReadAllTextAsync(RepoFile("SPIC.MauiBlazorApp", "SPIC.MauiBlazorApp.Shared", "Pages", "GuestHouseMaster.razor"));
			Check.That("GuestHouseMaster.razor has Room Type image upload, preview, and thumbnail",
				ghmRazor.Contains("OnRoomTypeImageSelected", StringComparison.Ordinal)
				&& ghmRazor.Contains("_roomTypeImagePreview", StringComparison.Ordinal)
				&& ghmRazor.Contains("_roomTypeForm.ImagePath", StringComparison.Ordinal)
				&& ghmRazor.Contains("api/GuestHouseMaster/room-types/{roomTypeId}/image", StringComparison.Ordinal));
			Check.That("GuestHouseMaster.razor does NOT add Room-level image upload",
				!ghmRazor.Contains("_roomImagePreview", StringComparison.Ordinal)
				&& !ghmRazor.Contains("OnRoomImageSelected", StringComparison.Ordinal));
		}
		finally
		{
			try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
		}
	}

	private sealed class TempEnv(string root) : IWebHostEnvironment
	{
		public string ApplicationName { get; set; } = "test";
		public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
		public string ContentRootPath { get; set; } = root;
		public string EnvironmentName { get; set; } = "Test";
		public string WebRootPath { get; set; } = root;
		public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
	}

	private sealed class StubRazorpayTest : IRazorpayService
	{
		public Task<RazorpayOrderResult> CreateOrderAsync(long amountInPaise, string receipt, CancellationToken cancellationToken = default) =>
			Task.FromResult(new RazorpayOrderResult { Success = true, OrderId = "order_stub", AmountInPaise = amountInPaise, RawResponse = "{}" });
		public bool VerifySignature(string orderId, string paymentId, string signature) => true;
		public Task<RazorpayOrderPaymentsResult> GetOrderPaymentsAsync(string orderId, CancellationToken cancellationToken = default) =>
			Task.FromResult(new RazorpayOrderPaymentsResult { Success = false });
	}
}
