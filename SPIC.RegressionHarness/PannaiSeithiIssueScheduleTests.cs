using SpicAPI.Controllers;

using System.Security.Claims;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Spic.Infrastructure.Data;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;
using SpicAPI.Controllers;
using static SPIC.Core.Entities.EmployeeRegistration;

namespace SPIC.RegressionHarness;

/// <summary>
/// Exhaustive verification for Pannai Seithi per-subscriber Start Month bi-monthly scheduling:
/// Office ID Start Month -> first issue in SAME month -> every 2 calendar months -> exactly 6 / 12 / 18 issues.
/// </summary>
internal static class PannaiSeithiIssueScheduleTests
{
    public static void Run()
    {
        Console.WriteLine("PannaiSeithiIssueSchedule");

        // Exact confirmed client examples
        VerifySequence("Jan 2027 (1 yr)", new DateOnly(2027, 1, 1), 6,
            new[] { (2027, 1), (2027, 3), (2027, 5), (2027, 7), (2027, 9), (2027, 11) });

        VerifySequence("Feb 2027 (1 yr)", new DateOnly(2027, 2, 1), 6,
            new[] { (2027, 2), (2027, 4), (2027, 6), (2027, 8), (2027, 10), (2027, 12) });

        VerifySequence("Feb 2027 mid-month (1 yr)", new DateOnly(2027, 2, 15), 6,
            new[] { (2027, 2), (2027, 4), (2027, 6), (2027, 8), (2027, 10), (2027, 12) });

        VerifySequence("Mar 2027 (1 yr)", new DateOnly(2027, 3, 1), 6,
            new[] { (2027, 3), (2027, 5), (2027, 7), (2027, 9), (2027, 11), (2028, 1) });

        VerifySequence("Dec 2027 (1 yr)", new DateOnly(2027, 12, 1), 6,
            new[] { (2027, 12), (2028, 2), (2028, 4), (2028, 6), (2028, 8), (2028, 10) });

        // Explicitly confirm Feb-start subscriber receives Feb and NOT Mar
        Check.That("Feb 2027 eligible for Feb 2027 issue",
            PannaiSeithiController.IssueScheduleSkipReason(new DateOnly(2027, 2, 15), 6, new DateOnly(2027, 2, 1)) is null);
        Check.Equal("Feb 2027 NOT eligible for Mar 2027 issue",
            "Not scheduled for this issue",
            PannaiSeithiController.IssueScheduleSkipReason(new DateOnly(2027, 2, 15), 6, new DateOnly(2027, 3, 1)));
        Check.Equal("Feb 2027 NOT eligible for Jan 2027 issue",
            "Starts after this issue",
            PannaiSeithiController.IssueScheduleSkipReason(new DateOnly(2027, 2, 15), 6, new DateOnly(2027, 1, 1)));
        Check.Equal("Feb 2027 NOT eligible for Feb 2028 issue",
            "Expired before this issue",
            PannaiSeithiController.IssueScheduleSkipReason(new DateOnly(2027, 2, 15), 6, new DateOnly(2028, 2, 1)));

        // Exhaustive matrix: all 12 Start Months x days (1, 15, 28) x 1/2/3 year plans (6/12/18 issues) = 108 cases
        var allMonths = new List<DateOnly>();
        var cursor = new DateOnly(2026, 1, 1);
        var end = new DateOnly(2032, 12, 1);
        while (cursor <= end)
        {
            allMonths.Add(cursor);
            cursor = cursor.AddMonths(1);
        }

        int matrixFailures = 0;
        for (int m = 1; m <= 12; m++)
        {
            foreach (var day in new[] { 1, 15, 28 })
            {
                foreach (var years in new[] { 1, 2, 3 })
                {
                    var start = new DateOnly(2027, m, day);
                    var planIssues = years * 6;
                    var scheduled = PannaiSeithiController.ScheduledIssueMonths(start, planIssues);
                    var eligible = allMonths
                        .Where(im => PannaiSeithiController.IssueScheduleSkipReason(start, planIssues, im) is null)
                        .ToList();

                    if (scheduled.Count != planIssues ||
                        scheduled.Distinct().Count() != planIssues ||
                        scheduled[0] != new DateOnly(2027, m, 1) ||
                        !scheduled.SequenceEqual(eligible))
                    {
                        matrixFailures++;
                    }
                }
            }
        }
        Check.Equal("All 108 cases (12 months x 3 days x 1/2/3 yrs) match exact 6/12/18 schedule", 0, matrixFailures);

        VerifyApiWorkflowEndToEnd();

        var pgCs = Environment.GetEnvironmentVariable("SPIC_PS_TEST_PG");
        if (!string.IsNullOrWhiteSpace(pgCs))
            VerifyPostgresDispatchWorkflow(pgCs);
        else
            Console.WriteLine("  SKIP  PostgreSQL dispatch workflow (SPIC_PS_TEST_PG not set)");
    }

    private sealed class StubEnv : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "SpicAPI";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = Path.GetTempPath();
        public string EnvironmentName { get; set; } = "Testing";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static void VerifyApiWorkflowEndToEnd()
    {
        var dbName = $"PsApi_{Guid.NewGuid():N}";
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(dbName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        using var db = new AppDbContext(opts);

        db.Regions.Add(new Region { Id = 29, RegionName = "Madurai", StateId = 26, IsActive = true, UpdatedBy = "t" });
        db.PannaiPlans.Add(new PannaiPlan { Id = 1, FyStartYear = 2026, Years = 1, Issues = 6, Price = 100m, IsActive = true });
        db.PannaiSubscribers.AddRange(
            new PannaiSubscriber { Id = 1, Name = "Feb Subscriber", Mobile = "9000000001", CreatedByName = "t" },
            new PannaiSubscriber { Id = 2, Name = "Mar Subscriber", Mobile = "9000000002", CreatedByName = "t" }
        );
        db.PannaiSubscriptions.AddRange(
            new PannaiSubscription
            {
                Id = 10, RegistrationNo = "REG-FEB", ReceiptNo = 10001, RegionId = 29, FyStartYear = 2026, PlanId = 1,
                SubscriberId = 1, StartMonth = new DateOnly(2027, 2, 15), ValidTill = new DateOnly(2028, 2, 15),
                EntryStatus = PannaiEntryStatus.Complete
            },
            new PannaiSubscription
            {
                Id = 20, RegistrationNo = "REG-MAR", ReceiptNo = 10002, RegionId = 29, FyStartYear = 2026, PlanId = 1,
                SubscriberId = 2, StartMonth = new DateOnly(2027, 3, 10), ValidTill = new DateOnly(2028, 3, 10),
                EntryStatus = PannaiEntryStatus.Complete
            }
        );

        // Seed all monthly issues from Jan 2027 through Feb 2028
        for (int i = 0; i < 14; i++)
        {
            var m = new DateOnly(2027, 1, 1).AddMonths(i);
            db.PannaiIssues.Add(new PannaiIssue { Id = i + 1, IssueMonth = m, Title = "", CreatedByName = "t" });
        }
        db.SaveChanges();

        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, "office-u1"),
            new Claim(ClaimTypes.Name, "Office User"),
            new Claim(ClaimTypes.Role, AppRole.Admin.ToString())
        };
        var ctrl = new PannaiSeithiController(db, new StubEnv(), new ConfigurationBuilder().Build())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth")) }
            }
        };

        var issues = db.PannaiIssues.AsNoTracking().OrderBy(i => i.IssueMonth).ToList();
        var febEligible = new List<string>();
        var marEligible = new List<string>();
        foreach (var iss in issues)
        {
            var rev = ((OkObjectResult)ctrl.DispatchReview(iss.Id, 29).GetAwaiter().GetResult()).Value as PsDispatchReviewDto;
            if (rev!.Rows.First(r => r.SubscriptionId == 10).EligibleForIssue) febEligible.Add(iss.IssueMonth.ToString("MMM yyyy"));
            if (rev.Rows.First(r => r.SubscriptionId == 20).EligibleForIssue) marEligible.Add(iss.IssueMonth.ToString("MMM yyyy"));
        }

        var expectedFeb = new[] { "Feb 2027", "Apr 2027", "Jun 2027", "Aug 2027", "Oct 2027", "Dec 2027" };
        var expectedMar = new[] { "Mar 2027", "May 2027", "Jul 2027", "Sept 2027", "Nov 2027", "Jan 2028" };
        Check.That($"API DispatchReview Feb 2027 start -> [{string.Join(", ", febEligible)}]",
            febEligible.SequenceEqual(expectedFeb));
        Check.That($"API DispatchReview Mar 2027 start -> [{string.Join(", ", marEligible)}]",
            marEligible.SequenceEqual(expectedMar));

        // Confirm ReadyForDispatch / EligibleForIssue counts isolate odd vs even subscribers accurately
        var febReview = ((OkObjectResult)ctrl.DispatchReview(2, 29).GetAwaiter().GetResult()).Value as PsDispatchReviewDto;
        var marReview = ((OkObjectResult)ctrl.DispatchReview(3, 29).GetAwaiter().GetResult()).Value as PsDispatchReviewDto;
        Check.Equal("Feb 2027 issue has 1 ready subscriber (Feb start only)", 1, febReview!.ReadyForDispatch);
        Check.Equal("Mar 2027 issue has 1 ready subscriber (Mar start only)", 1, marReview!.ReadyForDispatch);
        Check.Equal("Mar 2027 subscriber skip reason in Feb 2027", "Starts after this issue", febReview.Rows.First(r => r.SubscriptionId == 20).IneligibleReason);
        Check.Equal("Feb 2027 subscriber skip reason in Mar 2027", "Not scheduled for this issue", marReview.Rows.First(r => r.SubscriptionId == 10).IneligibleReason);
    }

    private static void VerifyPostgresDispatchWorkflow(string cs)
    {
        AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);
        var opts = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(cs).Options;

        int regionId, febIssueId, marIssueId, febSubId, marSubId;
        using (var db = new AppDbContext(opts))
        {
            var zone = db.Zones.FirstOrDefault() ?? new Zone { ZoneName = "South", ZoneCode = "SZ", IsActive = true, UpdatedBy = "t" };
            if (zone.Id == 0) { db.Zones.Add(zone); db.SaveChanges(); }
            var state = db.States.FirstOrDefault() ?? new State { StateName = "Tamil Nadu", StateCode = "TN", ZoneId = zone.Id, IsActive = true, UpdatedBy = "t" };
            if (state.Id == 0) { db.States.Add(state); db.SaveChanges(); }
            var region = new Region { RegionName = "PS Test Region", StateId = state.Id, IsActive = true, UpdatedBy = "t" };
            db.Regions.Add(region);
            db.SaveChanges();
            regionId = region.Id;

            var plan = new PannaiPlan { FyStartYear = 2026, Years = 1, Issues = 6, Price = 100m, IsActive = true };
            db.PannaiPlans.Add(plan);
            db.SaveChanges();

            var subFeb = new PannaiSubscriber { Name = "Feb PG Subscriber", Mobile = "9111111111", CreatedByName = "t" };
            var subMar = new PannaiSubscriber { Name = "Mar PG Subscriber", Mobile = "9222222222", CreatedByName = "t" };
            db.PannaiSubscribers.AddRange(subFeb, subMar);
            db.SaveChanges();

            var stock = new PannaiReceiptStock
            {
                StockNo = "STK-PG-1", FyStartYear = 2026, ReceiptCode = "SPC26", PlanId = plan.Id,
                ReceiptFrom = 10001, ReceiptTo = 10050, ReceiptsPerBook = 50, CreatedByName = "t"
            };
            db.PannaiReceiptStocks.Add(stock);
            db.SaveChanges();

            var alloc = new PannaiAllocation
            {
                AllocationNo = "ALC-PG-1", Level = PannaiLevel.Field, StockId = stock.Id, RegionId = regionId,
                ToUserId = "u-field", ToName = "Field",
                ReceiptFrom = 10001, ReceiptTo = 10010,
                AllocatedByUserId = "u-admin", AllocatedByName = "Admin"
            };
            db.PannaiAllocations.Add(alloc);
            db.SaveChanges();

            var submission = new PannaiSubmission
            {
                SubmissionNo = "SUB-PG-1", AllocationId = alloc.Id, RegionId = regionId,
                SubmittedByUserId = "u-field", SubmittedByName = "Field",
                CollectedFrom = 10001, CollectedTo = 10002, BooksCollected = 1,
                ReceivedFrom = 10001, ReceivedTo = 10002,
                Status = PannaiSubmissionStatus.Verified
            };
            db.PannaiSubmissions.Add(submission);
            db.SaveChanges();

            var sFeb = new PannaiSubscription
            {
                SubmissionId = submission.Id, RegistrationNo = "PG-REG-FEB", ReceiptNo = 10001,
                RegionId = regionId, FyStartYear = 2026, PlanId = plan.Id, SubscriberId = subFeb.Id,
                StartMonth = new DateOnly(2027, 2, 15), ValidTill = new DateOnly(2028, 2, 15),
                EntryStatus = PannaiEntryStatus.Complete
            };
            var sMar = new PannaiSubscription
            {
                SubmissionId = submission.Id, RegistrationNo = "PG-REG-MAR", ReceiptNo = 10002,
                RegionId = regionId, FyStartYear = 2026, PlanId = plan.Id, SubscriberId = subMar.Id,
                StartMonth = new DateOnly(2027, 3, 10), ValidTill = new DateOnly(2028, 3, 10),
                EntryStatus = PannaiEntryStatus.Complete
            };
            db.PannaiSubscriptions.AddRange(sFeb, sMar);
            var iFeb = new PannaiIssue { IssueMonth = new DateOnly(2027, 2, 1), Title = "", CreatedByName = "t" };
            var iMar = new PannaiIssue { IssueMonth = new DateOnly(2027, 3, 1), Title = "", CreatedByName = "t" };
            db.PannaiIssues.AddRange(iFeb, iMar);
            db.SaveChanges();

            febSubId = sFeb.Id;
            marSubId = sMar.Id;
            febIssueId = iFeb.Id;
            marIssueId = iMar.Id;
        }

        PannaiSeithiController NewPgCtrl(AppDbContext db) => new(db, new StubEnv(), new ConfigurationBuilder().Build())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                    {
                        new Claim(ClaimTypes.NameIdentifier, "pg-office-1"),
                        new Claim(ClaimTypes.Name, "PG Office"),
                        new Claim(ClaimTypes.Role, AppRole.Admin.ToString())
                    }, "TestAuth"))
                }
            }
        };

        // 1. Exclude Feb subscriber -> Generate creates 0 labels
        using (var db = new AppDbContext(opts))
        {
            var ctrl = NewPgCtrl(db);
            var exc = ctrl.Exclude(new PsExcludeDto { IssueId = febIssueId, RegionId = regionId, SubscriptionIds = new List<int> { febSubId }, Exclude = true }).GetAwaiter().GetResult();
            Check.That("PG Exclude Feb subscriber succeeds", exc is OkObjectResult);

            var gen0 = ((OkObjectResult)ctrl.Generate(new PsIssueRegionDto { IssueId = febIssueId, RegionId = regionId }).GetAwaiter().GetResult()).Value as PsGenerateResultDto;
            Check.Equal("PG Generate while excluded creates 0 labels", 0, gen0!.Created);
            Check.Equal("PG Generate while excluded reports 1 excluded", 1, gen0.Excluded);

            // Un-exclude
            var unexc = ctrl.Exclude(new PsExcludeDto { IssueId = febIssueId, RegionId = regionId, SubscriptionIds = new List<int> { febSubId }, Exclude = false }).GetAwaiter().GetResult();
            Check.That("PG Un-exclude Feb subscriber succeeds", unexc is OkObjectResult);
        }

        // 2. Generate twice -> 1 label, 0 duplicates
        int febLabelId;
        using (var db = new AppDbContext(opts))
        {
            var ctrl = NewPgCtrl(db);
            var gen1 = ((OkObjectResult)ctrl.Generate(new PsIssueRegionDto { IssueId = febIssueId, RegionId = regionId }).GetAwaiter().GetResult()).Value as PsGenerateResultDto;
            var gen2 = ((OkObjectResult)ctrl.Generate(new PsIssueRegionDto { IssueId = febIssueId, RegionId = regionId }).GetAwaiter().GetResult()).Value as PsGenerateResultDto;
            Check.Equal("PG Generate Feb 2027 first call creates 1 label", 1, gen1!.Created);
            Check.Equal("PG Generate Feb 2027 second call creates 0 duplicates", 0, gen2!.Created);
            Check.Equal("PG Generate Feb 2027 second call reports 1 existing", 1, gen2.AlreadyExisting);
            Check.Equal("PG DB has exactly 1 label for Feb 2027", 1, db.PannaiDispatchLabels.Count(l => l.IssueId == febIssueId));
            var lbl = db.PannaiDispatchLabels.Single(l => l.IssueId == febIssueId);
            Check.Equal("PG Feb 2027 label belongs to Feb subscriber only", febSubId, lbl.SubscriptionId);
            febLabelId = lbl.Id;
        }

        static bool Is409(IActionResult res) => res is ConflictObjectResult || (res is ObjectResult o && o.StatusCode == 409);

        // 3. MarkDispatched blocked before printing -> Print + Reprint -> MarkDispatched succeeds
        using (var db = new AppDbContext(opts))
        {
            var ctrl = NewPgCtrl(db);
            var beforePrint = ctrl.MarkDispatched(new PsIssueRegionDto { IssueId = febIssueId, RegionId = regionId }).GetAwaiter().GetResult();
            Check.That("PG MarkDispatched rejected before printing (409)", Is409(beforePrint));

            var p1 = ((OkObjectResult)ctrl.Print(new PsPrintDto { LabelIds = new List<int> { febLabelId } }).GetAwaiter().GetResult()).Value as List<PsLabelDto>;
            var p2 = ((OkObjectResult)ctrl.Print(new PsPrintDto { LabelIds = new List<int> { febLabelId } }).GetAwaiter().GetResult()).Value as List<PsLabelDto>;
            Check.Equal("PG first print sets PrintCount = 1", 1, p1!.Single().PrintCount);
            Check.Equal("PG reprint increments PrintCount = 2", 2, p2!.Single().PrintCount);
            Check.Equal("PG reprint keeps total label count = 1", 1, db.PannaiDispatchLabels.Count(l => l.IssueId == febIssueId));

            var disp = ctrl.MarkDispatched(new PsIssueRegionDto { IssueId = febIssueId, RegionId = regionId }).GetAwaiter().GetResult();
            Check.That("PG MarkDispatched succeeds after printing", disp is OkObjectResult);
            Check.Equal("PG label status is Dispatched", PannaiLabelStatus.Dispatched, db.PannaiDispatchLabels.Single(l => l.Id == febLabelId).Status);

            // Post-dispatch guards
            var genAfter = ctrl.Generate(new PsIssueRegionDto { IssueId = febIssueId, RegionId = regionId }).GetAwaiter().GetResult();
            var excAfter = ctrl.Exclude(new PsExcludeDto { IssueId = febIssueId, RegionId = regionId, SubscriptionIds = new List<int> { febSubId }, Exclude = true }).GetAwaiter().GetResult();
            Check.That("PG Generate after dispatch rejected (409)", Is409(genAfter));
            Check.That("PG Exclude after dispatch rejected (409)", Is409(excAfter));
        }

        // 4. March 2027 issue -> only Mar subscriber gets 1 label
        using (var db = new AppDbContext(opts))
        {
            var ctrl = NewPgCtrl(db);
            var genMar = ((OkObjectResult)ctrl.Generate(new PsIssueRegionDto { IssueId = marIssueId, RegionId = regionId }).GetAwaiter().GetResult()).Value as PsGenerateResultDto;
            Check.Equal("PG Generate Mar 2027 creates 1 label (Mar subscriber only)", 1, genMar!.Created);
            Check.Equal("PG Mar 2027 label belongs to Mar subscriber", marSubId, db.PannaiDispatchLabels.Single(l => l.IssueId == marIssueId).SubscriptionId);
        }
    }

    private static void VerifySequence(string label, DateOnly start, int planIssues, (int Year, int Month)[] expected)
    {
        var actual = PannaiSeithiController.ScheduledIssueMonths(start, planIssues);
        var exp = expected.Select(e => new DateOnly(e.Year, e.Month, 1)).ToList();
        Check.That($"{label} exact months ({string.Join(", ", exp.Select(d => d.ToString("MMM yyyy")))})",
            actual.SequenceEqual(exp));
    }
}
