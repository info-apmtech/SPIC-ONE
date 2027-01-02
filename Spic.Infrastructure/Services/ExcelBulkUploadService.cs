using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Spic.Infrastructure.Data;
using Spic.Infrastructure.Services.MasterData;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;
using SPIC.Core.Interfaces;
using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Spic.Infrastructure.Services
{
	public class ExcelBulkUploadService : IExcelBulkUploadService
	{
		private const int MaxDataRows = 100_000;
		private const int MaxColumns = 100;
		private const int MaxCellCharacters = 4_000;
		private const decimal QuantityTolerance = 0.001m;

		private readonly AppDbContext _db;
		private readonly ILogger<ExcelBulkUploadService> _logger;

		// Dealer names come from external Excel/CSV files. These values must never
		// create IFMS masters such as "0", "00", "000", "NA" or punctuation-only names.
		private static readonly HashSet<string> InvalidDealerNameTokens =
			new(StringComparer.OrdinalIgnoreCase)
			{
				"0", "00", "000", "0000",
				"NA", "N/A", "NONE", "NULL", "NIL",
				"NOT AVAILABLE", "UNKNOWN", "-", "--", "."
			};

		private static readonly char[] DealerNameEdgeCharacters =
			".,;:-_/\\|\"'`~*#".ToCharArray();

		private static readonly HashSet<string> InvalidProductNameTokens =
			new(StringComparer.OrdinalIgnoreCase)
			{
				"0", "00", "000", "NA", "N/A", "NONE", "NULL", "NIL",
				"NOT AVAILABLE", "UNKNOWN", "-", "--", "."
			};

		public ExcelBulkUploadService(AppDbContext db, ILogger<ExcelBulkUploadService> logger)
		{
			_db = db;
			_logger = logger;
		}

		public async Task<ExcelBulkUploadResult> ImportAsync(
			Stream fileStream,
			string currentUserId,
			string fileExtension,
			string categoryId,
			string fileName,
			DateTime? reportDate,
			CancellationToken cancellationToken = default)
		{
			if (fileStream is null || !fileStream.CanRead)
				return Failed("The uploaded file stream is not readable.");

			categoryId = (categoryId ?? string.Empty).Trim();
			fileExtension = (fileExtension ?? string.Empty).Trim().ToLowerInvariant();
			currentUserId = string.IsNullOrWhiteSpace(currentUserId) ? "System" : currentUserId.Trim();
			fileName = Path.GetFileName(string.IsNullOrWhiteSpace(fileName) ? "upload" + fileExtension : fileName);

			if (!SupportedCategories.Contains(categoryId))
				return Failed($"Unsupported upload category '{categoryId}'.");

			if (fileExtension != ".xlsx" && fileExtension != ".csv")
				return Failed("Only .xlsx and .csv files are supported. Legacy .xls is not supported by ClosedXML.");

			if (RequiresReportDate(categoryId) && !reportDate.HasValue)
				return Failed("Report Date is required for this upload category.");

			var now = DateTime.UtcNow;
			var reportDateUtc = reportDate.HasValue ? ToUtcDate(reportDate.Value) : (DateTime?)null;
			var records = new List<Dictionary<string, string>>();

			var requiredCols = categoryId == "One"
				? new[]
				{
					"statename", "districtname", "retailerid", "retailername",
					"product", "openingbalance", "receivedquantity", "soldquantity",
					"availabilty", "closingbalance"
				}
				: categoryId == "Two"
				? new[]
				{
					"transactionid", "invoiceno", "invoicedate", "dealername", "state",
					"district", "companyproduct", "unit", "quantity", "quantity(mt)",
					"receivedquantity", "status", "entrydate"
				}
				: categoryId is "Three" or "Eight"
				? new[]
				{
					"company", "plant", "product", "state", "district", "agencyname",
					"wholesalerob", "comp-wssale", "comp-wssalercpt", "receivedfromws",
					"receivedfromwsack", "ws-rtsale", "ws-rtsalercpt", "ws-wssale",
					"ws-wssalercpt", "totalsalesbyws", "stocktransferfromwstoretailer",
					"stocktransferfromwstoretailerack", "balancewithws", "totalacktows"
				}
				: categoryId == "Four"
				? new[]
				{
					"transactionid", "invoiceno", "invoicedate", "marketer", "wholesalerid",
					"wholesaleragencyname", "state", "sellerdistrict", "buyerdistrict",
					"dealerid", "dealertype", "agencyname", "companyproduct", "unit",
					"quantity", "quantity(mt)", "receivedquantity(mt)", "status", "txntype",
					"entrydate"
				}
				: categoryId == "Six"
				? new[] { "state", "openingstock", "openinggit", "production/imports", "receipt", "dispatches", "sales", "salesreturn", "stockadjustment", "closinggit", "closingstock" }
				: categoryId == "Seven"
				? new[] { "state", "district", "warehouse/location", "openingstock(atlocation)", "openingstock(git)", "imports/production", "receipt", "dispatches", "sales", "salesreturn", "stockadjustment", "closinggit", "closingstock" }
				: new[]
				{
					"state", "district", "dealerid", "agencyname", "dealertype",
					"dealershipnature", "company", "plant", "product", "stock", "stockdate"
				};

			bool IsHeaderRow(List<string> rowValues)
			{
				if (categoryId == "One") return rowValues.Contains("statename") && rowValues.Contains("retailerid");
				if (categoryId == "Two") return rowValues.Contains("transactionid") && rowValues.Contains("dealername");
				if (categoryId is "Three" or "Eight")
				{
					return rowValues.Contains("company") &&
						rowValues.Contains("plant") &&
						rowValues.Contains("product") &&
						rowValues.Contains("agencyname");
				}
				if (categoryId == "Four") return rowValues.Contains("transactionid") && rowValues.Contains("marketer");
				if (categoryId == "Six") return rowValues.Contains("state") && rowValues.Contains("openingstock");
				if (categoryId == "Seven") return rowValues.Contains("state") && rowValues.Contains("district") && rowValues.Contains("warehouse/location");
				return rowValues.Contains("state") && rowValues.Contains("dealerid");
			}

			string globalPlantStr = null;
			string globalProductStr = null;
			// Category Eight (Company Dealer Wise Report) prints its sale periods above the
			// header row, e.g. "First Pt Sale Period From :01-04-2024".
			DateTime? firstPeriodFrom = null, firstPeriodTo = null;
			DateTime? secondPeriodFrom = null, secondPeriodTo = null;
			void ExtractSalePeriod(string cellText)
			{
				var separator = cellText.IndexOf(':');
				if (separator <= 0)
					return;

				var label = new string(cellText[..separator].Where(char.IsLetterOrDigit).ToArray())
					.ToLowerInvariant();
				if (label is not ("firstptsaleperiodfrom" or "firstptsaleperiodto" or
					"secondptsaleperiodfrom" or "secondptsaleperiodto"))
				{
					return;
				}

				var value = ToUtcDate(ParseDate(cellText[(separator + 1)..], 0, cellText[..separator].Trim()));
				if (label == "firstptsaleperiodfrom") firstPeriodFrom ??= value;
				else if (label == "firstptsaleperiodto") firstPeriodTo ??= value;
				else if (label == "secondptsaleperiodfrom") secondPeriodFrom ??= value;
				else secondPeriodTo ??= value;
			}

			void ExtractCategoryTitle(string cellText)
			{
				if (categoryId == "Eight" && !string.IsNullOrWhiteSpace(cellText))
					ExtractSalePeriod(cellText);

				if (!string.IsNullOrWhiteSpace(cellText))
				{
					if ((categoryId == "Six" && cellText.StartsWith("State-Wise Global Stock Reconciliation", StringComparison.OrdinalIgnoreCase)) ||
						(categoryId == "Seven" && cellText.StartsWith("District-Wise Details Global Stock Reconciliation", StringComparison.OrdinalIgnoreCase)))
					{
						var parts = cellText.Split(new[] { " for " }, StringSplitOptions.RemoveEmptyEntries);
						if (parts.Length >= 3)
						{
							globalPlantStr = parts[1].Trim();
							if (globalPlantStr.Equals("GFL", StringComparison.OrdinalIgnoreCase))
							{
								globalPlantStr = "Green Star";
							}
							globalProductStr = parts[2].Trim();
						}
					}
				}
			}

			void EnsureCellWithinLimits(string value, int rowNumber, string columnName)
			{
				if (value.Length <= MaxCellCharacters)
					return;

				throw new UploadValidationException(
					$"Row {rowNumber}: Column '{columnName}' exceeds the {MaxCellCharacters}-character limit.");
			}

			void AddRecord(Dictionary<string, string> record, int rowNumber)
			{
				if (records.Count >= MaxDataRows)
				{
					throw new UploadValidationException(
						$"Row {rowNumber}: The file exceeds the maximum of {MaxDataRows:N0} data rows. " +
						"Split it into smaller files.");
				}

				records.Add(record);
			}

			try
			{
				if (fileExtension == ".csv")
				{
					using var reader = new StreamReader(fileStream);
					using var csv = new CsvHelper.CsvReader(reader, new CsvHelper.Configuration.CsvConfiguration(System.Globalization.CultureInfo.InvariantCulture) { HasHeaderRecord = false });

					var headerMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
					bool headerFound = false;
					int sourceRowNumber = 0;

					while (csv.Read())
					{
						sourceRowNumber++;
						cancellationToken.ThrowIfCancellationRequested();
						if (!headerFound)
						{
							var rowValues = new List<string>();
							for (int i = 0; csv.TryGetField<string>(i, out var field); i++)
							{
								if (i >= MaxColumns)
								{
									throw new UploadValidationException(
										$"Row {sourceRowNumber}: The file exceeds the maximum of {MaxColumns} columns.");
								}

								var text = field?.Trim() ?? "";
								EnsureCellWithinLimits(text, sourceRowNumber, $"Column {i + 1}");
								ExtractCategoryTitle(text);
								rowValues.Add(text.Trim('\uFEFF', '\u200B', ' ', '"').Replace(" ", "").ToLowerInvariant());
							}

							if (IsHeaderRow(rowValues))
							{
								headerFound = true;
								for (int i = 0; i < rowValues.Count; i++)
								{
									var h = rowValues[i];
									if (categoryId is "Three" or "Eight" && h.StartsWith("wholesalerob")) h = "wholesalerob";
									if (!string.IsNullOrEmpty(h) && !headerMap.ContainsKey(h))
										headerMap[h] = i;
								}
							}
							continue;
						}

						// Files joined from several exports repeat the header line: skip it.
						var cells = new List<string>();
						for (int i = 0; i < MaxColumns && csv.TryGetField<string>(i, out var cell); i++)
							cells.Add((cell ?? string.Empty).Trim('\uFEFF', '\u200B', ' ', '"').Replace(" ", "").ToLowerInvariant());
						if (IsHeaderRow(cells))
							continue;

						var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
						{
							["__rownumber"] = sourceRowNumber.ToString(CultureInfo.InvariantCulture)
						};
						foreach (var kvp in headerMap)
						{
							var value = csv.TryGetField<string>(kvp.Value, out var fieldValue)
								? fieldValue?.Trim() ?? string.Empty
								: string.Empty;
							EnsureCellWithinLimits(value, sourceRowNumber, kvp.Key);
							dict[kvp.Key] = value;
						}

						if (dict.Any(x =>
							!x.Key.StartsWith("__", StringComparison.Ordinal) &&
							!string.IsNullOrWhiteSpace(x.Value)))
						{
							AddRecord(dict, sourceRowNumber);
						}
					}
				}
				else
				{
					using var workbook = new XLWorkbook(fileStream);
					var ws = workbook.Worksheets.First();
					var lastUsedColumn = ws.LastColumnUsed()?.ColumnNumber() ?? 0;
					if (lastUsedColumn > MaxColumns)
					{
						throw new UploadValidationException(
							$"The worksheet exceeds the maximum of {MaxColumns} columns.");
					}

					var headerMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
					int headerRowIndex = -1;

					var rows = ws.RowsUsed().Take(50).ToList();
					foreach (var row in rows)
					{
						var rowValues = new List<string>();
						int lastCol = row.LastCellUsed()?.Address.ColumnNumber ?? 0;
						for (int c = 1; c <= lastCol; c++)
						{
							var text = row.Cell(c).GetString().Trim();
							EnsureCellWithinLimits(text, row.RowNumber(), $"Column {c}");
							ExtractCategoryTitle(text);
							rowValues.Add(text.Trim('\uFEFF', '\u200B', ' ', '"').Replace(" ", "").ToLowerInvariant());
						}

						if (IsHeaderRow(rowValues))
						{
							headerRowIndex = row.RowNumber();
							for (int c = 1; c <= lastCol; c++)
							{
								var h = rowValues[c - 1];
								if (categoryId is "Three" or "Eight" && h.StartsWith("wholesalerob")) h = "wholesalerob";
								if (!string.IsNullOrEmpty(h) && !headerMap.ContainsKey(h))
									headerMap[h] = c;
							}
							break;
						}
					}

					if (headerRowIndex != -1)
					{
						var dataRows = ws.RowsUsed().Where(r => r.RowNumber() > headerRowIndex);
						foreach (var row in dataRows)
						{
							cancellationToken.ThrowIfCancellationRequested();
							var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
							{
								["__rownumber"] = row.RowNumber().ToString(CultureInfo.InvariantCulture)
							};
							foreach (var kvp in headerMap)
							{
								var value = row.Cell(kvp.Value).GetString().Trim();
								EnsureCellWithinLimits(value, row.RowNumber(), kvp.Key);
								dict[kvp.Key] = value;
							}

							if (dict.Any(x =>
								!x.Key.StartsWith("__", StringComparison.Ordinal) &&
								!string.IsNullOrWhiteSpace(x.Value)))
							{
								AddRecord(dict, row.RowNumber());
							}
						}
					}
				}
			}
			catch (OperationCanceledException)
			{
				throw;
			}
			catch (Exception ex)
			{
				if (ex is UploadValidationException)
					return Failed(ex.Message);

				var errorReference = CreateErrorReference();
				_logger.LogError(
					ex,
					"Failed to parse bulk upload category {CategoryId} file {FileName}. Reference {ErrorReference}",
					categoryId,
					fileName,
					errorReference);

				return Failed(
					$"The file could not be read. Verify that it is a valid {fileExtension} file and try again. " +
					$"Reference: {errorReference}.");
			}

			if (records.Count == 0)
			{
				return Failed("No data rows found. Please ensure the file contains valid headers and data.");
			}

			foreach (var rc in requiredCols)
			{
				if (!records[0].ContainsKey(rc))
				{
					var foundHeaders = string.Join(", ", records[0].Keys);
					return Failed($"Missing required column: {rc}. Found headers: {foundHeaders}");
				}
			}

			if (categoryId == "Eight")
			{
				if (!firstPeriodFrom.HasValue || !firstPeriodTo.HasValue)
				{
					return Failed(
						"The sale period could not be read from the report. The file must keep the line " +
						"'First Pt Sale Period From :dd-MM-yyyy, First Pt Sale Period To :dd-MM-yyyy' above the column headers.");
				}

				if (firstPeriodTo.Value < firstPeriodFrom.Value)
					return Failed("First Pt Sale Period To cannot be before First Pt Sale Period From.");
			}

			if (categoryId is "Six" or "Seven")
			{
				if (string.IsNullOrWhiteSpace(globalPlantStr) ||
					string.IsNullOrWhiteSpace(globalProductStr))
				{
					return Failed(
						"Plant and Product could not be read from the reconciliation report title. " +
						"Use the approved template title: '<Report Name> for <Plant> for <Product>'.");
				}
			}

			// Strips only leading/trailing single quotes (straight ' and smart ' ')
			// so Excel text-prefixed numbers like '3326401039 or '3326401039' become
			// clean values, while inner apostrophes (e.g. O'Brien) stay intact.
			static string CleanCell(string value)
			{
				if (string.IsNullOrEmpty(value))
					return string.Empty;

				return value.Trim().Trim('\'', '\u2018', '\u2019').Trim();
			}

			string GetCell(Dictionary<string, string> rowDict, string key) =>
				rowDict.TryGetValue(key, out var val) ? CleanCell(val) : string.Empty;

			string GetFirstCell(Dictionary<string, string> rowDict, params string[] keys)
			{
				foreach (var key in keys)
				{
					var value = GetCell(rowDict, key);
					if (!string.IsNullOrWhiteSpace(value))
						return value;
				}

				return string.Empty;
			}

			static bool IsNullToken(string? value)
			{
				if (string.IsNullOrWhiteSpace(value))
					return true;

				var normalized = value.Trim();
				return normalized.Equals("NA", StringComparison.OrdinalIgnoreCase) ||
					normalized.Equals("N/A", StringComparison.OrdinalIgnoreCase) ||
					normalized.Equals("NULL", StringComparison.OrdinalIgnoreCase) ||
					normalized.Equals("NONE", StringComparison.OrdinalIgnoreCase) ||
					normalized == "-";
			}

			string OptionalText(Dictionary<string, string> rowDict, string key)
			{
				var value = GetCell(rowDict, key);
				return IsNullToken(value) ? string.Empty : value;
			}

			string? ParseOptionalMobile(
				Dictionary<string, string> rowDict,
				int rowNumber,
				params string[] keys)
			{
				var raw = GetFirstCell(rowDict, keys);
				if (string.IsNullOrWhiteSpace(raw))
					return null;

				var trimmed = raw.Trim();
				if (IsNullToken(trimmed) || trimmed == "0")
					return null;

				// Handles Excel scientific notation such as 9.87654321E+09.
				if ((trimmed.Contains('E') || trimmed.Contains('e')) &&
					double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var scientific))
				{
					trimmed = Math.Round(scientific, 0, MidpointRounding.AwayFromZero)
						.ToString("0", CultureInfo.InvariantCulture);
				}

				var digits = new string(trimmed.Where(char.IsDigit).ToArray());
				if (digits.Length == 12 && digits.StartsWith("91", StringComparison.Ordinal))
					digits = digits[2..];
				else if (digits.Length == 11 && digits.StartsWith("0", StringComparison.Ordinal))
					digits = digits[1..];

				if (digits.Length is < 10 or > 15)
				{
					throw new UploadValidationException(
						$"Row {rowNumber}: Invalid mobile number '{raw}'. Expected 10 to 15 digits.");
				}

				return digits;
			}

			decimal ParseDecimal(Dictionary<string, string> rowDict, string key, int rowNumber)
			{
				var raw = GetCell(rowDict, key);
				if (string.IsNullOrWhiteSpace(raw)) return 0m;

				var normalized = raw.Replace(",", string.Empty).Trim();
				if (decimal.TryParse(normalized, NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var value))
					return value;

				throw new UploadValidationException($"Row {rowNumber}: Invalid numeric value '{raw}' in column '{key}'.");
			}

			// Raw dealer/wholesaler/retailer id as typed in the Excel sheet itself - distinct
			// from IfmsDealerId/IfmsWholesalerId, which hold the matched IfmsDealer master's
			// surrogate key, not the literal Excel value.
			int? ParseOptionalExternalId(string? raw)
			{
				if (string.IsNullOrWhiteSpace(raw)) return null;
				var normalized = raw.Replace(",", string.Empty).Trim();
				return int.TryParse(normalized, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
					? value
					: null;
			}

			void EnsureNonNegative(decimal value, int rowNumber, string columnName)
			{
				if (value >= 0m)
					return;

				throw new UploadValidationException(
					$"Row {rowNumber}: Column '{columnName}' cannot contain a negative value ({value}).");
			}

			void EnsureAlmostEqual(
				decimal actual,
				decimal expected,
				int rowNumber,
				string rule)
			{
				if (Math.Abs(actual - expected) <= QuantityTolerance)
					return;

				throw new UploadValidationException(
					$"Row {rowNumber}: {rule}. Expected {expected:0.###}, found {actual:0.###}.");
			}

			void ValidateUnitConversion(
				string unit,
				decimal quantity,
				decimal quantityMt,
				int rowNumber)
			{
				var normalizedUnit = NormalizeKey(unit).Replace(" ", string.Empty);
				if (normalizedUnit is "mt" or "metricton" or "metrictonne")
				{
					EnsureAlmostEqual(
						quantityMt,
						quantity,
						rowNumber,
						"Quantity (MT) must equal Quantity when Unit is MT");
				}
				else if (normalizedUnit.Contains("50kg", StringComparison.Ordinal))
				{
					EnsureAlmostEqual(
						quantityMt,
						quantity * 0.05m,
						rowNumber,
						"Quantity (MT) must equal Quantity × 0.05 for a 50 Kg unit");
				}
			}

			void ValidateEntryDate(
				DateTime? invoiceDate,
				DateTime? entryDate,
				int rowNumber)
			{
				if (invoiceDate.HasValue && entryDate.HasValue &&
					entryDate.Value.Date < invoiceDate.Value.Date)
				{
					throw new UploadValidationException(
						$"Row {rowNumber}: Entry Date cannot be before Invoice Date.");
				}
			}

			int? GetPreloadedMasterId(
				IReadOnlyDictionary<string, int> lookup,
				string? value,
				int rowNumber,
				string masterName)
			{
				if (string.IsNullOrWhiteSpace(value))
					return null;

				var key = NormalizeKey(value);
				if (lookup.TryGetValue(key, out var id))
					return id;

				throw new InvalidOperationException(
					$"Row {rowNumber}: {masterName} '{value}' was not resolved during master preload.");
			}

			DateTime? ParseOptionalDate(Dictionary<string, string> rowDict, string key, int rowNumber)
			{
				var raw = GetCell(rowDict, key);
				if (IsNullToken(raw)) return null;
				return ParseDate(raw, rowNumber, key);
			}

			DateTime ParseRequiredDate(Dictionary<string, string> rowDict, string key, int rowNumber)
			{
				var raw = GetCell(rowDict, key);
				if (IsNullToken(raw))
					throw new UploadValidationException($"Row {rowNumber}: Column '{key}' is required.");
				return ParseDate(raw, rowNumber, key);
			}

			await using var transaction = await _db.Database.BeginTransactionAsync(
				IsolationLevel.Serializable,
				cancellationToken);
			try
			{
				var result = new ExcelBulkUploadResult
				{
					Success = true,
					Message = "Upload completed successfully.",
					FileName = fileName,
					CategoryId = categoryId,
					ReportDate = reportDateUtc,
					TotalRows = records.Count
				};

				var ifmsDealerMobileUpdatedIds = new HashSet<int>();
				var uploadedMobileByDealerLocation =
					new Dictionary<string, string>(StringComparer.Ordinal);
				var warningKeys = new HashSet<string>(StringComparer.Ordinal);

				void AddWarningOnce(string warningKey, string message)
				{
					if (!warningKeys.Add(warningKey))
						return;

					if (result.Warnings.Count < 100)
					{
						result.Warnings.Add(message);
					}
					else if (warningKeys.Add("warnings:truncated"))
					{
						result.Warnings.Add("Additional warnings were omitted after the first 100 entries.");
					}
				}

				void TrackUploadedMobile(
					string dealerLookupKey,
					string displayDealerName,
					string? mobileNo,
					int rowNumber)
				{
					if (string.IsNullOrWhiteSpace(mobileNo))
						return;

					if (uploadedMobileByDealerLocation.TryGetValue(
						dealerLookupKey,
						out var firstMobile))
					{
						if (!string.Equals(firstMobile, mobileNo, StringComparison.Ordinal))
						{
							AddWarningOnce(
								"mobile:file:" + dealerLookupKey,
								$"Row {rowNumber}: Dealer '{displayDealerName}' has multiple mobile numbers " +
								$"('{firstMobile}', '{mobileNo}') in the file. The first valid number was retained for the IFMS master.");
						}
						return;
					}

					uploadedMobileByDealerLocation[dealerLookupKey] = mobileNo;
				}

				void ApplyIfmsDealerMobile(
					IfmsDealer dealer,
					string dealerLookupKey,
					string displayDealerName,
					string? mobileNo,
					int rowNumber)
				{
					// Transaction/report files must never erase or silently replace a verified master mobile.
					if (string.IsNullOrWhiteSpace(mobileNo))
						return;

					var existingMobile = dealer.MobileNo?.Trim();
					if (string.Equals(existingMobile, mobileNo, StringComparison.Ordinal))
						return;

					if (!string.IsNullOrWhiteSpace(existingMobile))
					{
						AddWarningOnce(
							"mobile:db:" + dealerLookupKey,
							$"Row {rowNumber}: IFMS dealer '{displayDealerName}' already has mobile '{existingMobile}', " +
							$"so uploaded mobile '{mobileNo}' was not used to overwrite the master.");
						return;
					}

					dealer.MobileNo = mobileNo;
					dealer.UpdatedAt = now;
					dealer.UpdatedBy = currentUserId;

					if (dealer.Id > 0 && ifmsDealerMobileUpdatedIds.Add(dealer.Id))
						result.IfmsDealerMobileNumbersUpdated++;
				}

				// NOTE: build every lookup with GroupBy(...).First() rather than
				// ToDictionaryAsync(keySelector). If the master tables already contain
				// two rows whose names normalize to the same key (e.g. "Puducherry" and
				// "Puducherry ", or a genuine duplicate), ToDictionaryAsync throws
				// "An item with the same key has already been added". Grouping keeps the
				// first matching row instead of crashing.
				var stateDict = (await _db.States
						.Where(s => s.StateName != null)
						.Select(s => new { s.Id, s.StateName })
						.ToListAsync(cancellationToken))
					.GroupBy(s => NormalizeKey(s.StateName))
					.ToDictionary(g => g.Key, g => g.First().Id);

				var districtRows = await _db.Districts
					.Where(d => d.DistrictName != null)
					.Select(d => new { d.Id, d.DistrictName, d.StateId })
					.ToListAsync(cancellationToken);
				var districtNameById = districtRows.ToDictionary(d => d.Id, d => d.DistrictName);
				var districtDict = districtRows
					.GroupBy(d => $"{NormalizeKey(d.DistrictName)}_{d.StateId}")
					.ToDictionary(g => g.Key, g => g.First().Id);

				var subDistrictRows = await _db.SubDistricts
					.Where(sd => sd.SubDistrictName != null)
					.Select(sd => new { sd.Id, sd.SubDistrictName, sd.DistrictId })
					.ToListAsync(cancellationToken);
				var subDistrictDict = subDistrictRows
					.GroupBy(sd => $"{NormalizeKey(sd.SubDistrictName)}_{sd.DistrictId}")
					.ToDictionary(g => g.Key, g => g.First().Id);

				// Districts are reorganised over time, so a file may list a sub-district under a
				// district the master still holds under its former parent. Such a name is taken
				// from the same state when exactly one sub-district carries it there.
				var districtStateById = districtRows.ToDictionary(d => d.Id, d => d.StateId);
				var subDistrictByState = subDistrictRows
					.Where(sd => districtStateById.ContainsKey(sd.DistrictId))
					.GroupBy(sd => $"{NormalizeKey(sd.SubDistrictName)}_{districtStateById[sd.DistrictId]}")
					.ToDictionary(g => g.Key, g => g.Select(sd => sd.Id).Distinct().ToList());

				var rawRegDealers = await _db.DealerRegistrations
					.Where(d => d.FirmName != null)
					.Select(d => new
					{
						d.Id,
						d.FirmName,
						d.StateId,
						d.DistrictId,
						d.DealerCode,
						d.SPICCode,
						d.GreenStarCode,
						d.TnCode,
						d.NCode,
						d.WholesalemFMSCode,
						d.RetailmFMSCode
					})
					.ToListAsync(cancellationToken);

				/*
				 * Excel Dealer/Retailer ID is not saved in IfmsDealer because the
				 * existing entity must remain unchanged. It is still used to resolve
				 * an existing DealerRegistration through its available code columns.
				 */
				var registrationIdsByExternalKey =
					new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);

				void AddRegistrationExternalId(string? rawExternalId, int registrationId)
				{
					foreach (var externalKey in ExternalDealerIdKeys(rawExternalId))
					{
						if (!registrationIdsByExternalKey.TryGetValue(externalKey, out var ids))
						{
							ids = new HashSet<int>();
							registrationIdsByExternalKey[externalKey] = ids;
						}

						ids.Add(registrationId);
					}
				}

				foreach (var registeredDealer in rawRegDealers)
				{
					AddRegistrationExternalId(registeredDealer.DealerCode, registeredDealer.Id);
					AddRegistrationExternalId(registeredDealer.SPICCode, registeredDealer.Id);
					AddRegistrationExternalId(registeredDealer.GreenStarCode, registeredDealer.Id);
					AddRegistrationExternalId(registeredDealer.TnCode, registeredDealer.Id);
					AddRegistrationExternalId(registeredDealer.NCode, registeredDealer.Id);
					AddRegistrationExternalId(registeredDealer.WholesalemFMSCode, registeredDealer.Id);
					AddRegistrationExternalId(registeredDealer.RetailmFMSCode, registeredDealer.Id);
				}

				var dealerRegByLocation = rawRegDealers
					.GroupBy(d => DealerLocationKey(d.FirmName, d.StateId, d.DistrictId), StringComparer.Ordinal)
					.ToDictionary(g => g.Key, g => g.OrderBy(x => x.Id).ToList(), StringComparer.Ordinal);

				var dealerRegByNameState = rawRegDealers
					.GroupBy(d => DealerNameStateKey(d.FirmName, d.StateId), StringComparer.Ordinal)
					.ToDictionary(g => g.Key, g => g.OrderBy(x => x.Id).ToList(), StringComparer.Ordinal);

				var rawIfmsDealers = await _db.IfmsDealers
					.Where(d => d.Name != null)
					.ToListAsync(cancellationToken);

				var ifmsDealerById = rawIfmsDealers.ToDictionary(d => d.Id);

				var ifmsDealerByLocation = rawIfmsDealers
					.GroupBy(d => DealerLocationKey(d.Name, d.StateId, d.DistrictId), StringComparer.Ordinal)
					.ToDictionary(
						g => g.Key,
						g => g.OrderByDescending(x => x.UpdatedAt)
							.ThenByDescending(x => x.Id)
							.ToList(),
						StringComparer.Ordinal);

				var ifmsDealerByNameState = rawIfmsDealers
					.GroupBy(d => DealerNameStateKey(d.Name, d.StateId), StringComparer.Ordinal)
					.ToDictionary(
						g => g.Key,
						g => g.OrderByDescending(x => x.UpdatedAt)
							.ThenByDescending(x => x.Id)
							.ToList(),
						StringComparer.Ordinal);

				var ifmsDealerByComposite = rawIfmsDealers
					.GroupBy(
						d => IfmsDealerCompositeKey(
							d.Name,
							d.StateId,
							d.DistrictId,
							d.MobileNo,
							d.DealerTypeId,
							d.DealershipNatureId),
						StringComparer.Ordinal)
					.ToDictionary(
						g => g.Key,
						g => g.OrderBy(x => x.Id).ToList(),
						StringComparer.Ordinal);

				/*
				 * Since IfmsDealer has no external-ID column, these maps hold:
				 * 1) in-file external key -> IfmsDealer (scoped by StateId + DistrictId),
				 * 2) persisted (ExternalId, StateId, DistrictId) -> IfmsDealerId affinity
				 *    collected read-only from report tables for IDs in this upload, and
				 * 3) IfmsDealer.Id -> verified persisted ExternalIds (prevents assigning
				 *    another external dealer's existing IfmsDealer row by name alone).
				 */
				var ifmsDealerByUploadedExternalKey =
					new Dictionary<string, IfmsDealer>(StringComparer.Ordinal);
				var claimedIfmsDealers =
					new Dictionary<IfmsDealer, string>(ReferenceComparer<IfmsDealer>.Instance);
				var persistedDealerIdsByExternalScope =
					new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
				var persistedLegacyDealerIdsByExternalScope =
					new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
				var persistedExternalKeysByDealerId =
					new Dictionary<int, HashSet<string>>();

				static bool SameIfmsDealer(IfmsDealer left, IfmsDealer right) =>
					ReferenceEquals(left, right) ||
					(left.Id > 0 && right.Id > 0 && left.Id == right.Id);

				void AddIfmsToIndexes(IfmsDealer dealer)
				{
					var locationKey = DealerLocationKey(
						dealer.Name,
						dealer.StateId,
						dealer.DistrictId);

					if (!ifmsDealerByLocation.TryGetValue(locationKey, out var locationRows))
					{
						locationRows = new List<IfmsDealer>();
						ifmsDealerByLocation[locationKey] = locationRows;
					}
					if (!locationRows.Any(x => SameIfmsDealer(x, dealer)))
						locationRows.Add(dealer);

					var nameStateKey = DealerNameStateKey(dealer.Name, dealer.StateId);
					if (!ifmsDealerByNameState.TryGetValue(nameStateKey, out var stateRows))
					{
						stateRows = new List<IfmsDealer>();
						ifmsDealerByNameState[nameStateKey] = stateRows;
					}
					if (!stateRows.Any(x => SameIfmsDealer(x, dealer)))
						stateRows.Add(dealer);

					var compositeKey = IfmsDealerCompositeKey(
						dealer.Name,
						dealer.StateId,
						dealer.DistrictId,
						dealer.MobileNo,
						dealer.DealerTypeId,
						dealer.DealershipNatureId);

					if (!ifmsDealerByComposite.TryGetValue(compositeKey, out var compositeRows))
					{
						compositeRows = new List<IfmsDealer>();
						ifmsDealerByComposite[compositeKey] = compositeRows;
					}
					if (!compositeRows.Any(x => SameIfmsDealer(x, dealer)))
						compositeRows.Add(dealer);
				}

				(int? RegistrationId, IfmsDealer? IfmsDealer) ResolveDealer(
					string? externalDealerId,
					string? dealerName,
					int? dealerStateId,
					int? dealerDistrictId,
					int? dealerTypeId,
					int? dealerNatureId,
					string? mobileNo,
					int rowNumber,
					string roleName)
				{
					var cleanedDealerName = CleanDealerName(dealerName);
					var externalKeys = ExternalDealerIdKeys(externalDealerId);
					var primaryExternalKey = externalKeys.FirstOrDefault() ?? string.Empty;

					if (string.IsNullOrWhiteSpace(cleanedDealerName) && externalKeys.Count == 0)
						return (null, null);

					var displayDealerName = cleanedDealerName;

					/*
					 * When Excel supplies an ID, that ID is authoritative for checking
					 * DealerRegistration. A name-only registration match is not used in
					 * this branch because different Excel IDs can share the same name.
					 */
					if (externalKeys.Count > 0)
					{
						var registrationIds = externalKeys
							.Where(registrationIdsByExternalKey.ContainsKey)
							.SelectMany(x => registrationIdsByExternalKey[x])
							.Distinct()
							.ToList();

						if (registrationIds.Count > 1)
						{
							var narrowed = rawRegDealers
								.Where(x => registrationIds.Contains(x.Id))
								.Where(x => !dealerStateId.HasValue || x.StateId == dealerStateId)
								.Where(x => !dealerDistrictId.HasValue || x.DistrictId == dealerDistrictId)
								.Where(x => string.IsNullOrWhiteSpace(cleanedDealerName) ||
									NormalizeDealerNameKey(x.FirmName) == NormalizeDealerNameKey(cleanedDealerName))
								.Select(x => x.Id)
								.Distinct()
								.ToList();

							if (narrowed.Count == 1)
								registrationIds = narrowed;
						}

						// The IFMS file is taken as it is: an ID shared by several registrations
						// does not stop the upload. Pick the registration whose firm name is closest
						// to the file (then the file's District, then the oldest). If none resembles
						// the file, leave the dealer unlinked rather than credit the wrong firm.
						if (registrationIds.Count > 1)
						{
							var ranked = rawRegDealers
								.Where(x => registrationIds.Contains(x.Id))
								.Where(x => !dealerStateId.HasValue || x.StateId == dealerStateId)
								.Select(x => new
								{
									Dealer = x,
									Score = DealerNameSimilarity(NormalizeDealerNameKey(x.FirmName), NormalizeDealerNameKey(cleanedDealerName)),
									SameDistrict = dealerDistrictId.HasValue && x.DistrictId == dealerDistrictId
								})
								.OrderByDescending(x => x.Score)
								.ThenByDescending(x => x.SameDistrict)
								.ThenBy(x => x.Dealer.Id)
								.ToList();

							var chosen = ranked.FirstOrDefault(x => x.Score >= 0.6);
							if (chosen is null && ranked.Count(x => x.SameDistrict) == 1)
								chosen = ranked.First(x => x.SameDistrict);

							AddWarningOnce(
								$"dealer:shared-id:{primaryExternalKey}:{NormalizeDealerNameKey(cleanedDealerName)}",
								chosen is null
									? $"Row {rowNumber}: {roleName} ID '{externalDealerId}' is on several registrations and none matches '{cleanedDealerName}'. It was not linked to a registration."
									: $"Row {rowNumber}: {roleName} ID '{externalDealerId}' is on several registrations. '{chosen.Dealer.FirmName}' (Id {chosen.Dealer.Id}) was used for '{cleanedDealerName}'.");

							registrationIds = new();
							if (chosen is not null)
								registrationIds.Add(chosen.Dealer.Id);
						}

						// A registration in another State is never linked; the file's dealer is
						// kept as an IFMS dealer instead.
						if (registrationIds.Count == 1 && dealerStateId.HasValue &&
							rawRegDealers.First(x => x.Id == registrationIds[0]).StateId != dealerStateId.Value)
						{
							var otherState = rawRegDealers.First(x => x.Id == registrationIds[0]);
							AddWarningOnce(
								$"dealer:state-mismatch:{otherState.Id}:{dealerStateId.Value}",
								$"Row {rowNumber}: {roleName} ID '{externalDealerId}' belongs to '{otherState.FirmName}' registered in another State. It was not linked to that registration.");
							registrationIds = new();
						}

						if (registrationIds.Count == 1)
						{
							var registeredDealer = rawRegDealers.First(x => x.Id == registrationIds[0]);

							// The District is taken from the IFMS file: a different registered
							// district is reported, not rejected.
							if (dealerDistrictId.HasValue && registeredDealer.DistrictId != dealerDistrictId.Value)
							{
								var fileDistrict = districtNameById.GetValueOrDefault(dealerDistrictId.Value)
									?? dealerDistrictId.Value.ToString(CultureInfo.InvariantCulture);
								var registeredDistrict = registeredDealer.DistrictId is int registeredDistrictId
									? districtNameById.GetValueOrDefault(registeredDistrictId)
										?? registeredDistrictId.ToString(CultureInfo.InvariantCulture)
									: "not set";
								AddWarningOnce(
									$"dealer:district-mismatch:{registeredDealer.Id}:{dealerDistrictId.Value}",
									$"Row {rowNumber}: {roleName} '{registeredDealer.FirmName}' (ID {externalDealerId}) is registered in district '{registeredDistrict}', " +
									$"but the file says '{fileDistrict}'. The file's district was used.");
							}

							if (!string.IsNullOrWhiteSpace(cleanedDealerName) &&
								NormalizeDealerNameKey(registeredDealer.FirmName) != NormalizeDealerNameKey(cleanedDealerName))
							{
								AddWarningOnce(
									$"dealer:name-mismatch:{registeredDealer.Id}:{NormalizeDealerNameKey(cleanedDealerName)}",
									$"Row {rowNumber}: Excel {roleName} ID '{externalDealerId}' matched DealerRegistration Id {registeredDealer.Id}, " +
									$"but Excel name '{cleanedDealerName}' differs from registered firm name '{registeredDealer.FirmName}'. Dealer ID match was used.");
							}

							return (registeredDealer.Id, null);
						}

						var scopedInFileKeys = externalKeys
							.Select(k => ScopedExternalKey(k, dealerStateId, dealerDistrictId))
							.ToList();
						var primaryScopedKey = scopedInFileKeys[0];

						bool IsOwnedByDifferentExternalKey(IfmsDealer candidate) =>
							candidate.Id > 0 &&
							persistedExternalKeysByDealerId.TryGetValue(candidate.Id, out var ownerKeys) &&
							ownerKeys.Count > 0 &&
							!externalKeys.Any(k => ownerKeys.Contains(k));

						bool IsClaimedByOtherExternalKey(IfmsDealer candidate) =>
							claimedIfmsDealers.TryGetValue(candidate, out var claimedBy) &&
							!string.Equals(claimedBy, primaryScopedKey, StringComparison.Ordinal);

						int PreferredDealerId(IEnumerable<int> ids) => ids
							.OrderByDescending(id => ifmsDealerById.TryGetValue(id, out var d) &&
								NormalizeDealerNameKey(d.Name) == NormalizeDealerNameKey(cleanedDealerName))
							.ThenBy(id => id)
							.First();

						var mappedIfmsDealers = scopedInFileKeys
							.Where(ifmsDealerByUploadedExternalKey.ContainsKey)
							.Select(x => ifmsDealerByUploadedExternalKey[x])
							.Distinct(ReferenceComparer<IfmsDealer>.Instance)
							.ToList();

						IfmsDealer? ifmsDealer = null;
						if (mappedIfmsDealers.Count > 0)
						{
							ifmsDealer = mappedIfmsDealers[0];
							if (!IsValidDealerName(displayDealerName))
								displayDealerName = CleanDealerName(ifmsDealer.Name);
						}
						else
						{
							// An unmatched external ID must not be used as the IFMS dealer name.
							// A valid textual dealer name is required before an IFMS master can be created.
							if (!IsValidDealerName(cleanedDealerName))
							{
								throw new UploadValidationException(
									$"Row {rowNumber}: Invalid {roleName} name '{dealerName}'. " +
									$"Excel ID '{externalDealerId}' did not match DealerRegistration, so a valid name containing letters is required.");
							}

							// Priority 3: Verified persisted External IFMS ID relationships in (ExternalId, StateId, DistrictId).
							var persistedExactIds = new HashSet<int>();
							foreach (var scopedKey in scopedInFileKeys)
							{
								if (persistedDealerIdsByExternalScope.TryGetValue(scopedKey, out var ids))
								{
									foreach (var id in ids)
									{
										if (ifmsDealerById.ContainsKey(id))
											persistedExactIds.Add(id);
									}
								}
							}

							if (persistedExactIds.Count > 1)
								persistedExactIds = new HashSet<int> { PreferredDealerId(persistedExactIds) };

							if (persistedExactIds.Count == 1)
							{
								var candidate = ifmsDealerById[persistedExactIds.First()];
								if (candidate.Id > 0 &&
									persistedExternalKeysByDealerId.TryGetValue(candidate.Id, out var owners) &&
									owners.Select(o => o.TrimStart('0')).Where(o => o.Length > 0).Distinct(StringComparer.Ordinal).Count() > 1)
								{
									AddWarningOnce(
										$"dealer:multiple-ids:{candidate.Id}",
										$"Row {rowNumber}: IFMS dealer '{candidate.Name}' is saved under more than one IFMS ID.");
								}

								if (!IsClaimedByOtherExternalKey(candidate) && candidate.StateId == dealerStateId &&
									(!dealerDistrictId.HasValue || !candidate.DistrictId.HasValue || candidate.DistrictId == dealerDistrictId))
								{
									ifmsDealer = candidate;
								}
							}
							else if (dealerDistrictId.HasValue)
							{
								// Legacy NULL-DistrictId persisted external ID affinity:
								// match only when DistrictId on both the persisted report and IfmsDealer is NULL.
								var legacyIds = new HashSet<int>();
								foreach (var extKey in externalKeys)
								{
									var legacyScope = ScopedExternalKey(extKey, dealerStateId, null);
									if (persistedLegacyDealerIdsByExternalScope.TryGetValue(legacyScope, out var ids))
									{
										foreach (var id in ids)
										{
											if (ifmsDealerById.TryGetValue(id, out var d) &&
												!d.DistrictId.HasValue &&
												d.StateId == dealerStateId)
											{
												legacyIds.Add(id);
											}
										}
									}
								}

								if (legacyIds.Count > 1)
									legacyIds = new HashSet<int> { PreferredDealerId(legacyIds) };

								if (legacyIds.Count == 1)
								{
									var candidate = ifmsDealerById[legacyIds.First()];
									if (!IsClaimedByOtherExternalKey(candidate) && !IsOwnedByDifferentExternalKey(candidate))
									{
										ifmsDealer = candidate;
										if (!ifmsDealer.DistrictId.HasValue)
										{
											ifmsDealer.DistrictId = dealerDistrictId;
											ifmsDealer.UpdatedAt = now;
											ifmsDealer.UpdatedBy = currentUserId;
											AddIfmsToIndexes(ifmsDealer);
										}
									}
								}
							}

							// Priority 4: Safe existing IfmsDealer matching without external-ID affinity.
							if (ifmsDealer is null)
							{
								var compositeKey = IfmsDealerCompositeKey(
									cleanedDealerName,
									dealerStateId,
									dealerDistrictId,
									mobileNo,
									dealerTypeId,
									dealerNatureId);

								var candidates = ifmsDealerByComposite
									.TryGetValue(compositeKey, out var exactRows)
									? exactRows
										.Where(x => !IsClaimedByOtherExternalKey(x) && !IsOwnedByDifferentExternalKey(x))
										.OrderBy(x => x.Id == 0 ? int.MaxValue : x.Id)
										.ToList()
									: new List<IfmsDealer>();

								if (candidates.Count == 0)
								{
									var locationKey = DealerLocationKey(
										cleanedDealerName,
										dealerStateId,
										dealerDistrictId);

									if (ifmsDealerByLocation.TryGetValue(locationKey, out var locationRows))
									{
										candidates = locationRows
											.Where(x => !IsClaimedByOtherExternalKey(x) && !IsOwnedByDifferentExternalKey(x))
											.Where(x => string.IsNullOrWhiteSpace(mobileNo) ||
												string.IsNullOrWhiteSpace(x.MobileNo) ||
												string.Equals(x.MobileNo.Trim(), mobileNo, StringComparison.Ordinal))
											.OrderBy(x => x.Id == 0 ? int.MaxValue : x.Id)
											.ToList();
									}
								}

								// Fallback for un-linked legacy NULL-District IfmsDealer matching uniquely by Name+State+Mobile.
								if (candidates.Count == 0 && dealerDistrictId.HasValue)
								{
									var legacyLocKey = DealerLocationKey(cleanedDealerName, dealerStateId, null);
									if (ifmsDealerByLocation.TryGetValue(legacyLocKey, out var legacyLocRows))
									{
										var legacyCandidates = legacyLocRows
											.Where(x => !x.DistrictId.HasValue &&
												!IsClaimedByOtherExternalKey(x) &&
												!IsOwnedByDifferentExternalKey(x))
											.Where(x => string.IsNullOrWhiteSpace(mobileNo) ||
												string.IsNullOrWhiteSpace(x.MobileNo) ||
												string.Equals(x.MobileNo.Trim(), mobileNo, StringComparison.Ordinal))
											.OrderBy(x => x.Id == 0 ? int.MaxValue : x.Id)
											.ToList();

										if (legacyCandidates.Count > 1)
											legacyCandidates = legacyCandidates.Take(1).ToList();

										if (legacyCandidates.Count == 1)
										{
											candidates = legacyCandidates;
											var upgrade = legacyCandidates[0];
											upgrade.DistrictId = dealerDistrictId;
											upgrade.UpdatedAt = now;
											upgrade.UpdatedBy = currentUserId;
											AddIfmsToIndexes(upgrade);
										}
									}
								}

								ifmsDealer = candidates.FirstOrDefault();
							}

							if (ifmsDealer is null)
							{
								ifmsDealer = new IfmsDealer
								{
									Name = displayDealerName,
									MobileNo = mobileNo,
									StateId = dealerStateId,
									DistrictId = dealerDistrictId,
									DealerTypeId = dealerTypeId,
									DealershipNatureId = dealerNatureId,
									CreatedAt = now,
									UpdatedAt = now,
									UpdatedBy = currentUserId
								};

								_db.IfmsDealers.Add(ifmsDealer);
								AddIfmsToIndexes(ifmsDealer);
								result.NewMastersCreated.IfmsDealers++;
							}

							claimedIfmsDealers[ifmsDealer] = primaryScopedKey;
							foreach (var scopedKey in scopedInFileKeys)
								ifmsDealerByUploadedExternalKey[scopedKey] = ifmsDealer;
						}

						var trackingKey = "external:" + primaryScopedKey;
						TrackUploadedMobile(
							trackingKey,
							displayDealerName,
							mobileNo,
							rowNumber);
						ApplyIfmsDealerMobile(
							ifmsDealer,
							trackingKey,
							displayDealerName,
							mobileNo,
							rowNumber);

						return (null, ifmsDealer);
					}

					/*
					 * Legacy templates without Dealer ID use the existing name/location
					 * resolution. This path cannot separate two otherwise identical dealers.
					 */
					if (string.IsNullOrWhiteSpace(cleanedDealerName))
						return (null, null);

					if (!IsValidDealerName(cleanedDealerName))
					{
						throw new UploadValidationException(
							$"Row {rowNumber}: Invalid {roleName} name '{dealerName}'. " +
							"Use a real dealer/agency name containing letters.");
					}

					var dealerLookupKey = DealerLocationKey(
						cleanedDealerName,
						dealerStateId,
						dealerDistrictId);

					if (dealerRegByLocation.TryGetValue(dealerLookupKey, out var registeredMatches))
					{
						if (registeredMatches.Count > 1)
						{
							AddWarningOnce(
								"dealer:shared-name:" + dealerLookupKey,
								$"Row {rowNumber}: several registrations match {roleName} '{cleanedDealerName}'. The oldest was used.");
						}

						return (registeredMatches.Min(x => x.Id), null);
					}

					var dealerNameStateKey = DealerNameStateKey(cleanedDealerName, dealerStateId);

					// Keep the old name+state fallback only when the upload genuinely has no
					// district. If Excel has a district, never attach a DealerRegistration
					// from another district just because name+state happens to match.
					if (!dealerDistrictId.HasValue &&
						dealerRegByNameState.TryGetValue(dealerNameStateKey, out var nameStateMatchesWithoutDistrict) &&
						nameStateMatchesWithoutDistrict.Count == 1)
					{
						AddWarningOnce(
							"dealer:fallback-no-district:" + dealerNameStateKey,
							$"Row {rowNumber}: {roleName} '{cleanedDealerName}' matched DealerRegistration by name and state because no district was available in the upload.");
						return (nameStateMatchesWithoutDistrict[0].Id, null);
					}

					if (dealerDistrictId.HasValue &&
						dealerRegByNameState.TryGetValue(dealerNameStateKey, out var sameNameStateRegistrations) &&
						sameNameStateRegistrations.Count > 0)
					{
						AddWarningOnce(
							"dealer:district-mismatch-not-linked:" + dealerLookupKey,
							$"Row {rowNumber}: {roleName} '{cleanedDealerName}' exists in DealerRegistration for the same state, " +
							$"but not for DistrictId={dealerDistrictId.Value}. It was not linked to a DealerRegistration from another district.");
					}

					TrackUploadedMobile(
						"location:" + dealerLookupKey,
						cleanedDealerName,
						mobileNo,
						rowNumber);

					IfmsDealer? legacyIfmsDealer = null;
					if (ifmsDealerByLocation.TryGetValue(dealerLookupKey, out var legacyMatches) &&
						legacyMatches.Count > 0)
					{
						legacyIfmsDealer = legacyMatches
							.OrderByDescending(x => x.UpdatedAt)
							.ThenByDescending(x => x.Id)
							.First();

						if (legacyMatches.Count > 1)
						{
							AddWarningOnce(
								"ifms:duplicate:" + dealerLookupKey,
								$"Multiple IFMS dealer masters exist for '{cleanedDealerName}' in the same state/district. " +
								$"The latest row (Id {legacyIfmsDealer.Id}) was used.");
						}
					}
					else
					{
						legacyIfmsDealer = new IfmsDealer
						{
							Name = cleanedDealerName,
							MobileNo = mobileNo,
							StateId = dealerStateId,
							DistrictId = dealerDistrictId,
							DealerTypeId = dealerTypeId,
							DealershipNatureId = dealerNatureId,
							CreatedAt = now,
							UpdatedAt = now,
							UpdatedBy = currentUserId
						};

						_db.IfmsDealers.Add(legacyIfmsDealer);
						AddIfmsToIndexes(legacyIfmsDealer);
						result.NewMastersCreated.IfmsDealers++;
					}

					ApplyIfmsDealerMobile(
						legacyIfmsDealer,
						"location:" + dealerLookupKey,
						cleanedDealerName,
						mobileNo,
						rowNumber);

					return (null, legacyIfmsDealer);
				}

				// Local helper: load a name-keyed master into a duplicate-safe dictionary.
				async Task<Dictionary<string, int>> LoadNameDictAsync<TEntity>(
					IQueryable<TEntity> query,
					Func<TEntity, string?> nameSelector,
					Func<TEntity, int> idSelector)
					where TEntity : class
				{
					var list = await query
						.AsNoTracking()
						.ToListAsync(cancellationToken);

					return list
						.Select(entity => new
						{
							Entity = entity,
							Name = nameSelector(entity)
						})
						.Where(item => !string.IsNullOrWhiteSpace(item.Name))
						.GroupBy(
							item => NormalizeKey(item.Name),
							StringComparer.Ordinal)
						.ToDictionary(
							group => group.Key,
							group => idSelector(group.First().Entity),
							StringComparer.Ordinal);
				}

				var dealerTypeDict = await LoadNameDictAsync(_db.DealerTypes, dt => dt.Name, dt => dt.Id);
				var natureDict = await LoadNameDictAsync(_db.DealershipNatures, n => n.Name, n => n.Id);
				var companyDict = await LoadNameDictAsync(_db.Companies, c => c.Name, c => c.Id);
				var plantDict = await LoadNameDictAsync(_db.Plants, p => p.Name, p => p.Id);
				var productDict = await LoadNameDictAsync(_db.Products, p => p.Name, p => p.Id);
				var ifmsProductDict = await LoadNameDictAsync(
					_db.Set<IfmsProduct>(),
					p => p.Name,
					p => p.Id);

				var txnTypeDict = await LoadNameDictAsync(_db.TxnTypes, t => t.Name, t => t.Id);
				var unitDict = await LoadNameDictAsync(_db.Units, u => u.Name, u => u.Id);
				var statusDict = await LoadNameDictAsync(_db.Statuses, s => s.Name, s => s.Id);
				var ackThroughDict = await LoadNameDictAsync(_db.AckThroughs, a => a.Name, a => a.Id);
				var warehouseDict = await LoadNameDictAsync(_db.Warehouses, w => w.Name, w => w.Id);

				// A Warehouse/Location in the Seven layout may also be a rake point.
				var rakePoints = categoryId == "Seven"
					? await _db.RakePointMasters.AsNoTracking()
						.Select(r => new { r.Id, r.Name, r.RakePointCode })
						.ToListAsync(cancellationToken)
					: new();
				var rakePointByName = new Dictionary<string, int>(StringComparer.Ordinal);

				// A Seven location that is neither a warehouse nor a rake point is an IFMS depot
				// label ("SPIC Anantapur"). Those live in their own list, scoped by state because
				// two states can share a district name, and are added on first sight.
				var ifmsDepotByKey = categoryId == "Seven"
					? (await _db.IfmsDepots.AsNoTracking()
							.Select(d => new { d.Id, d.Name, d.StateId })
							.ToListAsync(cancellationToken))
						.GroupBy(d => IfmsDepotKey(d.Name, d.StateId), StringComparer.Ordinal)
						.ToDictionary(g => g.Key, g => g.First().Id, StringComparer.Ordinal)
					: new Dictionary<string, int>(StringComparer.Ordinal);
				var ifmsDepotRows = new List<PreparedMasterRow>();

				// -----------------------------------------------------------------
				// PRELOAD AND BATCH-CREATE EVERY MASTER USED BY THIS FILE.
				//
				// This pass removes SaveChangesAsync from the row-processing hot path.
				// The transaction and all existing validation/rollback semantics remain.
				// -----------------------------------------------------------------
				var preparedMasterRows = new List<PreparedMasterRow>(records.Count);
				var preloadLastState = string.Empty;

				for (var preloadIndex = 0; preloadIndex < records.Count; preloadIndex++)
				{
					cancellationToken.ThrowIfCancellationRequested();
					var sourceRow = records[preloadIndex];
					var preloadRowNumber = int.TryParse(
						GetCell(sourceRow, "__rownumber"),
						NumberStyles.Integer,
						CultureInfo.InvariantCulture,
						out var parsedPreloadRowNumber)
						? parsedPreloadRowNumber
						: preloadIndex + 2;

					var preloadState = categoryId == "One"
						? GetCell(sourceRow, "statename")
						: GetCell(sourceRow, "state");
					var preloadDistrict = categoryId == "One"
						? GetCell(sourceRow, "districtname")
						: GetCell(sourceRow, "district");
					var preloadDealerId = categoryId == "One"
						? GetCell(sourceRow, "retailerid")
						: GetCell(sourceRow, "dealerid");
					var preloadDealerName = CleanDealerName(
						categoryId == "One"
							? GetCell(sourceRow, "retailername")
							: categoryId == "Two"
								? GetCell(sourceRow, "dealername")
								: GetCell(sourceRow, "agencyname"));

					if (categoryId == "Seven")
					{
						if (IsWarehouseTotalLabel(preloadState))
						{
							preparedMasterRows.Add(new PreparedMasterRow
							{
								Index = preloadIndex,
								RowNumber = preloadRowNumber,
								Skip = true
							});
							continue;
						}

						if (string.IsNullOrWhiteSpace(preloadState) &&
							!string.IsNullOrWhiteSpace(preloadDistrict))
						{
							preloadState = preloadLastState;
						}
						else if (!string.IsNullOrWhiteSpace(preloadState) &&
							!preloadState.Equals("plant", StringComparison.OrdinalIgnoreCase))
						{
							preloadLastState = preloadState;
						}
					}

					var preloadWarehouse = GetCell(sourceRow, "warehouse/location");
					var preloadIsBlank =
						string.IsNullOrEmpty(preloadState) &&
						string.IsNullOrEmpty(preloadDistrict) &&
						string.IsNullOrEmpty(preloadDealerId) &&
						string.IsNullOrEmpty(preloadDealerName) &&
						string.IsNullOrEmpty(preloadWarehouse);

					var preloadSkip = preloadIsBlank ||
						(categoryId == "Six" &&
						 string.Equals(preloadState, "total", StringComparison.OrdinalIgnoreCase));

					var preloadDealerMobile = ParseOptionalMobile(
						sourceRow,
						preloadRowNumber,
						"mobileno",
						"mobileno.",
						"mobilenumber",
						"mobile",
						"contactno",
						"contactnumber",
						"phoneno",
						"phonenumber");

					var wholesalerName = CleanDealerName(GetCell(sourceRow, "wholesaleragencyname"));
					var wholesalerMobile = ParseOptionalMobile(
						sourceRow,
						preloadRowNumber,
						"wholesalermobileno",
						"wholesalermobileno.",
						"wholesalermobilenumber",
						"wholesalercontactno",
						"wholesalercontactnumber",
						"wholesalerphoneno");

					if (string.IsNullOrWhiteSpace(wholesalerMobile) &&
						string.Equals(wholesalerName, preloadDealerName, StringComparison.OrdinalIgnoreCase))
					{
						wholesalerMobile = preloadDealerMobile;
					}

					if (categoryId is "One" or "Two" or "Three" or "Five" or "Eight")
					{
						EnsureValidDealerName(preloadDealerName, preloadRowNumber, "Dealer/Retailer/Agency");
					}

					if (categoryId == "Four")
					{
						EnsureValidDealerName(wholesalerName, preloadRowNumber, "Wholesaler agency");

						// Buyer/retailer name can be omitted only when a usable external ID resolves
						// to an existing DealerRegistration. A supplied invalid name is rejected.
						if (!string.IsNullOrWhiteSpace(preloadDealerName) &&
							!IsValidDealerName(preloadDealerName))
						{
							throw new UploadValidationException(
								$"Row {preloadRowNumber}: Invalid buyer dealer name '{preloadDealerName}'.");
						}
					}

					var preloadProductName = CleanProductName(
						categoryId is "Six" or "Seven"
							? globalProductStr ?? string.Empty
							: categoryId is "Two" or "Four"
								? GetCell(sourceRow, "companyproduct")
								: GetCell(sourceRow, "product"));

					if (!preloadSkip)
						EnsureValidProductName(preloadProductName, preloadRowNumber);

					preparedMasterRows.Add(new PreparedMasterRow
					{
						Index = preloadIndex,
						RowNumber = preloadRowNumber,
						Skip = preloadSkip,
						StateName = preloadState,
						DistrictName = preloadDistrict,
						SellerDistrictName = GetCell(sourceRow, "sellerdistrict"),
						BuyerDistrictName = GetCell(sourceRow, "buyerdistrict"),
						SubDistrictName = categoryId == "One" ? GetCell(sourceRow, "subdistrict") : string.Empty,
						DealerExternalId = preloadDealerId,
						DealerName = preloadDealerName,
						DealerMobileNo = preloadDealerMobile,
						DealerTypeName = categoryId == "One" ? string.Empty : GetCell(sourceRow, "dealertype"),
						NatureName = categoryId is "Three" or "Eight"
							? OptionalText(sourceRow, "dealernature")
							: GetCell(sourceRow, "dealershipnature"),
						CompanyName = categoryId is "Two" or "Four"
							? GetCell(sourceRow, "manufacturer")
							: GetCell(sourceRow, "company"),
						PlantName = categoryId is "Six" or "Seven"
							? globalPlantStr ?? string.Empty
							: GetCell(sourceRow, "plant"),
						ProductName = CleanProductName(
							categoryId is "Six" or "Seven"
								? globalProductStr ?? string.Empty
								: categoryId is "Two" or "Four"
									? GetCell(sourceRow, "companyproduct")
									: GetCell(sourceRow, "product")),
						MarketerName = categoryId is "Two" or "Four"
							? OptionalText(sourceRow, "marketer")
							: string.Empty,
						WholesalerExternalId = GetCell(sourceRow, "wholesalerid"),
						WholesalerName = wholesalerName,
						WholesalerMobileNo = wholesalerMobile,
						WholesalerNatureName = OptionalText(sourceRow, "wholesalernature"),
						DealerNatureName = OptionalText(sourceRow, "dealernature"),
						TxnTypeName = OptionalText(sourceRow, "txntype"),
						UnitName = OptionalText(sourceRow, "unit"),
						StatusName = OptionalText(sourceRow, "status"),
						AckThroughName = OptionalText(sourceRow, "ackthrough"),
						WarehouseName = preloadWarehouse
					});
				}

				var activePreparedRows = preparedMasterRows.Where(x => !x.Skip).ToList();

				// -----------------------------------------------------------------
				// VALIDATE EVERY REFERENCED MASTER BEFORE ANY WRITE.
				//
				// This importer used to preload and batch-create every master the file
				// happened to mention — State, District, SubDistrict, DealerType,
				// DealershipNature, Company, Plant, Product, TxnType, Unit, Status,
				// AckThrough, Warehouse — with State.ZoneId pinned to 1 and
				// IfmsProduct.CategoryId pinned to 1. Importing transactions therefore
				// grew the master tables as a side effect, and a typo in a state name
				// silently became a brand new state that no region could ever reference.
				//
				// None of that happens now. Every referenced master is resolved against
				// rows that already exist; if any is missing the entire file is rejected
				// with every missing value and all of its row numbers, before a single
				// row is written. District and SubDistrict are resolved parent-scoped, so
				// a district that exists under a different state reads as missing rather
				// than being matched to the wrong parent.
				// -----------------------------------------------------------------
				var missingMasters = new MissingMasterCollector();

				// "plant" is a section label in the Six/Seven layouts, not a state name.
				bool UsesStateName(PreparedMasterRow row) =>
					!string.IsNullOrWhiteSpace(row.StateName) &&
					!(categoryId is "Six" or "Seven" &&
					  row.StateName.Equals("plant", StringComparison.OrdinalIgnoreCase));

				foreach (var prepared in activePreparedRows)
				{
					if (!UsesStateName(prepared))
					{
						prepared.StateId = null;
						continue;
					}

					if (TryResolveState(stateDict, prepared.StateName, out var stateId))
						prepared.StateId = stateId;
					else
					{
						prepared.StateId = null;
						missingMasters.Add("State", prepared.StateName, prepared.RowNumber);
					}
				}

				// Districts are scoped by their state. When the state itself is missing the
				// district is left alone: reporting it would name a master that may well
				// exist under a different state, and the state is already on the list.
				void ResolveDistrict(string? districtName, PreparedMasterRow prepared)
				{
					if (string.IsNullOrWhiteSpace(districtName))
						return;

					if (prepared.StateId is not int resolvedStateId)
						return;

					if (districtDict.TryGetValue($"{NormalizeKey(districtName)}_{resolvedStateId}", out var id))
						return;

					missingMasters.Add("District", districtName, prepared.RowNumber);
				}

				foreach (var prepared in activePreparedRows)
				{
					ResolveDistrict(prepared.DistrictName, prepared);

					if (categoryId == "Four")
					{
						ResolveDistrict(prepared.SellerDistrictName, prepared);
						ResolveDistrict(prepared.BuyerDistrictName, prepared);
					}

					if (prepared.StateId is not int stateId)
						continue;

					if (!string.IsNullOrWhiteSpace(prepared.DistrictName) &&
						districtDict.TryGetValue($"{NormalizeKey(prepared.DistrictName)}_{stateId}", out var districtId))
					{
						prepared.DistrictId = districtId;
					}

					if (categoryId != "Four")
						continue;

					if (!string.IsNullOrWhiteSpace(prepared.SellerDistrictName) &&
						districtDict.TryGetValue($"{NormalizeKey(prepared.SellerDistrictName)}_{stateId}", out var sellerDistrictId))
					{
						prepared.SellerDistrictId = sellerDistrictId;
					}

					if (!string.IsNullOrWhiteSpace(prepared.BuyerDistrictName) &&
						districtDict.TryGetValue($"{NormalizeKey(prepared.BuyerDistrictName)}_{stateId}", out var buyerDistrictId))
					{
						prepared.BuyerDistrictId = buyerDistrictId;
					}
				}

				// SubDistrict is scoped by its district (Retailer Sales only).
				foreach (var prepared in activePreparedRows)
				{
					if (categoryId != "One" || string.IsNullOrWhiteSpace(prepared.SubDistrictName))
						continue;

					if (prepared.DistrictId is not int districtId)
						continue;

					if (subDistrictDict.TryGetValue($"{NormalizeKey(prepared.SubDistrictName)}_{districtId}", out var id))
						prepared.SubDistrictId = id;
					else if (prepared.StateId is int subDistrictStateId &&
						subDistrictByState.TryGetValue(
							$"{NormalizeKey(prepared.SubDistrictName)}_{subDistrictStateId}", out var sameStateIds) &&
						sameStateIds.Count == 1)
						prepared.SubDistrictId = sameStateIds[0];
					else
						missingMasters.Add("SubDistrict", prepared.SubDistrictName, prepared.RowNumber);
				}

				// Every remaining referenced master is a plain name → id lookup against rows that
				// already exist. Collect the misses for the whole file before reporting, so the
				// user gets one complete list instead of discovering them one upload at a time.
				void RequireExisting(string kind, string? value, IReadOnlyDictionary<string, int> existing, int rowNumber)
				{
					if (string.IsNullOrWhiteSpace(value))
						return;

					if (!existing.ContainsKey(NormalizeKey(value)))
						missingMasters.Add(kind, value, rowNumber);
				}

				foreach (var prepared in activePreparedRows)
				{
					RequireExisting("Dealer Type", prepared.DealerTypeName, dealerTypeDict, prepared.RowNumber);
					RequireExisting("Dealership Nature", prepared.NatureName, natureDict, prepared.RowNumber);
					RequireExisting("Wholesaler Nature", prepared.WholesalerNatureName, natureDict, prepared.RowNumber);
					RequireExisting("Dealer Nature", prepared.DealerNatureName, natureDict, prepared.RowNumber);
					RequireExisting("Company", prepared.CompanyName, companyDict, prepared.RowNumber);
					RequireExisting("Marketer", prepared.MarketerName, companyDict, prepared.RowNumber);
					RequireExisting("Plant", prepared.PlantName, plantDict, prepared.RowNumber);
					RequireExisting("Transaction Type", prepared.TxnTypeName, txnTypeDict, prepared.RowNumber);
					RequireExisting("Unit", prepared.UnitName, unitDict, prepared.RowNumber);
					RequireExisting("Status", prepared.StatusName, statusDict, prepared.RowNumber);
					RequireExisting("Acknowledgement Through", prepared.AckThroughName, ackThroughDict, prepared.RowNumber);
					// The warehouse master wins; otherwise the name may be a rake point. The exact
					// name is preferred, then the same name ignoring spaces and punctuation.
					if (!string.IsNullOrWhiteSpace(prepared.WarehouseName) &&
						!warehouseDict.ContainsKey(NormalizeKey(prepared.WarehouseName)))
					{
						var nameKey = NormalizeKey(prepared.WarehouseName);
						var looseKey = new string(nameKey.Where(char.IsLetterOrDigit).ToArray());
						var matches = rakePoints.Where(r => NormalizeKey(r.Name) == nameKey).ToList();
						if (matches.Count == 0)
						{
							matches = rakePoints.Where(r => new string(
								NormalizeKey(r.Name).Where(char.IsLetterOrDigit).ToArray()) == looseKey).ToList();
						}

						if (matches.Count == 1)
							rakePointByName[nameKey] = matches[0].Id;
						else if (matches.Count > 1)
							throw new UploadValidationException(
								$"Row {prepared.RowNumber}: '{prepared.WarehouseName}' matches more than one rake point " +
								$"(codes {string.Join(", ", matches.Select(m => m.RakePointCode))}). " +
								"Correct the name in the file or in the Rake Point master.");
						else if (categoryId == "Seven")
							ifmsDepotRows.Add(prepared);
						else
							RequireExisting("Warehouse", prepared.WarehouseName, warehouseDict, prepared.RowNumber);
					}

					// A product may live in either the SPIC product master or the IFMS product
					// master; both are pre-existing records now, neither is extended by an import.
					if (!string.IsNullOrWhiteSpace(prepared.ProductName))
					{
						var productKey = NormalizeKey(prepared.ProductName);
						if (!productDict.ContainsKey(productKey) && !ifmsProductDict.ContainsKey(productKey))
							missingMasters.Add("Product", prepared.ProductName, prepared.RowNumber);
					}
				}

				if (missingMasters.HasAny)
					throw new MissingMasterUploadException(missingMasters);

				// Only reached when every other master resolved, so a rejected file adds no depot.
				var newIfmsDepots = new Dictionary<string, IfmsDepot>(StringComparer.Ordinal);
				foreach (var prepared in ifmsDepotRows)
				{
					var depotKey = IfmsDepotKey(prepared.WarehouseName, prepared.StateId);
					if (ifmsDepotByKey.ContainsKey(depotKey) || newIfmsDepots.ContainsKey(depotKey))
						continue;

					var depot = new IfmsDepot
					{
						Name = string.Join(' ', prepared.WarehouseName.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)),
						StateId = prepared.StateId,
						DistrictId = prepared.DistrictId,
						IsActive = true,
						CreatedAt = now,
						UpdatedAt = now,
						UpdatedBy = currentUserId
					};
					_db.IfmsDepots.Add(depot);
					newIfmsDepots[depotKey] = depot;
				}

				if (newIfmsDepots.Count > 0)
				{
					await _db.SaveChangesAsync(cancellationToken);
					foreach (var (depotKey, depot) in newIfmsDepots)
						ifmsDepotByKey[depotKey] = depot.Id;
					result.Warnings.Add($"IFMS Depots auto-created: {newIfmsDepots.Count}");
				}

				foreach (var prepared in activePreparedRows)
				{

					if (!string.IsNullOrWhiteSpace(prepared.DealerTypeName))
						prepared.DealerTypeId = dealerTypeDict[NormalizeKey(prepared.DealerTypeName)];
					if (!string.IsNullOrWhiteSpace(prepared.NatureName))
						prepared.NatureId = natureDict[NormalizeKey(prepared.NatureName)];
					if (!string.IsNullOrWhiteSpace(prepared.WholesalerNatureName))
						prepared.WholesalerNatureId = natureDict[NormalizeKey(prepared.WholesalerNatureName)];
					if (!string.IsNullOrWhiteSpace(prepared.DealerNatureName))
						prepared.DealerNatureId = natureDict[NormalizeKey(prepared.DealerNatureName)];
					if (!string.IsNullOrWhiteSpace(prepared.ProductName))
					{
						var productKey = NormalizeKey(prepared.ProductName);
						if (productDict.TryGetValue(productKey, out var masterProductId))
						{
							prepared.ProductId = masterProductId;
							prepared.IfmsProductId = null;
						}
						else if (ifmsProductDict.TryGetValue(productKey, out var ifmsProductId))
						{
							prepared.ProductId = null;
							prepared.IfmsProductId = ifmsProductId;
						}
						else
						{
							throw new InvalidOperationException(
								$"Row {prepared.RowNumber}: Product '{prepared.ProductName}' was not resolved.");
						}
					}
				}

				// Preload read-only External IFMS ID relationships from existing report tables
				// strictly for external IDs and same-location candidate IfmsDealers present in
				// this upload (avoids full historical table scans and per-row queries).
				if (categoryId is "One" or "Two" or "Three" or "Four" or "Five" or "Eight")
				{
					var neededExtIds = new HashSet<int>();
					var neededLocationDealerIds = new HashSet<int>();

					void CollectExtKeys(string? rawId)
					{
						foreach (var key in ExternalDealerIdKeys(rawId))
						{
							if (int.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
								neededExtIds.Add(parsed);
						}
					}

					void CollectLocationCandidates(string? name, int? stId, int? distId)
					{
						var cleaned = CleanDealerName(name);
						if (string.IsNullOrWhiteSpace(cleaned))
							return;

						if (ifmsDealerByLocation.TryGetValue(DealerLocationKey(cleaned, stId, distId), out var list))
						{
							foreach (var d in list)
							{
								if (d.Id > 0)
									neededLocationDealerIds.Add(d.Id);
							}
						}

						if (distId.HasValue &&
							ifmsDealerByLocation.TryGetValue(DealerLocationKey(cleaned, stId, null), out var legacyList))
						{
							foreach (var d in legacyList)
							{
								if (d.Id > 0)
									neededLocationDealerIds.Add(d.Id);
							}
						}
					}

					foreach (var prepared in activePreparedRows)
					{
						if (categoryId == "Four")
						{
							CollectExtKeys(prepared.DealerExternalId);
							CollectExtKeys(prepared.WholesalerExternalId);
							CollectLocationCandidates(prepared.DealerName, prepared.StateId, prepared.BuyerDistrictId);
							CollectLocationCandidates(prepared.WholesalerName, prepared.StateId, prepared.SellerDistrictId);
						}
						else
						{
							CollectExtKeys(prepared.DealerExternalId);
							CollectLocationCandidates(prepared.DealerName, prepared.StateId, prepared.DistrictId);
						}
					}

					void RecordPersistedLink(int extIdInt, int? stId, int? distId, int ifmsDlrId)
					{
						foreach (var extKey in ExternalDealerIdKeys(extIdInt.ToString(CultureInfo.InvariantCulture)))
						{
							var scopeKey = ScopedExternalKey(extKey, stId, distId);
							if (!persistedDealerIdsByExternalScope.TryGetValue(scopeKey, out var scopedSet))
							{
								scopedSet = new HashSet<int>();
								persistedDealerIdsByExternalScope[scopeKey] = scopedSet;
							}
							scopedSet.Add(ifmsDlrId);

							if (!distId.HasValue)
							{
								var legacyScopeKey = ScopedExternalKey(extKey, stId, null);
								if (!persistedLegacyDealerIdsByExternalScope.TryGetValue(legacyScopeKey, out var legacySet))
								{
									legacySet = new HashSet<int>();
									persistedLegacyDealerIdsByExternalScope[legacyScopeKey] = legacySet;
								}
								legacySet.Add(ifmsDlrId);
							}

							if (!persistedExternalKeysByDealerId.TryGetValue(ifmsDlrId, out var ownerSet))
							{
								ownerSet = new HashSet<string>(StringComparer.Ordinal);
								persistedExternalKeysByDealerId[ifmsDlrId] = ownerSet;
							}
							ownerSet.Add(extKey);
						}
					}

					void RecordOwnerOnly(int extIdInt, int ifmsDlrId)
					{
						foreach (var extKey in ExternalDealerIdKeys(extIdInt.ToString(CultureInfo.InvariantCulture)))
						{
							if (!persistedExternalKeysByDealerId.TryGetValue(ifmsDlrId, out var ownerSet))
							{
								ownerSet = new HashSet<string>(StringComparer.Ordinal);
								persistedExternalKeysByDealerId[ifmsDlrId] = ownerSet;
							}
							ownerSet.Add(extKey);
						}
					}

					foreach (var chunk in neededExtIds.Chunk(1000))
					{
						var keys = chunk.ToList();

						var dptLinks = await _db.DptReports
							.AsNoTracking()
							.Where(x => x.IfmsDealerId.HasValue && x.IfmsId.HasValue && keys.Contains(x.IfmsId.Value))
							.Select(x => new { ExtId = x.IfmsId!.Value, x.StateId, x.DistrictId, DealerId = x.IfmsDealerId!.Value })
							.Distinct()
							.ToListAsync(cancellationToken);
						foreach (var l in dptLinks) RecordPersistedLink(l.ExtId, l.StateId, l.DistrictId, l.DealerId);

						var csLinks = await _db.SalesCompanySales
							.AsNoTracking()
							.Where(x => x.IfmsDealerId.HasValue && x.IfmsId.HasValue && keys.Contains(x.IfmsId.Value))
							.Select(x => new { ExtId = x.IfmsId!.Value, x.StateId, x.DistrictId, DealerId = x.IfmsDealerId!.Value })
							.Distinct()
							.ToListAsync(cancellationToken);
						foreach (var l in csLinks) RecordPersistedLink(l.ExtId, l.StateId, l.DistrictId, l.DealerId);

						var srLinks = await _db.SalesAndReceipts
							.AsNoTracking()
							.Where(x => x.IfmsDealerId.HasValue && x.IfmsId.HasValue && keys.Contains(x.IfmsId.Value))
							.Select(x => new { ExtId = x.IfmsId!.Value, x.StateId, x.DistrictId, DealerId = x.IfmsDealerId!.Value })
							.Distinct()
							.ToListAsync(cancellationToken);
						foreach (var l in srLinks) RecordPersistedLink(l.ExtId, l.StateId, l.DistrictId, l.DealerId);

						var wsStockLinks = await _db.WholesalerStockAsOnTodays
							.AsNoTracking()
							.Where(x => x.IfmsDealerId.HasValue && x.IfmsId.HasValue && keys.Contains(x.IfmsId.Value))
							.Select(x => new { ExtId = x.IfmsId!.Value, x.StateId, x.DistrictId, DealerId = x.IfmsDealerId!.Value })
							.Distinct()
							.ToListAsync(cancellationToken);
						foreach (var l in wsStockLinks) RecordPersistedLink(l.ExtId, l.StateId, l.DistrictId, l.DealerId);

						// Period stock (category Eight) rows carry the same Dealer Id link, so a
						// dealer first seen in one month keeps its IfmsDealer in the next.
						var periodStockLinks = await _db.WholesalerStocks
							.AsNoTracking()
							.Where(x => x.IfmsDealerId.HasValue && x.IfmsId.HasValue && keys.Contains(x.IfmsId.Value))
							.Select(x => new { ExtId = x.IfmsId!.Value, x.StateId, x.DistrictId, DealerId = x.IfmsDealerId!.Value })
							.Distinct()
							.ToListAsync(cancellationToken);
						foreach (var l in periodStockLinks) RecordPersistedLink(l.ExtId, l.StateId, l.DistrictId, l.DealerId);

						var wsBuyerLinks = await _db.SalesWholesalers
							.AsNoTracking()
							.Where(x => x.IfmsDealerId.HasValue && x.IfmsDealerSalesId.HasValue && keys.Contains(x.IfmsDealerSalesId.Value))
							.Select(x => new { ExtId = x.IfmsDealerSalesId!.Value, x.StateId, DistrictId = x.BuyerDistrictId, DealerId = x.IfmsDealerId!.Value })
							.Distinct()
							.ToListAsync(cancellationToken);
						foreach (var l in wsBuyerLinks) RecordPersistedLink(l.ExtId, l.StateId, l.DistrictId, l.DealerId);

						var wsSellerLinks = await _db.SalesWholesalers
							.AsNoTracking()
							.Where(x => x.IfmsWholesalerId.HasValue && x.IfmsWholesalerSalesId.HasValue && keys.Contains(x.IfmsWholesalerSalesId.Value))
							.Select(x => new { ExtId = x.IfmsWholesalerSalesId!.Value, x.StateId, DistrictId = x.SellerDistrictId, DealerId = x.IfmsWholesalerId!.Value })
							.Distinct()
							.ToListAsync(cancellationToken);
						foreach (var l in wsSellerLinks) RecordPersistedLink(l.ExtId, l.StateId, l.DistrictId, l.DealerId);
					}

					foreach (var chunk in neededLocationDealerIds.Chunk(1000))
					{
						var dealerIds = chunk.ToList();

						var dptOwners = await _db.DptReports
							.AsNoTracking()
							.Where(x => x.IfmsDealerId.HasValue && x.IfmsId.HasValue && dealerIds.Contains(x.IfmsDealerId.Value))
							.Select(x => new { ExtId = x.IfmsId!.Value, DealerId = x.IfmsDealerId!.Value })
							.Distinct()
							.ToListAsync(cancellationToken);
						foreach (var o in dptOwners) RecordOwnerOnly(o.ExtId, o.DealerId);

						var csOwners = await _db.SalesCompanySales
							.AsNoTracking()
							.Where(x => x.IfmsDealerId.HasValue && x.IfmsId.HasValue && dealerIds.Contains(x.IfmsDealerId.Value))
							.Select(x => new { ExtId = x.IfmsId!.Value, DealerId = x.IfmsDealerId!.Value })
							.Distinct()
							.ToListAsync(cancellationToken);
						foreach (var o in csOwners) RecordOwnerOnly(o.ExtId, o.DealerId);

						var srOwners = await _db.SalesAndReceipts
							.AsNoTracking()
							.Where(x => x.IfmsDealerId.HasValue && x.IfmsId.HasValue && dealerIds.Contains(x.IfmsDealerId.Value))
							.Select(x => new { ExtId = x.IfmsId!.Value, DealerId = x.IfmsDealerId!.Value })
							.Distinct()
							.ToListAsync(cancellationToken);
						foreach (var o in srOwners) RecordOwnerOnly(o.ExtId, o.DealerId);

						var wsStockOwners = await _db.WholesalerStockAsOnTodays
							.AsNoTracking()
							.Where(x => x.IfmsDealerId.HasValue && x.IfmsId.HasValue && dealerIds.Contains(x.IfmsDealerId.Value))
							.Select(x => new { ExtId = x.IfmsId!.Value, DealerId = x.IfmsDealerId!.Value })
							.Distinct()
							.ToListAsync(cancellationToken);
						foreach (var o in wsStockOwners) RecordOwnerOnly(o.ExtId, o.DealerId);

						var periodStockOwners = await _db.WholesalerStocks
							.AsNoTracking()
							.Where(x => x.IfmsDealerId.HasValue && x.IfmsId.HasValue && dealerIds.Contains(x.IfmsDealerId.Value))
							.Select(x => new { ExtId = x.IfmsId!.Value, DealerId = x.IfmsDealerId!.Value })
							.Distinct()
							.ToListAsync(cancellationToken);
						foreach (var o in periodStockOwners) RecordOwnerOnly(o.ExtId, o.DealerId);

						var wsBuyerOwners = await _db.SalesWholesalers
							.AsNoTracking()
							.Where(x => x.IfmsDealerId.HasValue && x.IfmsDealerSalesId.HasValue && dealerIds.Contains(x.IfmsDealerId.Value))
							.Select(x => new { ExtId = x.IfmsDealerSalesId!.Value, DealerId = x.IfmsDealerId!.Value })
							.Distinct()
							.ToListAsync(cancellationToken);
						foreach (var o in wsBuyerOwners) RecordOwnerOnly(o.ExtId, o.DealerId);

						var wsSellerOwners = await _db.SalesWholesalers
							.AsNoTracking()
							.Where(x => x.IfmsWholesalerId.HasValue && x.IfmsWholesalerSalesId.HasValue && dealerIds.Contains(x.IfmsWholesalerId.Value))
							.Select(x => new { ExtId = x.IfmsWholesalerSalesId!.Value, DealerId = x.IfmsWholesalerId!.Value })
							.Distinct()
							.ToListAsync(cancellationToken);
						foreach (var o in wsSellerOwners) RecordOwnerOnly(o.ExtId, o.DealerId);
					}
				}

				var dealerResolutionByRow = new Dictionary<int, (int? RegistrationId, IfmsDealer? IfmsDealer)>();
				var buyerResolutionByRow = new Dictionary<int, (int? RegistrationId, IfmsDealer? IfmsDealer)>();
				var wholesalerResolutionByRow = new Dictionary<int, (int? RegistrationId, IfmsDealer? IfmsDealer)>();

				foreach (var prepared in activePreparedRows)
				{
					cancellationToken.ThrowIfCancellationRequested();

					if (categoryId == "Four")
					{
						buyerResolutionByRow[prepared.Index] = ResolveDealer(
							prepared.DealerExternalId,
							prepared.DealerName,
							prepared.StateId,
							prepared.BuyerDistrictId,
							prepared.DealerTypeId,
							prepared.DealerNatureId,
							prepared.DealerMobileNo,
							prepared.RowNumber,
							"buyer dealer");

						wholesalerResolutionByRow[prepared.Index] = ResolveDealer(
							prepared.WholesalerExternalId,
							prepared.WholesalerName,
							prepared.StateId,
							prepared.SellerDistrictId,
							null,
							prepared.WholesalerNatureId,
							prepared.WholesalerMobileNo,
							prepared.RowNumber,
							"wholesaler");
					}
					else if (categoryId is "One" or "Two" or "Three" or "Five" or "Eight")
					{
						dealerResolutionByRow[prepared.Index] = ResolveDealer(
							prepared.DealerExternalId,
							prepared.DealerName,
							prepared.StateId,
							prepared.DistrictId,
							prepared.DealerTypeId,
							prepared.NatureId,
							prepared.DealerMobileNo,
							prepared.RowNumber,
							"dealer");
					}
				}

				// A single save assigns IDs to every newly discovered IFMS dealer and
				// persists safe mobile updates to existing dealers.
				if (_db.ChangeTracker.Entries<IfmsDealer>().Any(x =>
					x.State is EntityState.Added or EntityState.Modified))
				{
					await _db.SaveChangesAsync(cancellationToken);
				}

				// Existing rows are preloaded once for the current business scope. This avoids
				// one database query per Excel row and makes repeated uploads idempotent.
				var dptByKey = new Dictionary<string, DptReport>(StringComparer.Ordinal);
				var stockByKey = new Dictionary<string, WholesalerStockAsOnToday>(StringComparer.Ordinal);
				var salesReceiptByKey = new Dictionary<string, SalesAndReceipt>(StringComparer.Ordinal);
				var wholesalerSaleByKey = new Dictionary<string, SalesWholesaler>(StringComparer.Ordinal);
				var companySaleByKey = new Dictionary<string, SalesCompanySale>(StringComparer.Ordinal);
				var stateReconByKey = new Dictionary<string, StateGlobalStockReconciliation>(StringComparer.Ordinal);
				var warehouseReconByKey = new Dictionary<string, WarehouseDistrictGlobalStockReconciliation>(StringComparer.Ordinal);

				// Exact duplicate rows in the same file are skipped. Conflicting rows with the
				// same business key fail the file because row order must not decide the result.
				var uploadedBusinessKeys = new Dictionary<string, string>(StringComparer.Ordinal);

				var dptByExternalKey = new Dictionary<string, List<DptReport>>(StringComparer.Ordinal);
				var dptLegacyNullByScope = new Dictionary<string, List<DptReport>>(StringComparer.Ordinal);
				var claimedDptRecordIds = new HashSet<int>();

				var stockByExternalKey = new Dictionary<string, List<WholesalerStockAsOnToday>>(StringComparer.Ordinal);
				var stockLegacyNullByScope = new Dictionary<string, List<WholesalerStockAsOnToday>>(StringComparer.Ordinal);
				var claimedStockRecordIds = new HashSet<int>();

				var salesReceiptByExternalKey = new Dictionary<string, List<SalesAndReceipt>>(StringComparer.Ordinal);
				var salesReceiptLegacyNullByScope = new Dictionary<string, List<SalesAndReceipt>>(StringComparer.Ordinal);
				var claimedSalesReceiptRecordIds = new HashSet<int>();

				var periodStockByKey = new Dictionary<string, WholesalerStock>(StringComparer.Ordinal);
				var periodStockByExternalKey = new Dictionary<string, List<WholesalerStock>>(StringComparer.Ordinal);
				var claimedPeriodStockIds = new HashSet<int>();

				var warehouseLegacyNullByScope = new Dictionary<string, List<WarehouseDistrictGlobalStockReconciliation>>(StringComparer.Ordinal);
				var claimedWarehouseReconIds = new HashSet<int>();

				static void AddToBucket<T>(IDictionary<string, List<T>> dict, string key, T item)
				{
					if (!dict.TryGetValue(key, out var list))
					{
						list = new List<T>();
						dict[key] = list;
					}
					list.Add(item);
				}

				if (categoryId == "One")
				{
					var start = reportDateUtc!.Value;
					var end = start.AddDays(1);
					var existingRows = await _db.DptReports
						.Where(x => x.CreatedAt >= start && x.CreatedAt < end)
						.ToListAsync(cancellationToken);
					BuildLatest(existingRows, DptKey, x => x.UpdatedAt, dptByKey, result);
					foreach (var row in existingRows)
					{
						if (row.IfmsId.HasValue)
						{
							var extScopeKey = ExternalReportKey(
								row.IfmsId.Value, row.ProductId, row.IfmsProductId, null,
								row.StateId, row.DistrictId, row.CompanyId, row.PlantId, row.CreatedAt);
							AddToBucket(dptByExternalKey, extScopeKey, row);
						}

						if (!row.DistrictId.HasValue)
						{
							var legacyKey = LegacyNullDistrictReportScopeKey(
								row.StateId, row.ProductId, row.IfmsProductId, null,
								row.CompanyId, row.PlantId, row.CreatedAt);
							AddToBucket(dptLegacyNullByScope, legacyKey, row);
						}
					}
				}
				else if (categoryId == "Three")
				{
					var start = reportDateUtc!.Value;
					var end = start.AddDays(1);
					var existingRows = await _db.SalesAndReceipts
						.Where(x => x.CreatedAt >= start && x.CreatedAt < end)
						.ToListAsync(cancellationToken);
					BuildLatest(existingRows, SalesReceiptKey, x => x.UpdatedAt, salesReceiptByKey, result);
					foreach (var row in existingRows)
					{
						if (row.IfmsId.HasValue)
						{
							var extScopeKey = ExternalReportKey(
								row.IfmsId.Value, row.ProductId, row.IfmsProductId, null,
								row.StateId, row.DistrictId, row.CompanyId, row.PlantId, row.CreatedAt);
							AddToBucket(salesReceiptByExternalKey, extScopeKey, row);
						}

						if (!row.DistrictId.HasValue)
						{
							var legacyKey = LegacyNullDistrictReportScopeKey(
								row.StateId, row.ProductId, row.IfmsProductId, null,
								row.CompanyId, row.PlantId, row.CreatedAt);
							AddToBucket(salesReceiptLegacyNullByScope, legacyKey, row);
						}
					}
				}
				else if (categoryId == "Eight")
				{
					var periodFrom = firstPeriodFrom!.Value;
					var periodTo = firstPeriodTo!.Value;
					var existingRows = await _db.WholesalerStocks
						.Where(x => x.PeriodFrom == periodFrom && x.PeriodTo == periodTo)
						.ToListAsync(cancellationToken);
					BuildLatest(existingRows, PeriodStockKey, x => x.UpdatedAt, periodStockByKey, result);
					foreach (var row in existingRows)
					{
						if (row.IfmsId.HasValue)
						{
							var extScopeKey = ExternalReportKey(
								row.IfmsId.Value, row.ProductId, row.IfmsProductId, null,
								row.StateId, row.DistrictId, row.CompanyId, row.PlantId, row.PeriodTo);
							AddToBucket(periodStockByExternalKey, extScopeKey, row);
						}
					}
				}
				else if (categoryId == "Five")
				{
					var parsedDates = records
						.Select((row, index) => ParseRequiredDate(row, "stockdate", index + 2))
						.Select(ToUtcDate)
						.ToList();

					var start = parsedDates.Min();
					var end = parsedDates.Max().AddDays(1);
					var existingRows = await _db.WholesalerStockAsOnTodays
						.Where(x => x.StockDate >= start && x.StockDate < end)
						.ToListAsync(cancellationToken);
					BuildLatest(existingRows, WholesalerStockKey, x => x.UpdatedAt, stockByKey, result);
					foreach (var row in existingRows)
					{
						if (row.IfmsId.HasValue)
						{
							var extScopeKey = ExternalReportKey(
								row.IfmsId.Value, row.ProductId, row.IfmsProductId, null,
								row.StateId, row.DistrictId, row.CompanyId, row.PlantId, row.StockDate);
							AddToBucket(stockByExternalKey, extScopeKey, row);
						}

						if (!row.DistrictId.HasValue)
						{
							var legacyKey = LegacyNullDistrictReportScopeKey(
								row.StateId, row.ProductId, row.IfmsProductId, null,
								row.CompanyId, row.PlantId, row.StockDate);
							AddToBucket(stockLegacyNullByScope, legacyKey, row);
						}
					}
				}
				else if (categoryId == "Two")
				{
					var transactionKeys = records
						.Select(row => NormalizeKey(GetCell(row, "transactionid")))
						.Where(x => x.Length > 0)
						.Distinct(StringComparer.Ordinal)
						.ToList();

					var existingRows = new List<SalesCompanySale>();
					foreach (var chunk in transactionKeys.Chunk(500))
					{
						var keys = chunk.ToList();
						existingRows.AddRange(await _db.SalesCompanySales
							.Where(x => x.TransactionId != null && keys.Contains(x.TransactionId.ToLower()))
							.ToListAsync(cancellationToken));
					}
					BuildLatest(existingRows, CompanySaleKey, x => x.UpdatedAt, companySaleByKey, result);
				}
				else if (categoryId == "Four")
				{
					var transactionKeys = records
						.Select(row => NormalizeKey(GetCell(row, "transactionid")))
						.Where(x => x.Length > 0)
						.Distinct(StringComparer.Ordinal)
						.ToList();

					var existingRows = new List<SalesWholesaler>();
					foreach (var chunk in transactionKeys.Chunk(500))
					{
						var keys = chunk.ToList();
						existingRows.AddRange(await _db.SalesWholesalers
							.Where(x => x.TransactionId != null && keys.Contains(x.TransactionId.ToLower()))
							.ToListAsync(cancellationToken));
					}
					BuildLatest(existingRows, WholesalerSaleKey, x => x.UpdatedAt, wholesalerSaleByKey, result);
				}
				else if (categoryId == "Six")
				{
					var start = reportDateUtc!.Value;
					var end = start.AddDays(1);
					var existingRows = await _db.StateGlobalStockReconciliations
						.Where(x => x.CreatedAt >= start && x.CreatedAt < end)
						.ToListAsync(cancellationToken);
					BuildLatest(existingRows, StateReconciliationKey, x => x.UpdatedAt, stateReconByKey, result);
				}
				else if (categoryId == "Seven")
				{
					var start = reportDateUtc!.Value;
					var end = start.AddDays(1);
					var existingRows = await _db.WarehouseDistrictGlobalStockReconciliations
						.Where(x => x.CreatedAt >= start && x.CreatedAt < end)
						.ToListAsync(cancellationToken);
					BuildLatest(existingRows, WarehouseReconciliationKey, x => x.UpdatedAt, warehouseReconByKey, result);
					foreach (var row in existingRows)
					{
						if (!row.DistrictId.HasValue && row.StateId.HasValue)
						{
							var legacyKey = WarehouseReconciliationKey(
								row.WarehouseId, row.RakePointId, row.IfmsDepotId, row.StateId, null, row.PlantId,
								row.ProductId, row.IfmsProductId, null, row.CreatedAt);
							AddToBucket(warehouseLegacyNullByScope, legacyKey, row);
						}
					}
				}

				if (result.ExistingDuplicateRowsDetected > 0)
				{
					result.Warnings.Add(
						$"{result.ExistingDuplicateRowsDetected} existing duplicate row(s) were detected. " +
						"They were not deleted automatically. Review and clean them before relying on historical totals.");
				}

				var previousAutoDetectChanges = _db.ChangeTracker.AutoDetectChangesEnabled;
				_db.ChangeTracker.AutoDetectChangesEnabled = false;

				try
				{
					for (int i = 0; i < records.Count; i++)
					{
						cancellationToken.ThrowIfCancellationRequested();
						var row = records[i];
						int rowNumber = int.TryParse(
							GetCell(row, "__rownumber"),
							NumberStyles.Integer,
							CultureInfo.InvariantCulture,
							out var parsedRowNumber)
							? parsedRowNumber
							: i + 2;

						var preparedMaster = preparedMasterRows[i];
						if (preparedMaster.Skip)
						{
							result.RowsSkipped++;
							continue;
						}

						var stateStr = preparedMaster.StateName;
						var districtStr = preparedMaster.DistrictName;
						var agencyNameStr = preparedMaster.DealerName;
						var productStr = preparedMaster.ProductName;
						var dealerMobileNo = preparedMaster.DealerMobileNo;

						if (categoryId is "One" or "Two" or "Three" or "Five" or "Eight")
						{
							EnsureValidDealerName(agencyNameStr, rowNumber, "Dealer/Retailer/Agency");
						}

						if (categoryId == "Four")
						{
							EnsureValidDealerName(
								preparedMaster.WholesalerName,
								rowNumber,
								"Wholesaler agency");
						}

						if (categoryId is "One" or "Two" or "Three" or "Four" or "Five" or "Eight")
						{
							if (string.IsNullOrWhiteSpace(stateStr))
								throw new UploadValidationException($"Row {rowNumber}: State is required.");
							if (string.IsNullOrWhiteSpace(productStr))
								throw new UploadValidationException($"Row {rowNumber}: Product is required.");
						}

						var stateId = preparedMaster.StateId;
						var districtId = preparedMaster.DistrictId;
						var subDistrictId = preparedMaster.SubDistrictId;
						var dealerTypeId = preparedMaster.DealerTypeId;
						var natureId = preparedMaster.NatureId;

						int? dealerRegistrationId = null;
						int? ifmsDealerId = null;

						// Dealers were resolved in the preload pass so no row-level database save is required.
						if (categoryId != "Four" && !string.IsNullOrWhiteSpace(agencyNameStr) &&
							dealerResolutionByRow.TryGetValue(i, out var dealerResolution))
						{
							dealerRegistrationId = dealerResolution.RegistrationId;
							ifmsDealerId = dealerResolution.IfmsDealer?.Id;
						}

						var companyId = GetPreloadedMasterId(
							companyDict,
							preparedMaster.CompanyName,
							rowNumber,
							"Company");
						var plantId = GetPreloadedMasterId(
							plantDict,
							preparedMaster.PlantName,
							rowNumber,
							"Plant");
						int? productId = preparedMaster.ProductId;
						int? ifmsProductId = preparedMaster.IfmsProductId;

						if (!productId.HasValue && !ifmsProductId.HasValue)
							throw new InvalidOperationException(
								$"Row {rowNumber}: Product '{productStr}' was not resolved.");

						if (categoryId == "One")
						{
							var mobileNoStr = dealerMobileNo;
							var openBal = ParseDecimal(row, "openingbalance", rowNumber);
							var recvQty = ParseDecimal(row, "receivedquantity", rowNumber);
							var soldQty = ParseDecimal(row, "soldquantity", rowNumber);
							var avail = ParseDecimal(row, "availabilty", rowNumber);
							var closeBal = ParseDecimal(row, "closingbalance", rowNumber);

							EnsureNonNegative(openBal, rowNumber, "openingbalance");
							EnsureNonNegative(recvQty, rowNumber, "receivedquantity");
							EnsureNonNegative(soldQty, rowNumber, "soldquantity");
							EnsureNonNegative(avail, rowNumber, "availabilty");
							EnsureNonNegative(closeBal, rowNumber, "closingbalance");
							EnsureAlmostEqual(
								avail,
								openBal + recvQty - soldQty,
								rowNumber,
								"Availability must equal Opening Balance + Received Quantity - Sold Quantity");
							EnsureAlmostEqual(
								closeBal,
								avail,
								rowNumber,
								"Closing Balance must equal Availability");

							var parsedExternalId = ParseOptionalExternalId(preparedMaster.DealerExternalId);
							var dptBusinessKey = DptKey(
								dealerRegistrationId, ifmsDealerId, agencyNameStr,
								productId, ifmsProductId, productStr, stateId, districtId, companyId, plantId,
								reportDateUtc!.Value);
							if (!ShouldProcessUploadedKey(uploadedBusinessKeys, dptBusinessKey, RowFingerprint(row), rowNumber, result))
								continue;

							DptReport? dptRecord = null;
							if (dptByKey.TryGetValue(dptBusinessKey, out var exactDpt) &&
								(exactDpt.Id == 0 || !claimedDptRecordIds.Contains(exactDpt.Id)))
							{
								dptRecord = exactDpt;
							}
							else if (parsedExternalId.HasValue)
							{
								var extScopeKey = ExternalReportKey(
									parsedExternalId.Value, productId, ifmsProductId, productStr,
									stateId, districtId, companyId, plantId, reportDateUtc.Value);
								if (dptByExternalKey.TryGetValue(extScopeKey, out var extMatches))
								{
									var unclaimedExt = extMatches
										.Where(x => x.Id == 0 || !claimedDptRecordIds.Contains(x.Id))
										.ToList();
									if (unclaimedExt.Count > 1)
									{
										throw new UploadValidationException(
											$"Row {rowNumber}: Multiple existing Retail Stock records match external ID {parsedExternalId.Value} for the same product, plant, state, district and date.");
									}
									if (unclaimedExt.Count == 1)
										dptRecord = unclaimedExt[0];
								}
							}

							if (dptRecord is null && districtId.HasValue)
							{
								var legacyScopeKey = LegacyNullDistrictReportScopeKey(
									stateId, productId, ifmsProductId, productStr,
									companyId, plantId, reportDateUtc.Value);
								if (dptLegacyNullByScope.TryGetValue(legacyScopeKey, out var legacyRows))
								{
									var normalizedDealerName = NormalizeDealerNameKey(agencyNameStr);
									var legacyMatches = legacyRows
										.Where(x => x.Id == 0 || !claimedDptRecordIds.Contains(x.Id))
										.Where(x => IsLegacyDealerReportMatch(
											x.IfmsId, x.IfmsDealerId, x.DealerRegistrationId, x.RetailerName,
											parsedExternalId, ifmsDealerId, dealerRegistrationId, normalizedDealerName))
										.ToList();
									if (legacyMatches.Count > 1)
									{
										throw new UploadValidationException(
											$"Row {rowNumber}: Multiple legacy NULL-District Retail Stock records match '{agencyNameStr}' in the same state, product, plant and date.");
									}
									if (legacyMatches.Count == 1)
										dptRecord = legacyMatches[0];
								}
							}

							if (dptRecord is null)
							{
								dptRecord = new DptReport
								{
									CreatedAt = reportDateUtc.Value,
									StateId = stateId,
									DistrictId = districtId,
									SubDistrictId = subDistrictId,
									DealerRegistrationId = dealerRegistrationId,
									IfmsDealerId = ifmsDealerId
								};
								_db.DptReports.Add(dptRecord);
								dptByKey[dptBusinessKey] = dptRecord;
								result.RowsInserted++;
							}
							else
							{
								if (dptRecord.Id > 0)
									claimedDptRecordIds.Add(dptRecord.Id);
								if (!dptRecord.DistrictId.HasValue && districtId.HasValue)
									dptRecord.DistrictId = districtId;
								if (!dptRecord.SubDistrictId.HasValue && subDistrictId.HasValue)
									dptRecord.SubDistrictId = subDistrictId;
								if (!(dptRecord.IfmsDealerId.HasValue && !dptRecord.DealerRegistrationId.HasValue))
								{
									dptRecord.DealerRegistrationId = dealerRegistrationId;
									dptRecord.IfmsDealerId = ifmsDealerId;
								}
								result.RowsUpdated++;
							}

							dptRecord.RetailerName = agencyNameStr;
							dptRecord.IfmsId = parsedExternalId ?? dptRecord.IfmsId;
							if (!string.IsNullOrWhiteSpace(mobileNoStr))
								dptRecord.MobileNo = mobileNoStr;
							dptRecord.DealershipNatureId = natureId;
							dptRecord.CompanyId = companyId;
							dptRecord.PlantId = plantId;
							dptRecord.ProductId = productId;
							dptRecord.IfmsProductId = ifmsProductId;
							dptRecord.OpeningBalance = openBal;
							dptRecord.ReceivedQuantity = recvQty;
							dptRecord.SoldQuantity = soldQty;
							dptRecord.Availability = avail;
							dptRecord.ClosingBalance = closeBal;
							dptRecord.UpdatedAt = now;
							dptRecord.UpdatedBy = currentUserId;
						}
						else if (categoryId == "Five")
						{
							var stockValue = ParseDecimal(row, "stock", rowNumber);
							var stockDate = ToUtcDate(ParseRequiredDate(row, "stockdate", rowNumber));
							EnsureNonNegative(stockValue, rowNumber, "stock");
							var parsedExternalId = ParseOptionalExternalId(preparedMaster.DealerExternalId);
							var stockBusinessKey = WholesalerStockKey(
								dealerRegistrationId, ifmsDealerId, agencyNameStr,
								productId, ifmsProductId, productStr, stateId, districtId, companyId, plantId, stockDate);
							if (!ShouldProcessUploadedKey(uploadedBusinessKeys, stockBusinessKey, RowFingerprint(row), rowNumber, result))
								continue;

							WholesalerStockAsOnToday? stockRecord = null;
							if (stockByKey.TryGetValue(stockBusinessKey, out var exactStock) &&
								(exactStock.Id == 0 || !claimedStockRecordIds.Contains(exactStock.Id)))
							{
								stockRecord = exactStock;
							}
							else if (parsedExternalId.HasValue)
							{
								var extScopeKey = ExternalReportKey(
									parsedExternalId.Value, productId, ifmsProductId, productStr,
									stateId, districtId, companyId, plantId, stockDate);
								if (stockByExternalKey.TryGetValue(extScopeKey, out var extMatches))
								{
									var unclaimedExt = extMatches
										.Where(x => x.Id == 0 || !claimedStockRecordIds.Contains(x.Id))
										.ToList();
									if (unclaimedExt.Count > 1)
									{
										throw new UploadValidationException(
											$"Row {rowNumber}: Multiple existing Wholesaler Stock records match external ID {parsedExternalId.Value} for the same product, plant, state, district and date.");
									}
									if (unclaimedExt.Count == 1)
										stockRecord = unclaimedExt[0];
								}
							}

							if (stockRecord is null && districtId.HasValue)
							{
								var legacyScopeKey = LegacyNullDistrictReportScopeKey(
									stateId, productId, ifmsProductId, productStr,
									companyId, plantId, stockDate);
								if (stockLegacyNullByScope.TryGetValue(legacyScopeKey, out var legacyRows))
								{
									var normalizedDealerName = NormalizeDealerNameKey(agencyNameStr);
									var legacyMatches = legacyRows
										.Where(x => x.Id == 0 || !claimedStockRecordIds.Contains(x.Id))
										.Where(x => IsLegacyDealerReportMatch(
											x.IfmsId, x.IfmsDealerId, x.DealerRegistrationId, x.AgencyName,
											parsedExternalId, ifmsDealerId, dealerRegistrationId, normalizedDealerName))
										.ToList();
									if (legacyMatches.Count > 1)
									{
										throw new UploadValidationException(
											$"Row {rowNumber}: Multiple legacy NULL-District Wholesaler Stock records match '{agencyNameStr}' in the same state, product, plant and date.");
									}
									if (legacyMatches.Count == 1)
										stockRecord = legacyMatches[0];
								}
							}

							if (stockRecord is null)
							{
								stockRecord = new WholesalerStockAsOnToday
								{
									CreatedAt = now,
									StateId = stateId,
									DistrictId = districtId,
									DealerRegistrationId = dealerRegistrationId,
									IfmsDealerId = ifmsDealerId
								};
								_db.WholesalerStockAsOnTodays.Add(stockRecord);
								stockByKey[stockBusinessKey] = stockRecord;
								result.RowsInserted++;
							}
							else
							{
								if (stockRecord.Id > 0)
									claimedStockRecordIds.Add(stockRecord.Id);
								if (!stockRecord.DistrictId.HasValue && districtId.HasValue)
									stockRecord.DistrictId = districtId;
								if (!(stockRecord.IfmsDealerId.HasValue && !stockRecord.DealerRegistrationId.HasValue))
								{
									stockRecord.DealerRegistrationId = dealerRegistrationId;
									stockRecord.IfmsDealerId = ifmsDealerId;
								}
								result.RowsUpdated++;
							}

							stockRecord.IfmsId = parsedExternalId ?? stockRecord.IfmsId;
							stockRecord.AgencyName = agencyNameStr;
							stockRecord.DealerTypeId = dealerTypeId;
							stockRecord.DealershipNatureId = natureId;
							stockRecord.CompanyId = companyId;
							stockRecord.PlantId = plantId;
							stockRecord.ProductId = productId;
							stockRecord.IfmsProductId = ifmsProductId;
							stockRecord.Stock = stockValue;
							stockRecord.StockDate = stockDate;
							stockRecord.UpdatedAt = now;
							stockRecord.UpdatedBy = currentUserId;
						}
						else if (categoryId == "Three")
						{
							var openingBalance = ParseDecimal(row, "wholesalerob", rowNumber);
							var compWsSale = ParseDecimal(row, "comp-wssale", rowNumber);
							var compWsSaleRcpt = ParseDecimal(row, "comp-wssalercpt", rowNumber);
							var receivedFromWs = ParseDecimal(row, "receivedfromws", rowNumber);
							var receivedFromWsAck = ParseDecimal(row, "receivedfromwsack", rowNumber);
							var wsRtSale = ParseDecimal(row, "ws-rtsale", rowNumber);
							var wsRtSaleRcpt = ParseDecimal(row, "ws-rtsalercpt", rowNumber);
							var wsWsSale = ParseDecimal(row, "ws-wssale", rowNumber);
							var wsWsSaleRcpt = ParseDecimal(row, "ws-wssalercpt", rowNumber);
							var totalSalesByWs = ParseDecimal(row, "totalsalesbyws", rowNumber);
							var stockTransferWsToRetailer = ParseDecimal(row, "stocktransferfromwstoretailer", rowNumber);
							var stockTransferWsToRetailerAck = ParseDecimal(row, "stocktransferfromwstoretailerack", rowNumber);
							var balanceWithWs = ParseDecimal(row, "balancewithws", rowNumber);
							var totalAckToWs = ParseDecimal(row, "totalacktows", rowNumber);

							EnsureNonNegative(openingBalance, rowNumber, "wholesalerob");
							EnsureNonNegative(compWsSale, rowNumber, "comp-wssale");
							EnsureNonNegative(compWsSaleRcpt, rowNumber, "comp-wssalercpt");
							EnsureNonNegative(receivedFromWs, rowNumber, "receivedfromws");
							EnsureNonNegative(receivedFromWsAck, rowNumber, "receivedfromwsack");
							EnsureNonNegative(wsRtSale, rowNumber, "ws-rtsale");
							EnsureNonNegative(wsRtSaleRcpt, rowNumber, "ws-rtsalercpt");
							EnsureNonNegative(wsWsSale, rowNumber, "ws-wssale");
							EnsureNonNegative(wsWsSaleRcpt, rowNumber, "ws-wssalercpt");
							EnsureNonNegative(totalSalesByWs, rowNumber, "totalsalesbyws");
							EnsureNonNegative(stockTransferWsToRetailer, rowNumber, "stocktransferfromwstoretailer");
							EnsureNonNegative(stockTransferWsToRetailerAck, rowNumber, "stocktransferfromwstoretailerack");
							// BalanceWithWs can legitimately go negative (a deficit), unlike every other
							// field in this row - no non-negative check here on purpose.
							EnsureNonNegative(totalAckToWs, rowNumber, "totalacktows");

							var parsedExternalId = ParseOptionalExternalId(preparedMaster.DealerExternalId);
							var salesReceiptBusinessKey = SalesReceiptKey(
								dealerRegistrationId, ifmsDealerId, agencyNameStr,
								productId, ifmsProductId, productStr, stateId, districtId, companyId, plantId,
								reportDateUtc!.Value);
							if (!ShouldProcessUploadedKey(uploadedBusinessKeys, salesReceiptBusinessKey, RowFingerprint(row), rowNumber, result))
								continue;

							SalesAndReceipt? srRecord = null;
							if (salesReceiptByKey.TryGetValue(salesReceiptBusinessKey, out var exactSr) &&
								(exactSr.Id == 0 || !claimedSalesReceiptRecordIds.Contains(exactSr.Id)))
							{
								srRecord = exactSr;
							}
							else if (parsedExternalId.HasValue)
							{
								var extScopeKey = ExternalReportKey(
									parsedExternalId.Value, productId, ifmsProductId, productStr,
									stateId, districtId, companyId, plantId, reportDateUtc.Value);
								if (salesReceiptByExternalKey.TryGetValue(extScopeKey, out var extMatches))
								{
									var unclaimedExt = extMatches
										.Where(x => x.Id == 0 || !claimedSalesReceiptRecordIds.Contains(x.Id))
										.ToList();
									if (unclaimedExt.Count > 1)
									{
										throw new UploadValidationException(
											$"Row {rowNumber}: Multiple existing Sales & Receipt records match external ID {parsedExternalId.Value} for the same product, plant, state, district and date.");
									}
									if (unclaimedExt.Count == 1)
										srRecord = unclaimedExt[0];
								}
							}

							if (srRecord is null && districtId.HasValue)
							{
								var legacyScopeKey = LegacyNullDistrictReportScopeKey(
									stateId, productId, ifmsProductId, productStr,
									companyId, plantId, reportDateUtc.Value);
								if (salesReceiptLegacyNullByScope.TryGetValue(legacyScopeKey, out var legacyRows))
								{
									var normalizedDealerName = NormalizeDealerNameKey(agencyNameStr);
									var legacyMatches = legacyRows
										.Where(x => x.Id == 0 || !claimedSalesReceiptRecordIds.Contains(x.Id))
										.Where(x => IsLegacyDealerReportMatch(
											x.IfmsId, x.IfmsDealerId, x.DealerRegistrationId, x.AgencyName,
											parsedExternalId, ifmsDealerId, dealerRegistrationId, normalizedDealerName))
										.ToList();
									if (legacyMatches.Count > 1)
									{
										throw new UploadValidationException(
											$"Row {rowNumber}: Multiple legacy NULL-District Sales & Receipt records match '{agencyNameStr}' in the same state, product, plant and date.");
									}
									if (legacyMatches.Count == 1)
										srRecord = legacyMatches[0];
								}
							}

							if (srRecord is null)
							{
								srRecord = new SalesAndReceipt
								{
									CreatedAt = reportDateUtc.Value,
									StateId = stateId,
									DistrictId = districtId,
									DealerRegistrationId = dealerRegistrationId,
									IfmsDealerId = ifmsDealerId
								};
								_db.SalesAndReceipts.Add(srRecord);
								salesReceiptByKey[salesReceiptBusinessKey] = srRecord;
								result.RowsInserted++;
							}
							else
							{
								if (srRecord.Id > 0)
									claimedSalesReceiptRecordIds.Add(srRecord.Id);
								if (!srRecord.DistrictId.HasValue && districtId.HasValue)
									srRecord.DistrictId = districtId;
								if (!(srRecord.IfmsDealerId.HasValue && !srRecord.DealerRegistrationId.HasValue))
								{
									srRecord.DealerRegistrationId = dealerRegistrationId;
									srRecord.IfmsDealerId = ifmsDealerId;
								}
								result.RowsUpdated++;
							}

							srRecord.CompanyId = companyId;
							srRecord.PlantId = plantId;
							srRecord.ProductId = productId;
							srRecord.IfmsProductId = ifmsProductId;
							srRecord.DealershipNatureId = natureId;
							srRecord.AgencyName = agencyNameStr;
							srRecord.IfmsId = parsedExternalId ?? srRecord.IfmsId;
							srRecord.OpeningBalance = openingBalance;
							srRecord.CompWsSale = compWsSale;
							srRecord.CompWsSaleRcpt = compWsSaleRcpt;
							srRecord.ReceivedFromWs = receivedFromWs;
							srRecord.ReceivedFromWsAck = receivedFromWsAck;
							srRecord.WsRtSale = wsRtSale;
							srRecord.WsRtSaleRcpt = wsRtSaleRcpt;
							srRecord.WsWsSale = wsWsSale;
							srRecord.WsWsSaleRcpt = wsWsSaleRcpt;
							srRecord.TotalSalesByWs = totalSalesByWs;
							srRecord.StockTransferWsToRetailer = stockTransferWsToRetailer;
							srRecord.StockTransferWsToRetailerAck = stockTransferWsToRetailerAck;
							srRecord.BalanceWithWs = balanceWithWs;
							srRecord.TotalAckToWs = totalAckToWs;
							srRecord.UpdatedAt = now;
							srRecord.UpdatedBy = currentUserId;
						}
						else if (categoryId == "Eight")
						{
							var openingBalance = ParseDecimal(row, "wholesalerob", rowNumber);
							var compWsSale = ParseDecimal(row, "comp-wssale", rowNumber);
							var compWsSaleRcpt = ParseDecimal(row, "comp-wssalercpt", rowNumber);
							var receivedFromWs = ParseDecimal(row, "receivedfromws", rowNumber);
							var receivedFromWsAck = ParseDecimal(row, "receivedfromwsack", rowNumber);
							var wsRtSale = ParseDecimal(row, "ws-rtsale", rowNumber);
							var wsRtSaleRcpt = ParseDecimal(row, "ws-rtsalercpt", rowNumber);
							var wsWsSale = ParseDecimal(row, "ws-wssale", rowNumber);
							var wsWsSaleRcpt = ParseDecimal(row, "ws-wssalercpt", rowNumber);
							var totalSalesByWs = ParseDecimal(row, "totalsalesbyws", rowNumber);
							var stockTransferWsToRetailer = ParseDecimal(row, "stocktransferfromwstoretailer", rowNumber);
							var stockTransferWsToRetailerAck = ParseDecimal(row, "stocktransferfromwstoretailerack", rowNumber);
							var balanceWithWs = ParseDecimal(row, "balancewithws", rowNumber);
							var totalAckToWs = ParseDecimal(row, "totalacktows", rowNumber);

							// Same rules as Sales & Receipt: only Balance With WS may be negative
							// (the report itself says so when the two sale periods differ).
							EnsureNonNegative(openingBalance, rowNumber, "wholesalerob");
							EnsureNonNegative(compWsSale, rowNumber, "comp-wssale");
							EnsureNonNegative(compWsSaleRcpt, rowNumber, "comp-wssalercpt");
							EnsureNonNegative(receivedFromWs, rowNumber, "receivedfromws");
							EnsureNonNegative(receivedFromWsAck, rowNumber, "receivedfromwsack");
							EnsureNonNegative(wsRtSale, rowNumber, "ws-rtsale");
							EnsureNonNegative(wsRtSaleRcpt, rowNumber, "ws-rtsalercpt");
							EnsureNonNegative(wsWsSale, rowNumber, "ws-wssale");
							EnsureNonNegative(wsWsSaleRcpt, rowNumber, "ws-wssalercpt");
							EnsureNonNegative(totalSalesByWs, rowNumber, "totalsalesbyws");
							EnsureNonNegative(stockTransferWsToRetailer, rowNumber, "stocktransferfromwstoretailer");
							EnsureNonNegative(stockTransferWsToRetailerAck, rowNumber, "stocktransferfromwstoretailerack");
							EnsureNonNegative(totalAckToWs, rowNumber, "totalacktows");

							var periodFrom = firstPeriodFrom!.Value;
							var periodTo = firstPeriodTo!.Value;
							var parsedExternalId = ParseOptionalExternalId(preparedMaster.DealerExternalId);
							var periodStockBusinessKey = PeriodStockKey(
								dealerRegistrationId, ifmsDealerId, agencyNameStr, parsedExternalId,
								productId, ifmsProductId, productStr, stateId, districtId, companyId, plantId,
								periodTo);
							if (!ShouldProcessUploadedKey(uploadedBusinessKeys, periodStockBusinessKey, RowFingerprint(row), rowNumber, result))
								continue;

							WholesalerStock? periodStock = null;
							if (periodStockByKey.TryGetValue(periodStockBusinessKey, out var exactPeriodStock) &&
								(exactPeriodStock.Id == 0 || !claimedPeriodStockIds.Contains(exactPeriodStock.Id)))
							{
								periodStock = exactPeriodStock;
							}
							else if (parsedExternalId.HasValue)
							{
								var extScopeKey = ExternalReportKey(
									parsedExternalId.Value, productId, ifmsProductId, productStr,
									stateId, districtId, companyId, plantId, periodTo);
								if (periodStockByExternalKey.TryGetValue(extScopeKey, out var extMatches))
								{
									var unclaimedExt = extMatches
										.Where(x => x.Id == 0 || !claimedPeriodStockIds.Contains(x.Id))
										.ToList();
									if (unclaimedExt.Count > 1)
									{
										throw new UploadValidationException(
											$"Row {rowNumber}: Multiple existing Wholesaler Stock records match external ID {parsedExternalId.Value} for the same product, plant, state, district and sale period.");
									}
									if (unclaimedExt.Count == 1)
										periodStock = unclaimedExt[0];
								}
							}

							if (periodStock is null)
							{
								periodStock = new WholesalerStock
								{
									CreatedAt = now,
									PeriodFrom = periodFrom,
									PeriodTo = periodTo,
									StateId = stateId,
									DistrictId = districtId
								};
								_db.WholesalerStocks.Add(periodStock);
								periodStockByKey[periodStockBusinessKey] = periodStock;
								result.RowsInserted++;
							}
							else
							{
								if (periodStock.Id > 0)
									claimedPeriodStockIds.Add(periodStock.Id);
								result.RowsUpdated++;
							}

							periodStock.SecondPeriodFrom = secondPeriodFrom;
							periodStock.SecondPeriodTo = secondPeriodTo;
							periodStock.DealerRegistrationId = dealerRegistrationId;
							periodStock.IfmsDealerId = ifmsDealerId;
							periodStock.CompanyId = companyId;
							periodStock.PlantId = plantId;
							periodStock.ProductId = productId;
							periodStock.IfmsProductId = ifmsProductId;
							periodStock.DealershipNatureId = natureId;
							periodStock.AgencyName = agencyNameStr;
							periodStock.IfmsId = parsedExternalId ?? periodStock.IfmsId;
							periodStock.OpeningBalance = openingBalance;
							periodStock.CompWsSale = compWsSale;
							periodStock.CompWsSaleRcpt = compWsSaleRcpt;
							periodStock.ReceivedFromWs = receivedFromWs;
							periodStock.ReceivedFromWsAck = receivedFromWsAck;
							periodStock.WsRtSale = wsRtSale;
							periodStock.WsRtSaleRcpt = wsRtSaleRcpt;
							periodStock.WsWsSale = wsWsSale;
							periodStock.WsWsSaleRcpt = wsWsSaleRcpt;
							periodStock.TotalSalesByWs = totalSalesByWs;
							periodStock.StockTransferWsToRetailer = stockTransferWsToRetailer;
							periodStock.StockTransferWsToRetailerAck = stockTransferWsToRetailerAck;
							periodStock.BalanceWithWs = balanceWithWs;
							periodStock.TotalAckToWs = totalAckToWs;
							periodStock.UpdatedAt = now;
							periodStock.UpdatedBy = currentUserId;
						}
						else if (categoryId == "Four")
						{
							var marketerStr = preparedMaster.MarketerName;
							var ackThroughStr = preparedMaster.AckThroughName;
							var unitStr = preparedMaster.UnitName;
							var wholesalerAgencyStr = preparedMaster.WholesalerName;

							var marketerId = GetPreloadedMasterId(
								companyDict, marketerStr, rowNumber, "Marketer");
							var ackThroughId = GetPreloadedMasterId(
								ackThroughDict, ackThroughStr, rowNumber, "ACK Through");
							var txnTypeId = GetPreloadedMasterId(
								txnTypeDict, preparedMaster.TxnTypeName, rowNumber, "Transaction Type");
							var unitId = GetPreloadedMasterId(
								unitDict, unitStr, rowNumber, "Unit");
							var statusId = GetPreloadedMasterId(
								statusDict, preparedMaster.StatusName, rowNumber, "Status");
							var wholesalerNatureId = preparedMaster.WholesalerNatureId;
							var dealerNatureId = preparedMaster.DealerNatureId;
							var sellerDistrictId = preparedMaster.SellerDistrictId;
							var buyerDistrictId = preparedMaster.BuyerDistrictId;

							if (!buyerResolutionByRow.TryGetValue(i, out var buyerResolution))
								throw new InvalidOperationException($"Row {rowNumber}: Buyer dealer was not pre-resolved.");
							dealerRegistrationId = buyerResolution.RegistrationId;
							ifmsDealerId = buyerResolution.IfmsDealer?.Id;

							if (!wholesalerResolutionByRow.TryGetValue(i, out var wholesalerResolution))
								throw new InvalidOperationException($"Row {rowNumber}: Wholesaler was not pre-resolved.");
							var wholesalerRegistrationId = wholesalerResolution.RegistrationId;
							var ifmsWholesalerId = wholesalerResolution.IfmsDealer?.Id;

							var transactionId = GetCell(row, "transactionid");
							var invoiceNo = GetCell(row, "invoiceno");
							if (string.IsNullOrWhiteSpace(transactionId))
								throw new UploadValidationException($"Row {rowNumber}: transactionid is required.");
							if (string.IsNullOrWhiteSpace(invoiceNo))
								throw new UploadValidationException($"Row {rowNumber}: invoiceno is required.");

							var invDate = ParseOptionalDate(row, "invoicedate", rowNumber);
							var entDate = ParseOptionalDate(row, "entrydate", rowNumber);
							var lckDate = ParseOptionalDate(row, "lockdate", rowNumber);
							var rrDate = ParseOptionalDate(row, "retailerreceiptdate", rowNumber);
							var qty = ParseDecimal(row, "quantity", rowNumber);
							var qtymt = ParseDecimal(row, "quantity(mt)", rowNumber);
							var recvQtymt = ParseDecimal(row, "receivedquantity(mt)", rowNumber);
							var m1qty = ParseDecimal(row, "month1qty", rowNumber);
							var m2qty = ParseDecimal(row, "month2qty", rowNumber);
							var lorryCap = ParseDecimal(row, "lorrycapacity", rowNumber);

							EnsureNonNegative(qty, rowNumber, "quantity");
							EnsureNonNegative(qtymt, rowNumber, "quantity(mt)");
							EnsureNonNegative(recvQtymt, rowNumber, "receivedquantity(mt)");
							EnsureNonNegative(m1qty, rowNumber, "month1qty");
							EnsureNonNegative(m2qty, rowNumber, "month2qty");
							EnsureNonNegative(lorryCap, rowNumber, "lorrycapacity");
							ValidateUnitConversion(unitStr, qty, qtymt, rowNumber);
							ValidateEntryDate(invDate, entDate, rowNumber);

							var wholesalerSaleBusinessKey = WholesalerSaleKey(
								transactionId,
								invoiceNo,
								productId, ifmsProductId, productStr);
							if (!ShouldProcessUploadedKey(uploadedBusinessKeys, wholesalerSaleBusinessKey, RowFingerprint(row), rowNumber, result))
								continue;

							var isNewWholesalerSale = false;
							if (!wholesalerSaleByKey.TryGetValue(wholesalerSaleBusinessKey, out var salesWholesaler))
							{
								salesWholesaler = new SalesWholesaler
								{
									CreatedAt = now,
									WholesalerId = wholesalerRegistrationId,
									IfmsWholesalerId = ifmsWholesalerId,
									SellerDistrictId = sellerDistrictId,
									BuyerDistrictId = buyerDistrictId,
									DealerId = dealerRegistrationId,
									IfmsDealerId = ifmsDealerId
								};
								_db.SalesWholesalers.Add(salesWholesaler);
								wholesalerSaleByKey[wholesalerSaleBusinessKey] = salesWholesaler;
								result.RowsInserted++;
								isNewWholesalerSale = true;
							}
							else
							{
								if (!salesWholesaler.SellerDistrictId.HasValue && sellerDistrictId.HasValue)
									salesWholesaler.SellerDistrictId = sellerDistrictId;
								if (!salesWholesaler.BuyerDistrictId.HasValue && buyerDistrictId.HasValue)
									salesWholesaler.BuyerDistrictId = buyerDistrictId;
								if (!(salesWholesaler.IfmsWholesalerId.HasValue && !salesWholesaler.WholesalerId.HasValue))
								{
									salesWholesaler.WholesalerId = wholesalerRegistrationId;
									salesWholesaler.IfmsWholesalerId = ifmsWholesalerId;
								}
								if (!(salesWholesaler.IfmsDealerId.HasValue && !salesWholesaler.DealerId.HasValue))
								{
									salesWholesaler.DealerId = dealerRegistrationId;
									salesWholesaler.IfmsDealerId = ifmsDealerId;
								}
								result.RowsUpdated++;
							}

							salesWholesaler.TransactionId = transactionId;
							salesWholesaler.InvoiceNo = invoiceNo;
							salesWholesaler.InvoiceDate = invDate;
							salesWholesaler.MarketerId = marketerId;
							salesWholesaler.ManufacturerId = companyId;
							salesWholesaler.PlantId = plantId;
							salesWholesaler.IfmsWholesalerSalesId = ParseOptionalExternalId(preparedMaster.WholesalerExternalId)
								?? (isNewWholesalerSale ? null : salesWholesaler.IfmsWholesalerSalesId);
							salesWholesaler.WholesalerAgencyName = wholesalerAgencyStr;
							salesWholesaler.WholesalerNatureId = wholesalerNatureId;
							salesWholesaler.StateId = stateId;
							salesWholesaler.DealerTypeId = dealerTypeId;
							salesWholesaler.IfmsDealerSalesId = ParseOptionalExternalId(preparedMaster.DealerExternalId)
								?? (isNewWholesalerSale ? null : salesWholesaler.IfmsDealerSalesId);
							salesWholesaler.AgencyName = agencyNameStr;
							salesWholesaler.DealerNatureId = dealerNatureId;
							if (!string.IsNullOrWhiteSpace(dealerMobileNo))
								salesWholesaler.MobileNo = dealerMobileNo;
							salesWholesaler.ProductId = productId;
							salesWholesaler.IfmsProductId = ifmsProductId;
							salesWholesaler.UnitId = unitId;
							salesWholesaler.Quantity = qty;
							salesWholesaler.QuantityMT = qtymt;
							salesWholesaler.ReceivedQuantityMT = recvQtymt;
							salesWholesaler.StatusId = statusId;
							salesWholesaler.TxnTypeId = txnTypeId;
							salesWholesaler.EntryDate = entDate;
							salesWholesaler.LockDate = lckDate;
							salesWholesaler.AckThroughId = ackThroughId;
							salesWholesaler.TxnRemark = GetCell(row, "txnremark");
							salesWholesaler.SubsidyMonth1 = GetCell(row, "subsidymonth1");
							salesWholesaler.SubsidyYear1 = GetCell(row, "subsidyyear1");
							salesWholesaler.Month1Qty = m1qty;
							salesWholesaler.SubsidyMonth2 = GetCell(row, "subsidymonth2");
							salesWholesaler.SubsidyYear2 = GetCell(row, "subsidyyear2");
							salesWholesaler.Month2Qty = m2qty;
							salesWholesaler.ChallanNo = GetCell(row, "challanno");
							salesWholesaler.LorryNo = GetCell(row, "lorryno");
							salesWholesaler.LorryCapacity = lorryCap;
							salesWholesaler.DispatchNo = GetCell(row, "dispatchno");
							salesWholesaler.RetailerReceiptDate = rrDate;
							salesWholesaler.UpdatedAt = now;
							salesWholesaler.UpdatedBy = currentUserId;
						}
						else if (categoryId == "Two")
						{
							var marketerStr = preparedMaster.MarketerName;
							var ackThroughStr = preparedMaster.AckThroughName;
							var unitStr = preparedMaster.UnitName;

							var marketerId = GetPreloadedMasterId(
								companyDict, marketerStr, rowNumber, "Marketer");
							var ackThroughId = GetPreloadedMasterId(
								ackThroughDict, ackThroughStr, rowNumber, "ACK Through");
							var unitId = GetPreloadedMasterId(
								unitDict, unitStr, rowNumber, "Unit");
							var statusId = GetPreloadedMasterId(
								statusDict, preparedMaster.StatusName, rowNumber, "Status");

							var transactionId = GetCell(row, "transactionid");
							var invoiceNo = GetCell(row, "invoiceno");
							if (string.IsNullOrWhiteSpace(transactionId))
								throw new UploadValidationException($"Row {rowNumber}: transactionid is required.");
							if (string.IsNullOrWhiteSpace(invoiceNo))
								throw new UploadValidationException($"Row {rowNumber}: invoiceno is required.");

							var invDate = ParseOptionalDate(row, "invoicedate", rowNumber);
							var entDate = ParseOptionalDate(row, "entrydate", rowNumber);
							var lckDate = ParseOptionalDate(row, "lockdate", rowNumber);
							var rrDate = ParseOptionalDate(row, "retailerreceiptdate", rowNumber);
							var qty = ParseDecimal(row, "quantity", rowNumber);
							var qtymt = ParseDecimal(row, "quantity(mt)", rowNumber);
							var recvQty = ParseDecimal(row, "receivedquantity", rowNumber);
							var m1qty = ParseDecimal(row, "month1qty", rowNumber);
							var m2qty = ParseDecimal(row, "month2qty", rowNumber);
							var lorryCap = ParseDecimal(row, "lorrycapacity", rowNumber);

							EnsureNonNegative(qty, rowNumber, "quantity");
							EnsureNonNegative(qtymt, rowNumber, "quantity(mt)");
							EnsureNonNegative(recvQty, rowNumber, "receivedquantity");
							EnsureNonNegative(m1qty, rowNumber, "month1qty");
							EnsureNonNegative(m2qty, rowNumber, "month2qty");
							EnsureNonNegative(lorryCap, rowNumber, "lorrycapacity");
							ValidateUnitConversion(unitStr, qty, qtymt, rowNumber);
							ValidateEntryDate(invDate, entDate, rowNumber);

							var companySaleBusinessKey = CompanySaleKey(
								transactionId,
								invoiceNo,
								productId, ifmsProductId, productStr);
							if (!ShouldProcessUploadedKey(uploadedBusinessKeys, companySaleBusinessKey, RowFingerprint(row), rowNumber, result))
								continue;

							var isNewCompanySale = false;
							if (!companySaleByKey.TryGetValue(companySaleBusinessKey, out var salesCompany))
							{
								salesCompany = new SalesCompanySale
								{
									CreatedAt = now,
									DealerRegistrationId = dealerRegistrationId,
									IfmsDealerId = ifmsDealerId,
									DistrictId = districtId
								};
								_db.SalesCompanySales.Add(salesCompany);
								companySaleByKey[companySaleBusinessKey] = salesCompany;
								result.RowsInserted++;
								isNewCompanySale = true;
							}
							else
							{
								if (!salesCompany.DistrictId.HasValue && districtId.HasValue)
									salesCompany.DistrictId = districtId;
								if (!(salesCompany.IfmsDealerId.HasValue && !salesCompany.DealerRegistrationId.HasValue))
								{
									salesCompany.DealerRegistrationId = dealerRegistrationId;
									salesCompany.IfmsDealerId = ifmsDealerId;
								}
								result.RowsUpdated++;
							}

							salesCompany.TransactionId = transactionId;
							salesCompany.InvoiceNo = invoiceNo;
							salesCompany.InvoiceDate = invDate;
							salesCompany.MarketerId = marketerId;
							salesCompany.ManufacturerId = companyId;
							salesCompany.PlantId = plantId;
							salesCompany.DealerName = agencyNameStr;
							salesCompany.DealerTypeId = dealerTypeId;
							salesCompany.DealershipNatureId = natureId;
							if (!string.IsNullOrWhiteSpace(dealerMobileNo))
								salesCompany.MobileNo = dealerMobileNo;
							salesCompany.IfmsId = ParseOptionalExternalId(preparedMaster.DealerExternalId)
								?? (isNewCompanySale ? null : salesCompany.IfmsId);
							salesCompany.StateId = stateId;
							salesCompany.ProductId = productId;
							salesCompany.IfmsProductId = ifmsProductId;
							salesCompany.UnitId = unitId;
							salesCompany.Quantity = qty;
							salesCompany.QuantityMT = qtymt;
							salesCompany.ReceivedQuantity = recvQty;
							salesCompany.StatusId = statusId;
							salesCompany.EntryDate = entDate;
							salesCompany.LockDate = lckDate;
							salesCompany.AckThroughId = ackThroughId;
							salesCompany.TxnRemark = GetCell(row, "txnremark");
							salesCompany.SubsidyMonth1 = GetCell(row, "subsidymonth1");
							salesCompany.SubsidyYear1 = GetCell(row, "subsidyyear1");
							salesCompany.Month1Qty = m1qty;
							salesCompany.SubsidyMonth2 = GetCell(row, "subsidymonth2");
							salesCompany.SubsidyYear2 = GetCell(row, "subsidyyear2");
							salesCompany.Month2Qty = m2qty;
							salesCompany.ChallanNo = GetCell(row, "challanno.");
							salesCompany.DdNo = GetCell(row, "ddno.");
							salesCompany.LorryNo = GetCell(row, "lorryno.");
							salesCompany.LorryCapacity = lorryCap;
							salesCompany.RetailerReceiptDate = rrDate;
							salesCompany.UpdatedAt = now;
							salesCompany.UpdatedBy = currentUserId;
						}
						else if (categoryId == "Six")
						{
							var openingStock = ParseDecimal(row, "openingstock", rowNumber);
							var openingGit = ParseDecimal(row, "openinggit", rowNumber);
							var production = ParseDecimal(row, "production/imports", rowNumber);
							var receipt = ParseDecimal(row, "receipt", rowNumber);
							var dispatches = ParseDecimal(row, "dispatches", rowNumber);
							var sales = ParseDecimal(row, "sales", rowNumber);
							var salesReturn = ParseDecimal(row, "salesreturn", rowNumber);
							var stockAdj = ParseDecimal(row, "stockadjustment", rowNumber);
							var closingGit = ParseDecimal(row, "closinggit", rowNumber);
							var closingStock = ParseDecimal(row, "closingstock", rowNumber);

							EnsureNonNegative(openingStock, rowNumber, "openingstock");
							EnsureNonNegative(openingGit, rowNumber, "openinggit");
							EnsureNonNegative(production, rowNumber, "production/imports");
							EnsureNonNegative(receipt, rowNumber, "receipt");
							EnsureNonNegative(dispatches, rowNumber, "dispatches");
							EnsureNonNegative(sales, rowNumber, "sales");
							EnsureNonNegative(salesReturn, rowNumber, "salesreturn");
							EnsureNonNegative(closingGit, rowNumber, "closinggit");
							EnsureNonNegative(closingStock, rowNumber, "closingstock");

							var stateReconciliationBusinessKey = StateReconciliationKey(stateId, plantId, productId, ifmsProductId, productStr, reportDateUtc!.Value);
							if (!ShouldProcessUploadedKey(uploadedBusinessKeys, stateReconciliationBusinessKey, RowFingerprint(row), rowNumber, result))
								continue;
							if (!stateReconByKey.TryGetValue(stateReconciliationBusinessKey, out var recon))
							{
								recon = new StateGlobalStockReconciliation { CreatedAt = reportDateUtc.Value };
								_db.StateGlobalStockReconciliations.Add(recon);
								stateReconByKey[stateReconciliationBusinessKey] = recon;
								result.RowsInserted++;
							}
							else
							{
								result.RowsUpdated++;
							}

							recon.PlantId = plantId;
							recon.ProductId = productId;
							recon.IfmsProductId = ifmsProductId;
							recon.StateId = stateId;
							recon.OpeningStock = openingStock;
							recon.OpeningGIT = openingGit;
							recon.ProductionImports = production;
							recon.Receipt = receipt;
							recon.Dispatches = dispatches;
							recon.Sales = sales;
							recon.SalesReturn = salesReturn;
							recon.StockAdjustment = stockAdj;
							recon.ClosingGIT = closingGit;
							recon.ClosingStock = closingStock;
							recon.UpdatedAt = now;
							recon.UpdatedBy = currentUserId;
						}
						else if (categoryId == "Seven")
						{
							if (!string.IsNullOrEmpty(districtStr) && !stateId.HasValue)
							{
								throw new UploadValidationException(
									$"Row {rowNumber}: District '{districtStr}' cannot be saved without a State.");
							}

							var distId = preparedMaster.DistrictId;
							int? rakePointId = rakePointByName.TryGetValue(
								NormalizeKey(preparedMaster.WarehouseName), out var matchedRakePointId)
								? matchedRakePointId
								: null;
							int? ifmsDepotId = !rakePointId.HasValue && ifmsDepotByKey.TryGetValue(
								IfmsDepotKey(preparedMaster.WarehouseName, stateId), out var matchedIfmsDepotId) &&
								!warehouseDict.ContainsKey(NormalizeKey(preparedMaster.WarehouseName))
								? matchedIfmsDepotId
								: null;
							var whseId = rakePointId.HasValue || ifmsDepotId.HasValue
								? null
								: GetPreloadedMasterId(
									warehouseDict,
									preparedMaster.WarehouseName,
									rowNumber,
									"Warehouse");

							var openingStockLoc = ParseDecimal(row, "openingstock(atlocation)", rowNumber);
							var openingGit = ParseDecimal(row, "openingstock(git)", rowNumber);
							var production = ParseDecimal(row, "imports/production", rowNumber);
							var receipt = ParseDecimal(row, "receipt", rowNumber);
							var dispatches = ParseDecimal(row, "dispatches", rowNumber);
							var sales = ParseDecimal(row, "sales", rowNumber);
							var salesReturn = ParseDecimal(row, "salesreturn", rowNumber);
							var stockAdj = ParseDecimal(row, "stockadjustment", rowNumber);
							var closingGit = ParseDecimal(row, "closinggit", rowNumber);
							var closingStock = ParseDecimal(row, "closingstock", rowNumber);

							EnsureNonNegative(openingStockLoc, rowNumber, "openingstock(atlocation)");
							EnsureNonNegative(openingGit, rowNumber, "openingstock(git)");
							EnsureNonNegative(production, rowNumber, "imports/production");
							EnsureNonNegative(receipt, rowNumber, "receipt");
							EnsureNonNegative(dispatches, rowNumber, "dispatches");
							EnsureNonNegative(sales, rowNumber, "sales");
							EnsureNonNegative(salesReturn, rowNumber, "salesreturn");
							EnsureNonNegative(closingGit, rowNumber, "closinggit");
							EnsureNonNegative(closingStock, rowNumber, "closingstock");

							var warehouseReconciliationBusinessKey = WarehouseReconciliationKey(
								whseId, rakePointId, ifmsDepotId, stateId, distId, plantId, productId, ifmsProductId, productStr, reportDateUtc!.Value);
							if (!ShouldProcessUploadedKey(uploadedBusinessKeys, warehouseReconciliationBusinessKey, RowFingerprint(row), rowNumber, result))
								continue;

							WarehouseDistrictGlobalStockReconciliation? recon = null;
							if (warehouseReconByKey.TryGetValue(warehouseReconciliationBusinessKey, out var exactRecon) &&
								(exactRecon.Id == 0 || !claimedWarehouseReconIds.Contains(exactRecon.Id)))
							{
								recon = exactRecon;
							}
							else if (distId.HasValue && stateId.HasValue)
							{
								var legacyWarehouseKey = WarehouseReconciliationKey(
									whseId, rakePointId, ifmsDepotId, stateId, null, plantId, productId, ifmsProductId, productStr, reportDateUtc.Value);
								if (warehouseLegacyNullByScope.TryGetValue(legacyWarehouseKey, out var legacyMatches))
								{
									var unclaimedLegacy = legacyMatches
										.Where(x => x.Id == 0 || !claimedWarehouseReconIds.Contains(x.Id))
										.ToList();
									if (unclaimedLegacy.Count > 1)
									{
										throw new UploadValidationException(
											$"Row {rowNumber}: Multiple legacy NULL-District Warehouse Reconciliation records match warehouse '{preparedMaster.WarehouseName}', state '{stateStr}', plant '{preparedMaster.PlantName}', product '{productStr}' and date.");
									}
									if (unclaimedLegacy.Count == 1)
										recon = unclaimedLegacy[0];
								}
							}

							if (recon is null)
							{
								recon = new WarehouseDistrictGlobalStockReconciliation
								{
									CreatedAt = reportDateUtc.Value,
									StateId = stateId,
									DistrictId = distId
								};
								_db.WarehouseDistrictGlobalStockReconciliations.Add(recon);
								warehouseReconByKey[warehouseReconciliationBusinessKey] = recon;
								result.RowsInserted++;
							}
							else
							{
								if (recon.Id > 0)
									claimedWarehouseReconIds.Add(recon.Id);
								if (!recon.DistrictId.HasValue && distId.HasValue)
									recon.DistrictId = distId;
								result.RowsUpdated++;
							}

							recon.PlantId = plantId;
							recon.ProductId = productId;
							recon.IfmsProductId = ifmsProductId;
							recon.WarehouseId = whseId;
							recon.RakePointId = rakePointId;
							recon.IfmsDepotId = ifmsDepotId;
							recon.OpeningStockAtLocation = openingStockLoc;
							recon.OpeningStockGIT = openingGit;
							recon.ProductionImports = production;
							recon.Receipt = receipt;
							recon.Dispatches = dispatches;
							recon.Sales = sales;
							recon.SalesReturn = salesReturn;
							recon.StockAdjustment = stockAdj;
							recon.ClosingGIT = closingGit;
							recon.ClosingStock = closingStock;
							recon.UpdatedAt = now;
							recon.UpdatedBy = currentUserId;
						}
					}
				}
				finally
				{
					_db.ChangeTracker.AutoDetectChangesEnabled = previousAutoDetectChanges;
				}

				await _db.SaveChangesAsync(cancellationToken);
				await transaction.CommitAsync(cancellationToken);

				result.Message = $"Upload completed. Inserted: {result.RowsInserted}, Updated: {result.RowsUpdated}, " +
					$"Skipped: {result.RowsSkipped}, IFMS dealer mobile numbers updated: {result.IfmsDealerMobileNumbersUpdated}, " +
					$"Existing duplicate rows detected: {result.ExistingDuplicateRowsDetected}.";
				return result;
			}
			catch (OperationCanceledException)
			{
				await transaction.RollbackAsync(CancellationToken.None);
				throw;
			}
			catch (Exception ex)
			{
				await transaction.RollbackAsync(CancellationToken.None);

				if (ex is UploadValidationException)
				{
					_logger.LogWarning(
						ex,
						"Bulk upload validation failed for category {CategoryId} file {FileName}",
						categoryId,
						fileName);

					if (ex is MissingMasterUploadException missingMasterFailure)
						return Failed(ex.Message, missingMasterFailure);

					return Failed(ex.Message);
				}

				var errorReference = CreateErrorReference();
				_logger.LogError(
					ex,
					"Error processing bulk upload category {CategoryId} file {FileName}. Reference {ErrorReference}",
					categoryId,
					fileName,
					errorReference);

				return Failed(
					$"Upload failed because of an internal processing error. Reference: {errorReference}.");
			}
		}

		private class UploadValidationException : Exception
		{
			public UploadValidationException(string message)
				: base(message)
			{
			}
		}

		/// <summary>
		/// Raised when the file references master data that does not exist. Carries the
		/// structured list alongside the message so the API and the UI can show every
		/// missing value and the rows it came from, instead of only the first failure.
		/// </summary>
		private sealed class MissingMasterUploadException : UploadValidationException
		{
			public MissingMasterUploadException(MissingMasterCollector collector)
				: base(collector.Build("IFMS").Message)
			{
				MissingMasters = collector.Entries;
				MissingMasterLines = collector.Build("IFMS").Lines;
			}

			public IReadOnlyList<MissingMaster> MissingMasters { get; }

			public IReadOnlyList<string> MissingMasterLines { get; }
		}

		private sealed class PreparedMasterRow
		{
			public int Index { get; init; }
			public int RowNumber { get; init; }
			public bool Skip { get; init; }
			public string StateName { get; init; } = string.Empty;
			public string DistrictName { get; init; } = string.Empty;
			public string SellerDistrictName { get; init; } = string.Empty;
			public string BuyerDistrictName { get; init; } = string.Empty;
			public string SubDistrictName { get; init; } = string.Empty;
			public string DealerExternalId { get; init; } = string.Empty;
			public string DealerName { get; init; } = string.Empty;
			public string? DealerMobileNo { get; init; }
			public string DealerTypeName { get; init; } = string.Empty;
			public string NatureName { get; init; } = string.Empty;
			public string CompanyName { get; init; } = string.Empty;
			public string PlantName { get; init; } = string.Empty;
			public string ProductName { get; init; } = string.Empty;
			public string MarketerName { get; init; } = string.Empty;
			public string WholesalerExternalId { get; init; } = string.Empty;
			public string WholesalerName { get; init; } = string.Empty;
			public string? WholesalerMobileNo { get; init; }
			public string WholesalerNatureName { get; init; } = string.Empty;
			public string DealerNatureName { get; init; } = string.Empty;
			public string TxnTypeName { get; init; } = string.Empty;
			public string UnitName { get; init; } = string.Empty;
			public string StatusName { get; init; } = string.Empty;
			public string AckThroughName { get; init; } = string.Empty;
			public string WarehouseName { get; init; } = string.Empty;
			public int? StateId { get; set; }
			public int? DistrictId { get; set; }
			public int? SellerDistrictId { get; set; }
			public int? BuyerDistrictId { get; set; }
			public int? SubDistrictId { get; set; }
			public int? DealerTypeId { get; set; }
			public int? NatureId { get; set; }
			public int? WholesalerNatureId { get; set; }
			public int? DealerNatureId { get; set; }
			public int? ProductId { get; set; }
			public int? IfmsProductId { get; set; }
		}

		private sealed class ReferenceComparer<T> : IEqualityComparer<T>
			where T : class
		{
			public static ReferenceComparer<T> Instance { get; } = new();

			public bool Equals(T? left, T? right) => ReferenceEquals(left, right);

			public int GetHashCode(T value) =>
				System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value);
		}

		private static readonly HashSet<string> SupportedCategories = new(StringComparer.Ordinal)
		{
			"One", "Two", "Three", "Four", "Five", "Six", "Seven", "Eight"
		};

		private static bool RequiresReportDate(string categoryId) =>
			categoryId is "One" or "Three" or "Six" or "Seven";

		private static ExcelBulkUploadResult Failed(string message) => new()
		{
			Success = false,
			Message = message
		};

		/// <summary>
		/// Failure result for a file that referenced master data which does not exist.
		/// The structured list lets the caller render one line per missing master with the
		/// rows it affected, instead of asking the user to parse a paragraph.
		/// </summary>
		private static ExcelBulkUploadResult Failed(string message, MissingMasterUploadException missing) => new()
		{
			Success = false,
			Message = message,
			MissingMasterLines = missing.MissingMasterLines.ToList(),
			MissingMasters = missing.MissingMasters
				.Select(m => new ExcelBulkUploadMissingMaster
				{
					Kind = m.Kind,
					Value = m.Value,
					RowNumbers = m.RowNumbers.ToList()
				})
				.ToList()
		};

		private static string CreateErrorReference() =>
			Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();

		/// <summary>
		/// State names that mean the same state as another master. The IFMS portal
		/// writes "Puducherry" while SPIC ONE's dealers, districts and sales all sit
		/// under "Pondicherry" (a second "Puducherry" state exists only because the
		/// IFMS set-up added one). Rows naming the alias resolve to the canonical
		/// state, so a Puducherry file matches the Pondicherry dealers instead of
		/// stopping with "StateId does not match". Keys are NormalizeKey values.
		/// </summary>
		private static readonly IReadOnlyDictionary<string, string> StateNameAliases =
			new Dictionary<string, string>(StringComparer.Ordinal)
			{
				["puducherry"] = "pondicherry",
			};

		/// <summary>
		/// Resolves a state name to its id, preferring the canonical state of an
		/// alias when that state exists, and falling back to the name as written.
		/// </summary>
		private static bool TryResolveState(IReadOnlyDictionary<string, int> stateDict, string? stateName, out int stateId)
		{
			var key = NormalizeKey(stateName);

			if (StateNameAliases.TryGetValue(key, out var canonical) &&
				stateDict.TryGetValue(canonical, out stateId))
			{
				return true;
			}

			return stateDict.TryGetValue(key, out stateId);
		}

		private static string NormalizeKey(string? value) =>
			// Canonical matching (control/zero-width removal, whitespace collapsing, edge
			// punctuation trimming) but kept lower-case: callers below compare the result
			// against lower-case literals such as "mt" and "metricton".
			MasterNormalizer.Normalize(value).ToLowerInvariant();

		private static string CleanDealerName(string? rawName)
		{
			if (string.IsNullOrWhiteSpace(rawName))
				return string.Empty;

			var withoutControls = new string(rawName
				.Where(character => !char.IsControl(character) &&
					character != '\uFEFF' &&
					character != '\u200B')
				.ToArray());

			var normalizedSpacing = string.Join(
				" ",
				withoutControls.Split(
					new[] { ' ', '\t', '\r', '\n' },
					StringSplitOptions.RemoveEmptyEntries));

			return normalizedSpacing
				.Trim()
				.Trim(DealerNameEdgeCharacters)
				.Trim();
		}

		/// <summary>Share of common letter pairs between two normalised names: 0 (none) to 1 (same).</summary>
		private static double DealerNameSimilarity(string first, string second)
		{
			if (first.Length == 0 || second.Length == 0)
				return 0;
			if (first == second)
				return 1;

			var pairs = new Dictionary<string, int>(StringComparer.Ordinal);
			for (var i = 0; i + 1 < first.Length; i++)
			{
				var pair = first.Substring(i, 2);
				pairs[pair] = pairs.GetValueOrDefault(pair) + 1;
			}

			var common = 0;
			for (var i = 0; i + 1 < second.Length; i++)
			{
				var pair = second.Substring(i, 2);
				if (pairs.TryGetValue(pair, out var left) && left > 0)
				{
					pairs[pair] = left - 1;
					common++;
				}
			}

			var total = first.Length - 1 + second.Length - 1;
			return total <= 0 ? 0 : 2.0 * common / total;
		}

		private static string NormalizeDealerNameKey(string? value) =>
			CleanDealerName(value).ToLowerInvariant();

		private static bool IsValidDealerName(string? dealerName)
		{
			var cleaned = CleanDealerName(dealerName);
			if (cleaned.Length < 2 || InvalidDealerNameTokens.Contains(cleaned))
				return false;

			// Unicode-aware: Tamil and other local-language letters are also accepted.
			// Numeric-only values and punctuation-only placeholders are rejected.
			return cleaned.Any(char.IsLetter);
		}

		private static void EnsureValidDealerName(
			string? dealerName,
			int rowNumber,
			string fieldLabel)
		{
			if (IsValidDealerName(dealerName))
				return;

			throw new UploadValidationException(
				$"Row {rowNumber}: {fieldLabel} name '{dealerName}' is invalid. " +
				"Use a real name containing letters; values such as 0, 00, 000, NA, NULL or punctuation-only text are not allowed.");
		}

		private static string CleanProductName(string? rawName)
		{
			if (string.IsNullOrWhiteSpace(rawName))
				return string.Empty;

			var withoutControls = new string(rawName
				.Where(character => !char.IsControl(character) &&
					character != '\uFEFF' &&
					character != '\u200B')
				.ToArray());

			return string.Join(
				" ",
				withoutControls.Split(
					new[] { ' ', '\t', '\r', '\n' },
					StringSplitOptions.RemoveEmptyEntries))
				.Trim();
		}

		private static bool IsValidProductName(string? productName)
		{
			var cleaned = CleanProductName(productName);
			return cleaned.Length > 0 && !InvalidProductNameTokens.Contains(cleaned);
		}

		private static void EnsureValidProductName(
			string? productName,
			int rowNumber)
		{
			if (IsValidProductName(productName))
				return;

			throw new UploadValidationException(
				$"Row {rowNumber}: Product name '{productName}' is invalid.");
		}

		private static string NormalizeExternalDealerId(string? rawValue)
		{
			if (string.IsNullOrWhiteSpace(rawValue))
				return string.Empty;

			var value = rawValue
				.Trim()
				.Trim('\'', '\u2018', '\u2019', '"')
				.Replace(" ", string.Empty)
				.ToUpperInvariant();

			if ((value.Contains('E') || value.Contains('e')) &&
				double.TryParse(
					value,
					NumberStyles.Float,
					CultureInfo.InvariantCulture,
					out var scientific))
			{
				value = Math.Round(scientific, 0, MidpointRounding.AwayFromZero)
					.ToString("0", CultureInfo.InvariantCulture);
			}

			if (value.Length == 0 ||
				InvalidDealerNameTokens.Contains(value) ||
				value is "N/A" or "NA" or "NONE" or "NULL" or "NIL")
			{
				return string.Empty;
			}

			var digitsOnly = new string(value.Where(char.IsDigit).ToArray());
			var containsLetter = value.Any(char.IsLetter);
			if (!containsLetter &&
				digitsOnly.Length > 0 &&
				digitsOnly.All(character => character == '0'))
			{
				return string.Empty;
			}

			return value;
		}

		private static IReadOnlyList<string> ExternalDealerIdKeys(string? rawValue)
		{
			var normalized = NormalizeExternalDealerId(rawValue);
			if (normalized.Length == 0)
				return Array.Empty<string>();

			// Alphanumeric dealer codes are exact identifiers. Never reduce TN123,
			// KA123, ABC001 etc. to their numeric portion because unrelated dealer
			// codes would then collide on 123 / 001.
			if (!normalized.All(char.IsDigit))
				return new[] { normalized };

			// Purely numeric IDs may arrive from Excel with leading zeroes removed.
			var keys = new List<string> { normalized };
			var withoutLeadingZeroes = normalized.TrimStart('0');

			if (withoutLeadingZeroes.Length > 0 &&
				!string.Equals(withoutLeadingZeroes, normalized, StringComparison.Ordinal))
			{
				keys.Add(withoutLeadingZeroes);
			}

			return keys;
		}

		private static string IfmsDealerCompositeKey(
			string? dealerName,
			int? stateId,
			int? districtId,
			string? mobileNo,
			int? dealerTypeId,
			int? dealerNatureId) => string.Join('|',
			NormalizeDealerNameKey(dealerName),
			IdPart(stateId),
			IdPart(districtId),
			NormalizeKey(mobileNo),
			IdPart(dealerTypeId),
			IdPart(dealerNatureId));

		private static string DealerNameStateKey(
			string? dealerName,
			int? stateId) => string.Join('|',
			NormalizeDealerNameKey(dealerName),
			IdPart(stateId));

		private static string DealerLocationKey(
			string? dealerName,
			int? stateId,
			int? districtId) => string.Join('|',
			NormalizeDealerNameKey(dealerName),
			IdPart(stateId),
			IdPart(districtId));

		private static bool IsWarehouseTotalLabel(string? value)
		{
			var normalized = NormalizeKey(value);
			return normalized == "total" ||
				normalized == "grand total" ||
				normalized.EndsWith("-total", StringComparison.Ordinal) ||
				normalized.EndsWith(" total", StringComparison.Ordinal);
		}

		private static string ScopedExternalKey(string extKey, int? stateId, int? districtId) =>
			string.Join('|', extKey, IdPart(stateId), IdPart(districtId));

		private static string ExternalReportKey(
			int extId,
			int? productId,
			int? ifmsProductId,
			string? productName,
			int? stateId,
			int? districtId,
			int? companyId,
			int? plantId,
			DateTime date) => string.Join('|',
			extId.ToString(CultureInfo.InvariantCulture),
			IdPart(stateId),
			IdPart(districtId),
			ProductIdentity(productId, ifmsProductId, productName),
			IdPart(companyId),
			IdPart(plantId),
			DayKey(date));

		private static string LegacyNullDistrictReportScopeKey(
			int? stateId,
			int? productId,
			int? ifmsProductId,
			string? productName,
			int? companyId,
			int? plantId,
			DateTime date) => string.Join('|',
			IdPart(stateId),
			ProductIdentity(productId, ifmsProductId, productName),
			IdPart(companyId),
			IdPart(plantId),
			DayKey(date));

		private static bool IsLegacyDealerReportMatch(
			int? rowIfmsId,
			int? rowIfmsDealerId,
			int? rowDealerRegistrationId,
			string? rowDealerName,
			int? parsedExternalId,
			int? ifmsDealerId,
			int? dealerRegistrationId,
			string normalizedDealerName)
		{
			if (parsedExternalId.HasValue && rowIfmsId.HasValue)
				return rowIfmsId.Value == parsedExternalId.Value;

			if (ifmsDealerId.HasValue && rowIfmsDealerId == ifmsDealerId.Value)
				return true;

			if (dealerRegistrationId.HasValue && rowDealerRegistrationId == dealerRegistrationId.Value)
				return true;

			return !parsedExternalId.HasValue &&
				!ifmsDealerId.HasValue &&
				!dealerRegistrationId.HasValue &&
				NormalizeDealerNameKey(rowDealerName) == normalizedDealerName;
		}

		private static DateTime ToUtcDate(DateTime value) =>
			DateTime.SpecifyKind(value.Date, DateTimeKind.Utc);

		private static DateTime ParseDate(string raw, int rowNumber, string column)
		{
			var value = raw.Trim();
			var formats = new[]
			{
				"dd-MM-yyyy", "dd-MM-yyyy HH:mm", "dd-MM-yyyy HH:mm:ss",
				"d-M-yyyy", "d-M-yyyy HH:mm", "d-M-yyyy HH:mm:ss",
				"dd/MM/yyyy", "dd/MM/yyyy HH:mm", "dd/MM/yyyy HH:mm:ss",
				"d/M/yyyy", "d/M/yyyy H:mm", "d/M/yyyy H:mm:ss",
				"yyyy-MM-dd", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm",
				"yyyy/MM/dd", "MM/dd/yyyy", "M/d/yyyy"
			};

			if (DateTime.TryParseExact(value, formats, CultureInfo.InvariantCulture,
				DateTimeStyles.AllowWhiteSpaces, out var parsed) ||
				DateTime.TryParse(value, CultureInfo.InvariantCulture,
					DateTimeStyles.AllowWhiteSpaces, out parsed) ||
				DateTime.TryParse(value, CultureInfo.GetCultureInfo("en-IN"),
					DateTimeStyles.AllowWhiteSpaces, out parsed))
			{
				return DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
			}

			if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var oaDate) &&
				oaDate > 0 && oaDate < 2958466)
			{
				return DateTime.SpecifyKind(DateTime.FromOADate(oaDate), DateTimeKind.Utc);
			}

			throw new UploadValidationException(
				$"Row {rowNumber}: Invalid date '{raw}' in column '{column}'.");
		}

		private static string DealerIdentity(int? registrationId, int? ifmsId, string? name)
		{
			if (registrationId.HasValue) return "R:" + registrationId.Value;
			if (ifmsId.HasValue) return "I:" + ifmsId.Value;
			return "N:" + NormalizeDealerNameKey(name);
		}

		private static string DayKey(DateTime value) => ToUtcDate(value).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
		private static string IdPart(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "0";

		private static string ProductIdentity(
			int? productId,
			int? ifmsProductId,
			string? productName)
		{
			if (productId.HasValue) return "P:" + productId.Value;
			if (ifmsProductId.HasValue) return "I:" + ifmsProductId.Value;
			return "N:" + NormalizeKey(productName);
		}

		private static string DptKey(DptReport x) => DptKey(
			x.DealerRegistrationId, x.IfmsDealerId, x.RetailerName,
			x.ProductId, x.IfmsProductId, null,
			x.StateId, x.DistrictId, x.CompanyId, x.PlantId, x.CreatedAt);

		private static string DptKey(
			int? registrationId, int? ifmsId, string? dealerName,
			int? productId, int? ifmsProductId, string? productName,
			int? stateId, int? districtId, int? companyId, int? plantId,
			DateTime reportDate) => string.Join('|',
			DealerIdentity(registrationId, ifmsId, dealerName),
			IdPart(stateId), IdPart(districtId),
			ProductIdentity(productId, ifmsProductId, productName),
			IdPart(companyId), IdPart(plantId), DayKey(reportDate));

		private static string WholesalerStockKey(WholesalerStockAsOnToday x) => WholesalerStockKey(
			x.DealerRegistrationId, x.IfmsDealerId, x.AgencyName,
			x.ProductId, x.IfmsProductId, null,
			x.StateId, x.DistrictId, x.CompanyId, x.PlantId, x.StockDate);

		private static string WholesalerStockKey(
			int? registrationId, int? ifmsId, string? dealerName,
			int? productId, int? ifmsProductId, string? productName,
			int? stateId, int? districtId, int? companyId, int? plantId,
			DateTime stockDate) => string.Join('|',
			DealerIdentity(registrationId, ifmsId, dealerName),
			IdPart(stateId), IdPart(districtId),
			ProductIdentity(productId, ifmsProductId, productName),
			IdPart(companyId), IdPart(plantId), DayKey(stockDate));

		private static string SalesReceiptKey(SalesAndReceipt x) => SalesReceiptKey(
			x.DealerRegistrationId, x.IfmsDealerId, x.AgencyName,
			x.ProductId, x.IfmsProductId, null,
			x.StateId, x.DistrictId, x.CompanyId, x.PlantId, x.CreatedAt);

		private static string SalesReceiptKey(
			int? registrationId, int? ifmsId, string? dealerName,
			int? productId, int? ifmsProductId, string? productName,
			int? stateId, int? districtId, int? companyId, int? plantId,
			DateTime reportDate) => string.Join('|',
			DealerIdentity(registrationId, ifmsId, dealerName),
			IdPart(stateId), IdPart(districtId),
			ProductIdentity(productId, ifmsProductId, productName),
			IdPart(companyId), IdPart(plantId), DayKey(reportDate));

		private static string PeriodStockKey(WholesalerStock x) => PeriodStockKey(
			x.DealerRegistrationId, x.IfmsDealerId, x.AgencyName, x.IfmsId,
			x.ProductId, x.IfmsProductId, null,
			x.StateId, x.DistrictId, x.CompanyId, x.PlantId, x.PeriodTo);

		// The file's own Dealer Id is part of the key: two Dealer Ids that resolve to the
		// same registered dealer are two report lines, not one conflicting record.
		private static string PeriodStockKey(
			int? registrationId, int? ifmsId, string? dealerName, int? externalDealerId,
			int? productId, int? ifmsProductId, string? productName,
			int? stateId, int? districtId, int? companyId, int? plantId,
			DateTime periodTo) => string.Join('|',
			DealerIdentity(registrationId, ifmsId, dealerName), IdPart(externalDealerId),
			IdPart(stateId), IdPart(districtId),
			ProductIdentity(productId, ifmsProductId, productName),
			IdPart(companyId), IdPart(plantId), DayKey(periodTo));

		private static string CompanySaleKey(SalesCompanySale x) =>
			CompanySaleKey(x.TransactionId, x.InvoiceNo, x.ProductId, x.IfmsProductId, null);

		private static string CompanySaleKey(
			string? transactionId,
			string? invoiceNo,
			int? productId,
			int? ifmsProductId,
			string? productName) => string.Join('|',
			NormalizeKey(transactionId),
			NormalizeKey(invoiceNo),
			ProductIdentity(productId, ifmsProductId, productName));

		private static string WholesalerSaleKey(SalesWholesaler x) =>
			WholesalerSaleKey(x.TransactionId, x.InvoiceNo, x.ProductId, x.IfmsProductId, null);

		private static string WholesalerSaleKey(
			string? transactionId,
			string? invoiceNo,
			int? productId,
			int? ifmsProductId,
			string? productName) => string.Join('|',
			NormalizeKey(transactionId),
			NormalizeKey(invoiceNo),
			ProductIdentity(productId, ifmsProductId, productName));

		private static string StateReconciliationKey(StateGlobalStockReconciliation x) =>
			StateReconciliationKey(
				x.StateId, x.PlantId, x.ProductId, x.IfmsProductId, null, x.CreatedAt);

		private static string StateReconciliationKey(
			int? stateId, int? plantId, int? productId, int? ifmsProductId,
			string? productName, DateTime reportDate) => string.Join('|',
			IdPart(stateId), IdPart(plantId),
			ProductIdentity(productId, ifmsProductId, productName), DayKey(reportDate));

		private static string WarehouseReconciliationKey(WarehouseDistrictGlobalStockReconciliation x) =>
			WarehouseReconciliationKey(
				x.WarehouseId, x.RakePointId, x.IfmsDepotId, x.StateId, x.DistrictId, x.PlantId,
				x.ProductId, x.IfmsProductId, null, x.CreatedAt);

		private static string IfmsDepotKey(string? name, int? stateId) =>
			$"{NormalizeKey(name)}_{IdPart(stateId)}";

		private static string WarehouseReconciliationKey(
			int? warehouseId, int? rakePointId, int? ifmsDepotId, int? stateId, int? districtId, int? plantId,
			int? productId, int? ifmsProductId, string? productName,
			DateTime reportDate) => string.Join('|',
			IdPart(warehouseId), IdPart(rakePointId), IdPart(ifmsDepotId), IdPart(stateId), IdPart(districtId), IdPart(plantId),
			ProductIdentity(productId, ifmsProductId, productName), DayKey(reportDate));

		private static void BuildLatest<TEntity>(
			IEnumerable<TEntity> rows,
			Func<TEntity, string> keySelector,
			Func<TEntity, DateTime> updatedAtSelector,
			IDictionary<string, TEntity> destination,
			ExcelBulkUploadResult result)
			where TEntity : class
		{
			foreach (var group in rows.GroupBy(keySelector, StringComparer.Ordinal))
			{
				var ordered = group.OrderByDescending(updatedAtSelector).ToList();
				destination[group.Key] = ordered[0];

				if (ordered.Count > 1)
				{
					// Production-safe behavior: detect existing duplicates but never delete
					// rows automatically because other tables may reference them.
					result.ExistingDuplicateRowsDetected += ordered.Count - 1;
				}
			}
		}

		private static string RowFingerprint(IReadOnlyDictionary<string, string> row) =>
			string.Join("|", row
				.Where(x => !x.Key.StartsWith("__", StringComparison.Ordinal))
				.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
				.Select(x => $"{NormalizeKey(x.Key)}={NormalizeKey(x.Value)}"));

		private static bool ShouldProcessUploadedKey(
			IDictionary<string, string> uploadedKeys,
			string businessKey,
			string rowFingerprint,
			int rowNumber,
			ExcelBulkUploadResult result)
		{
			if (!uploadedKeys.TryGetValue(businessKey, out var firstFingerprint))
			{
				uploadedKeys[businessKey] = rowFingerprint;
				return true;
			}

			if (string.Equals(firstFingerprint, rowFingerprint, StringComparison.Ordinal))
			{
				result.RowsSkipped++;
				if (result.Warnings.Count < 100)
					result.Warnings.Add($"Row {rowNumber}: Exact duplicate row skipped.");
				return false;
			}

			throw new UploadValidationException(
				$"Row {rowNumber}: The file contains conflicting values for the same business record. " +
				"Correct the duplicate rows and upload again.");
		}

	}
}