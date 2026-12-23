using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;

namespace SpicAPI.Controllers
{
    // Subscriber registration entry by Office ID (new / existing / additional / renewal), and the
    // Subscriber Data Entry and Existing Subscriber reports. Subscriptions are never deleted.
    public partial class PannaiSeithiController
    {
        private static DateOnly Today => DateOnly.FromDateTime(DateTime.Today);

        private async Task<IQueryable<PannaiSubscription>> ScopedSubscriptionsAsync()
        {
            var q = _db.PannaiSubscriptions.AsNoTracking();
            var regions = await ReadableRegionIdsAsync();
            if (regions is null) return q;
            var me = Uid();
            var ownSubmissions = _db.PannaiSubmissions.Where(s => s.SubmittedByUserId == me).Select(s => s.Id);
            return q.Where(s => regions.Contains(s.RegionId) || ownSubmissions.Contains(s.SubmissionId));
        }

        private static string? Validity(PannaiSubscription s) =>
            s.ValidTill is not DateOnly v ? null : v >= Today ? "Active" : "Expired";

        private async Task<List<PsSubscriptionDto>> SubscriptionDtosAsync(IQueryable<PannaiSubscription> query)
        {
            var rows = await query.Include(s => s.Plan).Include(s => s.Subscriber).Include(s => s.Submission).ToListAsync();
            if (rows.Count == 0) return new();
            var allocIds = rows.Select(r => r.Submission!.AllocationId).Distinct().ToList();
            var codes = await (from a in _db.PannaiAllocations.AsNoTracking()
                               join st in _db.PannaiReceiptStocks.AsNoTracking() on a.StockId equals st.Id
                               where allocIds.Contains(a.Id)
                               select new { a.Id, st.ReceiptCode }).ToDictionaryAsync(x => x.Id, x => x.ReceiptCode);
            var ids = rows.Select(r => r.Id).ToList();
            var prevIds = rows.Where(r => r.PreviousSubscriptionId != null).Select(r => r.PreviousSubscriptionId!.Value).Distinct().ToList();
            var prevNos = await _db.PannaiSubscriptions.AsNoTracking().Where(s => prevIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.RegistrationNo);
            var renewedBy = (await _db.PannaiSubscriptions.AsNoTracking().Where(s => s.PreviousSubscriptionId != null && ids.Contains(s.PreviousSubscriptionId.Value))
                .Select(s => new { Prev = s.PreviousSubscriptionId!.Value, s.RegistrationNo }).ToListAsync())
                .GroupBy(x => x.Prev).ToDictionary(g => g.Key, g => g.First().RegistrationNo);
            var labels = await _db.PannaiDispatchLabels.AsNoTracking().Where(l => ids.Contains(l.SubscriptionId))
                .GroupBy(l => l.SubscriptionId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count);
            var names = await LocationNamesAsync();
            var today = Today;
            return rows.Select(s => new PsSubscriptionDto
            {
                Id = s.Id, SubmissionId = s.SubmissionId, SubmissionNo = s.Submission?.SubmissionNo ?? "", ReceiptNo = s.ReceiptNo,
                ReceiptCode = s.Submission != null ? codes.GetValueOrDefault(s.Submission.AllocationId) ?? "" : "",
                RegistrationNo = s.RegistrationNo, RegionId = s.RegionId, RegionName = names.Region(s.RegionId),
                PlanId = s.PlanId, PlanLabel = PlanLabel(s.Plan), PlanIssues = s.Plan?.Issues ?? 0, PlanYears = s.Plan?.Years ?? 0,
                SubscriberId = s.SubscriberId, Name = s.Subscriber?.Name, FatherName = s.Subscriber?.FatherName, DoorStreet = s.Subscriber?.DoorStreet,
                VillagePost = s.Subscriber?.VillagePost, District = s.Subscriber?.District, Pincode = s.Subscriber?.Pincode, Mobile = s.Subscriber?.Mobile,
                StartMonth = s.StartMonth, ValidTill = s.ValidTill, Type = s.Type, PreviousSubscriptionId = s.PreviousSubscriptionId,
                PreviousRegistrationNo = s.PreviousSubscriptionId is int p ? prevNos.GetValueOrDefault(p) : null,
                RenewedByRegistrationNo = renewedBy.GetValueOrDefault(s.Id),
                EntryStatus = s.EntryStatus, EnteredAt = s.EnteredAt, EnteredByName = s.EnteredByName,
                ValidityStatus = Validity(s),
                DaysSinceExpiry = s.ValidTill is DateOnly v && v < today ? today.DayNumber - v.DayNumber : null,
                IssuesLabelled = labels.GetValueOrDefault(s.Id), EmployeeName = s.Submission?.SubmittedByName
            }).ToList();
        }

        /// <summary>Subscriber Data Entry Report and Existing Subscriber Report (tab = all | active |
        /// expired | expired0to30 | expired31plus | expiring | pending). "expiring" needs
        /// PannaiSeithi:ExpiringSoonDays to be configured; until then it returns no rows.
        /// Optional filters (Subscriber Data Entry Report design): employeeId = the field employee who
        /// collected the receipt, type = New / Additional / Renewal, status = active | expired | pending
        /// (entry not complete) | expiring. They narrow the counts as well as the rows.</summary>
        [HttpGet("subscriptions")]
        public async Task<IActionResult> Subscriptions([FromQuery] string? tab, [FromQuery] int? regionId, [FromQuery] int? submissionId,
            [FromQuery] DateOnly? from, [FromQuery] DateOnly? to, [FromQuery] string? q,
            [FromQuery] string? employeeId = null, [FromQuery] PannaiSubscriptionType? type = null, [FromQuery] string? status = null)
        {
            var query = await ScopedSubscriptionsAsync();
            if (regionId is int r) query = query.Where(s => s.RegionId == r);
            if (submissionId is int sid) query = query.Where(s => s.SubmissionId == sid);
            if (!string.IsNullOrWhiteSpace(employeeId)) query = query.Where(s => _db.PannaiSubmissions.Any(x => x.Id == s.SubmissionId && x.SubmittedByUserId == employeeId));
            if (type is PannaiSubscriptionType ty) query = query.Where(s => s.EntryStatus == PannaiEntryStatus.Complete && s.Type == ty);
            if (from is DateOnly f) query = query.Where(s => s.StartMonth >= f);
            if (to is DateOnly t) query = query.Where(s => s.StartMonth <= t);
            if (!string.IsNullOrWhiteSpace(q))
            {
                var term = q.Trim().ToLower();
                query = query.Where(s => s.RegistrationNo.ToLower().Contains(term) ||
                    (s.Subscriber != null && (s.Subscriber.Name.ToLower().Contains(term) || s.Subscriber.Mobile.Contains(term))));
            }
            var all = await SubscriptionDtosAsync(query.OrderBy(s => s.RegistrationNo));
            var soonDays = ExpiringSoonDays();
            bool Expiring(PsSubscriptionDto s) => soonDays is int d && s.ValidTill is DateOnly v && v >= Today && v.DayNumber - Today.DayNumber <= d;
            bool Done(PsSubscriptionDto s) => s.EntryStatus == PannaiEntryStatus.Complete;
            all = (status ?? "").Trim().ToLowerInvariant() switch
            {
                "active" => all.Where(s => Done(s) && s.ValidityStatus == "Active").ToList(),
                "expired" => all.Where(s => Done(s) && s.ValidityStatus == "Expired").ToList(),
                "expiring" => all.Where(s => Done(s) && Expiring(s)).ToList(),
                "pending" => all.Where(s => !Done(s)).ToList(),
                _ => all
            };
            var entered = all.Where(Done).ToList();
            var report = new PsSubscriptionReportDto
            {
                Total = entered.Count,
                Active = entered.Count(s => s.ValidityStatus == "Active"),
                Expired = entered.Count(s => s.ValidityStatus == "Expired"),
                Expired0To30 = entered.Count(s => s.DaysSinceExpiry is >= 0 and <= 30),
                Expired31Plus = entered.Count(s => s.DaysSinceExpiry is > 30),
                ExpiringSoon = soonDays is null ? null : entered.Count(Expiring),
                VerifiedReceipts = all.Count,
                EntriesCompleted = entered.Count,
                EntriesPending = all.Count - entered.Count,
                NewCount = entered.Count(s => s.Type == PannaiSubscriptionType.New),
                AdditionalCount = entered.Count(s => s.Type == PannaiSubscriptionType.Additional),
                RenewalCount = entered.Count(s => s.Type == PannaiSubscriptionType.Renewal)
            };
            report.Rows = (tab ?? "all").ToLowerInvariant() switch
            {
                "active" => entered.Where(s => s.ValidityStatus == "Active").ToList(),
                "expired" => entered.Where(s => s.ValidityStatus == "Expired").OrderBy(s => s.DaysSinceExpiry).ToList(),
                "expired0to30" => entered.Where(s => s.DaysSinceExpiry is >= 0 and <= 30).ToList(),
                "expired31plus" => entered.Where(s => s.DaysSinceExpiry is > 30).ToList(),
                "expiring" => entered.Where(Expiring).ToList(),
                "pending" => all.Where(s => s.EntryStatus != PannaiEntryStatus.Complete).ToList(),
                "entered" => entered,
                _ => all
            };
            return Ok(report);
        }

        [HttpGet("subscriptions/{id:int}")]
        public async Task<IActionResult> Subscription(int id)
        {
            var list = await SubscriptionDtosAsync((await ScopedSubscriptionsAsync()).Where(s => s.Id == id));
            return list.Count == 0 ? Missing("Subscription") : Ok(list[0]);
        }

        /// <summary>Existing-subscriber popup: everyone registered with this mobile, their
        /// subscriptions, and which expired one a renewal would link to.</summary>
        [HttpGet("subscribers/by-mobile")]
        public async Task<IActionResult> ByMobile([FromQuery] string mobile)
        {
            if (!await IsOfficeAsync()) return Forbid();
            var m = NormalizeMobile(mobile);
            if (m is null) return Bad("Enter a 10-digit mobile number.");
            var subscribers = await _db.PannaiSubscribers.AsNoTracking().Where(s => s.Mobile == m &&
                _db.PannaiSubscriptions.Any(x => x.SubscriberId == s.Id && x.EntryStatus == PannaiEntryStatus.Complete)).ToListAsync();
            var ids = subscribers.Select(s => s.Id).ToList();
            var subs = await SubscriptionDtosAsync(_db.PannaiSubscriptions.AsNoTracking().Where(s => s.SubscriberId != null && ids.Contains(s.SubscriberId.Value)).OrderBy(s => s.ValidTill));
            return Ok(new PsMobileCheckDto
            {
                Mobile = m,
                Matches = subscribers.Select(p =>
                {
                    var mine = subs.Where(s => s.SubscriberId == p.Id).ToList();
                    return new PsSubscriberMatchDto
                    {
                        SubscriberId = p.Id, Name = p.Name, FatherName = p.FatherName, VillagePost = p.VillagePost, Subscriptions = mine,
                        HasActive = mine.Any(s => s.ValidityStatus == "Active"),
                        RenewableSubscriptionId = mine.Where(s => s.ValidityStatus == "Expired" && s.RenewedByRegistrationNo == null)
                            .OrderByDescending(s => s.ValidTill).Select(s => (int?)s.Id).FirstOrDefault()
                    };
                }).ToList()
            });
        }

        private static string? NormalizeMobile(string? mobile)
        {
            var digits = new string((mobile ?? "").Where(char.IsDigit).ToArray());
            if (digits.Length == 12 && digits.StartsWith("91")) digits = digits[2..];
            return digits.Length == 10 ? digits : null;
        }

        [HttpPut("subscriptions/{id:int}/entry")]
        public async Task<IActionResult> SaveEntry(int id, [FromBody] PsEntryDto dto)
        {
            await using var tx = await _db.Database.BeginTransactionAsync();
            await LockAsync(SubmissionLockKey);
            var sub = await _db.PannaiSubscriptions.Include(s => s.Plan).Include(s => s.Subscriber).FirstOrDefaultAsync(s => s.Id == id);
            if (sub is null) return Missing("Subscription");
            if (!await OfficeCoversRegionAsync(sub.RegionId)) return Forbid();

            var name = (dto.Name ?? "").Trim();
            var mobile = NormalizeMobile(dto.Mobile);
            if (name.Length == 0) return Bad("Enter the subscriber name.");
            if (name.Length > 150) return Bad("The name is too long.");
            if (!dto.SaveAsDraft)
            {
                if (mobile is null) return Bad("Enter a 10-digit mobile number.");
                if (string.IsNullOrWhiteSpace(dto.DoorStreet) && string.IsNullOrWhiteSpace(dto.VillagePost)) return Bad("Enter the address.");
                if (string.IsNullOrWhiteSpace(dto.District)) return Bad("Enter the district.");
                if (string.IsNullOrWhiteSpace(dto.Pincode) || dto.Pincode.Trim().Length != 6 || !dto.Pincode.Trim().All(char.IsDigit)) return Bad("Enter a 6-digit pincode.");
                if (dto.StartMonth is null) return Bad("Enter the subscription date.");
            }
            else if (dto.Mobile is { Length: > 0 } && mobile is null) return Bad("Enter a 10-digit mobile number.");

            var me = await MyNameAsync();

            // A completed entry keeps its subscriber link and type: only the contact details are corrected.
            if (sub.EntryStatus == PannaiEntryStatus.Complete && sub.Subscriber != null)
            {
                if (dto.SaveAsDraft) return Problem409("This entry is complete; save it as complete.");
                ApplySubscriber(sub.Subscriber, dto, mobile!);
                sub.Subscriber.UpdatedAt = DateTime.UtcNow;
                await _db.SaveChangesAsync();
                await tx.CommitAsync();
                return Ok((await SubscriptionDtosAsync(_db.PannaiSubscriptions.AsNoTracking().Where(s => s.Id == id)))[0]);
            }

            PannaiSubscriber? subscriber = null;
            PannaiSubscriptionType type = PannaiSubscriptionType.New;
            int? previousId = null;
            if (!dto.SaveAsDraft)
            {
                // This entry's own draft subscriber row is not "someone else" with the same mobile.
                var ownDraft = sub.SubscriberId;
                var existing = await _db.PannaiSubscribers.Where(s => s.Mobile == mobile && s.Id != ownDraft &&
                    _db.PannaiSubscriptions.Any(x => x.SubscriberId == s.Id && x.EntryStatus == PannaiEntryStatus.Complete)).ToListAsync();
                switch (dto.Mode)
                {
                    case PsEntryMode.New:
                        if (existing.Count > 0)
                            return Problem409("This mobile number is already registered. Choose Additional, Renewal or Keep existing & continue.");
                        break;
                    case PsEntryMode.KeepExistingAndContinue:
                        break;
                    case PsEntryMode.Additional:
                        subscriber = existing.FirstOrDefault(s => s.Id == dto.LinkSubscriberId);
                        if (subscriber is null) return Bad("Choose the existing subscriber with this mobile number.");
                        type = PannaiSubscriptionType.Additional;
                        break;
                    case PsEntryMode.Renewal:
                        subscriber = existing.FirstOrDefault(s => s.Id == dto.LinkSubscriberId);
                        if (subscriber is null) return Bad("Choose the existing subscriber with this mobile number.");
                        var prev = await _db.PannaiSubscriptions.FirstOrDefaultAsync(s => s.Id == dto.PreviousSubscriptionId && s.SubscriberId == subscriber.Id);
                        if (prev is null) return Bad("Choose the expired subscription being renewed.");
                        if (prev.ValidTill is not DateOnly pv || pv >= Today) return Problem409("Only an expired subscription can be renewed.");
                        if (await _db.PannaiSubscriptions.AnyAsync(s => s.PreviousSubscriptionId == prev.Id && s.Id != sub.Id))
                            return Problem409($"{prev.RegistrationNo} has already been renewed.");
                        type = PannaiSubscriptionType.Renewal;
                        previousId = prev.Id;
                        break;
                }
            }

            if (subscriber is null)
            {
                // Reuse this entry's own draft subscriber row if it has one; otherwise a new person.
                subscriber = sub.Subscriber ?? new PannaiSubscriber { CreatedByName = me };
                if (subscriber.Id == 0) _db.PannaiSubscribers.Add(subscriber);
                ApplySubscriber(subscriber, dto, mobile ?? "");
            }
            else
            {
                // Linking to an existing subscriber: their record stays unchanged; drop an unused draft row.
                if (sub.Subscriber != null && sub.Subscriber.Id != subscriber.Id &&
                    !await _db.PannaiSubscriptions.AnyAsync(s => s.SubscriberId == sub.Subscriber.Id && s.Id != sub.Id))
                    _db.PannaiSubscribers.Remove(sub.Subscriber);
            }

            sub.Subscriber = subscriber;
            sub.StartMonth = dto.StartMonth;
            sub.ValidTill = dto.StartMonth is DateOnly start && sub.Plan != null ? start.AddYears(sub.Plan.Years) : null;
            sub.EnteredByName = me;
            sub.EnteredAt = DateTime.UtcNow;
            if (dto.SaveAsDraft)
            {
                sub.EntryStatus = PannaiEntryStatus.InProgress;
            }
            else
            {
                sub.EntryStatus = PannaiEntryStatus.Complete;
                sub.Type = type;
                sub.PreviousSubscriptionId = previousId;
                // Per-subscriber bi-monthly schedule: ensure all 6 / 12 / 18 issue months starting
                // from the Office ID-selected Start Month exist in PannaiIssues (odd or even month).
                if (sub.StartMonth is DateOnly startMonth && sub.Plan is not null && sub.Plan.Issues > 0)
                    await EnsureIssueMonthsAsync(ScheduledIssueMonths(startMonth, sub.Plan.Issues));
            }
            await _db.SaveChangesAsync();
            await tx.CommitAsync();
            return Ok((await SubscriptionDtosAsync(_db.PannaiSubscriptions.AsNoTracking().Where(s => s.Id == id)))[0]);
        }

        private static void ApplySubscriber(PannaiSubscriber s, PsEntryDto dto, string mobile)
        {
            s.Name = dto.Name.Trim();
            s.FatherName = Clean(dto.FatherName);
            s.DoorStreet = Clean(dto.DoorStreet);
            s.VillagePost = Clean(dto.VillagePost);
            s.District = Clean(dto.District);
            s.Pincode = Clean(dto.Pincode);
            s.Mobile = mobile;
        }
    }
}
