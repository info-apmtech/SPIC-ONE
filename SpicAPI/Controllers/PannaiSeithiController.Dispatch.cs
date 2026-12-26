using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;

namespace SpicAPI.Controllers
{
    // Process for Dispatch: Subscription Review per issue + region, "Select to Exclude" for that batch
    // only, unique address labels (one subscriber + one issue), printing (reprints only count prints),
    // dispatch status, plus the role dashboards and the Payment & Registration report.
    public partial class PannaiSeithiController
    {
        private async Task<bool> CanReadRegionAsync(int regionId)
        {
            var readable = await ReadableRegionIdsAsync();
            return readable is null || readable.Contains(regionId);
        }

        private sealed record ReviewRow(PannaiSubscription Sub, bool Eligible, string? Reason, bool Excluded, PannaiDispatchLabel? Label);

        private async Task<(PannaiIssue Issue, PannaiDispatchBatch? Batch, List<ReviewRow> Rows)?> ReviewRowsAsync(int issueId, int regionId)
        {
            var issue = await _db.PannaiIssues.AsNoTracking().FirstOrDefaultAsync(i => i.Id == issueId);
            if (issue is null) return null;
            var issueStart = issue.IssueMonth;
            var allRegions = regionId <= 0;
            var readable = allRegions ? await ReadableRegionIdsAsync() : null;
            var q = _db.PannaiSubscriptions.AsNoTracking().Include(s => s.Plan).Include(s => s.Subscriber)
                .Where(s => s.EntryStatus == PannaiEntryStatus.Complete);
            if (allRegions)
            {
                if (readable != null) q = q.Where(s => readable.Contains(s.RegionId));
            }
            else
            {
                q = q.Where(s => s.RegionId == regionId);
            }
            if (ReviewWindowYears() is int years) { var since = Today.AddYears(-years); q = q.Where(s => s.ValidTill >= since); }
            var subs = await q.OrderBy(s => s.RegistrationNo).ToListAsync();
            var ids = subs.Select(s => s.Id).ToList();
            var batches = allRegions
                ? await _db.PannaiDispatchBatches.AsNoTracking().Where(b => b.IssueId == issueId).ToListAsync()
                : await _db.PannaiDispatchBatches.AsNoTracking().Where(b => b.IssueId == issueId && b.RegionId == regionId).ToListAsync();
            var batch = allRegions ? null : batches.FirstOrDefault();
            var batchIds = batches.Select(b => b.Id).ToList();
            var excluded = batchIds.Count == 0 ? new HashSet<int>() :
                (await _db.PannaiDispatchExclusions.AsNoTracking().Where(e => batchIds.Contains(e.BatchId)).Select(e => e.SubscriptionId).ToListAsync()).ToHashSet();
            var labels = await _db.PannaiDispatchLabels.AsNoTracking().Where(l => ids.Contains(l.SubscriptionId)).ToListAsync();
            var thisIssue = labels.Where(l => l.IssueId == issueId).ToDictionary(l => l.SubscriptionId);
            var otherCounts = labels.Where(l => l.IssueId != issueId).GroupBy(l => l.SubscriptionId).ToDictionary(g => g.Key, g => g.Count());

            var rows = subs.Select(s =>
            {
                string? reason = null;
                if (s.StartMonth is not DateOnly start || s.ValidTill is not DateOnly till || s.Plan is null) reason = "Entry incomplete";
                else if (IssueScheduleSkipReason(start, s.Plan.Issues, issueStart) is { } skipReason && skipReason != "Expired before this issue") reason = skipReason;
                else if (otherCounts.GetValueOrDefault(s.Id) >= s.Plan.Issues) reason = $"All {s.Plan.Issues} issues already labelled";
                thisIssue.TryGetValue(s.Id, out var label);
                return new ReviewRow(s, reason is null, reason, excluded.Contains(s.Id), label);
            }).ToList();
            return (issue, batch, rows);
        }

        [HttpGet("dispatch/review")]
        public async Task<IActionResult> DispatchReview([FromQuery] int issueId, [FromQuery] int regionId = 0)
        {
            if (regionId > 0 && !await CanReadRegionAsync(regionId)) return Forbid();
            var data = await ReviewRowsAsync(issueId, regionId);
            if (data is null) return Missing("Issue");
            var (issue, batch, rows) = data.Value;
            var names = await LocationNamesAsync();
            var today = Today;
            var years = ReviewWindowYears();
            return Ok(new PsDispatchReviewDto
            {
                Issue = new PsIssueDto { Id = issue.Id, IssueMonth = issue.IssueMonth, Title = issue.Title },
                RegionId = regionId, RegionName = regionId > 0 ? names.Region(regionId) : "All Regions",
                WindowNote = years is int y ? $"Subscriptions valid within the last {y} years." :
                    "The review window (\"last 3 years\" basis) is not configured yet, so all registered subscriptions of this region are listed.",
                BatchDispatched = batch?.DispatchedAt != null,
                Total = rows.Count,
                Active = rows.Count(r => r.Sub.ValidTill >= today),
                Expired0To30 = rows.Count(r => r.Sub.ValidTill is DateOnly v && v < today && today.DayNumber - v.DayNumber <= 30),
                Expired31Plus = rows.Count(r => r.Sub.ValidTill is DateOnly v && today.DayNumber - v.DayNumber > 30),
                Eligible = rows.Count(r => r.Eligible),
                Excluded = rows.Count(r => r.Excluded),
                AlreadyLabelled = rows.Count(r => r.Label != null),
                ReadyForDispatch = rows.Count(r => r.Eligible && !r.Excluded && r.Label is null),
                Rows = rows.Select(r => new PsDispatchRowDto
                {
                    SubscriptionId = r.Sub.Id, RegistrationNo = r.Sub.RegistrationNo, ReceiptNo = r.Sub.ReceiptNo, Name = r.Sub.Subscriber?.Name ?? "",
                    Mobile = r.Sub.Subscriber?.Mobile ?? "", PlanLabel = PlanLabel(r.Sub.Plan), StartMonth = r.Sub.StartMonth, ValidTill = r.Sub.ValidTill,
                    ValidityStatus = r.Sub.ValidTill >= today ? "Active" : "Expired",
                    DaysSinceExpiry = r.Sub.ValidTill is DateOnly v && v < today ? today.DayNumber - v.DayNumber : null,
                    EligibleForIssue = r.Eligible, IneligibleReason = r.Reason, Excluded = r.Excluded, Labelled = r.Label != null,
                    LabelStatus = r.Label is null ? null : r.Label.Status == PannaiLabelStatus.Dispatched ? "Dispatched" : "Label Generated"
                }).ToList()
            });
        }

        private async Task<PannaiDispatchBatch> BatchForWriteAsync(int issueId, int regionId)
        {
            var batch = await _db.PannaiDispatchBatches.FirstOrDefaultAsync(b => b.IssueId == issueId && b.RegionId == regionId);
            if (batch != null) return batch;
            batch = new PannaiDispatchBatch { IssueId = issueId, RegionId = regionId, CreatedByName = await MyNameAsync() };
            _db.PannaiDispatchBatches.Add(batch);
            await _db.SaveChangesAsync();
            return batch;
        }

        /// <summary>Select to Exclude: leaves subscriptions out of THIS issue's batch for the region only.
        /// The subscription, its history and later issues are untouched.</summary>
        [HttpPost("dispatch/exclude")]
        public async Task<IActionResult> Exclude([FromBody] PsExcludeDto dto)
        {
            if (dto.RegionId > 0 && !await OfficeCoversRegionAsync(dto.RegionId)) return Forbid();
            if (dto.SubscriptionIds is null || dto.SubscriptionIds.Count == 0) return Bad("Select at least one subscriber.");
            if (!await _db.PannaiIssues.AnyAsync(i => i.Id == dto.IssueId)) return Missing("Issue");
            await using var tx = await _db.Database.BeginTransactionAsync();
            await LockAsync(DispatchLockKey);
            var ids = dto.SubscriptionIds.Distinct().ToList();
            var subs = await _db.PannaiSubscriptions.AsNoTracking()
                .Where(s => ids.Contains(s.Id) && (dto.RegionId <= 0 || s.RegionId == dto.RegionId))
                .Select(s => new { s.Id, s.RegionId, s.ValidTill })
                .ToListAsync();
            if (subs.Count != ids.Count) return Bad("Some subscribers do not belong to the selected region.");
            var regionIds = subs.Select(s => s.RegionId).Distinct().ToList();
            foreach (var rid in regionIds)
                if (!await OfficeCoversRegionAsync(rid)) return Forbid();
            if (dto.Exclude)
            {
                var today = Today;
                if (subs.Any(s => s.ValidTill >= today))
                    return Bad("Active subscriptions cannot be excluded. Only expired subscriptions can be excluded.");
                if (await _db.PannaiDispatchLabels.AnyAsync(l => l.IssueId == dto.IssueId && ids.Contains(l.SubscriptionId)))
                    return Problem409("Labels are already generated for some of these subscribers in this issue.");
                var name = await MyNameAsync();
                foreach (var g in subs.GroupBy(s => s.RegionId))
                {
                    var batch = await BatchForWriteAsync(dto.IssueId, g.Key);
                    if (batch.DispatchedAt != null) return Problem409("This batch is already dispatched.");
                    var gIds = g.Select(x => x.Id).ToList();
                    var existing = await _db.PannaiDispatchExclusions.Where(e => e.BatchId == batch.Id && gIds.Contains(e.SubscriptionId)).Select(e => e.SubscriptionId).ToListAsync();
                    foreach (var id in gIds.Except(existing))
                        _db.PannaiDispatchExclusions.Add(new PannaiDispatchExclusion { BatchId = batch.Id, SubscriptionId = id, ExcludedByName = name });
                }
            }
            else
            {
                foreach (var g in subs.GroupBy(s => s.RegionId))
                {
                    var batch = await BatchForWriteAsync(dto.IssueId, g.Key);
                    if (batch.DispatchedAt != null) return Problem409("This batch is already dispatched.");
                    var gIds = g.Select(x => x.Id).ToList();
                    _db.PannaiDispatchExclusions.RemoveRange(await _db.PannaiDispatchExclusions.Where(e => e.BatchId == batch.Id && gIds.Contains(e.SubscriptionId)).ToListAsync());
                }
            }
            await _db.SaveChangesAsync();
            await tx.CommitAsync();
            return Ok(new { Success = true });
        }

        /// <summary>Generate Dispatch Labels: one label per eligible, not-excluded subscriber for this
        /// issue. Running it again only adds subscribers that are new since - never duplicates.</summary>
        [HttpPost("dispatch/generate")]
        public async Task<IActionResult> Generate([FromBody] PsIssueRegionDto dto)
        {
            if (dto.RegionId > 0 && !await OfficeCoversRegionAsync(dto.RegionId)) return Forbid();
            await using var tx = await _db.Database.BeginTransactionAsync();
            await LockAsync(DispatchLockKey);
            var data = await ReviewRowsAsync(dto.IssueId, dto.RegionId);
            if (data is null) return Missing("Issue");
            var rows = data.Value.Rows;
            var name = await MyNameAsync();
            var ready = rows.Where(r => r.Eligible && !r.Excluded && r.Label is null).ToList();
            if (dto.RegionId > 0)
            {
                var batch = await BatchForWriteAsync(dto.IssueId, dto.RegionId);
                if (batch.DispatchedAt != null) return Problem409("This batch is already dispatched.");
                foreach (var r in ready)
                    _db.PannaiDispatchLabels.Add(new PannaiDispatchLabel { IssueId = dto.IssueId, SubscriptionId = r.Sub.Id, BatchId = batch.Id, GeneratedByName = name });
            }
            else
            {
                foreach (var g in ready.GroupBy(r => r.Sub.RegionId))
                {
                    if (!await OfficeCoversRegionAsync(g.Key)) continue;
                    var batch = await BatchForWriteAsync(dto.IssueId, g.Key);
                    if (batch.DispatchedAt != null) continue;
                    foreach (var r in g)
                        _db.PannaiDispatchLabels.Add(new PannaiDispatchLabel { IssueId = dto.IssueId, SubscriptionId = r.Sub.Id, BatchId = batch.Id, GeneratedByName = name });
                }
            }
            await _db.SaveChangesAsync();
            await tx.CommitAsync();
            return Ok(new PsGenerateResultDto { Created = ready.Count, AlreadyExisting = rows.Count(r => r.Label != null), Excluded = rows.Count(r => r.Excluded) });
        }

        [HttpGet("dispatch/labels")]
        public async Task<IActionResult> Labels([FromQuery] int issueId, [FromQuery] int regionId = 0)
        {
            if (regionId > 0)
            {
                if (!await CanReadRegionAsync(regionId)) return Forbid();
                return Ok(await LabelDtosAsync(_db.PannaiDispatchLabels.AsNoTracking().Where(l => l.IssueId == issueId && l.Subscription!.RegionId == regionId)));
            }
            var readable = await ReadableRegionIdsAsync();
            var q = _db.PannaiDispatchLabels.AsNoTracking().Where(l => l.IssueId == issueId);
            if (readable != null) q = q.Where(l => readable.Contains(l.Subscription!.RegionId));
            return Ok(await LabelDtosAsync(q));
        }

        private async Task<List<PsLabelDto>> LabelDtosAsync(IQueryable<PannaiDispatchLabel> q)
        {
            var names = await LocationNamesAsync();
            var rows = await q.OrderBy(l => l.Subscription!.Subscriber!.Pincode).ThenBy(l => l.Subscription!.RegistrationNo).Select(l => new PsLabelDto
            {
                Id = l.Id, SubscriptionId = l.SubscriptionId, RegionId = l.Subscription!.RegionId,
                RegistrationNo = l.Subscription!.RegistrationNo,
                Name = l.Subscription.Subscriber != null ? l.Subscription.Subscriber.Name : "",
                FatherName = l.Subscription.Subscriber != null ? l.Subscription.Subscriber.FatherName : null,
                DoorStreet = l.Subscription.Subscriber != null ? l.Subscription.Subscriber.DoorStreet : null,
                VillagePost = l.Subscription.Subscriber != null ? l.Subscription.Subscriber.VillagePost : null,
                District = l.Subscription.Subscriber != null ? l.Subscription.Subscriber.District : null,
                Pincode = l.Subscription.Subscriber != null ? l.Subscription.Subscriber.Pincode : null,
                Mobile = l.Subscription.Subscriber != null ? l.Subscription.Subscriber.Mobile : null,
                Status = l.Status, PrintCount = l.PrintCount, GeneratedAt = l.GeneratedAt, LastPrintedAt = l.LastPrintedAt
            }).ToListAsync();
            foreach (var r in rows) r.RegionName = names.Region(r.RegionId);
            return rows;
        }

        /// <summary>Records a print (or reprint). Only PrintCount changes - label, subscriber and dispatch
        /// counts stay the same however often a label is printed.</summary>
        [HttpPost("dispatch/labels/print")]
        public async Task<IActionResult> Print([FromBody] PsPrintDto dto)
        {
            if (dto.LabelIds is null || dto.LabelIds.Count == 0) return Bad("Select labels to print.");
            var labels = await _db.PannaiDispatchLabels.Include(l => l.Subscription).Where(l => dto.LabelIds.Contains(l.Id)).ToListAsync();
            foreach (var region in labels.Select(l => l.Subscription!.RegionId).Distinct())
                if (!await OfficeCoversRegionAsync(region)) return Forbid();
            var now = DateTime.UtcNow;
            foreach (var l in labels) { l.PrintCount++; l.LastPrintedAt = now; }
            await _db.SaveChangesAsync();
            var ids = labels.Select(l => l.Id).ToList();
            return Ok(await LabelDtosAsync(_db.PannaiDispatchLabels.AsNoTracking().Where(l => ids.Contains(l.Id))));
        }

        [HttpPost("dispatch/dispatched")]
        public async Task<IActionResult> MarkDispatched([FromBody] PsIssueRegionDto dto)
        {
            if (dto.RegionId > 0 && !await OfficeCoversRegionAsync(dto.RegionId)) return Forbid();
            await using var tx = await _db.Database.BeginTransactionAsync();
            await LockAsync(DispatchLockKey);
            var batches = dto.RegionId > 0
                ? await _db.PannaiDispatchBatches.Where(b => b.IssueId == dto.IssueId && b.RegionId == dto.RegionId).ToListAsync()
                : await _db.PannaiDispatchBatches.Where(b => b.IssueId == dto.IssueId && b.DispatchedAt == null).ToListAsync();
            if (dto.RegionId <= 0)
            {
                var readable = await ReadableRegionIdsAsync();
                if (readable != null) batches = batches.Where(b => readable.Contains(b.RegionId)).ToList();
            }
            if (batches.Count == 0) return Problem409("Generate the dispatch labels first.");
            if (dto.RegionId > 0 && batches[0].DispatchedAt != null) return Problem409("This batch is already dispatched.");
            var batchIds = batches.Select(b => b.Id).ToList();
            var labels = await _db.PannaiDispatchLabels.Where(l => batchIds.Contains(l.BatchId)).ToListAsync();
            if (labels.Count == 0) return Problem409("Generate the dispatch labels first.");
            if (labels.Any(l => l.PrintCount == 0)) return Problem409("Print all labels before marking the batch dispatched.");
            var now = DateTime.UtcNow;
            var name = await MyNameAsync();
            foreach (var l in labels) { l.Status = PannaiLabelStatus.Dispatched; l.DispatchedAt = now; }
            foreach (var b in batches) { b.DispatchedAt = now; b.DispatchedByName = name; }
            await _db.SaveChangesAsync();
            await tx.CommitAsync();
            return Ok(new { Success = true, Dispatched = labels.Count });
        }

        // ================================================================ reports

        /// <summary>Subscription Payment &amp; Registration Report: one row per collection submission with
        /// verification, registration range, entry progress, and the selected issue's label / dispatch status.
        /// Optional design filters: from / to (submission date), employeeId (submitter), role (submitter's
        /// role), hqId (HQ of the field allocation). They narrow the cards as well as the rows.</summary>
        [HttpGet("reports/payment-registration")]
        public async Task<IActionResult> PaymentRegistration([FromQuery] int? issueId, [FromQuery] int? regionId, [FromQuery] string? dispatchStatus,
            [FromQuery] DateOnly? from = null, [FromQuery] DateOnly? to = null, [FromQuery] string? employeeId = null,
            [FromQuery] AppRole? role = null, [FromQuery] int? hqId = null)
        {
            var q = await ScopedSubmissionsAsync();
            if (regionId is int r) q = q.Where(s => s.RegionId == r);
            if (from is DateOnly fd) { var start = fd.ToDateTime(TimeOnly.MinValue); q = q.Where(s => s.SubmittedAt >= start); }
            if (to is DateOnly td) { var end = td.AddDays(1).ToDateTime(TimeOnly.MinValue); q = q.Where(s => s.SubmittedAt < end); }
            if (!string.IsNullOrWhiteSpace(employeeId)) q = q.Where(s => s.SubmittedByUserId == employeeId);
            if (role is AppRole ro) q = q.Where(s => _db.Users.Any(u => u.Id == s.SubmittedByUserId && u.Role == ro));
            if (hqId is int hq) q = q.Where(s => _db.PannaiAllocations.Any(a => a.Id == s.AllocationId && a.HqId == hq));
            var subs = await SubmissionDtosAsync(q.OrderByDescending(s => s.SubmittedAt));
            var issue = issueId is int iid ? await _db.PannaiIssues.AsNoTracking().FirstOrDefaultAsync(i => i.Id == iid)
                : await _db.PannaiIssues.AsNoTracking().Where(i => i.IssueMonth <= Today).OrderByDescending(i => i.IssueMonth).FirstOrDefaultAsync();
            var subIds = subs.Select(s => s.Id).ToList();
            var labelRows = issue is null ? new() : await _db.PannaiDispatchLabels.AsNoTracking()
                .Where(l => l.IssueId == issue.Id && subIds.Contains(l.Subscription!.SubmissionId))
                .Select(l => new { l.Subscription!.SubmissionId, l.Status }).ToListAsync();
            var byS = labelRows.GroupBy(l => l.SubmissionId).ToDictionary(g => g.Key, g => (Total: g.Count(), Dispatched: g.Count(x => x.Status == PannaiLabelStatus.Dispatched)));

            var rows = subs.Select(s =>
            {
                var l = byS.GetValueOrDefault(s.Id);
                var status = s.Status == PannaiSubmissionStatus.PartiallyVerified ? "Partially Verified"
                    : s.Status != PannaiSubmissionStatus.Verified ? "Pending Verification"
                    : l.Total == 0 ? "Pending Dispatch"
                    : l.Dispatched == l.Total ? "Dispatched" : "Label Generated";
                return new PsPaymentRegistrationRowDto
                {
                    // The actual registered-receipt count (PannaiSubscription rows), never
                    // ReceivedTo-ReceivedFrom+1 - that width cannot represent a partially verified
                    // submission's real verified quantity once a receipt-level exception exists.
                    Submission = s, VerifiedQty = s.VerifiedQty,
                    FormsCompleted = s.EntriesCompleted, CurrentIssueLabels = l.Total, DispatchStatus = status
                };
            }).ToList();
            var report = new PsPaymentRegistrationDto
            {
                Issue = issue is null ? null : new PsIssueDto { Id = issue.Id, IssueMonth = issue.IssueMonth, Title = issue.Title },
                TotalSubmissions = rows.Count,
                FormsSubmitted = rows.Sum(x => x.Submission.CollectedQty),
                VerifiedReceipts = rows.Sum(x => x.VerifiedQty),
                CollectionValue = rows.Sum(x => x.Submission.CollectionAmount),
                // Money is received in full regardless of a physical-receipt discrepancy, so a
                // partially verified submission's payment still counts as received.
                PaymentReceived = rows.Where(x => x.Submission.Status is PannaiSubmissionStatus.Verified or PannaiSubmissionStatus.PartiallyVerified).Sum(x => x.Submission.CollectionAmount),
                EntriesCompleted = rows.Sum(x => x.FormsCompleted),
                CurrentIssueLabels = rows.Sum(x => x.CurrentIssueLabels),
                DispatchPending = rows.Count(x => x.DispatchStatus == "Pending Dispatch"),
                DispatchLabelsGenerated = rows.Count(x => x.DispatchStatus == "Label Generated"),
                DispatchDispatched = rows.Count(x => x.DispatchStatus == "Dispatched")
            };
            report.Rows = string.IsNullOrWhiteSpace(dispatchStatus) ? rows : rows.Where(x => x.DispatchStatus.Equals(dispatchStatus, StringComparison.OrdinalIgnoreCase)).ToList();
            return Ok(report);
        }

        // ================================================================ dashboards

        /// <summary>One dashboard per role (view = admin | hod | state | smm | rm | field | office); the
        /// default is the caller's highest Pannai Seithi role. A view the caller does not hold is refused.</summary>
        [HttpGet("dashboard")]
        public async Task<IActionResult> Dashboard([FromQuery] string? view, [FromQuery] string? receiptCode = null, [FromQuery] int? stateId = null)
        {
            var allowed = new List<string>();
            if (await IsAdminSasAsync()) allowed.Add("admin");
            if (await IsHodAsync()) allowed.Add("hod");
            if (IsStateMdo()) allowed.Add("state");
            if (IsSmm()) allowed.Add("smm");
            if (IsRm()) allowed.Add("rm");
            if (IsField()) allowed.Add("field");
            if (await IsOfficeAsync()) allowed.Add("office");
            if (IsSuper()) allowed = new() { "admin", "hod", "state", "smm", "rm", "field", "office" };
            var v = string.IsNullOrWhiteSpace(view) ? allowed.FirstOrDefault() : view.ToLowerInvariant();
            if (v is null || !allowed.Contains(v)) return Forbid();
            return v == "office" ? Ok(await OfficeDashboardAsync()) : Ok(await AllocationDashboardAsync(v, receiptCode, stateId));
        }

        /// <summary>Receipt-book equivalent of a receipt count ("3 Books" / "3 Books + 30 Receipts").</summary>
        private static string BooksText(int receipts, int perBook)
        {
            if (perBook <= 0) return "";
            var books = receipts / perBook;
            var rest = receipts % perBook;
            return rest == 0 ? $"{books:N0} Book{(books == 1 ? "" : "s")}" : $"{books:N0} Book{(books == 1 ? "" : "s")} + {rest:N0} Receipt{(rest == 1 ? "" : "s")}";
        }

        private async Task<PsDashboardDto> AllocationDashboardAsync(string view, string? receiptCode = null, int? stateId = null)
        {
            var me = Uid();
            var state = MyStateId();
            IQueryable<PannaiAllocation> own = _db.PannaiAllocations.AsNoTracking();
            own = view switch
            {
                "admin" or "hod" => own.Where(a => a.Level == PannaiLevel.Hod),
                "state" or "smm" => IsSuper() ? own.Where(a => a.Level == PannaiLevel.State) : own.Where(a => a.Level == PannaiLevel.State && a.StateId == state),
                "rm" => IsSuper() ? own.Where(a => a.Level == PannaiLevel.Rm) : own.Where(a => a.Level == PannaiLevel.Rm && a.ToUserId == me),
                _ => IsSuper() ? own.Where(a => a.Level == PannaiLevel.Field) : own.Where(a => a.Level == PannaiLevel.Field && a.ToUserId == me)
            };
            var mine = await own.ToListAsync();
            var ctx = await LoadContextAsync(mine.Select(a => a.StockId));

            // Header selectors (SMM dashboard design): offer only what the caller already sees, then
            // narrow by the chosen value. A value outside that set narrows to nothing, never widens.
            var codeOptions = mine
                .Select(a => ctx.Stocks.TryGetValue(a.StockId, out var st) ? st : null)
                .Where(st => st != null)
                .GroupBy(st => st!.ReceiptCode)
                .Select(g =>
                {
                    var fy = g.Min(st => st!.FyStartYear);
                    return new PsDashboardFilterOption { Value = g.Key, Label = $"{g.Key} (FY {fy} - {(fy + 1) % 100:00})" };
                })
                .OrderByDescending(o => o.Label).ToList();
            var tnStateIds = await TamilNaduStateIdsAsync();
            var stateOptions = mine.Where(a => a.StateId != null && tnStateIds.Contains(a.StateId.Value)).Select(a => a.StateId!.Value).Distinct()
                .Select(id => new PsDashboardFilterOption { Value = id.ToString(), Label = ctx.Names.State(id) ?? $"State {id}" })
                .OrderBy(o => o.Label).ToList();
            var code = string.IsNullOrWhiteSpace(receiptCode) ? null : receiptCode.Trim().ToUpperInvariant();
            if (code != null)
                mine = mine.Where(a => ctx.Stocks.TryGetValue(a.StockId, out var st) && st.ReceiptCode == code).ToList();
            if (stateId is int sid && (view == "state" || view == "smm"))
                mine = mine.Where(a => a.StateId == sid).ToList();
            // Books are shown only when every visible stock uses the same book size (no mixed guess).
            var bookSizes = mine.Select(a => ctx.Stocks.TryGetValue(a.StockId, out var st) ? st.ReceiptsPerBook : 0).Distinct().ToList();
            var perBook = bookSizes.Count == 1 ? bookSizes[0] : 0;

            var dtos = mine.Select(a => ToAllocation(a, ctx)).ToList();

            var subtree = new HashSet<int>();
            void Walk(int id) { subtree.Add(id); foreach (var c in ctx.Children[id]) Walk(c.Id); }
            foreach (var a in mine) Walk(a.Id);
            var subQuery = _db.PannaiSubmissions.AsNoTracking().Where(s => subtree.Contains(s.AllocationId));
            var collectionValue = await subQuery.SumAsync(s => (decimal?)s.CollectionAmount) ?? 0;

            var received = dtos.Sum(d => d.TotalReceipts);
            var onward = dtos.Sum(d => d.AllocatedOnward);
            var collected = dtos.Sum(d => d.Collected);
            var verified = dtos.Sum(d => d.Verified);
            var pendingVerification = dtos.Sum(d => d.PendingVerification);
            var dash = new PsDashboardDto { Allocated = received, Collected = collected, PendingCollection = received - collected };

            string receivedLabel, onwardLabel;
            switch (view)
            {
                case "admin":
                    dash.Title = "ADMIN SAS Dashboard";
                    dash.Subtitle = "Receipt stock, HOD allocation and collection across all states.";
                    var stockTotal = await _db.PannaiReceiptStocks.SumAsync(s => (int?)(s.ReceiptTo - s.ReceiptFrom + 1)) ?? 0;
                    dash.Kpis.Add(new PsKpiDto { Key = "stock", Label = "Total Receipt Stock", Value = stockTotal, Hint = "Receipt forms created", Tone = "blue" });
                    dash.Kpis.Add(new PsKpiDto { Key = "stockAvailable", Label = "Stock Not Allocated", Value = stockTotal - received, Hint = "Available to allocate to HOD", Tone = "amber" });
                    receivedLabel = "Allocated to HOD MD&CS"; onwardLabel = "Allocated to State MDO";
                    break;
                case "hod":
                    dash.Title = "HOD MD&CS Dashboard";
                    dash.Subtitle = "Receipts received from ADMIN SAS and allocated to State MDOs.";
                    receivedLabel = "Received from ADMIN SAS"; onwardLabel = "Allocated to State MDO";
                    break;
                case "state":
                    dash.Title = "State MDO Dashboard";
                    dash.Subtitle = "State receipts, region-wise proposal and collection progress.";
                    receivedLabel = "Received from HOD"; onwardLabel = "Allocated to RMs";
                    break;
                case "smm":
                    dash.Title = "SMM Dashboard";
                    dash.Subtitle = "Overview of receipt stock, RM allocations and submission status for your state.";
                    receivedLabel = "State Receipts"; onwardLabel = "Allocated to RMs";
                    break;
                case "rm":
                    dash.Title = "RM Dashboard";
                    dash.Subtitle = "Overview of receipt allocation, stock received and submission status for your region.";
                    receivedLabel = "Received from SMM"; onwardLabel = "Allocated to Field Staff";
                    break;
                default:
                    dash.Title = "My Receipts";
                    dash.Subtitle = "Receipts allocated to you and your collection progress.";
                    receivedLabel = "Total Allocated"; onwardLabel = "";
                    break;
            }
            dash.ReceiptCodes = codeOptions;
            dash.States = stateOptions;
            dash.ReceiptCode = code;
            dash.StateId = view is "state" or "smm" ? stateId : null;
            dash.AllocatedOnward = onward;

            if (view is "smm" or "rm")
            {
                // SMM / RM dashboard designs: stock received, allocated onward, balance, collected and
                // pending (allocated onward but not yet collected), each with its receipt-book footer.
                string? B(int n) => perBook > 0 ? BooksText(n, perBook) : null;
                if (view == "rm") receivedLabel = "Allocated Stock (from SMM)";
                dash.Kpis.Add(new PsKpiDto { Key = "received", Label = receivedLabel, Value = received, Hint = $"{mine.Count} allocation(s)", Tone = "green", Books = perBook > 0 ? $"{B(received)} ({perBook} Receipts / Book)" : null });
                dash.Kpis.Add(new PsKpiDto { Key = "onward", Label = onwardLabel, Value = onward, Hint = Percent(onward, received) + " of received", Tone = "blue", Books = B(onward) });
                dash.Kpis.Add(new PsKpiDto { Key = "balance", Label = "Balance", Value = received - onward, Hint = "Not yet allocated", Tone = "amber", Books = B(received - onward) });
                dash.Kpis.Add(new PsKpiDto { Key = "collected", Label = "Collected & Submitted", Value = collected, Hint = Percent(collected, onward) + " of allocated", Tone = "purple", Books = B(collected) });
                dash.Kpis.Add(new PsKpiDto { Key = "pending", Label = "Pending Forms", Value = Math.Max(0, onward - collected), Hint = "Allocated, not yet collected", Tone = "amber", Books = B(Math.Max(0, onward - collected)) });
            }
            else
            {
                dash.Kpis.Add(new PsKpiDto { Key = "received", Label = receivedLabel, Value = received, Hint = $"{mine.Count} allocation(s)", Tone = "blue" });
                if (view != "field")
                    dash.Kpis.Add(new PsKpiDto { Key = "onward", Label = onwardLabel, Value = onward, Hint = $"Balance {received - onward}", Tone = "purple" });
                dash.Kpis.Add(new PsKpiDto { Key = "collected", Label = "Collected & Submitted", Value = collected, Hint = Percent(collected, received) + " of received forms", Tone = "green" });
                dash.Kpis.Add(new PsKpiDto { Key = "pending", Label = "Pending Forms", Value = received - collected, Hint = "Not yet collected", Tone = "amber" });
            }
            dash.Kpis.Add(new PsKpiDto { Key = "verified", Label = "Verified by Office ID", Value = verified, Hint = $"{pendingVerification} awaiting verification", Tone = "green" });
            dash.Kpis.Add(new PsKpiDto { Key = "value", Label = "Collection Value (₹)", Value = (long)collectionValue, Hint = "As entered in submissions", Tone = "blue" });

            List<PannaiAllocation> level = view switch
            {
                "admin" => mine,
                "field" => mine,
                _ => mine.SelectMany(a => ctx.Children[a.Id]).ToList()
            };
            (string Key, string Label, string? Sub) GroupOf(PannaiAllocation a) => view switch
            {
                "hod" => ($"s{a.StateId}", ctx.Names.State(a.StateId) ?? "-", a.ToName),
                "state" => ($"r{a.RegionId}", ctx.Names.Region(a.RegionId) ?? "-", a.ToName),
                "field" => ($"a{a.Id}", $"{a.ReceiptFrom} - {a.ReceiptTo}", a.AllocationNo),
                _ => ($"u{a.ToUserId}", a.ToName, view == "smm" ? ctx.Names.Region(a.RegionId) : view == "rm" ? RoleLabel(a.ToRole) : null)
            };
            dash.BreakdownTitle = view switch
            {
                "admin" => "HOD-wise Allocation", "hod" => "State-wise Allocation", "state" => "Region-wise Progress",
                "smm" => "RM Summary", "rm" => "Employee-wise Submission Summary", _ => "Allocation-wise Progress"
            };
            dash.Breakdown = level.GroupBy(GroupOf).Select(g =>
            {
                var items = g.Select(a => ToAllocation(a, ctx)).ToList();
                return new PsBreakdownRowDto
                {
                    Key = g.Key.Key, Label = g.Key.Label, Sub = g.Key.Sub, Allocated = items.Sum(i => i.TotalReceipts),
                    Collected = items.Sum(i => i.Collected), Verified = items.Sum(i => i.Verified), Pending = items.Sum(i => i.Pending), AllocationCount = items.Count
                };
            }).OrderBy(r => r.Label).ToList();
            if (view == "rm")
                dash.ByRole = level.GroupBy(a => RoleLabel(a.ToRole)).Select(g =>
                {
                    var items = g.Select(a => ToAllocation(a, ctx)).ToList();
                    return new PsBreakdownRowDto { Key = g.Key, Label = g.Key, Allocated = items.Sum(i => i.TotalReceipts), Collected = items.Sum(i => i.Collected), Verified = items.Sum(i => i.Verified), Pending = items.Sum(i => i.Pending), AllocationCount = items.Count };
                }).OrderBy(r => r.Label).ToList();
            dash.RecentSubmissions = await SubmissionDtosAsync(subQuery.OrderByDescending(s => s.SubmittedAt).Take(8));
            // RM column (SMM dashboard design): the RM is whoever received the Rm-level ancestor of the
            // submission's allocation - derived from the allocation tree, never stored.
            foreach (var s in dash.RecentSubmissions)
            {
                ctx.All.TryGetValue(s.AllocationId, out var node);
                var guard = 0;
                while (node is not null && node.Level != PannaiLevel.Rm && guard++ < 10)
                    node = node.ParentId is int p && ctx.All.TryGetValue(p, out var up) ? up : null;
                s.RmName = node?.Level == PannaiLevel.Rm ? node.ToName : null;
            }
            return dash;
        }

        private async Task<PsDashboardDto> OfficeDashboardAsync()
        {
            var scope = await OfficeRegionIdsAsync();
            var subs = _db.PannaiSubmissions.AsNoTracking().Where(s => scope == null || (s.RegionId != null && scope.Contains(s.RegionId.Value)));
            var subscriptions = _db.PannaiSubscriptions.AsNoTracking().Where(s => scope == null || scope.Contains(s.RegionId));
            var today = Today;
            var pending = await subs.CountAsync(s => s.Status == PannaiSubmissionStatus.Pending);
            var clarification = await subs.CountAsync(s => s.Status == PannaiSubmissionStatus.Clarification);
            var verified = await subs.CountAsync(s => s.Status == PannaiSubmissionStatus.Verified);
            var partiallyVerified = await subs.CountAsync(s => s.Status == PannaiSubmissionStatus.PartiallyVerified);
            var receipts = await subscriptions.CountAsync();
            var entered = await subscriptions.CountAsync(s => s.EntryStatus == PannaiEntryStatus.Complete);
            var active = await subscriptions.CountAsync(s => s.EntryStatus == PannaiEntryStatus.Complete && s.ValidTill >= today);
            var expired = await subscriptions.CountAsync(s => s.EntryStatus == PannaiEntryStatus.Complete && s.ValidTill < today);
            var currentIssue = await _db.PannaiIssues.AsNoTracking().Where(i => i.IssueMonth <= today).OrderByDescending(i => i.IssueMonth).FirstOrDefaultAsync();
            var labels = currentIssue is null ? 0 : await _db.PannaiDispatchLabels.CountAsync(l => l.IssueId == currentIssue.Id && (scope == null || scope.Contains(l.Subscription!.RegionId)));
            var dispatched = currentIssue is null ? 0 : await _db.PannaiDispatchLabels.CountAsync(l => l.IssueId == currentIssue.Id && l.Status == PannaiLabelStatus.Dispatched && (scope == null || scope.Contains(l.Subscription!.RegionId)));

            // Office ID Dashboard design: receipts allocated to field staff (MO / RMDO / JMDO) in the
            // regions this Office ID covers, what they collected & submitted, and what is still pending.
            var fieldAllocs = await _db.PannaiAllocations.AsNoTracking()
                .Where(a => a.Level == PannaiLevel.Field && (scope == null || (a.RegionId != null && scope.Contains(a.RegionId.Value))))
                .ToListAsync();
            var fctx = await LoadContextAsync(fieldAllocs.Select(a => a.StockId));
            var fieldDtos = fieldAllocs.Select(a => (Alloc: a, Dto: ToAllocation(a, fctx))).ToList();
            var allocatedStock = fieldDtos.Sum(x => x.Dto.TotalReceipts);
            var submitted = fieldDtos.Sum(x => x.Dto.Collected);
            var pendingSubmission = Math.Max(0, allocatedStock - submitted);
            // "Stock Received" has no confirmed definition for Office ID; shown as the forms Office ID
            // physically received (received range of verified submissions) - an open business rule.
            var stockReceived = await subs.Where(s => (s.Status == PannaiSubmissionStatus.Verified || s.Status == PannaiSubmissionStatus.PartiallyVerified) && s.ReceivedTo != null && s.ReceivedFrom != null)
                .SumAsync(s => (int?)(s.ReceivedTo!.Value - s.ReceivedFrom!.Value + 1)) ?? 0;
            var bookSizes = fieldAllocs.Select(a => fctx.Stocks.TryGetValue(a.StockId, out var st) ? st.ReceiptsPerBook : 0).Distinct().ToList();
            var perBook = bookSizes.Count == 1 ? bookSizes[0] : 0;
            string? B(int n) => perBook > 0 ? BooksText(n, perBook) : null;

            var dash = new PsDashboardDto
            {
                Title = "Office ID Dashboard",
                Subtitle = "Overview of receipt allocation, stock received and submission status for your region.",
                ExpiredSubscribers = expired,
                Allocated = allocatedStock,
                AllocatedOnward = allocatedStock,
                PendingCollection = pendingSubmission,
                Kpis =
                {
                    new PsKpiDto { Key = "allocatedStock", Label = "Allocated Stock", Value = allocatedStock, Hint = $"Receipts allocated to field staff · {fieldAllocs.Count} allocation(s)", Tone = "green", Books = perBook > 0 ? $"{B(allocatedStock)} ({perBook} Receipts / Book)" : null },
                    new PsKpiDto { Key = "stockReceived", Label = "Stock Received", Value = stockReceived, Hint = "Forms physically received by Office ID (verified submissions)", Tone = "blue", Books = B(stockReceived) },
                    new PsKpiDto { Key = "submitted", Label = "Submitted", Value = submitted, Hint = "Collected & submitted by field staff", Tone = "purple", Books = B(submitted) },
                    new PsKpiDto { Key = "pendingSubmission", Label = "Pending Submission", Value = pendingSubmission, Hint = "Allocated, not yet submitted", Tone = "amber", Books = B(pendingSubmission) },
                    new PsKpiDto { Key = "pending", Label = "Pending Verification", Value = pending, Hint = $"{clarification} awaiting clarification", Tone = "amber" },
                    new PsKpiDto { Key = "verified", Label = "Verified Submissions", Value = verified, Hint = $"{receipts} receipts registered", Tone = "green" },
                    new PsKpiDto { Key = "partiallyVerified", Label = "Partially Verified", Value = partiallyVerified, Hint = "Some receipts registered, discrepancy still open", Tone = "amber" },
                    new PsKpiDto { Key = "entries", Label = "Collection Details Entered", Value = entered, Hint = $"{receipts - entered} entries pending", Tone = "blue" },
                    new PsKpiDto { Key = "active", Label = "Active Subscribers", Value = active, Hint = "Valid today", Tone = "green" },
                    new PsKpiDto { Key = "expired", Label = "Expired Subscribers", Value = expired, Hint = "Kept for renewal - never deleted", Tone = "red" },
                    new PsKpiDto { Key = "labels", Label = "Current Issue Labels", Value = labels, Hint = currentIssue is null ? "No issue configured" : $"{currentIssue.IssueMonth:MMM yyyy} · {dispatched} dispatched", Tone = "purple" }
                }
            };
            // "Region-wise Submission Summary": one row per field employee and region (Sub = region).
            dash.BreakdownTitle = "Region-wise Submission Summary";
            dash.Breakdown = fieldDtos.GroupBy(x => (x.Alloc.ToUserId, x.Alloc.RegionId)).Select(g =>
            {
                var first = g.First().Alloc;
                var alloc = g.Sum(x => x.Dto.TotalReceipts);
                var coll = g.Sum(x => x.Dto.Collected);
                return new PsBreakdownRowDto
                {
                    Key = $"u{g.Key.ToUserId}r{g.Key.RegionId}", Label = first.ToName, Role = RoleLabel(first.ToRole), Sub = fctx.Names.Region(first.RegionId),
                    Allocated = alloc, Collected = coll, Verified = g.Sum(x => x.Dto.Verified), Pending = Math.Max(0, alloc - coll), AllocationCount = g.Count()
                };
            }).OrderBy(r => r.Label).ToList();
            // "Submission Status by Role" grouped bars (MO / RMDO / JMDO).
            dash.ByRole = fieldDtos.GroupBy(x => RoleLabel(x.Alloc.ToRole)).Select(g =>
            {
                var alloc = g.Sum(x => x.Dto.TotalReceipts);
                var coll = g.Sum(x => x.Dto.Collected);
                return new PsBreakdownRowDto { Key = g.Key, Label = g.Key, Allocated = alloc, Collected = coll, Verified = g.Sum(x => x.Dto.Verified), Pending = Math.Max(0, alloc - coll), AllocationCount = g.Count() };
            }).OrderBy(r => r.Label).ToList();
            dash.Collected = submitted;
            dash.RecentSubmissions = await SubmissionDtosAsync(subs.OrderByDescending(s => s.SubmittedAt).Take(8));
            return dash;
        }

        private static string Percent(long part, long whole) => whole == 0 ? "0%" : $"{Math.Round(part * 100.0 / whole)}%";
    }
}
