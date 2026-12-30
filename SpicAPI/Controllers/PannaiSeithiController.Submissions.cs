using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;

namespace SpicAPI.Controllers
{
    // Field collection submissions (receipts collected + payment + courier) and Office ID verification,
    // which issues one registration number per verified receipt.
    public partial class PannaiSeithiController
    {
        private async Task<IQueryable<PannaiSubmission>> ScopedSubmissionsAsync()
        {
            var allocIds = (await ScopedAllocationsAsync()).Where(a => a.Level == PannaiLevel.Field).Select(a => a.Id);
            return _db.PannaiSubmissions.AsNoTracking().Where(s => allocIds.Contains(s.AllocationId));
        }

        [HttpGet("submissions")]
        public async Task<IActionResult> Submissions([FromQuery] PannaiSubmissionStatus? status, [FromQuery] int? allocationId,
            [FromQuery] int? regionId, [FromQuery] bool mine = false)
        {
            var q = await ScopedSubmissionsAsync();
            if (status is PannaiSubmissionStatus st) q = q.Where(s => s.Status == st);
            if (allocationId is int a) q = q.Where(s => s.AllocationId == a);
            if (regionId is int r) q = q.Where(s => s.RegionId == r);
            if (mine) { var me = Uid(); q = q.Where(s => s.SubmittedByUserId == me); }
            return Ok(await SubmissionDtosAsync(q.OrderByDescending(s => s.SubmittedAt)));
        }

        [HttpGet("submissions/{id:int}")]
        public async Task<IActionResult> Submission(int id)
        {
            var list = await SubmissionDtosAsync((await ScopedSubmissionsAsync()).Where(s => s.Id == id));
            return list.Count == 0 ? Missing("Submission") : Ok(list[0]);
        }

        /// <summary>Editable (Pending/Clarification) vs reviewable (also PartiallyVerified) are now an
        /// explicit allow-list rather than "!= Verified", so a new status value can never silently fall
        /// into either bucket by accident.</summary>
        private static bool IsEditableStatus(PannaiSubmissionStatus s) => s is PannaiSubmissionStatus.Pending or PannaiSubmissionStatus.Clarification;
        private static bool IsReviewableStatus(PannaiSubmissionStatus s) => s is PannaiSubmissionStatus.Pending or PannaiSubmissionStatus.Clarification or PannaiSubmissionStatus.PartiallyVerified;

        private sealed record SubRegRow(int ReceiptNo, string RegistrationNo, int? RegistrationSeq);

        /// <summary>The submission's registration numbers, grouped into their real contiguous runs by
        /// RegistrationSeq (NOT by ReceiptNo, which may have gaps even inside one run). A submission
        /// with no RegistrationSeq on any row predates that column - it was necessarily registered in
        /// one single call before partial verification existed, so RegistrationFrom/To is already a
        /// safe, correct, single contiguous range for it and no grouping is needed.</summary>
        private static (string? Label, bool Contiguous) RegistrationDisplay(List<SubRegRow> subs, string? legacyFrom, string? legacyTo)
        {
            if (subs.Count == 0) return (null, true);
            if (subs.Any(x => x.RegistrationSeq is null))
                return (string.IsNullOrWhiteSpace(legacyTo) || legacyTo == legacyFrom ? legacyFrom : $"{legacyFrom} - {legacyTo}", true);
            var ordered = subs.OrderBy(x => x.RegistrationSeq!.Value).ToList();
            var runs = new List<List<SubRegRow>>();
            foreach (var x in ordered)
            {
                if (runs.Count > 0 && x.RegistrationSeq == runs[^1][^1].RegistrationSeq + 1) runs[^1].Add(x);
                else runs.Add(new List<SubRegRow> { x });
            }
            var label = string.Join(", ", runs.Select(r => r.Count == 1 ? r[0].RegistrationNo : $"{r[0].RegistrationNo} - {r[^1].RegistrationNo}"));
            return (label, runs.Count <= 1);
        }

        private async Task<List<PsSubmissionDto>> SubmissionDtosAsync(IQueryable<PannaiSubmission> query)
        {
            var rows = await query.Include(s => s.Files).ToListAsync();
            if (rows.Count == 0) return new();
            var allocIds = rows.Select(s => s.AllocationId).Distinct().ToList();
            var allocs = await _db.PannaiAllocations.AsNoTracking().Where(a => allocIds.Contains(a.Id)).ToDictionaryAsync(a => a.Id);
            var stockIds = allocs.Values.Select(a => a.StockId).Distinct().ToList();
            var stocks = await _db.PannaiReceiptStocks.AsNoTracking().Include(s => s.Plan).Where(s => stockIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id);
            var tillDate = await _db.PannaiSubmissions.AsNoTracking().Where(s => allocIds.Contains(s.AllocationId))
                .GroupBy(s => s.AllocationId).Select(g => new { g.Key, Sum = g.Sum(s => s.CollectedTo - s.CollectedFrom + 1) }).ToDictionaryAsync(x => x.Key, x => x.Sum);
            var subIds = rows.Select(s => s.Id).ToList();
            var entries = await _db.PannaiSubscriptions.AsNoTracking().Where(s => subIds.Contains(s.SubmissionId))
                .GroupBy(s => s.SubmissionId)
                .Select(g => new { g.Key, Total = g.Count(), Done = g.Count(x => x.EntryStatus == PannaiEntryStatus.Complete), Progress = g.Count(x => x.EntryStatus == PannaiEntryStatus.InProgress) })
                .ToDictionaryAsync(x => x.Key);
            // Verified quantity and the registration-range display both come from the actual
            // PannaiSubscription rows - never from ReceivedTo-ReceivedFrom+1, which cannot represent a
            // range with a hole in it once an exception exists.
            var subRegRows = await _db.PannaiSubscriptions.AsNoTracking().Where(x => subIds.Contains(x.SubmissionId))
                .Select(x => new { x.SubmissionId, x.ReceiptNo, x.RegistrationNo, x.RegistrationSeq }).ToListAsync();
            var subRegBySubmission = subRegRows.GroupBy(x => x.SubmissionId)
                .ToDictionary(g => g.Key, g => g.Select(x => new SubRegRow(x.ReceiptNo, x.RegistrationNo, x.RegistrationSeq)).ToList());
            var exceptionRows = await _db.PannaiReceiptExceptions.AsNoTracking()
                .Include(x => x.Attempts).ThenInclude(a => a.ProofFile)
                .Where(x => subIds.Contains(x.SubmissionId)).ToListAsync();
            var exceptionsBySubmission = exceptionRows.GroupBy(x => x.SubmissionId).ToDictionary(g => g.Key, g => g.ToList());
            var submitterIds = rows.Select(s => s.SubmittedByUserId).Distinct().ToList();
            var roles = await _db.Users.AsNoTracking().Where(u => submitterIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.Role);
            var names = await LocationNamesAsync();
            var me = Uid();
            var isOffice = await IsOfficeAsync();
            var officeScope = await OfficeRegionIdsAsync();

            return rows.Select(s =>
            {
                allocs.TryGetValue(s.AllocationId, out var alloc);
                PannaiReceiptStock? stock = null;
                if (alloc != null) stocks.TryGetValue(alloc.StockId, out stock);
                entries.TryGetValue(s.Id, out var e);
                var qty = s.CollectedTo - s.CollectedFrom + 1;
                var mySubs = subRegBySubmission.GetValueOrDefault(s.Id) ?? new();
                var (regLabel, regContiguous) = RegistrationDisplay(mySubs, s.RegistrationFrom, s.RegistrationTo);
                var myExceptions = exceptionsBySubmission.GetValueOrDefault(s.Id) ?? new();
                var openExceptions = myExceptions.Count(x => x.Status is not (PannaiExceptionStatus.Resolved or PannaiExceptionStatus.Cancelled));
                return new PsSubmissionDto
                {
                    Id = s.Id, SubmissionNo = s.SubmissionNo, AllocationId = s.AllocationId, AllocationNo = alloc?.AllocationNo ?? "",
                    AllocationFrom = alloc?.ReceiptFrom ?? 0, AllocationTo = alloc?.ReceiptTo ?? 0, ReceiptCode = stock?.ReceiptCode ?? "",
                    FyStartYear = stock?.FyStartYear ?? 0, PlanLabel = PlanLabel(stock?.Plan), PlanPrice = stock?.Plan?.Price ?? 0,
                    TargetDate = alloc?.TargetDate, RegionId = s.RegionId, RegionName = names.Region(s.RegionId), HqName = names.Hq(alloc?.HqId),
                    SubmittedByUserId = s.SubmittedByUserId, SubmittedByName = s.SubmittedByName,
                    SubmittedByRole = roles.TryGetValue(s.SubmittedByUserId, out var r) ? RoleLabel(r) : null, SubmittedAt = s.SubmittedAt,
                    CollectedFrom = s.CollectedFrom, CollectedTo = s.CollectedTo, BooksCollected = s.BooksCollected, CollectionAmount = s.CollectionAmount,
                    ExpectedAmount = qty * (stock?.Plan?.Price ?? 0), AllocationCollectedTillDate = tillDate.GetValueOrDefault(s.AllocationId),
                    PaymentMethod = s.PaymentMethod, PaymentDate = s.PaymentDate, PaymentReference = s.PaymentReference, BankName = s.BankName,
                    PaymentBy = s.PaymentBy, AccountedInFavourOf = s.AccountedInFavourOf,
                    CourierService = s.CourierService, CourierNumber = s.CourierNumber, CourierDate = s.CourierDate,
                    Status = s.Status, ReceivedCourierNo = s.ReceivedCourierNo, ReceivedDate = s.ReceivedDate, ReceivedFrom = s.ReceivedFrom, ReceivedTo = s.ReceivedTo,
                    OfficeRemarks = s.OfficeRemarks, EmployeeRemarks = s.EmployeeRemarks, ReviewedByName = s.ReviewedByName, ReviewedAt = s.ReviewedAt, VerifiedAt = s.VerifiedAt,
                    RegistrationFrom = s.RegistrationFrom, RegistrationTo = s.RegistrationTo,
                    RegistrationIsContiguous = regContiguous, RegistrationRangesLabel = regLabel,
                    VerifiedQty = mySubs.Count, OpenExceptionCount = openExceptions,
                    Exceptions = myExceptions.OrderBy(x => x.ReceiptNo).Select(x => new PsReceiptExceptionDto
                    {
                        Id = x.Id, SubmissionId = x.SubmissionId, ReceiptNo = x.ReceiptNo, Reason = x.Reason, Status = x.Status,
                        RaisedByName = x.RaisedByName, RaisedAt = x.RaisedAt, Remarks = x.Remarks,
                        ResolvedByName = x.ResolvedByName, ResolvedAt = x.ResolvedAt,
                        CancelledByName = x.CancelledByName, CancelledAt = x.CancelledAt, CancellationReason = x.CancellationReason,
                        CurrentAttemptCount = x.CurrentAttemptCount,
                        Attempts = x.Attempts.OrderBy(a => a.AttemptNo).Select(a => new PsResendAttemptDto
                        {
                            Id = a.Id, AttemptNo = a.AttemptNo, ResponseType = a.ResponseType, EmployeeRemarks = a.EmployeeRemarks,
                            ResendCourierNo = a.ResendCourierNo, ResendCourierDate = a.ResendCourierDate, ResendGroupId = a.ResendGroupId,
                            ProofFile = a.ProofFile is null ? null : new PsFileDto { Id = a.ProofFile.Id, Kind = a.ProofFile.Kind, FileName = a.ProofFile.FileName, Path = a.ProofFile.Path, SizeBytes = a.ProofFile.SizeBytes, UploadedAt = a.ProofFile.UploadedAt },
                            SentByName = a.SentByName, SentAt = a.SentAt, ReviewOutcome = a.ReviewOutcome,
                            ReviewedByName = a.ReviewedByName, ReviewedAt = a.ReviewedAt, ReviewRemarks = a.ReviewRemarks
                        }).ToList()
                    }).ToList(),
                    EntriesTotal = e?.Total ?? 0, EntriesCompleted = e?.Done ?? 0, EntriesInProgress = e?.Progress ?? 0,
                    CanEdit = s.SubmittedByUserId == me && IsEditableStatus(s.Status),
                    CanReview = isOffice && IsReviewableStatus(s.Status) && (officeScope is null || (s.RegionId is int rg && officeScope.Contains(rg))),
                    Files = s.Files.OrderBy(f => f.Id).Select(f => new PsFileDto { Id = f.Id, Kind = f.Kind, FileName = f.FileName, Path = f.Path, SizeBytes = f.SizeBytes, UploadedAt = f.UploadedAt }).ToList()
                };
            }).ToList();
        }

        [HttpPost("submissions")]
        public async Task<IActionResult> CreateSubmission([FromBody] PsSubmissionCreateDto dto)
        {
            var alloc = await _db.PannaiAllocations.AsNoTracking().FirstOrDefaultAsync(a => a.Id == dto.AllocationId && a.Level == PannaiLevel.Field);
            if (alloc is null) return Missing("Allocation");
            if (alloc.ToUserId != Uid()) return Forbid();
            var planPrice = await PlanPriceAsync(alloc.StockId);
            var error = ValidateSubmission(dto, alloc, planPrice);
            if (error != null) return Bad(error);

            await using var tx = await _db.Database.BeginTransactionAsync();
            await LockAsync(SubmissionLockKey);
            var clash = await CollectedClashAsync(alloc.Id, dto.CollectedFrom, dto.CollectedTo, null);
            if (clash != null) return Problem409(clash);
            var s = new PannaiSubmission
            {
                SubmissionNo = "TMP-" + Guid.NewGuid().ToString("N")[..16], AllocationId = alloc.Id, RegionId = alloc.RegionId,
                SubmittedByUserId = Uid(), SubmittedByName = await MyNameAsync()
            };
            Apply(s, dto);
            _db.PannaiSubmissions.Add(s);
            await _db.SaveChangesAsync();
            s.SubmissionNo = $"PSC{s.Id:D5}";
            await _db.SaveChangesAsync();
            await tx.CommitAsync();
            return Ok((await SubmissionDtosAsync(_db.PannaiSubmissions.AsNoTracking().Where(x => x.Id == s.Id)))[0]);
        }

        /// <summary>The submitter corrects a submission that Office ID has not verified (e.g. after a
        /// clarification request); a corrected submission goes back to Pending.</summary>
        [HttpPut("submissions/{id:int}")]
        public async Task<IActionResult> UpdateSubmission(int id, [FromBody] PsSubmissionCreateDto dto)
        {
            await using var tx = await _db.Database.BeginTransactionAsync();
            await LockAsync(SubmissionLockKey);
            var s = await _db.PannaiSubmissions.FirstOrDefaultAsync(x => x.Id == id);
            if (s is null) return Missing("Submission");
            if (s.SubmittedByUserId != Uid()) return Forbid();
            if (!IsEditableStatus(s.Status)) return Problem409("This submission is locked - the original collected range, payment and courier details can no longer be changed once any receipt has been verified.");
            var alloc = await _db.PannaiAllocations.AsNoTracking().FirstAsync(a => a.Id == s.AllocationId);
            dto.AllocationId = alloc.Id;
            var planPrice = await PlanPriceAsync(alloc.StockId);
            var error = ValidateSubmission(dto, alloc, planPrice);
            if (error != null) return Bad(error);
            var clash = await CollectedClashAsync(alloc.Id, dto.CollectedFrom, dto.CollectedTo, s.Id);
            if (clash != null) return Problem409(clash);
            Apply(s, dto);
            s.Status = PannaiSubmissionStatus.Pending;
            await _db.SaveChangesAsync();
            await tx.CommitAsync();
            return Ok((await SubmissionDtosAsync(_db.PannaiSubmissions.AsNoTracking().Where(x => x.Id == s.Id)))[0]);
        }

        private async Task<decimal> PlanPriceAsync(int stockId) =>
            await _db.PannaiReceiptStocks.AsNoTracking().Where(s => s.Id == stockId).Select(s => (decimal?)s.Plan.Price).FirstOrDefaultAsync() ?? 0;

        private static string? ValidateSubmission(PsSubmissionCreateDto dto, PannaiAllocation alloc, decimal planPrice)
        {
            if (dto.CollectedFrom <= 0 || dto.CollectedTo < dto.CollectedFrom) return "Enter a valid collected receipt range (From must not be greater than To).";
            if (dto.CollectedFrom < alloc.ReceiptFrom || dto.CollectedTo > alloc.ReceiptTo)
                return $"The collected receipt range must be within your allocation {alloc.ReceiptFrom} - {alloc.ReceiptTo}.";
            if (dto.BooksCollected < 0) return "Receipt books collected cannot be negative.";
            if (dto.CollectionAmount <= 0) return "Enter the collection amount.";
            if (planPrice > 0)
            {
                var qty = dto.CollectedTo - dto.CollectedFrom + 1;
                var expected = qty * planPrice;
                if (Math.Abs(dto.CollectionAmount - expected) > 0.01m)
                    return $"The collection amount must be {expected:0.00} ({qty} receipt(s) x {planPrice:0.00} per receipt).";
            }
            if (dto.PaymentDate == default) return "Enter the payment date.";
            if (dto.PaymentDate > DateOnly.FromDateTime(DateTime.Today)) return "The payment date cannot be in the future.";
            if (string.IsNullOrWhiteSpace(dto.PaymentReference)) return "Enter the transaction / cheque / DD number.";
            // Bank Name and Payment By are marked required in the Submit design and on the client form.
            if (string.IsNullOrWhiteSpace(dto.BankName)) return "Enter the bank name.";
            if (string.IsNullOrWhiteSpace(dto.PaymentBy)) return "Enter who made the payment (account holder name).";
            // Accounted In Favour Of is shown (and required) for Demand Draft only - hidden for Online
            // Transfer / Cheque on the client, so never required there.
            if (dto.PaymentMethod == PannaiPaymentMethod.DemandDraft && string.IsNullOrWhiteSpace(dto.AccountedInFavourOf))
                return "Enter whom the payment is accounted in favour of.";
            if (string.IsNullOrWhiteSpace(dto.CourierService)) return "Enter the courier service.";
            if (string.IsNullOrWhiteSpace(dto.CourierNumber)) return "Enter the courier / POD number.";
            return null;
        }

        private async Task<string?> CollectedClashAsync(int allocationId, int from, int to, int? exceptId)
        {
            var clash = await _db.PannaiSubmissions.AsNoTracking()
                .Where(s => s.AllocationId == allocationId && s.Id != (exceptId ?? 0) && s.CollectedFrom <= to && from <= s.CollectedTo)
                .Select(s => new { s.SubmissionNo, s.CollectedFrom, s.CollectedTo }).FirstOrDefaultAsync();
            return clash is null ? null : $"Receipts {from} - {to} overlap {clash.SubmissionNo} ({clash.CollectedFrom} - {clash.CollectedTo}), which is already submitted.";
        }

        private static void Apply(PannaiSubmission s, PsSubmissionCreateDto dto)
        {
            s.CollectedFrom = dto.CollectedFrom;
            s.CollectedTo = dto.CollectedTo;
            s.BooksCollected = dto.BooksCollected;
            s.CollectionAmount = dto.CollectionAmount;
            s.PaymentMethod = dto.PaymentMethod;
            s.PaymentDate = dto.PaymentDate;
            s.PaymentReference = Clean(dto.PaymentReference);
            s.BankName = Clean(dto.BankName);
            s.PaymentBy = Clean(dto.PaymentBy);
            // Belt-and-braces against a stale/buggy client payload: Online Transfer / Cheque never
            // store this field server-side either, regardless of what the request body contains -
            // only Demand Draft does.
            s.AccountedInFavourOf = dto.PaymentMethod == PannaiPaymentMethod.DemandDraft ? Clean(dto.AccountedInFavourOf) : null;
            s.CourierService = dto.CourierService.Trim();
            s.CourierNumber = dto.CourierNumber.Trim();
            s.CourierDate = dto.CourierDate;
            if (dto.EmployeeRemarks is not null) s.EmployeeRemarks = Clean(dto.EmployeeRemarks);
        }

        // ---------------------------------------------------------------- Office ID review

        [HttpPost("submissions/{id:int}/review")]
        public async Task<IActionResult> Review(int id, [FromBody] PsReviewDto dto)
        {
            await using var tx = await _db.Database.BeginTransactionAsync();
            await LockAsync(SubmissionLockKey);
            var s = await _db.PannaiSubmissions.FirstOrDefaultAsync(x => x.Id == id);
            if (s is null) return Missing("Submission");
            if (!await OfficeCoversRegionAsync(s.RegionId)) return Forbid();
            if (s.Status == PannaiSubmissionStatus.Verified) return Problem409("This submission is already verified.");
            // Once the first (partial) verification has happened, any remaining exception receipts are
            // resolved one at a time through the dedicated exception-review endpoint only - never by
            // calling this action again, which would try to re-register the whole remaining range.
            if (s.Status == PannaiSubmissionStatus.PartiallyVerified)
                return Problem409("This submission is partially verified. Resolve its open exceptions individually instead of verifying again.");

            s.ReceivedCourierNo = Clean(dto.ReceivedCourierNo) ?? s.ReceivedCourierNo;
            s.ReceivedDate = dto.ReceivedDate ?? s.ReceivedDate;
            s.ReceivedFrom = dto.ReceivedFrom ?? s.ReceivedFrom;
            s.ReceivedTo = dto.ReceivedTo ?? s.ReceivedTo;
            s.OfficeRemarks = Clean(dto.Remarks) ?? s.OfficeRemarks;
            s.ReviewedByUserId = Uid();
            s.ReviewedByName = await MyNameAsync();
            s.ReviewedAt = DateTime.UtcNow;

            if (dto.Action == PsReviewAction.Clarification)
            {
                if (string.IsNullOrWhiteSpace(dto.Remarks)) return Bad("Enter what needs clarification.");
                s.Status = PannaiSubmissionStatus.Clarification;
            }
            else if (dto.Action == PsReviewAction.Verify)
            {
                if (string.IsNullOrWhiteSpace(s.ReceivedCourierNo)) return Bad("Enter the received courier number.");
                if (s.ReceivedDate is null) return Bad("Enter the received date.");
                if (s.ReceivedFrom is not int rf || s.ReceivedTo is not int rt || rt < rf) return Bad("Enter the received receipt range.");
                if (rf < s.CollectedFrom || rt > s.CollectedTo) return Bad($"Received receipts must be within the collected range {s.CollectedFrom} - {s.CollectedTo}.");

                var alloc = await _db.PannaiAllocations.AsNoTracking().FirstAsync(a => a.Id == s.AllocationId);
                var stock = await _db.PannaiReceiptStocks.AsNoTracking().FirstAsync(x => x.Id == alloc.StockId);
                if (alloc.RegionId is not int regionId) return Problem409("This allocation has no region, so registration numbers cannot be issued.");
                var regionCode = (await _db.Regions.AsNoTracking().Where(r => r.Id == regionId).Select(r => r.RegionCode).FirstOrDefaultAsync())?.Trim().ToUpperInvariant();
                if (string.IsNullOrEmpty(regionCode))
                    return Problem409("This region has no Region Code in the Region master, so registration numbers (e.g. 26SLM01) cannot be issued. Set the Region Code first.");
                if (await _db.PannaiSubscriptions.AnyAsync(x => x.SubmissionId == s.Id)) return Problem409("Registration numbers were already issued for this submission.");

                // Re-read open exceptions here, under the lock, not from a pre-lock page load - a new
                // exception raised a moment ago must still be honoured.
                var openExceptionReceipts = await _db.PannaiReceiptExceptions.AsNoTracking()
                    .Where(x => x.SubmissionId == s.Id && x.Status != PannaiExceptionStatus.Resolved && x.Status != PannaiExceptionStatus.Cancelled)
                    .Select(x => x.ReceiptNo).ToListAsync();
                var toRegister = Enumerable.Range(rf, rt - rf + 1).Except(openExceptionReceipts).OrderBy(n => n).ToList();
                if (toRegister.Count == 0) return Bad("Every receipt in the received range has an open exception - nothing left to verify yet.");

                var count = toRegister.Count;
                // Atomic per (FY, region) counter: the row lock taken by ON CONFLICT DO UPDATE serialises
                // concurrent verifications, and RegistrationNo is unique as a second guard.
                var last = (await _db.Database.SqlQueryRaw<int>(
                    "INSERT INTO \"PannaiRegistrationCounters\" (\"FyStartYear\", \"RegionId\", \"LastSeq\") VALUES ({0}, {1}, {2}) " +
                    "ON CONFLICT (\"FyStartYear\", \"RegionId\") DO UPDATE SET \"LastSeq\" = \"PannaiRegistrationCounters\".\"LastSeq\" + EXCLUDED.\"LastSeq\" " +
                    "RETURNING \"LastSeq\" AS \"Value\"", stock.FyStartYear, regionId, count).ToListAsync()).Single();
                var first = last - count + 1;
                string RegNo(int seq) => $"{stock.FyStartYear % 100:00}{regionCode}{seq:00}";
                for (var i = 0; i < count; i++)
                {
                    _db.PannaiSubscriptions.Add(new PannaiSubscription
                    {
                        SubmissionId = s.Id, ReceiptNo = toRegister[i], RegistrationNo = RegNo(first + i), RegistrationSeq = first + i, RegionId = regionId,
                        FyStartYear = stock.FyStartYear, PlanId = stock.PlanId, EntryStatus = PannaiEntryStatus.NotStarted
                    });
                }
                // One counter draw is always contiguous, so RegistrationFrom/To is a genuinely safe
                // single range for this FIRST call, regardless of whether the receipt numbers it covers
                // have holes (toRegister may be non-contiguous; the registration numbers never are here).
                s.RegistrationFrom = RegNo(first);
                s.RegistrationTo = RegNo(last);
                s.Status = openExceptionReceipts.Count > 0 ? PannaiSubmissionStatus.PartiallyVerified : PannaiSubmissionStatus.Verified;
                s.VerifiedAt = s.Status == PannaiSubmissionStatus.Verified ? DateTime.UtcNow : null;
            }
            await _db.SaveChangesAsync();
            await tx.CommitAsync();
            return Ok((await SubmissionDtosAsync(_db.PannaiSubmissions.AsNoTracking().Where(x => x.Id == s.Id)))[0]);
        }

        // ---------------------------------------------------------------- files

        [HttpPost("submissions/{id:int}/files")]
        [RequestSizeLimit(25L * 1024 * 1024)]
        public async Task<IActionResult> Upload(int id, [FromQuery] PannaiFileKind kind, [FromForm] List<IFormFile> files)
        {
            var s = await _db.PannaiSubmissions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
            if (s is null) return Missing("Submission");
            if (s.SubmittedByUserId != Uid()) return Forbid();
            // A ResendProof upload belongs to the separate, still-open exception workflow, not to the
            // original submission - it must stay possible even once the original is locked. Every other
            // kind (the original Payment/Courier proof) is frozen the instant any receipt is verified.
            if (kind != PannaiFileKind.ResendProof && !IsEditableStatus(s.Status))
                return Problem409("This submission is locked - the original proof can no longer be changed once any receipt has been verified.");
            if (!Enum.IsDefined(kind)) return Bad("Unknown proof type.");
            if (files is null || files.Count == 0) return Bad("No file uploaded.");
            foreach (var f in files)
            {
                if (f.Length == 0 || f.Length > MaxFileBytes) return Bad($"\"{f.FileName}\" must be under 10 MB.");
                if (!AllowedExt.Contains(Path.GetExtension(f.FileName).ToLowerInvariant())) return Bad("Only PDF, JPG, PNG and WEBP files are allowed.");
                if (!await HasAllowedSignatureAsync(f)) return Bad($"\"{f.FileName}\" is not a valid PDF, JPG, PNG or WEBP file.");
            }
            var folder = Path.Combine(UploadsRoot(), "PannaiSeithi", id.ToString());
            Directory.CreateDirectory(folder);
            var name = await MyNameAsync();
            var saved = new List<PannaiFile>();
            foreach (var f in files)
            {
                var safe = $"{DateTime.UtcNow:yyyyMMddHHmmssfff}_{SafeName(f.FileName)}";
                await using (var stream = System.IO.File.Create(Path.Combine(folder, safe)))
                    await f.CopyToAsync(stream);
                var row = new PannaiFile { SubmissionId = id, Kind = kind, FileName = Path.GetFileName(f.FileName), Path = $"PannaiSeithi/{id}/{safe}", SizeBytes = f.Length, UploadedByName = name };
                _db.PannaiFiles.Add(row);
                saved.Add(row);
            }
            await _db.SaveChangesAsync();
            return Ok(saved.Select(f => new PsFileDto { Id = f.Id, Kind = f.Kind, FileName = f.FileName, Path = f.Path, SizeBytes = f.SizeBytes, UploadedAt = f.UploadedAt }).ToList());
        }

        /// <summary>The file's first bytes must match its type, so a renamed executable or HTML page
        /// cannot be stored as a "PDF" proof and later served to Office ID.</summary>
        private static async Task<bool> HasAllowedSignatureAsync(IFormFile file)
        {
            var head = new byte[12];
            await using var stream = file.OpenReadStream();
            var read = await stream.ReadAsync(head.AsMemory(0, head.Length));
            bool Starts(params byte[] sig) => read >= sig.Length && head.AsSpan(0, sig.Length).SequenceEqual(sig);
            return Path.GetExtension(file.FileName).ToLowerInvariant() switch
            {
                ".pdf" => Starts(0x25, 0x50, 0x44, 0x46),                       // %PDF
                ".png" => Starts(0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A),
                ".jpg" or ".jpeg" => Starts(0xFF, 0xD8, 0xFF),
                ".webp" => Starts(0x52, 0x49, 0x46, 0x46) && read >= 12 && head[8] == 0x57 && head[9] == 0x45 && head[10] == 0x42 && head[11] == 0x50,
                _ => false
            };
        }

        [HttpDelete("files/{id:int}")]
        public async Task<IActionResult> DeleteFile(int id)
        {
            var f = await _db.PannaiFiles.FirstOrDefaultAsync(x => x.Id == id);
            if (f is null) return Missing("File");
            var s = await _db.PannaiSubmissions.AsNoTracking().FirstAsync(x => x.Id == f.SubmissionId);
            if (s.SubmittedByUserId != Uid()) return Forbid();
            // Resend proofs are append-only history, same as the rest of a resend attempt - never
            // deletable through this generic endpoint, same as the original proof once locked.
            if (f.Kind == PannaiFileKind.ResendProof) return Problem409("A resend proof is part of the exception history and cannot be deleted.");
            if (!IsEditableStatus(s.Status)) return Problem409("This submission is locked - the original proof can no longer be changed once any receipt has been verified.");
            _db.PannaiFiles.Remove(f);
            await _db.SaveChangesAsync();
            return Ok(new { Success = true });
        }

        [HttpGet("file/{*path}")]
        public async Task<IActionResult> ViewFile(string path, [FromQuery] bool download = false)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Contains("..") || path.Contains(':') || !path.StartsWith("PannaiSeithi/", StringComparison.OrdinalIgnoreCase))
                return NotFound();
            var normalized = path.Replace('\\', '/').TrimStart('/');
            var owner = await _db.PannaiFiles.AsNoTracking().Where(f => f.Path == normalized)
                .Select(f => new { f.SubmissionId, f.AllocationId }).FirstOrDefaultAsync();
            if (owner is null) return NotFound();
            var allowed = owner.AllocationId is int allocId
                // Only people who can see the allocation may open its receipt copies.
                ? await (await ScopedAllocationsAsync()).AnyAsync(a => a.Id == allocId)
                // Only people who can see the submission may open its proofs.
                : owner.SubmissionId is int subId && await (await ScopedSubmissionsAsync()).AnyAsync(s => s.Id == subId);
            if (!allowed) return NotFound();
            var root = UploadsRoot();
            var full = Path.GetFullPath(Path.Combine(root, normalized.Replace('/', Path.DirectorySeparatorChar)));
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !System.IO.File.Exists(full)) return NotFound();
            var type = Path.GetExtension(full).ToLowerInvariant() switch
            {
                ".pdf" => "application/pdf", ".png" => "image/png", ".webp" => "image/webp", ".jpg" or ".jpeg" => "image/jpeg",
                _ => "application/octet-stream"
            };
            var name = Path.GetFileName(full);
            return download ? PhysicalFile(full, type, name.Length > 18 ? name[18..] : name) : PhysicalFile(full, type);
        }
    }
}
