using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualBasic.FileIO;
using SPIC.Core.Entities;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SpicAPI.Controllers
{
    public partial class CSR1Controller
    {
        // Separate historical import. No changes to the normal CSR-1 workflow.
        private const long ImportLimit = 20 * 1024 * 1024;
        private static string ImportKey(string? value) => (value ?? "").Trim().ToUpperInvariant();

        // Historical CSV import only: remove the leading SPIC brand prefix.
        private static string NormalizeImportProductName(string? value)
        {
            return System.Text.RegularExpressions.Regex.Replace(
                (value ?? "").Trim(), @"^SPIC\s+", "",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
        }

        private sealed class PreparedImport
        {
            public CSR1 Master { get; set; } = null!;
            public int[][] Crops { get; set; } = null!;
            public int[][] Products { get; set; } = null!;
            public List<CSR1Expenses> Expenses { get; set; } = new();
        }

        private static string ImportName(object entity, string property)
        {
            // Fail closed if the supplied master schema uses a different property name.
            var p = entity.GetType().GetProperty(property, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.IgnoreCase);
            if (p == null) throw new InvalidOperationException("Master property not found: " + property);
            return Convert.ToString(p.GetValue(entity), CultureInfo.InvariantCulture) ?? "";
        }
        private static int ImportId(object entity, string property)
        {
            var p = entity.GetType().GetProperty(property, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.IgnoreCase);
            return p == null ? 0 : Convert.ToInt32(p.GetValue(entity) ?? 0, CultureInfo.InvariantCulture);
        }
        private static int UniqueMaster<T>(IEnumerable<T> rows, Func<T, string> name, Func<T, int> id, string value, string label)
        {
            var matches = rows.Where(x => ImportKey(name(x)) == ImportKey(value)).Select(id).Distinct().ToArray();
            if (matches.Length != 1) throw new InvalidOperationException(label + " is missing or ambiguous: " + value);
            return matches[0];
        }
        private static ILookup<string, int> ImportMasterIndex<T>(IEnumerable<T> rows, Func<T, string> name, Func<T, int> id)
            => rows.ToLookup(x => ImportKey(name(x)), id);

        private static int UniqueIndexedMaster(ILookup<string, int> index, string value, string label)
        {
            var matches = index[ImportKey(value)].Distinct().Take(2).ToArray();
            if (matches.Length != 1) throw new InvalidOperationException(label + " is missing or ambiguous: " + value);
            return matches[0];
        }
        private static DateTime ImportUtc(DateTime value) => value.Kind == DateTimeKind.Utc ? value :
            value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : throw new InvalidOperationException("Historical audit dates must include an explicit UTC offset.");

        [HttpPost("import-preview")]
        [HttpPost("import-confirm")]
        [RequestSizeLimit(ImportLimit + 1024 * 1024)]
        public async Task<IActionResult> ImportHistoricalCSR1(IFormFile file, CancellationToken ct)
        {
            var confirm = Request.Path.Value?.EndsWith("/import-confirm", StringComparison.OrdinalIgnoreCase) == true;
            var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
            if (string.IsNullOrWhiteSpace(userId)) return Forbid();
            // Read-only preview follows the existing BudgetController login scope.
            // Historical approved writes require explicit authorization; never infer it from Entry UI.
            var policyProvider = HttpContext.RequestServices.GetRequiredService<IAuthorizationPolicyProvider>();
            var policy = await policyProvider.GetPolicyAsync("CSR1HistoricalImport");
            var authorization = HttpContext.RequestServices.GetRequiredService<IAuthorizationService>();
            var canConfirm = policy != null && (await authorization.AuthorizeAsync(User, null, policy)).Succeeded;
            if (confirm && !canConfirm)
                return StatusCode(403, new { message = "Historical save requires verified server-side migration permission. Preview remains available." });
            var caller = await _db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == userId, ct);
            if (caller == null) return Forbid();
            string CanonicalRole(string r) => r == "SMDO" ? "SMD" : r == "RMDO" ? "RMD" : r;
            var role = CanonicalRole(ImportKey(caller.Role.ToString()));
            if (!User.FindAll(ClaimTypes.Role).Any(x => CanonicalRole(ImportKey(x.Value)) == role)) return Forbid();
            var scope = role switch
            {
                "SMDO" or "SMD" or "SMM" => 1,
                "RMDO" or "RM" or "RMD" or "RMM" => 2,
                "MO" or "MDO" or "JMDO" => 3,
                _ => 0
            };
            if (scope == 0) return StatusCode(403, new { message = "This role is not allowed to import CSR-1 records." });
            // Same trusted JWT claims as BudgetController.GetApprovedPrograms.
            int.TryParse(User.FindFirst("spic:state_id")?.Value, out var loginStateId);
            int.TryParse(User.FindFirst("spic:region_id")?.Value, out var loginRegionId);
            int.TryParse(User.FindFirst("spic:hq_id")?.Value, out var loginHqId);
            if (loginStateId <= 0 || (scope >= 2 && loginRegionId <= 0) || (scope == 3 && loginHqId <= 0))
                return BadRequest(new { message = "Required login location claim is missing. No records saved." });
            var hqs = await _headquarterRepo.GetAll().Include(x => x.Region).AsNoTracking().ToListAsync(ct);
            if (scope == 3 && !hqs.Any(h => h.Id == loginHqId && h.RegionId == loginRegionId && h.Region != null && h.Region.StateId == loginStateId))
                return StatusCode(403, new { message = "Login HQ does not belong to assigned state and region." });


            if (file == null || file.Length <= 0 || file.Length > ImportLimit ||
                !string.Equals(Path.GetExtension(file.FileName), ".csv", StringComparison.OrdinalIgnoreCase))
                return BadRequest(new { message = "Choose a CSV file up to 20 MB. Save Excel as CSV UTF-8 first." });
            using var buffer = new MemoryStream();
            await file.CopyToAsync(buffer, ct);
            // Audit-light office migration is limited to an explicitly reviewed source export.
            // Adding a new digest requires a separate source review; the existing authorization
            // policy is still required, and every row is independently scoped to the login.
            var sourceDigest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length))));
            var trustedOfficeSource = string.Equals(sourceDigest,
                "7C087EE49224F720A9604C19E4BA630F7E7957C86DAEAA722E1541C176ECE0B5",
                StringComparison.Ordinal);
            buffer.Position = 0;
            var states = await _db.States.AsNoTracking().ToListAsync(ct);
            var regions = await _db.Regions.AsNoTracking().ToListAsync(ct);
            var state = states.SingleOrDefault(x => x.Id == loginStateId);
            var region = regions.SingleOrDefault(x => x.Id == loginRegionId && x.StateId == loginStateId);
            if (state == null || (scope >= 2 && region == null)) return Forbid();
            var allowedHq = hqs.Where(x => x.Region != null && x.Region.StateId == loginStateId &&
                (scope < 2 || x.RegionId == loginRegionId) && (scope < 3 || x.Id == loginHqId)).ToDictionary(x => x.Id);
            var stateName = ImportName(state, "StateName");
            // Legacy state-office rows use the state's SAP code, not a physical HQ.
            var stateCode = ImportKey(state.StateCode);
            if (scope == 1 && string.IsNullOrWhiteSpace(stateCode))
                return BadRequest(new { message = "State code is missing for your assigned state." });
            var cutoff = await GetCSR1CutoffDayAsync();
            var regionName = region == null ? "" : ImportName(region, "RegionName");
            var hqName = hqs.SingleOrDefault(x => x.Id == loginHqId)?.HeadquarterName ?? "";
            var programs = await _programMasterRepo.GetAll().AsNoTracking().ToListAsync(ct);
            var types = await _programTypeRepo.GetAll().AsNoTracking().ToListAsync(ct);
            var crops = await _cropRepo.GetAll().AsNoTracking().ToListAsync(ct);
            var products = await _productRepo.GetAll().AsNoTracking().ToListAsync(ct);
            var zones = await _zoneRepo.GetAll().AsNoTracking().ToListAsync(ct);
            var expenseMasters = await _db.Set<ExpenseInformation>().AsNoTracking().Where(x => x.IsActive).ToListAsync(ct);
            var typeIndex = ImportMasterIndex(types, x => x.Name, x => x.Id);
            var programIndexes = programs.GroupBy(x => x.ProgramTypeId).ToDictionary(g => g.Key, g => ImportMasterIndex(g, x => x.Name, x => x.Id));
            var cropIndex = ImportMasterIndex(crops, x => x.Name, x => x.Id);
            var productIndex = ImportMasterIndex(products, x => x.Name, x => x.Id);
            var expenseIndex = ImportMasterIndex(expenseMasters, x => x.Name, x => x.Id);
            var userRows = await _db.Users.AsNoTracking().ToListAsync(ct);
            var employeeLogins = await _db.Employeelogins.AsNoTracking().ToListAsync(ct);
            var existing = await _db.Set<CSR1>().AsNoTracking().Where(x => x.SanctionNo != null && x.SanctionNo != "").Select(x => x.SanctionNo).ToListAsync(ct);
            var sanctions = existing.Select(ImportKey).ToHashSet();
            // BudgetProgramMains.FinancialYear and Programs are the same relations used by
            // BudgetController.GetApprovedPrograms. Office migration requires approved allocations;
            // HQ keeps its existing budget matching rules.
            var budgetParents = await _db.Set<BudgetProgramMains>().AsNoTracking()
                .Where(x => x.StateId == loginStateId && (scope == 3 || x.Status == BudgetProgramStatus.Approved))
                .Include(x => x.FinancialYear).Include(x => x.Programs).ToListAsync(ct);
            var scopedBudgetParents = budgetParents.Where(parent =>
                ImportId(parent, "RegionId") == (scope == 1 ? 0 : loginRegionId) &&
                ImportId(parent, "HeadQuartersId") == (scope == 3 ? loginHqId : 0)).ToList();
            string ResolveUser(string value, string label)
            {
                if (string.IsNullOrWhiteSpace(value)) throw new InvalidOperationException(label + " is missing.");
                var matches = userRows.Where(u => ImportKey(u.Id) == ImportKey(value) || ImportKey(u.UserName) == ImportKey(value)).Select(u => u.Id).Distinct().ToArray();
                if (matches.Length != 1) throw new InvalidOperationException(label + " does not uniquely match a current user.");
                return matches[0];
            }
            DateTime AuditDate(string value, string label)
            {
                if (!System.Text.RegularExpressions.Regex.IsMatch(value, @"(?:Z|[+-]\d{2}:\d{2})$", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ||
                    !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    throw new InvalidOperationException(label + " requires a verified historical timestamp with UTC offset.");
                return date.UtcDateTime;
            }
            bool MatchesYear(BudgetProgramMains parent, DateTime date)
            {
                var start = date.Month >= 4 ? date.Year : date.Year - 1;
                var wanted = $"{start % 100:D2}{(start + 1) % 100:D2}";
                var full = $"{start:D4}{start + 1:D4}";
                var value = System.Text.RegularExpressions.Regex.Replace(parent.FinancialYear?.Name ?? "", @"[^0-9]", "");
                return value == wanted || value == full;
            }
            decimal MonthlyCount(BudgetProgram b, int month) => month switch
            {
                1 => b.JanuaryCount,
                2 => b.FebruaryCount,
                3 => b.MarchCount,
                4 => b.AprilCount,
                5 => b.MayCount,
                6 => b.JuneCount,
                7 => b.JulyCount,
                8 => b.AugustCount,
                9 => b.SeptemberCount,
                10 => b.OctoberCount,
                11 => b.NovemberCount,
                12 => b.DecemberCount,
                _ => 0m
            };
            var accepted = new List<PreparedImport>();
            var errors = new List<string>();
            var warnings = new List<string>();
            var seen = new HashSet<string>();
            int total = 0, outside = 0, duplicate = 0, invalid = 0, matched = 0;
            var matchedRows = new List<object>();
            var expenseColumns = new[] { "Printing And Stationary", "Publicity Material", "Stage Arrangements", "Service Charges LCA", "Transport Rent", "Jeep Running Expenses", "Refreshments", "Inputs", "Photography", "Compliments", "OthersExpenses" };
            using var parser = new TextFieldParser(buffer, Encoding.UTF8, true, true);
            parser.SetDelimiters(","); parser.HasFieldsEnclosedInQuotes = true; parser.TrimWhiteSpace = false;
            var headers = parser.ReadFields()?.Select(x => x.Trim().TrimStart('\ufeff')).ToArray() ?? Array.Empty<string>();
            var required = new[] { "SlNo", "Month", "ProgramType", "ProgramName", "BudgetPerProgram", "TotalBudget", "State", "Region", "HQ", "Location", "SanctionNo", "RMApproval" }
                .Concat(expenseColumns).Concat(Enumerable.Range(1, 3).Select(i => "FocusedCrop" + i))
                .Concat(Enumerable.Range(1, 3).SelectMany(i => Enumerable.Range(1, 3).Select(j => $"FocusedProduct{i}{j}")));
            if (headers.Distinct(StringComparer.OrdinalIgnoreCase).Count() != headers.Length || required.Any(x => !headers.Contains(x, StringComparer.OrdinalIgnoreCase)))
                return BadRequest(new { message = "CSV headers do not match CSR1Programs.csv." });
            var columnIndexes = headers.Select((h, i) => (h, i)).ToDictionary(x => x.h, x => x.i, StringComparer.OrdinalIgnoreCase);
            var stateKey = ImportKey(stateName);
            var regionKey = ImportKey(regionName);
            var hqKey = ImportKey(hqName);
            try
            {
                while (!parser.EndOfData)
                {
                    ct.ThrowIfCancellationRequested();
                    var values = parser.ReadFields(); total++;
                    if (total > 50000) return BadRequest(new { message = "Maximum 50,000 rows allowed." });
                    if (values == null || values.Length != headers.Length) { invalid++; if (errors.Count < 100) errors.Add($"Record {total}: incorrect column count."); continue; }
                    string V(string key) => columnIndexes.TryGetValue(key, out var index) ? (values[index] ?? "").Trim() : "";
                    var csvState = ImportKey(V("State"));
                    var csvRegion = ImportKey(V("Region"));
                    var csvHq = ImportKey(V("HQ"));
                    bool stateOffice = csvHq == "STATE MDO" &&
                        (csvRegion == stateCode + " STATE MDO" || csvRegion == stateCode + " STATE MD");
                    if (csvState != stateKey ||
                        (scope == 1 && !stateOffice) ||
                        (scope >= 2 && csvRegion != regionKey) ||
                        (scope == 2 && csvHq != "REGION MDO") ||
                        (scope == 3 && csvHq != hqKey)) { outside++; continue; }
                    matched++;
                    var sl = V("SlNo"); var sanction = V("SanctionNo");
                    if (matchedRows.Count < 100) matchedRows.Add(new { slNo = sl, month = V("Month"), program = V("ProgramName"), budget = V("BudgetPerProgram"), sanctionNo = sanction });
                    if (!string.IsNullOrWhiteSpace(sanction) && sanctions.Contains(ImportKey(sanction))) { duplicate++; continue; }
                    try
                    {
                        if (string.IsNullOrWhiteSpace(sl) || !seen.Add(ImportKey(sl))) throw new InvalidOperationException("Missing or duplicate SlNo.");
                        bool officeImport = scope == 1 || scope == 2;
                        if (officeImport && !trustedOfficeSource)
                            throw new InvalidOperationException("Office historical source has not been reviewed for migration. No records saved.");
                        Headquarter? targetHq = null;
                        int? locationId = null;
                        if (!officeImport)
                        {
                            var matchingHqs = allowedHq.Values.Where(h => ImportKey(h.HeadquarterName) == ImportKey(V("HQ")) &&
                                h.Region != null && ImportKey(ImportName(h.Region, "RegionName")) == ImportKey(V("Region"))).ToList();
                            if (matchingHqs.Count != 1) throw new InvalidOperationException("HQ/region is missing, ambiguous or outside your authorized location.");
                            targetHq = matchingHqs[0];
                            // Skip Location Master validation for historical CSR1 import.
                            locationId = null;
                        }
                        // Office rows have no physical HQ. Keep original Location/District in Remarks.
                        // Do not fabricate a location FK or assign an unrelated HQ.
                        var person = V("ResponsiblePerson");
                        // Numeric legacy identifiers cannot be assumed to be current EmployeeInformation IDs.
                        // Use explicit current UserId / username when source identifiers are legacy.
                        var responsibleSource = V("ResponsibleUser") != "" ? V("ResponsibleUser") : person;
                        // Historical office import only: unresolved legacy personnel are optional.
                        string? responsible = null;
                        string responsibleNote = "";
                        if (responsibleSource != "")
                        {
                            try
                            {
                                responsible = ResolveUser(responsibleSource, "Responsible person");
                            }
                            catch (InvalidOperationException)
                            {
                                responsibleNote = $"Source responsible person '{responsibleSource}' does not uniquely match a current user; left unassigned.";
                            }
                        }
                        if (responsible != null && !employeeLogins.Any(e => e.UserId == responsible &&
                            (!officeImport ? e.HeadquartersId == targetHq!.Id :
                                (ImportId(e, "StateId") == loginStateId && (scope == 1 || ImportId(e, "RegionId") == loginRegionId)) ||
                                allowedHq.ContainsKey(ImportId(e, "HeadquartersId")))))
                        {
                            if (!officeImport)
                                throw new InvalidOperationException("Responsible person is not assigned to the matched login scope.");
                            responsible = null;
                            responsibleNote = $"Source responsible person '{responsibleSource}' is outside the matched login scope; left unassigned.";
                        }
                        if (responsibleNote.Length > 0 && warnings.Count < 100)
                            warnings.Add($"SlNo {sl}: {responsibleNote}");
                        var typeId = UniqueIndexedMaster(typeIndex, V("ProgramType"), "Program type");
                        if (!programIndexes.TryGetValue(typeId, out var programIndex))
                            throw new InvalidOperationException("Program is missing or ambiguous: " + V("ProgramName"));
                        var programId = UniqueIndexedMaster(programIndex, V("ProgramName"), "Program");
                        if (!DateTime.TryParseExact(V("Month"), "MMM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var month))
                            throw new InvalidOperationException("Month must be a valid abbreviated month (MMM).");
                        DateTime? actualProgramDate = null;
                        int programYear;
                        if (V("ProgramDate") != "")
                        {
                            if (!DateTime.TryParseExact(V("ProgramDate"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var suppliedDate) || suppliedDate.Month != month.Month)
                                throw new InvalidOperationException("ProgramDate, when supplied, must be yyyy-MM-dd and match Month.");
                            actualProgramDate = suppliedDate.Date;
                            programYear = suppliedDate.Year;
                        }
                        else
                        {
                            // Source convention: FY27 denotes FY 2026-27; Apr-Dec are 2026.
                            // This is a financial period, not an invented actual program date.
                            var fyMatch = System.Text.RegularExpressions.Regex.Match(sanction, @"^FY(?<end>[0-9]{2})/", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                            if (!fyMatch.Success)
                                throw new InvalidOperationException("Cannot resolve ProgramYear from the source sanction FY prefix.");
                            var fyEndYear = 2000 + int.Parse(fyMatch.Groups["end"].Value, CultureInfo.InvariantCulture);
                            programYear = month.Month >= 4 ? fyEndYear - 1 : fyEndYear;
                        }
                        var periodReference = new DateTime(programYear, month.Month, 1);
                        var importEntityType = _db.Model.FindEntityType(typeof(CSR1));
                        var responsibleProperty = importEntityType?.FindProperty(nameof(CSR1.ResponsiblePersonId));
                        if (responsible == null && responsibleProperty?.IsNullable != true)
                        {
                            // The existing normal save uses a string identifier. Empty is allowed only
                            // for a required string that is not a mapped FK; never invent an employee.
                            if (responsibleProperty?.ClrType != typeof(string) ||
                                importEntityType!.GetForeignKeys().Any(f => f.Properties.Contains(responsibleProperty)))
                                throw new InvalidOperationException("ResponsiblePersonId cannot store an empty value under the existing EF constraints.");
                            responsible = "";
                        }
                        var dateIsNullable = importEntityType?.FindProperty(nameof(CSR1.CSR1Date))?.IsNullable == true &&
                            Nullable.GetUnderlyingType(typeof(CSR1).GetProperty(nameof(CSR1.CSR1Date))!.PropertyType) == typeof(DateTime);
                        bool periodPlaceholder = actualProgramDate == null && !dateIsNullable;
                        // Bulk import only: use the financial period reference when the existing schema requires a date.
                        // Warnings and Remarks explicitly identify this as a placeholder, not an event date.
                        // Scope 1: state office (no region/HQ). Scope 2: region office (no HQ).
                        // Scope 3: exact physical HQ. No new BudgetProgram or parent is created.
                        var matchingBudgets = scopedBudgetParents.Where(parent => MatchesYear(parent, periodReference))
                            .SelectMany(parent => parent.Programs)
                            .Where(b => b.ProgramId == programId)
                            .ToList();
                        // Historical office import only: a monthly plan count is not mandatory.
                        // Prefer a unique monthly allocation when multiple annual candidates exist.
                        // Never choose an arbitrary allocation or attach another office's budget.
                        if (officeImport && matchingBudgets.Count > 1)
                        {
                            var monthMatches = matchingBudgets.Where(b => MonthlyCount(b, month.Month) > 0).ToList();
                            if (monthMatches.Count == 1) matchingBudgets = monthMatches;
                        }
                        if (!officeImport && matchingBudgets.Count != 1)
                            throw new InvalidOperationException("No unique program budget allocation for the matched HQ and financial year.");
                        // Historical office imports may remain unlinked when no unique allocation exists.
                        var budget = matchingBudgets.Count == 1 ? matchingBudgets[0] : null;
                        var budgetProperty = typeof(CSR1).GetProperty(nameof(CSR1.BudgetProgramId))!;
                        if (officeImport && budget == null &&
                            (importEntityType?.FindProperty(nameof(CSR1.BudgetProgramId))?.IsNullable != true ||
                             Nullable.GetUnderlyingType(budgetProperty.PropertyType) != typeof(int)))
                            throw new InvalidOperationException("Historical import can skip budget matching, but BudgetProgramId is non-nullable in the EF model. A reviewed nullable relationship change is required before saving unlinked records.");
                        string budgetNote = budget == null ?
                            (matchingBudgets.Count > 1 ? "Multiple approved office allocations; no unique link established. " : "No matching approved office allocation. ") +
                            "BudgetProgramId is NULL; excluded from linked budget utilization." :
                            officeImport && MonthlyCount(budget, month.Month) <= 0 ? "Linked to unique approved annual office allocation; no positive monthly planned count." : "";
                        decimal Amount(string key)
                        {
                            if (V(key) == "") return 0m;
                            if (!decimal.TryParse(V(key), NumberStyles.Number, CultureInfo.InvariantCulture, out var a) || a < 0) throw new InvalidOperationException("Invalid amount: " + key);
                            return a;
                        }
                        var sourceBudgetPerProgram = Amount("BudgetPerProgram");
                        var sourceTotalBudget = Amount("TotalBudget");
                        // Reviewed historical office rows represent one source program.
                        // Keep the existing strict HQ import rule unchanged.
                        var budgetAmount = officeImport ? sourceTotalBudget : sourceBudgetPerProgram;
                        if (officeImport)
                        {
                            if (budgetAmount <= 0)
                                throw new InvalidOperationException("Total budget must be greater than zero.");
                            if (sourceBudgetPerProgram != sourceTotalBudget && warnings.Count < 100)
                                warnings.Add($"SlNo {sl}: BudgetPerProgram {sourceBudgetPerProgram:N2} differs from TotalBudget {sourceTotalBudget:N2}. TotalBudget used for historical office import.");
                        }
                        else if (budgetAmount <= 0 || budgetAmount != sourceTotalBudget)
                            throw new InvalidOperationException("Budget per program and total budget must agree for one-row/one-program import.");
                        var ep = new List<CSR1Expenses>();
                        foreach (var col in expenseColumns)
                        {
                            var a = Amount(col); if (a == 0) continue;
                            var expName = col == "OthersExpenses" ? "Others" : col;
                            var id = UniqueIndexedMaster(expenseIndex, expName, "Expense");
                            ep.Add(new CSR1Expenses { ExpenseId = id, ExpenseAmount = a, IsActive = true });
                        }
                        if (ep.Sum(x => x.ExpenseAmount) != budgetAmount || ep.Select(x => x.ExpenseId).Distinct().Count() != ep.Count) throw new InvalidOperationException("Expense breakdown does not equal budget or has duplicate expense mapping.");
                        var c = new int[3][]; var p = new int[3][];
                        for (int i = 1; i <= 3; i++)
                        {
                            var crop = V("FocusedCrop" + i);
                            c[i - 1] = crop == "" ? Array.Empty<int>() : new[] { UniqueIndexedMaster(cropIndex, crop, "Crop") };
                            p[i - 1] = Enumerable.Range(1, 3).Select(j => V($"FocusedProduct{i}{j}")).Where(x => x != "").Select(x => UniqueIndexedMaster(productIndex, NormalizeImportProductName(x), "Product")).Distinct().ToArray();
                            if ((c[i - 1].Length == 0) != (p[i - 1].Length == 0) || (i == 1 && c[i - 1].Length == 0)) throw new InvalidOperationException("Incomplete crop/product focus group " + i);
                        }
                        var status = ImportKey(V("RMApproval")) switch { "APPROVED" => CSR1Status.Approved, "REJECTED" => CSR1Status.Rejected, _ => throw new InvalidOperationException("Blank/unknown historical approval status requires separate review.") };
                        if (string.IsNullOrWhiteSpace(sanction)) throw new InvalidOperationException("Missing sanction number; no safe duplicate key.");
                        if (officeImport)
                        {
                            // Approved or Rejected is transcribed from the reviewed legacy export.
                            // Do not create approval/rejection details or invent original actors.
                            // ApprovedRs mismatches remain informational for historical office imports.

                            // Approved amount mismatch is informational only.
                            var sourceApprovedAmount = Amount("ApprovedRs");

                            if (sourceApprovedAmount != budgetAmount)
                            {
                                if (warnings.Count < 100)
                                {
                                    warnings.Add(
                                        $"SlNo {sl}: ApprovedRs differs from " +
                                        $"program budget. Source ApprovedRs: " +
                                        $"{sourceApprovedAmount:N2}, " +
                                        $"Budget: {budgetAmount:N2}. " +
                                        "Allowed for historical bulk import.");
                                }
                            }
                            var importedAt = DateTime.UtcNow;
                            var officeName = scope == 1 ? "State MDO" : "Region MDO";
                            var officeEntity = new CSR1
                            {
                                ProgramId = programId,
                                NumberOfPrograms = 1,
                                Budget = budgetAmount,
                                HeadquarterId = null,
                                LocationId = null,
                                ResponsiblePersonId = responsible!,
                                ProgramMonth = month.Month,
                                ProgramYear = programYear,
                                SanctionNo = sanction,
                                Status = status,
                                IsActive = true,
                                // This is the creation of the imported DB row, not the historical submission.
                                CreatedBy = userId,
                                CreatedAt = importedAt,
                                UpdatedBy = userId,
                                UpdatedAt = importedAt,
                                Remarks = $"Historical office import; SlNo {sl}; {officeName}; source {V("State")}/{V("Region")}/{V("HQ")}; location {V("Location")}; district {V("District")}; source RMApproval {V("RMApproval")}; ApprovedRs {V("ApprovedRs")}; source SubmittedBy {V("SubmittedBy")}; MDEntry {V("MDEntry")}; RMEntry {V("RMEntry")}; original creator/approval actor and timestamps not verified; actual program date {(actualProgramDate.HasValue ? "provided" : periodPlaceholder ? "not recorded; stored date is month-start placeholder" : "not recorded")}."
                            };
                            if (sourceBudgetPerProgram != sourceTotalBudget)
                                officeEntity.Remarks += $" Source BudgetPerProgram {sourceBudgetPerProgram.ToString(CultureInfo.InvariantCulture)}; TotalBudget {sourceTotalBudget.ToString(CultureInfo.InvariantCulture)} used as Budget.";
                            if (responsibleNote.Length > 0)
                                officeEntity.Remarks += " " + responsibleNote;
                            budgetProperty.SetValue(officeEntity, budget == null ? null : (object)budget.Id);
                            if (budgetNote.Length > 0)
                            {
                                officeEntity.Remarks += " " + budgetNote;
                                if (warnings.Count < 100) warnings.Add($"SlNo {sl}: {budgetNote}");
                            }
                            typeof(CSR1).GetProperty(nameof(CSR1.CSR1Date))!.SetValue(officeEntity,
                                actualProgramDate ?? (periodPlaceholder ? periodReference : (DateTime?)null));
                            if (warnings.Count < 100)
                                warnings.Add($"SlNo {sl}: historical {status} status copied from reviewed CSV; original approval/rejection actor not recorded. " +
                                    (periodPlaceholder ? $"CSR1Date = {periodReference:yyyy-MM-dd} (month-start placeholder, not actual date). " : "") +
                                    (string.IsNullOrEmpty(responsible) ? "Responsible person not recorded. " : "") +
                                    "Original location retained in Remarks; no physical HQ/location FK assigned.");
                            accepted.Add(new PreparedImport { Master = officeEntity, Crops = c, Products = p, Expenses = ep });
                            sanctions.Add(ImportKey(sanction));
                            continue;
                        }
                        var creator = ResolveUser(V("OriginalCreator"), "Original creator");
                        var originalCreatedAt = AuditDate(V("OriginalCreatedAt"), "OriginalCreatedAt");
                        var creatorRow = userRows.Single(u => u.Id == creator);
                        if (ResolveCSR1Scope(creatorRow.Role.ToString(), targetHq!.Id) != "HQ" ||
                            !employeeLogins.Any(e => e.UserId == creator && e.HeadquartersId == targetHq.Id))
                            throw new InvalidOperationException("Historical creator is not a verified HQ-scope user for this HQ.");
                        if (IsThreeLevelApplication(originalCreatedAt, cutoff))
                            throw new InvalidOperationException("Three-level historical approval details require separate migration review.");
                        // Only terminal approved legacy rows with full verified audit fields are saved.
                        if (status != CSR1Status.Approved) throw new InvalidOperationException("Rejected history requires a separately reviewed rejection mapping.");
                        var approver = ResolveUser(V("ApprovedBy"), "Historical approver");
                        var approvedAt = AuditDate(V("ApprovedAt"), "ApprovedAt");
                        var validator = ResolveUser(V("ValidateBy"), "Historical validator");
                        var validateAt = AuditDate(V("ValidateAt"), "ValidateAt");
                        var approverRole = ImportKey(userRows.Single(u => u.Id == approver).Role.ToString());
                        var validatorRole = ImportKey(userRows.Single(u => u.Id == validator).Role.ToString());
                        if (approverRole != "RM" && approverRole != "RMD" && approverRole != "RMDO") throw new InvalidOperationException("Historical approver role is not a regional approver.");
                        if (validatorRole != "MO") throw new InvalidOperationException("Historical validator role is not MO.");
                        if (!employeeLogins.Any(e => e.UserId == validator && e.HeadquartersId == targetHq.Id) ||
                            !employeeLogins.Any(e => e.UserId == approver && (ImportId(e, "RegionId") == targetHq.RegionId || hqs.Any(h => h.Id == e.HeadquartersId && h.RegionId == targetHq.RegionId))))
                            throw new InvalidOperationException("Historical approver/validator assignments cannot be verified.");
                        if (originalCreatedAt > validateAt || validateAt > approvedAt || approvedAt > DateTime.UtcNow)
                            throw new InvalidOperationException("Historical audit timestamps are not chronological.");
                        var entity = new CSR1
                        {
                            ProgramId = programId,
                            BudgetProgramId = budget!.Id,
                            NumberOfPrograms = 1,
                            Budget = budgetAmount,
                            HeadquarterId = targetHq.Id,
                            LocationId = locationId,
                            ResponsiblePersonId = responsible!,
                            ProgramMonth = month.Month,
                            ProgramYear = programYear,
                            SanctionNo = sanction,
                            Status = status,
                            IsActive = true,
                            CreatedBy = creator,
                            CreatedAt = originalCreatedAt,
                            UpdatedBy = userId,
                            UpdatedAt = DateTime.UtcNow,
                            Remarks = $"Historical import; source SlNo {sl}; source RMApproval {V("RMApproval")}.",
                            ValidateAt = validateAt,
                            ValidateBy = validator,
                            ApprovedBy = approver,
                            ApprovedAt = approvedAt
                        };
                        // Reflection permits compiling against either DateTime or DateTime?;
                        // the nullability guard above prevents default/sentinel dates being saved.
                        typeof(CSR1).GetProperty(nameof(CSR1.CSR1Date))!.SetValue(entity,
                            actualProgramDate ?? (periodPlaceholder ? periodReference : (DateTime?)null));
                        if (periodPlaceholder && warnings.Count < 100)
                            warnings.Add($"SlNo {sl}: CSR1Date = {periodReference:yyyy-MM-dd} (month-start placeholder, not actual date).");
                        if (periodPlaceholder) entity.Remarks += " Actual program date not recorded; CSR1Date is month-start placeholder.";
                        accepted.Add(new PreparedImport { Master = entity, Crops = c, Products = p, Expenses = ep });
                        sanctions.Add(ImportKey(sanction));
                    }
                    catch (InvalidOperationException ex) { invalid++; if (errors.Count < 100) errors.Add($"SlNo {sl}: {ex.Message}"); }
                }
            }
            catch (MalformedLineException) { return BadRequest(new { message = "Malformed CSV. No records saved." }); }
            if (!confirm || invalid > 0 || accepted.Count == 0)
                return Ok(new
                {
                    message = invalid > 0 ? "Resolve invalid matched rows before confirmation. No records saved." :
                    !canConfirm ? "Preview complete. Historical write permission is missing; contact the administrator." :
                    accepted.Count == 0 ? "No new eligible records." : "Preview complete. Confirm Import to save.",
                    total,
                    outside,
                    matched,
                    matchedRows,
                    duplicate,
                    invalid,
                    eligible = accepted.Count,
                    imported = 0,
                    canConfirm = canConfirm && invalid == 0 && accepted.Count > 0,
                    errors,
                    warnings,
                    permissionMissing = !canConfirm
                });
            // Atomic persistence. Serializable isolation + existing-sanction recheck protects concurrent imports.
            await using var tx = await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
            try
            {
                var currentSanctions = (await _db.Set<CSR1>().AsNoTracking().Where(x => x.SanctionNo != null && x.SanctionNo != "").Select(x => x.SanctionNo).ToListAsync(ct)).Select(ImportKey).ToHashSet();
                if (accepted.Any(x => currentSanctions.Contains(ImportKey(x.Master.SanctionNo)))) return Conflict(new { message = "Another import saved matching sanctions. Preview again; no records saved." });
                _db.Set<CSR1>().AddRange(accepted.Select(x => x.Master));
                await _db.SaveChangesAsync(ct);
                foreach (var item in accepted)
                {
                    var id = item.Master.Id;
                    foreach (var e in item.Expenses) e.CSR1Id = id;
                    _db.Set<CSR1Expenses>().AddRange(item.Expenses);
                    _db.Set<CSR1Products1>().Add(new CSR1Products1 { CSR1Id = id, CropId = item.Crops[0], ProductId = item.Products[0], IsActive = true });
                    if (item.Crops[1].Length > 0) _db.Set<CSR1Products2>().Add(new CSR1Products2 { CSR1Id = id, CropId = item.Crops[1], ProductId = item.Products[1], IsActive = true });
                    if (item.Crops[2].Length > 0) _db.Set<CSR1Products3>().Add(new CSR1Products3 { CSR1Id = id, CropId = item.Crops[2], ProductId = item.Products[2], IsActive = true });
                }
                await _db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
                return Ok(new { message = "Historical CSR-1 import saved.", total, outside, matched, matchedRows, duplicate, invalid, eligible = accepted.Count, imported = accepted.Count, errors, warnings });
            }
            catch (Exception ex) when (ex is DbUpdateException || ex is System.Data.Common.DbException)
            { await tx.RollbackAsync(CancellationToken.None); return Conflict(new { message = "Database rejected the import. Transaction rolled back; check server logs and constraints." }); }
        }

    }
}
