using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;

namespace SpicAPI.Controllers
{
    // Office ID summary screens: Collection & Courier Submissions (employee-wise), Employee Collection
    // & Courier Details, Collection Performance Report, Receipt Tracking + Allocation Flow / Employee
    // summary drawers, Subscriber Data Entry list and per-status submission counts. Read only. Every
    // query goes through the same scope helpers as the rest of the controller (ScopedAllocationsAsync,
    // ScopedSubmissionsAsync, ReadableRegionIdsAsync), so no role sees more here than elsewhere.
    public partial class PannaiSeithiController
    {
        private async Task<IQueryable<PannaiAllocation>> ScopedFieldAllocationsAsync(int? fy, DateOnly? from, DateOnly? to,
            AppRole? role, string? employeeId, string? receiptCode)
        {
            var q = (await ScopedAllocationsAsync()).Where(a => a.Level == PannaiLevel.Field);
            if (fy is int y) q = q.Where(a => _db.PannaiReceiptStocks.Any(s => s.Id == a.StockId && s.FyStartYear == y));
            if (from is DateOnly f) { var start = f.ToDateTime(TimeOnly.MinValue); q = q.Where(a => a.AllocatedAt >= start); }
            if (to is DateOnly t) { var end = t.AddDays(1).ToDateTime(TimeOnly.MinValue); q = q.Where(a => a.AllocatedAt < end); }
            if (role is AppRole r) q = q.Where(a => a.ToRole == r);
            if (!string.IsNullOrWhiteSpace(employeeId)) q = q.Where(a => a.ToUserId == employeeId);
            if (!string.IsNullOrWhiteSpace(receiptCode))
            {
                var code = receiptCode.Trim().ToUpperInvariant();
                q = q.Where(a => _db.PannaiReceiptStocks.Any(s => s.Id == a.StockId && s.ReceiptCode == code));
            }
            return q;
        }

        private static string FyText(int fy) => $"FY {fy} - {(fy + 1) % 100:00}";

        private async Task<List<PsOfficeEmployeeRowDto>> EmployeeRowsAsync(List<PannaiAllocation> allocs)
        {
            if (allocs.Count == 0) return new();
            var ctx = await LoadContextAsync(allocs.Select(a => a.StockId));
            var ids = allocs.Select(a => a.Id).ToList();
            var stats = await _db.PannaiSubmissions.AsNoTracking().Where(s => ids.Contains(s.AllocationId))
                .GroupBy(s => new { s.AllocationId, s.Status })
                .Select(g => new { g.Key.AllocationId, g.Key.Status, Count = g.Count(), Value = g.Sum(s => s.CollectionAmount) })
                .ToListAsync();
            var today = Today;

            return allocs.GroupBy(a => a.ToUserId).Select(g =>
            {
                var mine = g.OrderByDescending(a => a.AllocatedAt).ToList();
                var latest = mine[0];
                var dtos = mine.Select(a => ToAllocation(a, ctx)).ToList();
                var allocIds = mine.Select(a => a.Id).ToHashSet();
                var st = stats.Where(x => allocIds.Contains(x.AllocationId)).ToList();
                var allocated = dtos.Sum(d => d.TotalReceipts);
                var collected = dtos.Sum(d => d.Collected);
                var open = dtos.Where(d => d.Pending > 0 && d.TargetDate != null).OrderBy(d => d.TargetDate).FirstOrDefault();
                var target = open?.TargetDate ?? dtos.Where(d => d.TargetDate != null).Max(d => d.TargetDate);
                int? daysLeft = target is DateOnly td ? td.DayNumber - today.DayNumber : null;
                return new PsOfficeEmployeeRowDto
                {
                    UserId = g.Key, Name = latest.ToName, Role = RoleLabel(latest.ToRole),
                    RegionId = latest.RegionId, RegionName = ctx.Names.Region(latest.RegionId),
                    HqId = latest.HqId, HqName = ctx.Names.Hq(latest.HqId),
                    FyStartYears = dtos.Select(d => d.FyStartYear).Where(y => y > 0).Distinct().OrderBy(y => y).ToList(),
                    FyLabels = dtos.Select(d => d.FyStartYear).Where(y => y > 0).Distinct().OrderBy(y => y).Select(FyText).ToList(),
                    PlanLabels = dtos.Select(d => d.PlanLabel).Where(p => p.Length > 0).Distinct().OrderBy(p => p).ToList(),
                    ReceiptCodes = dtos.Select(d => d.ReceiptCode).Where(c => c.Length > 0).Distinct().OrderBy(c => c).ToList(),
                    AllocationCount = mine.Count, RangeFrom = mine.Min(a => a.ReceiptFrom), RangeTo = mine.Max(a => a.ReceiptTo),
                    Allocated = allocated, Collected = collected, Verified = dtos.Sum(d => d.Verified),
                    PendingVerification = dtos.Sum(d => d.PendingVerification), Balance = allocated - collected,
                    CollectionValue = st.Sum(x => x.Value), SubmissionCount = st.Sum(x => x.Count),
                    VerifiedSubmissions = st.Where(x => x.Status == PannaiSubmissionStatus.Verified).Sum(x => x.Count),
                    PendingSubmissions = st.Where(x => x.Status == PannaiSubmissionStatus.Pending).Sum(x => x.Count),
                    ClarificationSubmissions = st.Where(x => x.Status == PannaiSubmissionStatus.Clarification).Sum(x => x.Count),
                    PartiallyVerifiedSubmissions = st.Where(x => x.Status == PannaiSubmissionStatus.PartiallyVerified).Sum(x => x.Count),
                    LastAllocatedAt = latest.AllocatedAt, TargetDate = target, DaysLeft = daysLeft,
                    Overdue = daysLeft < 0 && allocated - collected > 0,
                    ProgressStatus = collected == 0 ? "Not Started" : collected >= allocated ? "Complete" : "In Progress"
                };
            }).OrderBy(r => r.RegionName).ThenBy(r => r.Name).ToList();
        }

        /// <summary>Field employees with their allocation / collection / verification totals. Region
        /// tabs always list every approved region in the caller's scope (counts taken before the region
        /// filter), even ones with zero field allocations yet.</summary>
        [HttpGet("office/employees")]
        public async Task<IActionResult> OfficeEmployees([FromQuery] int? fy, [FromQuery] int? regionId, [FromQuery] DateOnly? from,
            [FromQuery] DateOnly? to, [FromQuery] AppRole? role, [FromQuery] string? employeeId, [FromQuery] string? receiptCode)
        {
            var allocs = await (await ScopedFieldAllocationsAsync(fy, from, to, role, employeeId, receiptCode)).ToListAsync();
            var rows = await EmployeeRowsAsync(allocs);

            // Every approved region the caller is scoped to gets a tab, even with zero employees
            // allocated yet - not just the regions that happen to already have field allocations.
            var officeScope = await OfficeRegionIdsAsync();
            var regionQ = _db.Regions.AsNoTracking().Where(r => r.IsActive && r.RegionCode != null && ApprovedTnRegionCodes.Contains(r.RegionCode));
            if (officeScope != null) regionQ = regionQ.Where(r => officeScope.Contains(r.Id));
            var allRegions = await regionQ.Select(r => new { r.Id, r.RegionName, r.RegionCode }).ToListAsync();
            var counts = rows.Where(r => r.RegionId != null).GroupBy(r => r.RegionId!.Value).ToDictionary(g => g.Key, g => g.Count());

            var result = new PsOfficeEmployeesDto
            {
                Regions = allRegions
                    .OrderBy(r => Array.IndexOf(ApprovedTnRegionCodes, r.RegionCode ?? "")).ThenBy(r => r.RegionName)
                    .Select(r => new PsCountOption { Id = r.Id, Name = r.RegionName, Count = counts.GetValueOrDefault(r.Id) })
                    .ToList(),
                Rows = regionId is int rid ? rows.Where(r => r.RegionId == rid).ToList() : rows
            };
            return Ok(result);
        }

        /// <summary>Employee Collection &amp; Courier Details (and the Employee summary drawer).</summary>
        [HttpGet("office/employees/{userId}")]
        public async Task<IActionResult> OfficeEmployee(string userId, [FromQuery] int? fy)
        {
            var allocs = await (await ScopedFieldAllocationsAsync(fy, null, null, null, userId, null)).ToListAsync();
            if (allocs.Count == 0) return Missing("Employee");
            var row = (await EmployeeRowsAsync(allocs))[0];
            var ctx = await LoadContextAsync(allocs.Select(a => a.StockId));
            var ids = allocs.Select(a => a.Id).ToList();
            return Ok(new PsOfficeEmployeeDetailDto
            {
                Employee = row,
                Allocations = allocs.OrderBy(a => a.AllocatedAt).ThenBy(a => a.ReceiptFrom).Select(a => ToAllocation(a, ctx)).ToList(),
                Submissions = await SubmissionDtosAsync((await ScopedSubmissionsAsync()).Where(s => ids.Contains(s.AllocationId)).OrderByDescending(s => s.SubmittedAt))
            });
        }

        /// <summary>Per-status submission counts in the caller's scope (no rows loaded).</summary>
        [HttpGet("office/submission-counts")]
        public async Task<IActionResult> SubmissionCounts([FromQuery] int? regionId)
        {
            var q = await ScopedSubmissionsAsync();
            if (regionId is int r) q = q.Where(s => s.RegionId == r);
            var groups = await q.GroupBy(s => s.Status)
                .Select(g => new { g.Key, Count = g.Count(), Forms = g.Sum(s => s.CollectedTo - s.CollectedFrom + 1) }).ToListAsync();
            return Ok(new PsSubmissionCountsDto
            {
                Total = groups.Sum(g => g.Count),
                Pending = groups.Where(g => g.Key == PannaiSubmissionStatus.Pending).Sum(g => g.Count),
                Clarification = groups.Where(g => g.Key == PannaiSubmissionStatus.Clarification).Sum(g => g.Count),
                Verified = groups.Where(g => g.Key == PannaiSubmissionStatus.Verified).Sum(g => g.Count),
                PartiallyVerified = groups.Where(g => g.Key == PannaiSubmissionStatus.PartiallyVerified).Sum(g => g.Count),
                CollectedForms = groups.Sum(g => g.Forms)
            });
        }

        /// <summary>Subscriber Data Entry list: verified submissions with the time their entries last changed.</summary>
        [HttpGet("office/entry-list")]
        public async Task<IActionResult> EntryList()
        {
            // Widened to also include PartiallyVerified: subscriber entry is per-receipt
            // (PannaiSubscription/EntryStatus), so the already-registered receipts of a partially
            // verified submission are enterable immediately, without waiting for its remaining
            // exceptions to resolve.
            var subs = await SubmissionDtosAsync((await ScopedSubmissionsAsync())
                .Where(s => s.Status == PannaiSubmissionStatus.Verified || s.Status == PannaiSubmissionStatus.PartiallyVerified)
                .OrderByDescending(s => s.VerifiedAt ?? s.ReviewedAt));
            var ids = subs.Select(s => s.Id).ToList();
            var last = await _db.PannaiSubscriptions.AsNoTracking().Where(s => ids.Contains(s.SubmissionId) && s.EnteredAt != null)
                .GroupBy(s => s.SubmissionId).Select(g => new { g.Key, Last = g.Max(s => s.EnteredAt) }).ToDictionaryAsync(x => x.Key, x => x.Last);
            return Ok(subs.Select(s => new PsEntrySubmissionRowDto
            {
                Submission = s,
                LastUpdatedAt = last.GetValueOrDefault(s.Id) ?? s.VerifiedAt
            }).ToList());
        }

        /// <summary>Allocation Flow drawer: for every readable region, ADMIN SAS stock -> HOD -> State MDO
        /// proposal -> SMM final -> RM -> field staff. Draft proposals are not counted as proposed.</summary>
        [HttpGet("office/allocation-flow")]
        public async Task<IActionResult> AllocationFlow([FromQuery] int? fy)
        {
            var readable = await ReadableRegionIdsAsync();
            if (readable is { Count: 0 }) return Ok(new PsAllocationFlowDto());

            var rmQ = _db.PannaiAllocations.AsNoTracking().Where(a => a.Level == PannaiLevel.Rm && a.RegionId != null);
            if (readable != null) rmQ = rmQ.Where(a => readable.Contains(a.RegionId!.Value));
            var proposalQ = _db.PannaiRegionProposals.AsNoTracking().Include(p => p.Lines).Where(p => p.Status != PannaiProposalStatus.Draft);
            if (readable != null) proposalQ = proposalQ.Where(p => p.Lines.Any(l => readable.Contains(l.RegionId)));
            if (fy is int y)
            {
                rmQ = rmQ.Where(a => _db.PannaiReceiptStocks.Any(s => s.Id == a.StockId && s.FyStartYear == y));
                proposalQ = proposalQ.Where(p => _db.PannaiAllocations.Any(a => a.Id == p.StateAllocationId &&
                    _db.PannaiReceiptStocks.Any(s => s.Id == a.StockId && s.FyStartYear == y)));
            }
            var rms = await rmQ.ToListAsync();
            var proposals = await proposalQ.ToListAsync();
            var stateIds = rms.Where(a => a.ParentId != null).Select(a => a.ParentId!.Value).Concat(proposals.Select(p => p.StateAllocationId)).Distinct().ToList();
            var stockIds = await _db.PannaiAllocations.AsNoTracking().Where(a => stateIds.Contains(a.Id)).Select(a => a.StockId).Distinct().ToListAsync();
            var ctx = await LoadContextAsync(stockIds.Concat(rms.Select(a => a.StockId)));
            var names = ctx.Names;

            var regionIds = rms.Select(a => a.RegionId!.Value)
                .Concat(proposals.SelectMany(p => p.Lines).Select(l => l.RegionId))
                .Where(r => readable is null || readable.Contains(r)).Distinct().ToList();

            var result = new PsAllocationFlowDto();
            foreach (var regionId in regionIds)
            {
                var regionRms = rms.Where(a => a.RegionId == regionId).ToList();
                var lines = proposals.SelectMany(p => p.Lines.Select(l => (p, l))).Where(x => x.l.RegionId == regionId).ToList();
                // The state allocations feeding this region, their HOD allocations and their stock.
                var states = regionRms.Select(a => a.ParentId).Concat(lines.Select(x => (int?)x.p.StateAllocationId))
                    .Where(id => id != null && ctx.All.ContainsKey(id.Value)).Select(id => ctx.All[id!.Value]).DistinctBy(a => a.Id).ToList();
                var hods = states.Where(s => s.ParentId != null && ctx.All.ContainsKey(s.ParentId.Value)).Select(s => ctx.All[s.ParentId!.Value]).DistinctBy(a => a.Id).ToList();
                var stocks = states.Select(s => s.StockId).Distinct().Where(ctx.Stocks.ContainsKey).Select(id => ctx.Stocks[id]).ToList();

                var received = regionRms.Sum(a => a.ReceiptTo - a.ReceiptFrom + 1);
                var distributed = regionRms.Sum(a => ctx.Children[a.Id].Sum(c => c.ReceiptTo - c.ReceiptFrom + 1));
                var sub = regionRms.Select(a => ctx.Subtree(a.Id)).ToList();
                var collected = sub.Sum(s => s.Collected);
                var finalLines = lines.Where(x => x.p.Status == PannaiProposalStatus.Finalized).ToList();
                result.Regions.Add(new PsRegionFlowDto
                {
                    RegionId = regionId, RegionName = names.Region(regionId) ?? "-",
                    FyLabels = stocks.Select(s => s.FyStartYear).Concat(regionRms.Select(a => ctx.Stocks.TryGetValue(a.StockId, out var st) ? st.FyStartYear : 0))
                        .Where(v => v > 0).Distinct().OrderBy(v => v).Select(FyText).ToList(),
                    TotalStock = stocks.Sum(s => s.ReceiptTo - s.ReceiptFrom + 1),
                    HodApproved = hods.Sum(h => h.ReceiptTo - h.ReceiptFrom + 1),
                    StateProposed = lines.Count == 0 ? null : lines.Sum(x => x.l.ProposedQty),
                    SmmFinal = finalLines.Count == 0 ? null : finalLines.Sum(x => x.l.FinalQty ?? 0),
                    RmReceived = received, RmDistributed = distributed, RmBalance = received - distributed,
                    Collected = collected, Verified = sub.Sum(s => s.Verified), PendingVerification = sub.Sum(s => s.Pending),
                    FieldBalance = distributed - collected
                });
            }
            result.Regions = result.Regions.OrderBy(r => r.RegionName).ToList();
            return Ok(result);
        }
    }
}
