using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Spic.Infrastructure.Data;
using Spic.Infrastructure.Services;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;

namespace SPIC.RegressionHarness;

/// <summary>
/// Pins IFMS Excel upload dealer identity resolution, duplicate prevention,
/// dynamic company support, historical NULL-DistrictId recovery, and
/// Later DealerRegistration preservation rules in ExcelBulkUploadService.
/// </summary>
internal static class IfmsDealerIdentityAndDuplicateTests
{
	private static readonly DateTime ReportDate = new(2026, 4, 15, 0, 0, 0, DateTimeKind.Utc);

	public static void Run()
	{
		Console.WriteLine("IfmsDealerIdentityAndDuplicate");

		Step("1. DealerRegistration priority-1 across all 7 codes", DealerRegistrationAllSevenCodes);
		Step("2. DealerRegistration state/district mismatch and multiple-match fail safely", DealerRegistrationValidation);
		Step("3. DealerRegistration firm-name mismatch emits warning but preserves match", DealerRegistrationNameWarning);
		Step("4. Cross-category external ID reuses single IfmsDealer even if mobile/nature differ", CrossCategoryExternalIdReuse);
		Step("5. Leading zeros normalize for numeric IDs; alphanumeric codes stay distinct", NumericLeadingZeroAndAlphanumeric);
		Step("6. Same name+district with different external IDs stay separate IfmsDealers", SameNameDifferentExternalIds);
		Step("7. Same external ID in different districts creates separate IfmsDealers without false mobile conflict", SameExternalIdMultiDistrict);
		Step("8. Blank external ID fallback reuses IfmsDealer by name and location", BlankExternalIdFallback);
		Step("9. Category Four wholesaler vs buyer dealer identity and re-upload", CategoryFourWholesalerAndBuyer);
		Step("10. Re-upload idempotency across all 7 categories produces 0 duplicates", ReuploadIdempotencyAllCategories);
		Step("11. Dynamic 3rd company support without code changes", DynamicCompanyMasterSupport);
		Step("12. DistrictId and SubDistrictId persistence plus missing SubDistrict rejection", DistrictAndSubDistrictResolution);
		Step("13. Date parsing formats and receipt-date >= invoice-date validation", DateFormatsAndReceiptDate);
		Step("14. Later DealerRegistration preserves historical IfmsDealerId on update and uses RegId for new rows", LaterDealerRegistrationPreservation);
		Step("15. Legacy NULL DistrictId in-place backfill preserves PLANT rows and rejects ambiguous multiples", LegacyNullDistrictRecovery);
		Step("16. Conflicting persisted multi-IfmsDealer mappings fail safely", ConflictingPersistedMappingsRejected);
		Step("17. Stock location can be a warehouse or a rake point", WarehouseOrRakePoint);
		Step("18. Wholesaler Stock (Company Dealer Wise Report) goes to its own table by sale period", WholesalerStockBySalePeriod);
	}

	private static AppDbContext CreateDb()
	{
		var options = new DbContextOptionsBuilder<AppDbContext>()
			.UseInMemoryDatabase($"ifms_test_{Guid.NewGuid():N}")
			.ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
			.Options;

		var db = new AppDbContext(options);
		SeedBaseMasters(db);
		return db;
	}

	private static void SeedBaseMasters(AppDbContext db)
	{
		var now = new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc);

		db.Zones.Add(new Zone { Id = 1, ZoneName = "South Zone", IsActive = true, CreatedAt = now, UpdatedAt = now, UpdatedBy = "seed" });
		db.States.AddRange(
			new State { Id = 1, StateName = "Tamil Nadu", StateCode = "TN", ZoneId = 1, IsActive = true, CreatedAt = now, UpdatedAt = now, UpdatedBy = "seed" },
			new State { Id = 2, StateName = "Andhra Pradesh", StateCode = "AP", ZoneId = 1, IsActive = true, CreatedAt = now, UpdatedAt = now, UpdatedBy = "seed" });

		db.Districts.AddRange(
			new District { Id = 10, DistrictName = "Madurai", StateId = 1, IsActive = true, CreatedAt = now, UpdatedAt = now, UpdatedBy = "seed" },
			new District { Id = 11, DistrictName = "Erode", StateId = 1, IsActive = true, CreatedAt = now, UpdatedAt = now, UpdatedBy = "seed" },
			new District { Id = 20, DistrictName = "Guntur", StateId = 2, IsActive = true, CreatedAt = now, UpdatedAt = now, UpdatedBy = "seed" },
			new District { Id = 21, DistrictName = "Kurnool", StateId = 2, IsActive = true, CreatedAt = now, UpdatedAt = now, UpdatedBy = "seed" });

		db.SubDistricts.AddRange(
			new SubDistrict { Id = 100, SubDistrictName = "Melur", DistrictId = 10, IsActive = true, CreatedAt = now, UpdatedAt = now, UpdatedBy = "seed" },
			new SubDistrict { Id = 101, SubDistrictName = "Bhavani", DistrictId = 11, IsActive = true, CreatedAt = now, UpdatedAt = now, UpdatedBy = "seed" },
			new SubDistrict { Id = 200, SubDistrictName = "Tenali", DistrictId = 20, IsActive = true, CreatedAt = now, UpdatedAt = now, UpdatedBy = "seed" });

		db.Companies.AddRange(
			new Company { Id = 1, Name = "SPIC", IsActive = true, CreatedAt = now, UpdatedAt = now, UpdatedBy = "seed" },
			new Company { Id = 2, Name = "GFL", IsActive = true, CreatedAt = now, UpdatedAt = now, UpdatedBy = "seed" });

		db.Plants.AddRange(
			new Plant { Id = 1, Name = "SPIC", IsActive = true, CreatedAt = now, UpdatedAt = now, UpdatedBy = "seed" },
			new Plant { Id = 2, Name = "SPIC Tuticorin", IsActive = true, CreatedAt = now, UpdatedAt = now, UpdatedBy = "seed" },
			new Plant { Id = 3, Name = "Green Star", IsActive = true, CreatedAt = now, UpdatedAt = now, UpdatedBy = "seed" });

		db.IfmsProducts.AddRange(
			new IfmsProduct { Id = 1, Name = "Neem Coated Urea(45 Kg)", CategoryId = 1, IsActive = true, CreatedAt = now, UpdatedAt = now, UpdatedBy = "seed" },
			new IfmsProduct { Id = 2, Name = "DAP", CategoryId = 1, IsActive = true, CreatedAt = now, UpdatedAt = now, UpdatedBy = "seed" });

		db.DealerTypes.AddRange(
			new DealerType { Id = 1, Name = "WHOLESALER", IsActive = true, CreatedAt = now, UpdatedAt = now, UpdatedBy = "seed" },
			new DealerType { Id = 2, Name = "RETAILER", IsActive = true, CreatedAt = now, UpdatedAt = now, UpdatedBy = "seed" });

		db.DealershipNatures.AddRange(
			new DealershipNature { Id = 1, Name = "Private Retailer", IsActive = true, CreatedAt = now, UpdatedAt = now, UpdatedBy = "seed" },
			new DealershipNature { Id = 2, Name = "Private Wholsaler", IsActive = true, CreatedAt = now, UpdatedAt = now, UpdatedBy = "seed" },
			new DealershipNature { Id = 3, Name = "PACS", IsActive = true, CreatedAt = now, UpdatedAt = now, UpdatedBy = "seed" });

		db.Units.Add(new Unit { Id = 1, Name = "MT", IsActive = true, CreatedAt = now, UpdatedAt = now, UpdatedBy = "seed" });
		db.Statuses.Add(new Status { Id = 1, Name = "ACK", IsActive = true, CreatedAt = now, UpdatedAt = now, UpdatedBy = "seed" });
		db.TxnTypes.Add(new TxnType { Id = 1, Name = "Sale", IsActive = true, CreatedAt = now, UpdatedAt = now, UpdatedBy = "seed" });
		db.AckThroughs.Add(new AckThrough { Id = 1, Name = "Web", IsActive = true, CreatedAt = now, UpdatedAt = now, UpdatedBy = "seed" });

		db.Warehouses.Add(new Warehouse
		{
			Id = 1,
			Name = "SPIC Madurai",
			WarehouseCode = "WMDU",
			WarehouseCategory = LogisticsWarehouseCategory.CandFWH,
			InSpic = true,
			InGreenStar = false,
			StateId = 1,
			DistrictId = 10,
			IsActive = true,
			IsSubmittedForReview = false,
			CreatedAt = now,
			UpdatedAt = now,
			UpdatedBy = "seed"
		});

		db.SaveChanges();
	}

	private static DealerRegistration NewReg(
		int id,
		string firmName,
		int stateId = 1,
		int? districtId = 10,
		Action<DealerRegistration>? configure = null)
	{
		var reg = new DealerRegistration
		{
			Id = id,
			FirmName = firmName,
			StateId = stateId,
			DistrictId = districtId,
			IsDealer = true,
			Status = DealerStatus.Active,
			ShopNoORRoomNoOrBlockNo = "",
			Village = "",
			PinCode = "",
			OfficialContactNumber = "",
			WhatsAppNumber = "",
			AccountHolderName = "",
			AccountNumber = "",
			Branch = "",
			IFSC = "",
			AVPApproved = true,
			CreatedBy = "seed",
			UpdatedBy = "seed"
		};
		configure?.Invoke(reg);
		return reg;
	}

	private static ExcelBulkUploadResult ImportCsv(
		AppDbContext db,
		string categoryId,
		string csvText,
		string fileName = "test.csv",
		DateTime? reportDate = null)
	{
		var svc = new ExcelBulkUploadService(db, NullLogger<ExcelBulkUploadService>.Instance);
		using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csvText));
		return svc.ImportAsync(stream, "tester", ".csv", categoryId, fileName, reportDate ?? ReportDate)
			.GetAwaiter().GetResult();
	}

	private static string OneCsv(params string[] dataRows) =>
		"SR. NO,STATE NAME,DISTRICT NAME,SUB DISTRICT,RETAILER ID,RETAILER NAME,MOBILE No.,DEALERSHIP NATURE,COMPANY,PLANT,PRODUCT,OPENING BALANCE,RECEIVED QUANTITY,SOLD QUANTITY,AVAILABILTY,CLOSING BALANCE\n" +
		string.Join("\n", dataRows);

	private static string TwoCsv(params string[] dataRows) =>
		"Company Sale To Dealer Excel:\n\nTRANSACTION ID,INVOICE NO,INVOICE DATE,MARKETER,MANUFACTURER,PLANT,DEALER ID,DEALER NAME,DEALER TYPE,DEALERSHIP NATURE,MOBILE NO,STATE,DISTRICT,COMPANY PRODUCT,UNIT,QUANTITY,QUANTITY(MT),RECEIVED QUANTITY,STATUS,ENTRY DATE,LOCK DATE,ACK THROUGH,TXN REMARK,SUBSIDY MONTH1,SUBSIDY YEAR1,MONTH1 QTY,SUBSIDY MONTH2,SUBSIDY YEAR2,MONTH2 QTY,Challan No.,DD No.,Lorry No.,Lorry Capacity,Retailer Receipt Date\n" +
		string.Join("\n", dataRows);

	private static string ThreeCsv(params string[] dataRows) =>
		"Company Dealer Wise Report\n\nSerialNumber,Company,Plant,Product,State,District,Dealer Id,Dealer Nature,Agency Name,WholeSaler OB As on 01-04-2026,COMP-WS SALE,COMP-WS SALE RCPT,RECEIVED from WS,RECEIVED from WS ACK,WS-RT SALE,WS-RT SALE RCPT,WS-WS Sale,WS-WS Sale RCPT,Total Sales By WS,Stock Transfer From WS to Retailer,Stock Transfer From WS to Retailer Ack,Balance With WS,Total Ack To WS\n" +
		string.Join("\n", dataRows);

	private static string FourCsv(params string[] dataRows) =>
		"Wholesaler Sale Excel :\n\nTRANSACTION ID,INVOICE NO,INVOICE DATE,MARKETER,MANUFACTURER,PLANT,WHOLESALER ID,WHOLESALER AGENCY NAME,WHOLESALER NATURE,STATE,SELLER DISTRICT,BUYER DISTRICT,DEALER ID,DEALER TYPE,AGENCY NAME,DEALER NATURE,MOBILE NO,COMPANY PRODUCT,UNIT,QUANTITY,QUANTITY(MT),RECEIVED QUANTITY(MT),STATUS,Txn Type,ENTRY DATE,LOCK DATE,ACK THROUGH,TXN REMARK,SUBSIDY MONTH1,SUBSIDY YEAR1,MONTH1 QTY,SUBSIDY MONTH2,SUBSIDY YEAR2,MONTH2 QTY,Challan No,Lorry No,Lorry Capacity,Dispatch No,RetailerReceiptDate\n" +
		string.Join("\n", dataRows);

	private static string FiveCsv(params string[] dataRows) =>
		"WholeSaler Stock As On Today\nS.No,State,District,Dealer Id,Agency Name,Dealer Type,Dealership Nature,Company,Plant,Product,Stock,Stock Date\n" +
		string.Join("\n", dataRows);

	private static string SixCsv(string titlePlant, string titleProduct, params string[] dataRows) =>
		$"State-Wise Global Stock Reconciliation for {titlePlant} for {titleProduct}\nState,Opening Stock,Opening GIT,Production/Imports,Receipt,Dispatches,Sales,Sales Return,Stock Adjustment,Closing GIT,Closing Stock\n" +
		string.Join("\n", dataRows);

	private static string SevenCsv(string titlePlant, string titleProduct, params string[] dataRows) =>
		$"District-Wise Details Global Stock Reconciliation for {titlePlant} for {titleProduct}\nState,District,Warehouse/Location,Opening Stock(At Location),Opening Stock(GIT),Imports/Production,Receipt,Dispatches,Sales,Sales Return,Stock Adjustment,Closing GIT,Closing Stock\n" +
		string.Join("\n", dataRows);

	private static void DealerRegistrationAllSevenCodes()
	{
		using var db = CreateDb();
		db.DealerRegistrations.AddRange(
			NewReg(101, "Alpha Agro", 1, 10, d => d.DealerCode = "710001"),
			NewReg(102, "Beta Agro", 1, 10, d => d.SPICCode = "710002"),
			NewReg(103, "Gamma Agro", 1, 10, d => d.GreenStarCode = "710003"),
			NewReg(104, "Delta Agro", 1, 10, d => d.TnCode = "710004"),
			NewReg(105, "Epsilon Agro", 1, 10, d => d.NCode = "710005"),
			NewReg(106, "Zeta Agro", 1, 10, d => d.WholesalemFMSCode = "710006"),
			NewReg(107, "Eta Agro", 1, 10, d => d.RetailmFMSCode = "710007"));
		db.SaveChanges();

		var rows = new[]
		{
			"1,Tamil Nadu,Madurai,Melur,710001,Alpha Agro,9000000001,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),1,1,0,2,2",
			"2,Tamil Nadu,Madurai,Melur,710002,Beta Agro,9000000002,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),1,1,0,2,2",
			"3,Tamil Nadu,Madurai,Melur,710003,Gamma Agro,9000000003,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),1,1,0,2,2",
			"4,Tamil Nadu,Madurai,Melur,710004,Delta Agro,9000000004,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),1,1,0,2,2",
			"5,Tamil Nadu,Madurai,Melur,710005,Epsilon Agro,9000000005,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),1,1,0,2,2",
			"6,Tamil Nadu,Madurai,Melur,710006,Zeta Agro,9000000006,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),1,1,0,2,2",
			"7,Tamil Nadu,Madurai,Melur,710007,Eta Agro,9000000007,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),1,1,0,2,2"
		};

		var res = ImportCsv(db, "One", OneCsv(rows));
		Check.That("All 7 registration code rows succeed", res.Success && res.RowsInserted == 7);
		Check.Equal("Zero IfmsDealers created when all match DealerRegistration", 0, db.IfmsDealers.Count());

		var saved = db.DptReports.OrderBy(x => x.IfmsId).ToList();
		Check.Equal("Saved DealerRegistrationIds match all 7 codes",
			"101,102,103,104,105,106,107",
			string.Join(",", saved.Select(x => x.DealerRegistrationId)));
		Check.That("All 7 rows have IfmsDealerId=null and IfmsId preserved",
			saved.All(x => x.IfmsDealerId == null && x.IfmsId >= 710001));
	}

	private static void DealerRegistrationValidation()
	{
		using var db = CreateDb();
		db.DealerRegistrations.AddRange(
			NewReg(201, "Madurai Dealer", 1, 10, d => d.RetailmFMSCode = "820001"),
			NewReg(202, "Dup Shared", 1, 10, d => d.RetailmFMSCode = "820002"),
			NewReg(203, "Dup Shared", 1, 10, d => d.DealerCode = "820002"));
		db.SaveChanges();

		// State mismatch: the other State's registration is not linked, the file's dealer is kept
		var badState = ImportCsv(db, "One", OneCsv("1,Andhra Pradesh,Guntur,Tenali,820001,Madurai Dealer,,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),1,0,0,1,1"));
		Check.That("State mismatch still imports", badState.Success && badState.RowsInserted == 1);
		Check.That("State mismatch emits warning", badState.Warnings.Any(w => w.Contains("registered in another State", StringComparison.Ordinal)));
		Check.That("State mismatch is not linked to the registration", db.DptReports.Single().DealerRegistrationId is null);
		Check.Equal("State mismatch saves an IFMS dealer", 1, db.IfmsDealers.Count());

		// District mismatch: the file's district is used and the difference is only a warning
		var otherDist = ImportCsv(db, "One", OneCsv("1,Tamil Nadu,Erode,Bhavani,820001,Madurai Dealer,,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),1,0,0,1,1"));
		Check.That("District mismatch still imports", otherDist.Success && otherDist.RowsInserted == 1);
		Check.That("District mismatch emits warning", otherDist.Warnings.Any(w => w.Contains("The file's district was used", StringComparison.Ordinal)));
		var savedOtherDist = db.DptReports.OrderByDescending(x => x.Id).First();
		Check.Equal("District mismatch keeps DealerRegistration link", 201, savedOtherDist.DealerRegistrationId ?? 0);
		Check.Equal("District is saved from the file", db.Districts.Single(d => d.DistrictName == "Erode").Id, savedOtherDist.DistrictId ?? 0);
		Check.Equal("Registered district is not changed", 10, db.DealerRegistrations.Single(d => d.Id == 201).DistrictId ?? 0);

		// One ID on different firms, none like the file's name: not linked to either
		db.DealerRegistrations.AddRange(
			NewReg(204, "First Firm", 1, 10, d => d.RetailmFMSCode = "820003"),
			NewReg(205, "Second Company", 1, 10, d => d.DealerCode = "820003"));
		db.SaveChanges();
		var unknown = ImportCsv(db, "One", OneCsv("1,Tamil Nadu,Madurai,Melur,820003,Zeta Traders,,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),1,0,0,1,1"));
		Check.That("Unrelated firms still import", unknown.Success && unknown.RowsInserted == 1);
		Check.That("Unrelated firms are not linked", db.DptReports.OrderByDescending(x => x.Id).First().DealerRegistrationId is null);

		// One ID on different firms: the closest name is linked
		var closest = ImportCsv(db, "One", OneCsv("1,Tamil Nadu,Erode,Bhavani,820003,Second Companie,,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),1,0,0,1,1"));
		Check.That("Closest name imports", closest.Success && closest.RowsInserted == 1);
		Check.Equal("Closest name is linked", 205, db.DptReports.OrderByDescending(x => x.Id).First().DealerRegistrationId ?? 0);

		// One ID on several registrations of the same firm: oldest is used, file's district is kept
		var sameFirm = ImportCsv(db, "One", OneCsv("1,Tamil Nadu,Erode,Bhavani,820002,Dup Shared,,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),1,0,0,1,1"));
		Check.That("Same firm registered twice imports", sameFirm.Success && sameFirm.RowsInserted == 1);
		Check.That("Same firm registered twice emits warning", sameFirm.Warnings.Any(w => w.Contains("several registrations", StringComparison.Ordinal)));
		var sameFirmRow = db.DptReports.OrderByDescending(x => x.Id).First();
		Check.Equal("Oldest registration is linked", 202, sameFirmRow.DealerRegistrationId ?? 0);
		Check.Equal("File district is kept", db.Districts.Single(d => d.DistrictName == "Erode").Id, sameFirmRow.DistrictId ?? 0);
	}

	private static void DealerRegistrationNameWarning()
	{
		using (var repeated = CreateDb())
		{
			var header = OneCsv().Split('\n')[0];
			var joined = ImportCsv(repeated, "One", OneCsv(
				"1,Tamil Nadu,Madurai,Melur,840001,Joined File Dealer,,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),1,0,0,1,1",
				header,
				"2,Tamil Nadu,Madurai,Melur,840002,Another Joined Dealer,,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),1,0,0,1,1"));
			Check.That("Repeated header line is skipped", joined.Success && joined.RowsInserted == 2);
		}

		using var db = CreateDb();
		db.DealerRegistrations.Add(NewReg(301, "Registered Official Traders", 1, 10, d => d.RetailmFMSCode = "830001"));
		db.SaveChanges();

		var res = ImportCsv(db, "One", OneCsv("1,Tamil Nadu,Madurai,Melur,830001,Different Excel Spelling,,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),2,0,0,2,2"));
		Check.That("Name mismatch still imports via DealerRegistration", res.Success && res.RowsInserted == 1);
		Check.That("Name mismatch emits warning", res.Warnings.Any(w => w.Contains("differs from registered firm name", StringComparison.Ordinal)));
		Check.Equal("Matched DealerRegistrationId=301", 301, db.DptReports.Single().DealerRegistrationId ?? 0);
	}

	private static void CrossCategoryExternalIdReuse()
	{
		using var db = CreateDb();

		// First upload via Category One (Retail Stock) with Private Retailer
		var r1 = ImportCsv(db, "One", OneCsv("1,Tamil Nadu,Madurai,Melur,910001,Sri Murugan Traders,9876543210,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),5,0,0,5,5"));
		Check.That("Category One insert succeeds", r1.Success && r1.RowsInserted == 1);
		Check.Equal("One IfmsDealer created initially", 1, db.IfmsDealers.Count());
		var dealerId1 = db.IfmsDealers.Single().Id;

		// Next upload via Category Three (Sales & Receipt) with SAME external ID in SAME state/district,
		// even with different DealershipNature and blank mobile -> MUST reuse exact same IfmsDealerId!
		var r3 = ImportCsv(db, "Three", ThreeCsv("1,SPIC,SPIC,Neem Coated Urea(45 Kg),Tamil Nadu,Madurai,910001,PACS,SRI MURUGAN TRADERS,5,0,0,0,0,0,0,0,0,0,0,0,5,0"));
		Check.That("Category Three insert succeeds", r3.Success && r3.RowsInserted == 1);
		Check.Equal("No duplicate IfmsDealer created on Category Three", 1, db.IfmsDealers.Count());
		Check.Equal("Category Three reuses exact IfmsDealerId", dealerId1, db.SalesAndReceipts.Single().IfmsDealerId ?? 0);

		// Next upload via Category Five (Wholesaler Stock) -> STILL reuses same IfmsDealerId!
		var r5 = ImportCsv(db, "Five", FiveCsv("1,Tamil Nadu,Madurai,910001,Sri Murugan Traders,WHOLESALER,Private Wholsaler,SPIC,SPIC,Neem Coated Urea(45 Kg),12,15-04-2026"));
		Check.That("Category Five insert succeeds", r5.Success && r5.RowsInserted == 1);
		Check.Equal("No duplicate IfmsDealer created on Category Five", 1, db.IfmsDealers.Count());
		Check.Equal("Category Five reuses exact IfmsDealerId", dealerId1, db.WholesalerStockAsOnTodays.Single().IfmsDealerId ?? 0);
	}

	private static void NumericLeadingZeroAndAlphanumeric()
	{
		using var db = CreateDb();
		var r1 = ImportCsv(db, "One", OneCsv("1,Tamil Nadu,Madurai,Melur,00496176,Leading Zero Traders,,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),5,0,0,5,5"));
		Check.That("Leading-zero upload succeeds", r1.Success && r1.RowsInserted == 1);

		var r3 = ImportCsv(db, "Three", ThreeCsv("1,SPIC,SPIC,Neem Coated Urea(45 Kg),Tamil Nadu,Madurai,496176,PACS,LEADING ZERO TRADERS,5,0,0,0,0,0,0,0,0,0,0,0,5,0"));
		Check.That("Stripped-zero numeric upload succeeds", r3.Success && r3.RowsInserted == 1);
		Check.Equal("Leading-zero and stripped-zero reuse same IfmsDealer", 1, db.IfmsDealers.Count());

		// Alphanumeric codes TN123 vs KA123 must stay separate
		var alpha = ImportCsv(db, "One", OneCsv(
			"1,Tamil Nadu,Madurai,Melur,TN123,Alpha Corp,,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),1,0,0,1,1",
			"2,Tamil Nadu,Madurai,Melur,KA123,Beta Corp,,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),2,0,0,2,2"));
		Check.That("Alphanumeric distinct codes succeed", alpha.Success && alpha.RowsInserted == 2);
		Check.Equal("Alphanumeric codes TN123 and KA123 produce distinct IfmsDealers", 3, db.IfmsDealers.Count());
	}

	private static void SameNameDifferentExternalIds()
	{
		using var db = CreateDb();
		var r1 = ImportCsv(db, "One", OneCsv("1,Tamil Nadu,Madurai,Melur,510001,Common Agro Agency,9111111111,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),1,0,0,1,1"));
		Check.That("First external ID upload succeeds", r1.Success);

		var r2 = ImportCsv(db, "Three", ThreeCsv("1,SPIC,SPIC,Neem Coated Urea(45 Kg),Tamil Nadu,Madurai,510002,Private Retailer,Common Agro Agency,2,0,0,0,0,0,0,0,0,0,0,0,2,0"));
		Check.That("Second distinct external ID upload succeeds", r2.Success);

		var d1 = db.DptReports.Single().IfmsDealerId;
		var d2 = db.SalesAndReceipts.Single().IfmsDealerId;
		Check.That("Different external IDs with identical Name+State+District do NOT collapse",
			d1.HasValue && d2.HasValue && d1.Value != d2.Value);
		Check.Equal("Two distinct IfmsDealers created", 2, db.IfmsDealers.Count());
	}

	private static void SameExternalIdMultiDistrict()
	{
		using var db = CreateDb();
		var res = ImportCsv(db, "One", OneCsv(
			"1,Andhra Pradesh,Guntur,Tenali,496176,Branch Agro,9000000011,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),3,0,0,3,3",
			"2,Andhra Pradesh,Kurnool,,496176,Branch Agro,9000000022,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),4,0,0,4,4"));
		Check.That("Same external ID across two AP districts succeeds even with distinct mobiles", res.Success && res.RowsInserted == 2);
		Check.Equal("Creates one IfmsDealer per (ExternalId, StateId, DistrictId)", 2, db.IfmsDealers.Count());
	}

	private static void BlankExternalIdFallback()
	{
		using var db = CreateDb();
		var r1 = ImportCsv(db, "One", OneCsv("1,Tamil Nadu,Madurai,Melur,,Blank ID Dealer,9444444444,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),1,0,0,1,1"));
		var r2 = ImportCsv(db, "Five", FiveCsv("1,Tamil Nadu,Madurai,,Blank ID Dealer,WHOLESALER,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),2,15-04-2026"));
		Check.That("Blank external ID uploads succeed", r1.Success && r2.Success);
		Check.Equal("Blank external ID reuses single IfmsDealer in same location", 1, db.IfmsDealers.Count());
	}

	private static void CategoryFourWholesalerAndBuyer()
	{
		using var db = CreateDb();
		// Pre-create buyer external ID 600002 via Category One in Erode
		var pre = ImportCsv(db, "One", OneCsv("1,Tamil Nadu,Erode,Bhavani,600002,Erode Buyer Store,,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),1,0,0,1,1"));
		Check.That("Pre-upload buyer succeeds", pre.Success);
		var buyerIfmsId = db.DptReports.Single().IfmsDealerId!.Value;

		var row = "TXN-100,INV-100,2026-04-01,SPIC,SPIC,SPIC Tuticorin,600001,Madurai Wholesale Hub,Private Wholsaler,Tamil Nadu,Madurai,Erode,600002,RETAILER,Erode Buyer Store,Private Retailer,9888888888,Neem Coated Urea(45 Kg),MT,10,10,10,ACK,Sale,2026-04-02,,Web,,,,,,TRK01,20,D1,2026-04-03";
		var r4 = ImportCsv(db, "Four", FourCsv(row));
		Check.That("Category Four upload succeeds", r4.Success && r4.RowsInserted == 1);

		var ws = db.SalesWholesalers.Single();
		Check.Equal("Buyer reuses Category One IfmsDealerId", buyerIfmsId, ws.IfmsDealerId ?? 0);
		Check.Equal("Buyer external sales ID saved", 600002, ws.IfmsDealerSalesId ?? 0);
		Check.Equal("Wholesaler external sales ID saved", 600001, ws.IfmsWholesalerSalesId ?? 0);
		Check.That("Wholesaler and Buyer have distinct IfmsDealers", ws.IfmsWholesalerId.HasValue && ws.IfmsWholesalerId != ws.IfmsDealerId);

		// Re-upload must update cleanly with 0 inserts
		var r4b = ImportCsv(db, "Four", FourCsv(row));
		Check.That("Category Four re-upload updates without duplicate", r4b.Success && r4b.RowsInserted == 0 && r4b.RowsUpdated == 1);
	}

	private static void ReuploadIdempotencyAllCategories()
	{
		using var db = CreateDb();

		void AssertIdempotent(string cat, string csv)
		{
			var a = ImportCsv(db, cat, csv);
			var b = ImportCsv(db, cat, csv);
			Check.That($"Cat {cat} first insert + second update-only",
				a.Success && a.RowsInserted > 0 && b.Success && b.RowsInserted == 0 && b.RowsUpdated == a.RowsInserted,
				$"cat={cat}, a=({a.Success},{a.RowsInserted},{a.Message}), b=({b.Success},{b.RowsInserted},{b.RowsUpdated},{b.Message})");
		}

		AssertIdempotent("One", OneCsv("1,Tamil Nadu,Madurai,Melur,700001,R1,,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),1,1,0,2,2"));
		AssertIdempotent("Two", TwoCsv("TX-1,IN-1,2026-04-01,,SPIC,SPIC Tuticorin,700002,D2,WHOLESALER,Private Wholsaler,9000000001,Tamil Nadu,Madurai,Neem Coated Urea(45 Kg),MT,5,5,5,ACK,2026-04-01,,Web,,,,,,,,,,,10,2026-04-02"));
		AssertIdempotent("Three", ThreeCsv("1,SPIC,SPIC,Neem Coated Urea(45 Kg),Tamil Nadu,Madurai,700003,Private Wholsaler,W3,1,0,0,0,0,0,0,0,0,0,0,0,1,0"));
		AssertIdempotent("Four", FourCsv("TX-4,IN-4,2026-04-01,,SPIC,SPIC Tuticorin,700004,W4,Private Wholsaler,Tamil Nadu,Madurai,Erode,700005,RETAILER,B5,Private Retailer,,Neem Coated Urea(45 Kg),MT,2,2,2,ACK,Sale,2026-04-01,,Web,,,,,,,,,,10,D4,2026-04-02"));
		AssertIdempotent("Five", FiveCsv("1,Tamil Nadu,Madurai,700006,S6,WHOLESALER,Private Wholsaler,SPIC,SPIC,Neem Coated Urea(45 Kg),9,15-04-2026"));
		AssertIdempotent("Six", SixCsv("SPIC", "Neem Coated Urea(45 Kg)", "Tamil Nadu,10,0,0,5,0,3,0,0,0,12", "PLANT,20,0,0,0,0,0,0,0,0,20"));
		AssertIdempotent("Seven", SevenCsv("SPIC", "Neem Coated Urea(45 Kg)", "Tamil Nadu,Madurai,SPIC Madurai,5,0,0,2,0,1,0,0,0,6", "PLANT,,,10,0,0,0,0,0,0,0,0,10"));

		Check.Equal("Exact 1 DptReport", 1, db.DptReports.Count());
		Check.Equal("Exact 1 SalesCompanySale", 1, db.SalesCompanySales.Count());
		Check.Equal("Exact 1 SalesAndReceipt", 1, db.SalesAndReceipts.Count());
		Check.Equal("Exact 1 SalesWholesaler", 1, db.SalesWholesalers.Count());
		Check.Equal("Exact 1 WholesalerStockAsOnToday", 1, db.WholesalerStockAsOnTodays.Count());
		Check.Equal("Exact 2 StateRecon (state + PLANT)", 2, db.StateGlobalStockReconciliations.Count());
		Check.Equal("Exact 2 WarehouseRecon (warehouse + PLANT)", 2, db.WarehouseDistrictGlobalStockReconciliations.Count());
	}

	private static void DynamicCompanyMasterSupport()
	{
		using var db = CreateDb();
		var now = DateTime.UtcNow;
		db.Companies.Add(new Company { Id = 99, Name = "Coromandel", IsActive = true, CreatedAt = now, UpdatedAt = now, UpdatedBy = "seed" });
		db.Plants.Add(new Plant { Id = 99, Name = "Coromandel Ennore", IsActive = true, CreatedAt = now, UpdatedAt = now, UpdatedBy = "seed" });
		db.SaveChanges();

		var r1 = ImportCsv(db, "One", OneCsv("1,Tamil Nadu,Madurai,Melur,880001,Coro Retailer,,Private Retailer,Coromandel,Coromandel Ennore,Neem Coated Urea(45 Kg),3,0,0,3,3"));
		var r2 = ImportCsv(db, "Two", TwoCsv("TX-CORO,INV-CORO,2026-04-05,Coromandel,Coromandel,Coromandel Ennore,880002,Coro Buyer,WHOLESALER,Private Wholsaler,,Tamil Nadu,Madurai,Neem Coated Urea(45 Kg),MT,4,4,4,ACK,2026-04-05,,Web,,,,,,,,,,,10,2026-04-06"));
		Check.That("Dynamic 3rd company imports cleanly without code changes", r1.Success && r2.Success);
		Check.Equal("CompanyId=99 persisted on DptReport", 99, db.DptReports.Single().CompanyId ?? 0);
		Check.Equal("MarketerId=99 & ManufacturerId=99 persisted on SalesCompanySale", 99, db.SalesCompanySales.Single().ManufacturerId ?? 0);
	}

	private static void DistrictAndSubDistrictResolution()
	{
		using var db = CreateDb();
		var ok = ImportCsv(db, "One", OneCsv(
			"1,Tamil Nadu,Madurai,Melur,920001,D1,,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),1,0,0,1,1",
			"2,Tamil Nadu,Madurai,,920002,D2,,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),2,0,0,2,2"));
		Check.That("DistrictId + SubDistrictId saved and blank SubDistrict allowed", ok.Success && ok.RowsInserted == 2);
		var d1 = db.DptReports.Single(x => x.IfmsId == 920001);
		var d2 = db.DptReports.Single(x => x.IfmsId == 920002);
		Check.That("Resolved DistrictId=10 and SubDistrictId=100 vs null", d1.DistrictId == 10 && d1.SubDistrictId == 100 && d2.DistrictId == 10 && d2.SubDistrictId == null);

		var missingSd = ImportCsv(db, "One", OneCsv("1,Tamil Nadu,Madurai,NoSuchTaluk,920003,D3,,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),1,0,0,1,1"));
		Check.That("Missing SubDistrict fails validation", !missingSd.Success && missingSd.MissingMasters.Any(m => m.Kind == "SubDistrict"));

		// A sub-district listed under another district of the same state (district reorganised
		// since the master was loaded) resolves to that existing sub-district.
		var moved = ImportCsv(db, "One", OneCsv("1,Tamil Nadu,Madurai,Bhavani,920004,D4,,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),1,0,0,1,1"));
		Check.That("SubDistrict under another district of the same state is accepted", moved.Success && moved.RowsInserted == 1);
		var d4 = db.DptReports.SingleOrDefault(x => x.IfmsId == 920004);
		Check.That("Moved SubDistrict keeps the file's district and uses the existing sub-district", d4 != null && d4.DistrictId == 10 && d4.SubDistrictId == 101);

		var otherState = ImportCsv(db, "One", OneCsv("1,Andhra Pradesh,Guntur,Melur,920005,D5,,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),1,0,0,1,1"));
		Check.That("SubDistrict that exists only in another state is still missing", !otherState.Success && otherState.MissingMasters.Any(m => m.Kind == "SubDistrict"));
	}

	private static void DateFormatsAndReceiptDate()
	{
		using var db = CreateDb();
		var iso = ImportCsv(db, "Two", TwoCsv("TX-D1,IN-D1,2026-04-01,,SPIC,SPIC Tuticorin,930001,Date D1,WHOLESALER,Private Wholsaler,,Tamil Nadu,Madurai,Neem Coated Urea(45 Kg),MT,1,1,1,ACK,2026-04-01,,Web,,,,,,,,,,,10,2026-04-02 00:00:00"));
		var ind = ImportCsv(db, "Two", TwoCsv("TX-D2,IN-D2,01-04-2026,,SPIC,SPIC Tuticorin,930002,Date D2,WHOLESALER,Private Wholsaler,,Tamil Nadu,Madurai,Neem Coated Urea(45 Kg),MT,1,1,1,ACK,01-04-2026,,Web,,,,,,,,,,,10,02-04-2026 00:00"));
		Check.That("Both ISO and Indian date formats parse", iso.Success && ind.Success);

		var earlierRcpt = ImportCsv(db, "Two", TwoCsv("TX-D3,IN-D3,2026-04-10,,SPIC,SPIC Tuticorin,930003,Date D3,WHOLESALER,Private Wholsaler,,Tamil Nadu,Madurai,Neem Coated Urea(45 Kg),MT,1,1,1,ACK,2026-04-10,,Web,,,,,,,,,,,10,2026-04-09"));
		Check.That("Receipt date earlier than invoice date rejected", !earlierRcpt.Success);
	}

	private static void LaterDealerRegistrationPreservation()
	{
		using var db = CreateDb();
		var first = ImportCsv(db, "One", OneCsv("1,Tamil Nadu,Madurai,Melur,940001,Later Reg Dealer,,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),5,0,0,5,5"));
		Check.That("Initial unmatched upload creates IfmsDealer", first.Success && db.IfmsDealers.Count() == 1);
		var origIfmsDealerId = db.DptReports.Single().IfmsDealerId!.Value;

		// Dealer registers later with DealerCode=940001
		db.DealerRegistrations.Add(NewReg(901, "Later Reg Dealer", 1, 10, d => d.DealerCode = "940001"));
		db.SaveChanges();

		// Re-uploading the SAME report date updates the historical row in-place AND preserves IfmsDealerId
		var reupload = ImportCsv(db, "One", OneCsv("1,Tamil Nadu,Madurai,Melur,940001,Later Reg Dealer,,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),5,2,0,7,7"));
		Check.That("Re-upload after later registration updates without duplicate",
			reupload.Success && reupload.RowsInserted == 0 && reupload.RowsUpdated == 1);
		Check.Equal("Total DptReports stays 1", 1, db.DptReports.Count());
		var updated = db.DptReports.Single();
		Check.Equal("Historical IfmsDealerId preserved on update", origIfmsDealerId, updated.IfmsDealerId ?? 0);
		Check.That("Historical DealerRegistrationId not retroactively overwritten", updated.DealerRegistrationId == null);

		// Uploading a NEW report date uses DealerRegistrationId and creates 0 new IfmsDealers
		var nextDay = ImportCsv(db, "One", OneCsv("1,Tamil Nadu,Madurai,Melur,940001,Later Reg Dealer,,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),7,0,0,7,7"),
			reportDate: ReportDate.AddDays(1));
		Check.That("Subsequent report date inserts new row", nextDay.Success && nextDay.RowsInserted == 1);
		Check.Equal("No extra IfmsDealer created for registered dealer", 1, db.IfmsDealers.Count());
		var newRow = db.DptReports.Single(x => x.CreatedAt == ReportDate.AddDays(1));
		Check.Equal("New report row uses DealerRegistrationId=901", 901, newRow.DealerRegistrationId ?? 0);
		Check.That("New report row has IfmsDealerId=null", newRow.IfmsDealerId == null);
	}

	private static void LegacyNullDistrictRecovery()
	{
		using var db = CreateDb();
		var now = ReportDate;

		// Seed legacy NULL-District IfmsDealer + legacy NULL-District reports (One, Three, Five, Seven)
		var legDealer = new IfmsDealer
		{
			Id = 500,
			Name = "Legacy Null Dist Dealer",
			StateId = 1,
			DistrictId = null,
			CreatedAt = now,
			UpdatedAt = now,
			UpdatedBy = "legacy"
		};
		db.IfmsDealers.Add(legDealer);
		db.DptReports.Add(new DptReport
		{
			Id = 5001,
			StateId = 1,
			DistrictId = null,
			SubDistrictId = null,
			RetailerName = "Legacy Null Dist Dealer",
			IfmsDealerId = 500,
			IfmsId = 950001,
			CompanyId = 1,
			PlantId = 1,
			IfmsProductId = 1,
			OpeningBalance = 1,
			ClosingBalance = 1,
			CreatedAt = ReportDate,
			UpdatedAt = now,
			UpdatedBy = "legacy"
		});
		db.SalesAndReceipts.Add(new SalesAndReceipt
		{
			Id = 5002,
			StateId = 1,
			DistrictId = null,
			AgencyName = "Legacy Null Dist Dealer",
			IfmsDealerId = 500,
			IfmsId = 950001,
			CompanyId = 1,
			PlantId = 1,
			IfmsProductId = 1,
			CreatedAt = ReportDate,
			UpdatedAt = now,
			UpdatedBy = "legacy"
		});
		db.WholesalerStockAsOnTodays.Add(new WholesalerStockAsOnToday
		{
			Id = 5003,
			StateId = 1,
			DistrictId = null,
			AgencyName = "Legacy Null Dist Dealer",
			IfmsDealerId = 500,
			IfmsId = 950001,
			CompanyId = 1,
			PlantId = 1,
			IfmsProductId = 1,
			Stock = 3,
			StockDate = ReportDate,
			CreatedAt = now,
			UpdatedAt = now,
			UpdatedBy = "legacy"
		});
		db.WarehouseDistrictGlobalStockReconciliations.AddRange(
			new WarehouseDistrictGlobalStockReconciliation
			{
				Id = 5004,
				StateId = 1,
				DistrictId = null,
				WarehouseId = 1,
				PlantId = 1,
				IfmsProductId = 1,
				CreatedAt = ReportDate,
				UpdatedAt = now,
				UpdatedBy = "legacy"
			},
			new WarehouseDistrictGlobalStockReconciliation
			{
				Id = 5005,
				StateId = null,
				DistrictId = null,
				WarehouseId = null,
				PlantId = 1,
				IfmsProductId = 1,
				OpeningStockAtLocation = 10,
				CreatedAt = ReportDate,
				UpdatedAt = now,
				UpdatedBy = "legacy"
			});
		db.SaveChanges();

		var u1 = ImportCsv(db, "One", OneCsv("1,Tamil Nadu,Madurai,Melur,950001,Legacy Null Dist Dealer,,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),1,1,0,2,2"));
		var u3 = ImportCsv(db, "Three", ThreeCsv("1,SPIC,SPIC,Neem Coated Urea(45 Kg),Tamil Nadu,Madurai,950001,Private Retailer,Legacy Null Dist Dealer,4,0,0,0,0,0,0,0,0,0,0,0,4,0"));
		var u5 = ImportCsv(db, "Five", FiveCsv("1,Tamil Nadu,Madurai,950001,Legacy Null Dist Dealer,RETAILER,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),9,15-04-2026"));
		var u7 = ImportCsv(db, "Seven", SevenCsv("SPIC", "Neem Coated Urea(45 Kg)", "Tamil Nadu,Madurai,SPIC Madurai,7,0,0,0,0,0,0,0,0,7", "PLANT,,,10,0,0,0,0,0,0,0,0,10"));

		Check.That("All 4 categories update legacy NULL-District rows in-place with 0 inserts",
			u1.Success && u1.RowsInserted == 0 && u1.RowsUpdated == 1 &&
			u3.Success && u3.RowsInserted == 0 && u3.RowsUpdated == 1 &&
			u5.Success && u5.RowsInserted == 0 && u5.RowsUpdated == 1 &&
			u7.Success && u7.RowsInserted == 0 && u7.RowsUpdated == 2,
			$"u1=({u1.RowsInserted},{u1.RowsUpdated}), u3=({u3.RowsInserted},{u3.RowsUpdated}), u5=({u5.RowsInserted},{u5.RowsUpdated}), u7=({u7.RowsInserted},{u7.RowsUpdated})");

		Check.Equal("Legacy IfmsDealer still count=1 and DistrictId=10", 10, db.IfmsDealers.Single().DistrictId ?? 0);
		Check.That("DptReport backfilled DistrictId=10 & SubDistrictId=100 in-place", db.DptReports.Single().DistrictId == 10 && db.DptReports.Single().SubDistrictId == 100);
		Check.Equal("SalesAndReceipt backfilled DistrictId=10", 10, db.SalesAndReceipts.Single().DistrictId ?? 0);
		Check.Equal("WholesalerStock backfilled DistrictId=10", 10, db.WholesalerStockAsOnTodays.Single().DistrictId ?? 0);
		var w7 = db.WarehouseDistrictGlobalStockReconciliations.OrderBy(x => x.Id).ToList();
		Check.That("WarehouseRecon row updated to DistrictId=10 and PLANT row stayed StateId=null & DistrictId=null",
			w7[0].DistrictId == 10 && w7[1].StateId == null && w7[1].DistrictId == null);

		// Ambiguous multiple legacy NULL-District rows for same external ID in same scope must fail safely
		db.DptReports.AddRange(
			new DptReport { Id = 6001, StateId = 1, DistrictId = null, RetailerName = "Amb A", IfmsDealerId = 500, IfmsId = 950002, CompanyId = 1, PlantId = 1, IfmsProductId = 1, CreatedAt = ReportDate, UpdatedAt = now, UpdatedBy = "legacy" },
			new DptReport { Id = 6002, StateId = 1, DistrictId = null, RetailerName = "Amb B", IfmsDealerId = 500, IfmsId = 950002, CompanyId = 1, PlantId = 1, IfmsProductId = 1, CreatedAt = ReportDate, UpdatedAt = now, UpdatedBy = "legacy" });
		db.SaveChanges();

		var ambig = ImportCsv(db, "One", OneCsv("1,Tamil Nadu,Madurai,Melur,950002,Amb A,,Private Retailer,SPIC,SPIC,Neem Coated Urea(45 Kg),1,0,0,1,1"));
		Check.That("Ambiguous multiple legacy NULL-District rows fail safely", !ambig.Success && ambig.Message.Contains("Multiple legacy NULL-District", StringComparison.Ordinal));
	}

	private static void ConflictingPersistedMappingsRejected()
	{
		using var db = CreateDb();
		var now = ReportDate;
		db.IfmsDealers.AddRange(
			new IfmsDealer { Id = 701, Name = "Conflict One", StateId = 1, DistrictId = 10, CreatedAt = now, UpdatedAt = now, UpdatedBy = "seed" },
			new IfmsDealer { Id = 702, Name = "Conflict Two", StateId = 1, DistrictId = 10, CreatedAt = now, UpdatedAt = now, UpdatedBy = "seed" });
		db.DptReports.AddRange(
			new DptReport { Id = 7001, StateId = 1, DistrictId = 10, RetailerName = "Conflict One", IfmsDealerId = 701, IfmsId = 960001, CompanyId = 1, PlantId = 1, IfmsProductId = 1, CreatedAt = ReportDate, UpdatedAt = now, UpdatedBy = "seed" },
			new DptReport { Id = 7002, StateId = 1, DistrictId = 10, RetailerName = "Conflict Two", IfmsDealerId = 702, IfmsId = 960001, CompanyId = 1, PlantId = 1, IfmsProductId = 1, CreatedAt = ReportDate.AddDays(1), UpdatedAt = now, UpdatedBy = "seed" });
		db.SaveChanges();

		var conflict = ImportCsv(db, "Three", ThreeCsv("1,SPIC,SPIC,Neem Coated Urea(45 Kg),Tamil Nadu,Madurai,960001,Private Retailer,Conflict One,1,0,0,0,0,0,0,0,0,0,0,0,1,0"));
		Check.That("Two saved dealers for one ID still import", conflict.Success && conflict.RowsInserted == 1);
		Check.Equal("The dealer with the file's name is used", 701, db.SalesAndReceipts.Single().IfmsDealerId ?? 0);
		Check.Equal("No third dealer is created", 2, db.IfmsDealers.Count());
	}

	private static void WarehouseOrRakePoint()
	{
		using var db = CreateDb();
		var now = ReportDate;
		RakePointMaster Rake(int id, string name, string code) => new()
		{
			Id = id, Name = name, RakePointCode = code, IsActive = true,
			CreatedAt = now, UpdatedAt = now, CreatedBy = "seed", UpdatedBy = "seed"
		};
		db.RakePointMasters.AddRange(Rake(1, "Erode Rkpt", "PED"), Rake(2, "Salem - Rkpt", "PSA"), Rake(3, "Salem-Rkpt.", "PSB"));
		db.SaveChanges();
		string Row(string location, int stock) => $"Tamil Nadu,Madurai,{location},{stock},0,0,0,0,0,0,0,0,{stock}";
		ExcelBulkUploadResult Upload(params string[] rows) => ImportCsv(db, "Seven", SevenCsv("SPIC", "Neem Coated Urea(45 Kg)", rows));

		var mixed = Upload(Row("SPIC Madurai", 7), Row("Erode-Rkpt", 9));
		var saved = db.WarehouseDistrictGlobalStockReconciliations.OrderBy(x => x.ClosingStock).ToList();
		Check.That("Warehouse and rake point rows both import", mixed.Success && mixed.RowsInserted == 2);
		Check.That("Each row is linked to its own master",
			saved.Count == 2 && saved[0].WarehouseId == 1 && saved[0].RakePointId == null &&
			saved[1].WarehouseId == null && saved[1].RakePointId == 1);

		var again = Upload(Row("SPIC Madurai", 7), Row("Erode-Rkpt", 11));
		Check.That("Uploading again updates the same rows", again.Success && again.RowsInserted == 0 && again.RowsUpdated == 2);

		var ambiguous = Upload(Row("Salem Rkpt", 1));
		Check.That("A name on two rake points is rejected", !ambiguous.Success && ambiguous.Message.Contains("more than one rake point", StringComparison.Ordinal));
		// A location in neither master is an IFMS depot label ("SPIC <district>"): it is kept in
		// its own list instead of being rejected or added to the Logistics warehouse master.
		var depot = Upload(Row("SPIC Dindigul", 4));
		var depotRow = db.WarehouseDistrictGlobalStockReconciliations.SingleOrDefault(x => x.ClosingStock == 4);
		var savedDepot = db.IfmsDepots.SingleOrDefault();
		Check.That("A name in neither master imports as an IFMS depot", depot.Success && depot.RowsInserted == 1, depot.Message);
		Check.That("The IFMS depot keeps the name, state and district",
			savedDepot != null && savedDepot.Name == "SPIC Dindigul" && savedDepot.StateId == 1 && savedDepot.DistrictId == 10);
		Check.That("The row is linked to the IFMS depot only",
			depotRow != null && savedDepot != null && depotRow.IfmsDepotId == savedDepot.Id &&
			depotRow.WarehouseId == null && depotRow.RakePointId == null);
		var depotAgain = Upload(Row("spic  dindigul", 4));
		Check.That("Uploading the depot again updates the same row", depotAgain.Success && depotAgain.RowsInserted == 0 && depotAgain.RowsUpdated == 1, depotAgain.Message);
		Check.Equal("The IFMS depot is not duplicated", 1, db.IfmsDepots.Count());
		var otherStateDepot = ImportCsv(db, "Seven", SevenCsv("SPIC", "Neem Coated Urea(45 Kg)", "Andhra Pradesh,Guntur,SPIC Dindigul,3,0,0,0,0,0,0,0,0,3"));
		Check.That("The same depot name in another state is a separate IFMS depot",
			otherStateDepot.Success && db.IfmsDepots.Count() == 2 && db.IfmsDepots.Count(x => x.StateId == 2) == 1, otherStateDepot.Message);
		Check.Equal("No warehouse is created", 1, db.Warehouses.Count());
	}

	private static string EightCsv(string periodFrom, string periodTo, params string[] dataRows) =>
		",,,Company Dealer Wise Report,,,,Date : 07-12-2026\n\n" +
		$"First Pt Sale Period From :{periodFrom},First Pt Sale Period To :{periodTo},Second Pt Sale Period From :{periodFrom},Second Pt Sale Period To :{periodTo},,\n\n" +
		"SerialNumber,Company,Plant,Product,State,District,Dealer Id,Dealer Nature,Agency Name,WholeSaler OB As on 01-04-2024,COMP-WS SALE,COMP-WS SALE RCPT,RECEIVED from WS,RECEIVED from WS ACK,WS-RT SALE,WS-RT SALE RCPT,WS-WS Sale,WS-WS Sale RCPT,Total Sales By WS,Stock Transfer From WS to Retailer,Stock Transfer From WS to Retailer Ack,Balance With WS,Total Ack To WS,\n" +
		string.Join("\n", dataRows);

	private static void WholesalerStockBySalePeriod()
	{
		using var db = CreateDb();
		// The portal export wraps text cells in single quotes.
		const string first = "1','SPIC','SPIC Tuticorin','Neem Coated Urea(45 Kg)','Tamil Nadu','Madurai','880001','Private Wholsaler','Period Stock One',5.5,10,10,,,4,4,,,4,,,11.5,4,";
		const string deficit = "2','SPIC','SPIC Tuticorin','Neem Coated Urea(45 Kg)','Tamil Nadu','Erode','880002','Private Wholsaler','Period Stock Two',0.0,,,,,,,,,0.0,,,-15.075,0.0,";

		var april = ImportCsv(db, "Eight", EightCsv("01-04-2024", "30-04-2024", first, deficit), reportDate: null);
		Check.That("April file imports both rows", april.Success && april.RowsInserted == 2, april.Message);
		var saved = db.WholesalerStocks.OrderBy(x => x.IfmsId).ToList();
		Check.That("Sale period is read from the file",
			saved.Count == 2 && saved.All(x => x.PeriodFrom == new DateTime(2024, 4, 1) && x.PeriodTo == new DateTime(2024, 4, 30) &&
				x.SecondPeriodTo == new DateTime(2024, 4, 30)));
		Check.That("Columns and dealer link are stored",
			saved[0].OpeningBalance == 5.5m && saved[0].CompWsSale == 10m && saved[0].BalanceWithWs == 11.5m &&
			saved[0].IfmsId == 880001 && saved[0].IfmsDealerId.HasValue && saved[0].DistrictId == 10 && saved[0].PlantId == 2);
		Check.That("Negative Balance With WS is kept", saved[1].BalanceWithWs == -15.075m);

		var again = ImportCsv(db, "Eight", EightCsv("01-04-2024", "30-04-2024", first, deficit), reportDate: null);
		Check.That("Same period again updates, no duplicates", again.Success && again.RowsInserted == 0 && again.RowsUpdated == 2, again.Message);

		var may = ImportCsv(db, "Eight", EightCsv("01-05-2024", "31-05-2024", first), reportDate: null);
		Check.That("Another period adds its own rows", may.Success && may.RowsInserted == 1 && db.WholesalerStocks.Count() == 3, may.Message);

		Check.Equal("Sales and Receipt table untouched", 0, db.SalesAndReceipts.Count());
		Check.Equal("Wholesaler Stock As On Today table untouched", 0, db.WholesalerStockAsOnTodays.Count());

		var noPeriod = ImportCsv(db, "Eight", ThreeCsv("1,SPIC,SPIC,Neem Coated Urea(45 Kg),Tamil Nadu,Madurai,880003,Private Wholsaler,No Period,1,0,0,0,0,0,0,0,0,0,0,0,1,0"), reportDate: null);
		Check.That("A file without the sale period line is rejected",
			!noPeriod.Success && noPeriod.Message.Contains("sale period", StringComparison.OrdinalIgnoreCase), noPeriod.Message);
		Check.Equal("Rejected file writes nothing", 3, db.WholesalerStocks.Count());

		// One registered dealer listed under two Dealer Ids is two report lines.
		db.DealerRegistrations.Add(NewReg(301, "Twin Code Agro", 1, 10, d => { d.WholesalemFMSCode = "880010"; d.RetailmFMSCode = "880011"; }));
		db.SaveChanges();
		const string twinA = "1','SPIC','SPIC Tuticorin','Neem Coated Urea(45 Kg)','Tamil Nadu','Madurai','880010','Private Wholsaler','Twin Code Agro',1,,,,,,,,,0,,,1,0,";
		const string twinB = "2','SPIC','SPIC Tuticorin','Neem Coated Urea(45 Kg)','Tamil Nadu','Madurai','880011','Private Wholsaler','Twin Code Agro',2,,,,,,,,,0,,,2,0,";
		var twins = ImportCsv(db, "Eight", EightCsv("01-06-2024", "30-06-2024", twinA, twinB), reportDate: null);
		Check.That("Two Dealer Ids of one registered dealer both import", twins.Success && twins.RowsInserted == 2, twins.Message);
		var twinsAgain = ImportCsv(db, "Eight", EightCsv("01-06-2024", "30-06-2024", twinA, twinB), reportDate: null);
		Check.That("and re-upload updates both", twinsAgain.Success && twinsAgain.RowsInserted == 0 && twinsAgain.RowsUpdated == 2, twinsAgain.Message);

		// A Dealer Id seen in one period keeps its IFMS dealer when another Dealer Id
		// with the same name and place shows up first in the next period.
		const string sameNameA = "1','SPIC','SPIC Tuticorin','Neem Coated Urea(45 Kg)','Tamil Nadu','Erode','880020','Private Wholsaler','Main Store Erode',1,,,,,,,,,0,,,1,0,";
		const string sameNameB = "1','SPIC','SPIC Tuticorin','Neem Coated Urea(45 Kg)','Tamil Nadu','Erode','880021','Private Wholsaler','Main Store Erode',1,,,,,,,,,0,,,1,0,";
		ImportCsv(db, "Eight", EightCsv("01-07-2024", "31-07-2024", sameNameA), reportDate: null);
		var next = ImportCsv(db, "Eight", EightCsv("01-08-2024", "31-08-2024", sameNameB, sameNameA.Replace("1','SPIC", "2','SPIC")), reportDate: null);
		var dealerA = db.WholesalerStocks.Where(x => x.IfmsId == 880020).Select(x => x.IfmsDealerId).Distinct().ToList();
		var dealerB = db.WholesalerStocks.Where(x => x.IfmsId == 880021).Select(x => x.IfmsDealerId).Distinct().ToList();
		Check.That("Same-name dealers keep separate IFMS dealers across periods",
			next.Success && dealerA.Count == 1 && dealerB.Count == 1 && dealerA[0] != dealerB[0],
			$"{next.Message} A=[{string.Join(",", dealerA)}] B=[{string.Join(",", dealerB)}]");
	}

	private static void Step(string name, Action action)
	{
		Console.WriteLine($"  Case: {name}");
		action();
	}
}
