using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;

namespace SpicAPI.Controllers
{
    // Receipt-level discrepancies (missing / damaged / wrong / extra serial numbers) raised by Office ID
    // against one submission, the employee's resend/dispute response, and Office ID's review of that
    // response. Quantity Mismatch, Courier Issue and Payment Issue are NOT handled here - they reuse the
    // existing whole-submission Request Clarification action in PannaiSeithiController.Submissions.cs.
    public partial class PannaiSeithiController
    {
        /// <summary>Office ID: flag one or more receipt numbers of a submission as missing / damaged /
        /// wrong / extra. Allowed while the submission is still eligible for (first) verification -
        /// Pending, Clarification or already PartiallyVerified (a later-discovered problem among the
        /// receipts not yet registered). Never for a receipt already registered, and never a second open
        /// exception for the same receipt (the filtered unique index also guards this).</summary>
        [HttpPost("submissions/{id:int}/exceptions")]
        public async Task<IActionResult> RaiseExceptions(int id, [FromBody] PsRaiseExceptionDto dto)
        {
            if (dto.ReceiptNumbers is null || dto.ReceiptNumbers.Count == 0) return Bad("Enter at least one receipt number.");
            if (dto.Reason is PannaiExceptionReason.Other && string.IsNullOrWhiteSpace(dto.Remarks)) return Bad("Enter the reason when choosing Other.");
            var numbers = dto.ReceiptNumbers.Distinct().OrderBy(n => n).ToList();

            await using var tx = await _db.Database.BeginTransactionAsync();
            await LockAsync(SubmissionLockKey);
            var s = await _db.PannaiSubmissions.FirstOrDefaultAsync(x => x.Id == id);
            if (s is null) return Missing("Submission");
            if (!await OfficeCoversRegionAsync(s.RegionId)) return Forbid();
            if (s.Status == PannaiSubmissionStatus.Verified) return Problem409("This submission is already fully verified; there is nothing left to flag.");
            foreach (var n in numbers)
            {
                if (n < s.CollectedFrom || n > s.CollectedTo) return Bad($"Receipt {n} is outside this submission's collected range {s.CollectedFrom} - {s.CollectedTo}.");
            }
            var alreadyRegistered = await _db.PannaiSubscriptions.AsNoTracking()
                .Where(x => x.SubmissionId == id && numbers.Contains(x.ReceiptNo)).Select(x => x.ReceiptNo).ToListAsync();
            if (alreadyRegistered.Count > 0) return Bad($"Receipt(s) {string.Join(", ", alreadyRegistered)} are already registered and cannot be flagged.");
            var alreadyOpen = await _db.PannaiReceiptExceptions.AsNoTracking()
                .Where(x => x.SubmissionId == id && numbers.Contains(x.ReceiptNo) && x.Status != PannaiExceptionStatus.Resolved && x.Status != PannaiExceptionStatus.Cancelled)
                .Select(x => x.ReceiptNo).ToListAsync();
            if (alreadyOpen.Count > 0) return Bad($"Receipt(s) {string.Join(", ", alreadyOpen)} already have an open exception.");

            var me = Uid();
            var name = await MyNameAsync();
            var now = DateTime.UtcNow;
            var created = numbers.Select(n => new PannaiReceiptException
            {
                SubmissionId = id, ReceiptNo = n, Reason = dto.Reason, Status = PannaiExceptionStatus.AwaitingEmployee,
                RaisedByUserId = me, RaisedByName = name, RaisedAt = now, Remarks = Clean(dto.Remarks)
            }).ToList();
            _db.PannaiReceiptExceptions.AddRange(created);
            await _db.SaveChangesAsync();
            await tx.CommitAsync();

            await NotifyPannaiSeithiAsync(
                recipientUserId: s.SubmittedByUserId,
                title: "Receipt discrepancy raised",
                body: $"{s.SubmissionNo}: Office ID flagged receipt{(numbers.Count == 1 ? "" : "s")} {string.Join(", ", numbers)} as {dto.Reason}. Open the submission to respond.",
                sourceKey: $"pannai:exception:raised:{string.Join("-", created.Select(x => x.Id))}");

            return Ok((await SubmissionDtosAsync(_db.PannaiSubmissions.AsNoTracking().Where(x => x.Id == id)))[0]);
        }

        /// <summary>Office ID: cancel an exception raised in error. Never silently registers the receipt -
        /// it still needs an explicit Verify / exception-resolution to be registered.</summary>
        [HttpPost("exceptions/{exceptionId:int}/cancel")]
        public async Task<IActionResult> CancelException(int exceptionId, [FromBody] PsCancelExceptionDto dto)
        {
            if (string.IsNullOrWhiteSpace(dto.CancellationReason)) return Bad("Enter why this exception is being cancelled.");
            await using var tx = await _db.Database.BeginTransactionAsync();
            await LockAsync(SubmissionLockKey);
            var ex = await _db.PannaiReceiptExceptions.FirstOrDefaultAsync(x => x.Id == exceptionId);
            if (ex is null) return Missing("Exception");
            var s = await _db.PannaiSubmissions.FirstOrDefaultAsync(x => x.Id == ex.SubmissionId);
            if (s is null) return Missing("Submission");
            if (!await OfficeCoversRegionAsync(s.RegionId)) return Forbid();
            if (ex.Status is PannaiExceptionStatus.Resolved or PannaiExceptionStatus.Cancelled) return Problem409("This exception is already closed.");

            ex.Status = PannaiExceptionStatus.Cancelled;
            ex.CancelledByUserId = Uid();
            ex.CancelledByName = await MyNameAsync();
            ex.CancelledAt = DateTime.UtcNow;
            ex.CancellationReason = dto.CancellationReason.Trim();
            await _db.SaveChangesAsync();
            await tx.CommitAsync();

            await NotifyPannaiSeithiAsync(s.SubmittedByUserId, "Discrepancy cancelled",
                $"{s.SubmissionNo}: the exception for receipt {ex.ReceiptNo} was cancelled by Office ID. No action is needed.",
                $"pannai:exception:cancelled:{ex.Id}");

            return Ok((await SubmissionDtosAsync(_db.PannaiSubmissions.AsNoTracking().Where(x => x.Id == s.Id)))[0]);
        }

        /// <summary>Employee: respond to one open exception with a resend (new courier details + proof,
        /// uploaded separately beforehand via POST submissions/{id}/files?kind=ResendProof) or a dispute
        /// (no courier fields). Always appends a new attempt row - never edits a previous one. Only the
        /// employee who owns the submission may respond, and only to an exception on their own
        /// submission.</summary>
        [HttpPost("exceptions/{exceptionId:int}/respond")]
        public async Task<IActionResult> RespondToException(int exceptionId, [FromBody] PsResendRequestDto dto)
        {
            if (dto.ResponseType == PannaiResendResponseType.Resend)
            {
                if (string.IsNullOrWhiteSpace(dto.ResendCourierNo)) return Bad("Enter the new courier number.");
                if (dto.ResendCourierDate is null) return Bad("Enter the new courier date.");
                if (dto.ProofFileId is null) return Bad("Upload the new courier proof first.");
            }
            else if (string.IsNullOrWhiteSpace(dto.EmployeeRemarks))
            {
                return Bad("Enter your remarks explaining the dispute.");
            }

            await using var tx = await _db.Database.BeginTransactionAsync();
            await LockAsync(SubmissionLockKey);
            var ex = await _db.PannaiReceiptExceptions.FirstOrDefaultAsync(x => x.Id == exceptionId);
            if (ex is null) return Missing("Exception");
            var s = await _db.PannaiSubmissions.FirstOrDefaultAsync(x => x.Id == ex.SubmissionId);
            if (s is null) return Missing("Submission");
            if (s.SubmittedByUserId != Uid()) return Forbid();
            if (ex.Status is PannaiExceptionStatus.Resolved or PannaiExceptionStatus.Cancelled) return Problem409("This exception is already closed.");

            PannaiFile? proof = null;
            if (dto.ProofFileId is int pfId)
            {
                proof = await _db.PannaiFiles.FirstOrDefaultAsync(f => f.Id == pfId && f.SubmissionId == s.Id && f.Kind == PannaiFileKind.ResendProof);
                if (proof is null) return Bad("Upload the new courier proof first.");
                if (await _db.PannaiReceiptResendAttempts.AnyAsync(a => a.ProofFileId == pfId)) return Bad("That proof is already attached to another resend attempt.");
            }

            var attemptNo = ex.CurrentAttemptCount + 1;
            var me = Uid();
            var name = await MyNameAsync();
            var attempt = new PannaiReceiptResendAttempt
            {
                ExceptionId = ex.Id, AttemptNo = attemptNo, ResponseType = dto.ResponseType,
                EmployeeRemarks = Clean(dto.EmployeeRemarks),
                ResendCourierNo = dto.ResponseType == PannaiResendResponseType.Resend ? dto.ResendCourierNo!.Trim() : null,
                ResendCourierDate = dto.ResponseType == PannaiResendResponseType.Resend ? dto.ResendCourierDate : null,
                ProofFileId = proof?.Id,
                SentByUserId = me, SentByName = name, SentAt = DateTime.UtcNow
            };
            _db.PannaiReceiptResendAttempts.Add(attempt);
            ex.CurrentAttemptCount = attemptNo;
            ex.Status = dto.ResponseType == PannaiResendResponseType.Resend ? PannaiExceptionStatus.Resent : PannaiExceptionStatus.AwaitingEmployee;
            await _db.SaveChangesAsync();
            await tx.CommitAsync();

            await NotifyOfficeForSubmissionAsync(s, "Resend submitted",
                $"{s.SubmissionNo}: {name} responded to the receipt {ex.ReceiptNo} exception ({(dto.ResponseType == PannaiResendResponseType.Resend ? "resend" : "dispute")}). Review it.",
                $"pannai:exception:attempt:{attempt.Id}:submitted");

            return Ok((await SubmissionDtosAsync(_db.PannaiSubmissions.AsNoTracking().Where(x => x.Id == s.Id)))[0]);
        }

        /// <summary>Employee: respond to several open exceptions of the same submission in one physical
        /// courier parcel - one shared courier number/date/proof, but one PannaiReceiptResendAttempt row
        /// per exception (RespondToException's single-exception path is preserved unchanged and still
        /// used by older clients / single-receipt resends). Validates ownership, eligibility and
        /// concurrency exactly like the single path, then creates every attempt in one transaction so a
        /// failed grouped submission cannot leave a partial result.</summary>
        [HttpPost("exceptions/respond-group")]
        public async Task<IActionResult> RespondToExceptionsGroup([FromBody] PsGroupedResendRequestDto dto)
        {
            var ids = (dto.ExceptionIds ?? new()).Distinct().ToList();
            if (ids.Count == 0) return Bad("Select at least one receipt to resend.");
            if (dto.ResponseType == PannaiResendResponseType.Resend)
            {
                if (string.IsNullOrWhiteSpace(dto.ResendCourierNo)) return Bad("Enter the new courier number.");
                if (dto.ResendCourierDate is null) return Bad("Enter the new courier date.");
                if (dto.ProofFileId is null) return Bad("Upload the new courier proof first.");
            }
            else if (string.IsNullOrWhiteSpace(dto.EmployeeRemarks))
            {
                return Bad("Enter your remarks explaining the dispute.");
            }

            await using var tx = await _db.Database.BeginTransactionAsync();
            await LockAsync(SubmissionLockKey);
            var exceptions = await _db.PannaiReceiptExceptions.Where(x => ids.Contains(x.Id)).ToListAsync();
            if (exceptions.Count != ids.Count) return Missing("Exception");
            var submissionIds = exceptions.Select(x => x.SubmissionId).Distinct().ToList();
            if (submissionIds.Count != 1) return Bad("All selected receipts must belong to the same submission.");
            var s = await _db.PannaiSubmissions.FirstOrDefaultAsync(x => x.Id == submissionIds[0]);
            if (s is null) return Missing("Submission");
            if (s.SubmittedByUserId != Uid()) return Forbid();
            var closed = exceptions.Where(x => x.Status is PannaiExceptionStatus.Resolved or PannaiExceptionStatus.Cancelled).Select(x => x.ReceiptNo).ToList();
            if (closed.Count > 0) return Problem409($"Receipt(s) {string.Join(", ", closed)} already have a closed exception.");

            PannaiFile? proof = null;
            if (dto.ProofFileId is int pfId)
            {
                proof = await _db.PannaiFiles.FirstOrDefaultAsync(f => f.Id == pfId && f.SubmissionId == s.Id && f.Kind == PannaiFileKind.ResendProof);
                if (proof is null) return Bad("Upload the new courier proof first.");
                if (await _db.PannaiReceiptResendAttempts.AnyAsync(a => a.ProofFileId == pfId)) return Bad("That proof is already attached to another resend attempt.");
            }

            var me = Uid();
            var name = await MyNameAsync();
            var now = DateTime.UtcNow;
            // One id per call, shared by every attempt it creates - the only safe "these are one
            // physical parcel" signal for the UI (never infer grouping from a matching courier number).
            var groupId = Guid.NewGuid();
            var created = new List<PannaiReceiptResendAttempt>();
            foreach (var ex in exceptions)
            {
                var attemptNo = ex.CurrentAttemptCount + 1;
                var attempt = new PannaiReceiptResendAttempt
                {
                    ExceptionId = ex.Id, AttemptNo = attemptNo, ResponseType = dto.ResponseType,
                    EmployeeRemarks = Clean(dto.EmployeeRemarks), ResendGroupId = groupId,
                    ResendCourierNo = dto.ResponseType == PannaiResendResponseType.Resend ? dto.ResendCourierNo!.Trim() : null,
                    ResendCourierDate = dto.ResponseType == PannaiResendResponseType.Resend ? dto.ResendCourierDate : null,
                    ProofFileId = proof?.Id,
                    SentByUserId = me, SentByName = name, SentAt = now
                };
                created.Add(attempt);
                ex.CurrentAttemptCount = attemptNo;
                ex.Status = dto.ResponseType == PannaiResendResponseType.Resend ? PannaiExceptionStatus.Resent : PannaiExceptionStatus.AwaitingEmployee;
            }
            _db.PannaiReceiptResendAttempts.AddRange(created);
            await _db.SaveChangesAsync();
            await tx.CommitAsync();

            var receiptNos = string.Join(", ", exceptions.Select(x => x.ReceiptNo).OrderBy(n => n));
            await NotifyOfficeForSubmissionAsync(s, "Resend submitted",
                $"{s.SubmissionNo}: {name} responded to {exceptions.Count} receipt exception{(exceptions.Count == 1 ? "" : "s")} ({receiptNos}) in one parcel ({(dto.ResponseType == PannaiResendResponseType.Resend ? "resend" : "dispute")}). Review it.",
                $"pannai:exception:group:{string.Join("-", created.Select(x => x.ExceptionId))}:submitted");

            return Ok((await SubmissionDtosAsync(_db.PannaiSubmissions.AsNoTracking().Where(x => x.Id == s.Id)))[0]);
        }

        /// <summary>Office ID: review one resend/dispute attempt. Accepted resolves the exception and
        /// registers that single receipt number exactly once (idempotent - a repeat call on an already
        /// Resolved exception is rejected); StillMissing/Rejected leave the exception open for another
        /// attempt. Flips the submission from PartiallyVerified to Verified once no open exception
        /// remains.</summary>
        [HttpPost("attempts/{attemptId:int}/review")]
        public async Task<IActionResult> ReviewAttempt(int attemptId, [FromBody] PsReviewAttemptDto dto)
        {
            await using var tx = await _db.Database.BeginTransactionAsync();
            await LockAsync(SubmissionLockKey);
            var attempt = await _db.PannaiReceiptResendAttempts.FirstOrDefaultAsync(x => x.Id == attemptId);
            if (attempt is null) return Missing("Resend attempt");
            if (attempt.ReviewOutcome is not null) return Problem409("This attempt has already been reviewed.");
            var ex = await _db.PannaiReceiptExceptions.FirstOrDefaultAsync(x => x.Id == attempt.ExceptionId);
            if (ex is null) return Missing("Exception");
            if (ex.Status is PannaiExceptionStatus.Resolved or PannaiExceptionStatus.Cancelled) return Problem409("This exception is already closed.");
            var s = await _db.PannaiSubmissions.FirstOrDefaultAsync(x => x.Id == ex.SubmissionId);
            if (s is null) return Missing("Submission");
            if (!await OfficeCoversRegionAsync(s.RegionId)) return Forbid();
            // The one-time bulk Verify (Submissions.cs Review, Action=Verify) must run first: it is the
            // only place that registers every eligible non-exception receipt and persists the received
            // courier/date/range and reviewer. Without this guard, an exception raised before that first
            // Verify (allowed, since RaiseExceptions accepts Pending/Clarification too) could be resolved
            // here and flip the submission straight to Verified while the rest of its receipts were never
            // registered at all - exactly the submission 6 data-integrity defect this guard closes.
            if (s.Status != PannaiSubmissionStatus.PartiallyVerified)
                return Problem409("This submission has not completed its initial verification yet. Use Verify & Confirm first - it registers every eligible receipt and leaves only the flagged ones open for resend review.");

            var me = Uid();
            var name = await MyNameAsync();
            var now = DateTime.UtcNow;
            attempt.ReviewOutcome = dto.Outcome;
            attempt.ReviewedByUserId = me;
            attempt.ReviewedByName = name;
            attempt.ReviewedAt = now;
            attempt.ReviewRemarks = Clean(dto.ReviewRemarks);
            ex.Status = PannaiExceptionStatus.ReceivedByOffice;

            if (dto.Outcome == PannaiResendReviewOutcome.Accepted)
            {
                // Idempotency: this specific receipt number must not already be registered for this
                // submission - the unique (SubmissionId, ReceiptNo) index on PannaiSubscription is the
                // final, DB-level guard even if this application check were ever bypassed.
                if (await _db.PannaiSubscriptions.AnyAsync(x => x.SubmissionId == s.Id && x.ReceiptNo == ex.ReceiptNo))
                    return Problem409($"Receipt {ex.ReceiptNo} is already registered.");

                var alloc = await _db.PannaiAllocations.AsNoTracking().FirstAsync(a => a.Id == s.AllocationId);
                var stock = await _db.PannaiReceiptStocks.AsNoTracking().FirstAsync(x => x.Id == alloc.StockId);
                if (alloc.RegionId is not int regionId) return Problem409("This allocation has no region, so a registration number cannot be issued.");
                var regionCode = (await _db.Regions.AsNoTracking().Where(r => r.Id == regionId).Select(r => r.RegionCode).FirstOrDefaultAsync())?.Trim().ToUpperInvariant();
                if (string.IsNullOrEmpty(regionCode)) return Problem409("This region has no Region Code in the Region master, so a registration number cannot be issued.");

                var seq = (await _db.Database.SqlQueryRaw<int>(
                    "INSERT INTO \"PannaiRegistrationCounters\" (\"FyStartYear\", \"RegionId\", \"LastSeq\") VALUES ({0}, {1}, 1) " +
                    "ON CONFLICT (\"FyStartYear\", \"RegionId\") DO UPDATE SET \"LastSeq\" = \"PannaiRegistrationCounters\".\"LastSeq\" + 1 " +
                    "RETURNING \"LastSeq\" AS \"Value\"", stock.FyStartYear, regionId).ToListAsync()).Single();
                var regNo = $"{stock.FyStartYear % 100:00}{regionCode}{seq:00}";
                _db.PannaiSubscriptions.Add(new PannaiSubscription
                {
                    SubmissionId = s.Id, ReceiptNo = ex.ReceiptNo, RegistrationNo = regNo, RegistrationSeq = seq, RegionId = regionId,
                    FyStartYear = stock.FyStartYear, PlanId = stock.PlanId, EntryStatus = PannaiEntryStatus.NotStarted
                });
                // RegistrationTo only ever grows; RegistrationFrom was set by the first (partial) verify
                // and never needs to move earlier. Comparing the raw SEQUENCE (not the formatted string)
                // is required: "seq:00" only guarantees a minimum of 2 digits, so a lexical compare of
                // e.g. "26MDUI100" vs "26MDUI99" wrongly concludes 100 < 99 once a region/FY crosses the
                // 99-to-100 digit-width boundary.
                var priorMaxSeq = await _db.PannaiSubscriptions.AsNoTracking()
                    .Where(x => x.SubmissionId == s.Id && x.RegistrationSeq != null).MaxAsync(x => (int?)x.RegistrationSeq) ?? 0;
                if (seq > priorMaxSeq || string.IsNullOrEmpty(s.RegistrationTo)) s.RegistrationTo = regNo;
                s.RegistrationFrom ??= regNo;

                ex.Status = PannaiExceptionStatus.Resolved;
                ex.ResolvedByUserId = me;
                ex.ResolvedByName = name;
                ex.ResolvedAt = now;

                var stillOpen = await _db.PannaiReceiptExceptions.AsNoTracking()
                    .AnyAsync(x => x.SubmissionId == s.Id && x.Id != ex.Id && x.Status != PannaiExceptionStatus.Resolved && x.Status != PannaiExceptionStatus.Cancelled);
                if (!stillOpen)
                {
                    s.Status = PannaiSubmissionStatus.Verified;
                    s.VerifiedAt = now;
                }
            }

            await _db.SaveChangesAsync();
            await tx.CommitAsync();

            var outcomeText = dto.Outcome switch
            {
                PannaiResendReviewOutcome.Accepted => "accepted - its registration number has been issued",
                PannaiResendReviewOutcome.StillMissing => "still not received - please resend again",
                _ => "rejected - see the review remarks"
            };
            await NotifyPannaiSeithiAsync(s.SubmittedByUserId, "Resend reviewed",
                $"{s.SubmissionNo}: receipt {ex.ReceiptNo}'s resend was {outcomeText}.",
                $"pannai:exception:attempt:{attempt.Id}:reviewed");

            return Ok((await SubmissionDtosAsync(_db.PannaiSubmissions.AsNoTracking().Where(x => x.Id == s.Id)))[0]);
        }
    }
}
