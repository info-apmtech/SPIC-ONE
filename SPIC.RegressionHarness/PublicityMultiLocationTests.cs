using System.Security.Claims;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.FileProviders;
using Npgsql;
using Spic.Infrastructure.Data;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;
using SpicAPI.Controllers;
using static SPIC.Core.Entities.EmployeeRegistration;

namespace SPIC.RegressionHarness;

/// <summary>
/// Isolated PostgreSQL regression suite for "Support All Locations in One Request"
/// (Publicity Material, Gift Articles, General Product, Specific Product, Excel import).
/// Runs only when SPIC_TEST_PG is set (never touches shared spicone or Production).
/// </summary>
internal static class PublicityMultiLocationTests
{
    private sealed class StubEnv : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "SpicAPI";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = Path.GetTempPath();
        public string EnvironmentName { get; set; } = "Testing";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    public static void Run()
    {
        Console.WriteLine("Publicity multi-location (PostgreSQL)");
        var cs = Environment.GetEnvironmentVariable("SPIC_PUB_TEST_PG") ?? Environment.GetEnvironmentVariable("SPIC_TEST_PG");
        if (string.IsNullOrWhiteSpace(cs))
        {
            Console.WriteLine("  SKIP  Publicity multi-location (SPIC_TEST_PG not set)");
            return;
        }

        RunAll(cs);
    }

    private static AppDbContext NewDb(string cs)
    {
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(cs)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options;
        return new AppDbContext(opts);
    }

    private static PublicityController NewController(AppDbContext db, string userId, AppRole role,
        int stateId, int regionId, int hqId, int[]? hqIds = null, string name = "Test User")
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId),
            new(ClaimTypes.Name, name),
            new(ClaimTypes.Role, role.ToString()),
            new("spic:state_id", stateId.ToString()),
            new("spic:region_id", regionId.ToString()),
            new("spic:hq_id", hqId.ToString()),
        };
        if (hqIds is { Length: > 0 })
            claims.Add(new("spic:hq_ids", string.Join(",", hqIds)));

        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
        var controller = new PublicityController(db, new StubEnv())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = principal }
            }
        };
        return controller;
    }

    private static T OkValue<T>(IActionResult result)
    {
        if (result is ObjectResult obj && obj.StatusCode is null or >= 200 and < 300 && obj.Value is T val)
            return val;
        if (result is OkObjectResult ok && ok.Value is T okVal)
            return okVal;
        throw new InvalidOperationException($"Expected Ok<{typeof(T).Name}> but got {result.GetType().Name}");
    }

    private static void RunAll(string cs)
    {
        AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);

        // 1. Verify migrations on isolated PostgreSQL DB
        using (var db = NewDb(cs))
        {
            var applied = db.Database.GetAppliedMigrations().ToList();
            Check.That("20261216064757_AddPublicityRequestLocation applied",
                applied.Contains("20261216064757_AddPublicityRequestLocation"));
        }

        // Verify table exists in PostgreSQL
        using (var conn = new NpgsqlConnection(cs))
        {
            conn.Open();
            using var cmd = new NpgsqlCommand(
                "SELECT COUNT(*) FROM information_schema.tables WHERE table_name = 'PublicityRequestLocations';", conn);
            var exists = Convert.ToInt64(cmd.ExecuteScalar()) == 1;
            Check.That("PublicityRequestLocations table exists in PostgreSQL", exists);
        }

        // Seed isolated test master data
        int stateId, regMaduraiId, regTrichyId;
        int hqVnrId, hqTheniId, hqKovilId, hqTrichyId;
        int matGeneralId, matSpecificId, prod1Id, prod2Id;
        string rmdUserId = "rmdotn-user", mdoUserId = "mdo-user", rmUserId = "rm-user", smmUserId = "smm-user";

        using (var db = NewDb(cs))
        {
            var zone = db.Zones.FirstOrDefault();
            if (zone is null)
            {
                zone = new Zone { ZoneName = "South Zone", ZoneCode = "SZ", IsActive = true, UpdatedBy = "test" };
                db.Zones.Add(zone);
                db.SaveChanges();
            }
            var state = new State { StateName = "Tamil Nadu", StateCode = "TN", ZoneId = zone.Id, IsActive = true, UpdatedBy = "test" };
            db.States.Add(state);
            db.SaveChanges();
            stateId = state.Id;

            var regM = new Region { RegionName = "Madurai", StateId = stateId, IsActive = true, UpdatedBy = "test" };
            var regT = new Region { RegionName = "Trichy", StateId = stateId, IsActive = true, UpdatedBy = "test" };
            db.Regions.AddRange(regM, regT);
            db.SaveChanges();
            regMaduraiId = regM.Id;
            regTrichyId = regT.Id;

            var hq1 = new Headquarter { HeadquarterName = "Virudhunagar", RegionId = regMaduraiId, IsActive = true, UpdatedBy = "test" };
            var hq2 = new Headquarter { HeadquarterName = "Theni", RegionId = regMaduraiId, IsActive = true, UpdatedBy = "test" };
            var hq3 = new Headquarter { HeadquarterName = "Kovilpatti", RegionId = regMaduraiId, IsActive = true, UpdatedBy = "test" };
            var hq4 = new Headquarter { HeadquarterName = "Trichy HQ", RegionId = regTrichyId, IsActive = true, UpdatedBy = "test" };
            db.Headquarters.AddRange(hq1, hq2, hq3, hq4);
            db.SaveChanges();
            hqVnrId = hq1.Id;
            hqTheniId = hq2.Id;
            hqKovilId = hq3.Id;
            hqTrichyId = hq4.Id;

            var matGen = new PublicityMaterialType { Name = "Wall Banner", Category = PublicityMaterialCategory.General, IsActive = true };
            var matSpec = new PublicityMaterialType { Name = "Product Leaflet", Category = PublicityMaterialCategory.Specific, IsActive = true };
            db.PublicityMaterialTypes.AddRange(matGen, matSpec);

            var cat = db.Categories.FirstOrDefault();
            if (cat is null)
            {
                var unit = db.Units.FirstOrDefault();
                if (unit is null)
                {
                    unit = new Unit { Name = "Nos", IsActive = true, UpdatedBy = "test" };
                    db.Units.Add(unit);
                    db.SaveChanges();
                }
                cat = new Category { Name = "Fertilizer", UnitId = unit.Id, IsActive = true, UpdatedBy = "test" };
                db.Categories.Add(cat);
                db.SaveChanges();
            }

            var p1 = new Product { Name = "Technical Grade Urea", CategoryId = cat.Id, IsActive = true, UpdatedBy = "test" };
            var p2 = new Product { Name = "DAP Gold", CategoryId = cat.Id, IsActive = true, UpdatedBy = "test" };
            db.Products.AddRange(p1, p2);

            db.Users.AddRange(
                new UserInfo { Id = rmdUserId, UserName = "RMDOTN", Name = "RMDOTN", Role = AppRole.RMD, IsActive = true, Password = "test", UpdatedBy = "test" },
                new UserInfo { Id = mdoUserId, UserName = "MDO1", Name = "MDO User", Role = AppRole.MDO, IsActive = true, Password = "test", UpdatedBy = "test" },
                new UserInfo { Id = rmUserId, UserName = "RM1", Name = "RM Madurai", Role = AppRole.RM, IsActive = true, Password = "test", UpdatedBy = "test" },
                new UserInfo { Id = smmUserId, UserName = "SMM1", Name = "SMM TN", Role = AppRole.SMM, IsActive = true, Password = "test", UpdatedBy = "test" }
            );
            db.SaveChanges();
            matGeneralId = matGen.Id;
            matSpecificId = matSpec.Id;
            prod1Id = p1.Id;
            prod2Id = p2.Id;
        }

        // 2. RMD selects 1 specific HQ
        int singleReqId;
        using (var db = NewDb(cs))
        {
            var ctrl = NewController(db, rmdUserId, AppRole.RMD, stateId, regMaduraiId, hqVnrId, new[] { hqVnrId, hqTheniId, hqKovilId }, "RMDOTN");
            var res = ctrl.Create(new PubUpsertDto
            {
                MaterialTypeId = matGeneralId,
                ProductId = prod1Id,
                Quantity = 10,
                StateId = stateId,
                RegionId = regMaduraiId,
                HeadquarterId = hqVnrId,
                Submit = true
            }).GetAwaiter().GetResult();
            Check.That("RMD 1 HQ create succeeds", res is OkObjectResult);
            var reqs = db.PublicityRequests.AsNoTracking().ToList();
            Check.Equal("RMD 1 HQ creates 1 request", 1, reqs.Count);
            singleReqId = reqs[0].Id;
            Check.Equal("RMD 1 HQ has 0 child locations", 0, db.PublicityRequestLocations.Count(l => l.RequestId == singleReqId));
        }

        // 3. RMD selects All Headquarters -> 1 request, 1 IndentNo, 3 Locations, quantity stored once
        int allHqReqId;
        using (var db = NewDb(cs))
        {
            var ctrl = NewController(db, rmdUserId, AppRole.RMD, stateId, regMaduraiId, hqVnrId, new[] { hqVnrId, hqTheniId, hqKovilId }, "RMDOTN");
            var hqOpts = OkValue<List<PubRequestLocationOption>>(ctrl.RequestHeadquarters(regMaduraiId).GetAwaiter().GetResult());
            Check.That("RMD sees All Headquarters option", hqOpts.Any(h => h.IsAll && h.Id == PublicityScope.AllSentinel));
            Check.Equal("RMD sees All + 3 authorized HQs", 4, hqOpts.Count);

            var res = ctrl.Create(new PubUpsertDto
            {
                MaterialTypeId = matGeneralId,
                ProductId = prod1Id,
                Quantity = 25,
                StateId = stateId,
                RegionId = regMaduraiId,
                HeadquarterId = PublicityScope.AllSentinel,
                HeadquarterIds = new List<int> { hqVnrId, hqTheniId, hqKovilId },
                Remarks = "All 3 HQs in 1 request",
                Submit = true
            }).GetAwaiter().GetResult();
            Check.That("RMD All HQ create succeeds", res is OkObjectResult);

            var allReqs = db.PublicityRequests.AsNoTracking().OrderBy(r => r.Id).ToList();
            Check.Equal("RMD All HQ creates exactly 1 additional request (total 2)", 2, allReqs.Count);
            var multiReq = allReqs[1];
            allHqReqId = multiReq.Id;
            Check.Equal("Quantity stored once without multiplication", 25, multiReq.Quantity);
            var locs = db.PublicityRequestLocations.AsNoTracking().Where(l => l.RequestId == allHqReqId).Select(l => l.HeadquarterId).ToList();
            Check.Equal("3 PublicityRequestLocations saved", 3, locs.Count);
            Check.That("Contains Virudhunagar, Theni, Kovilpatti",
                locs.Contains(hqVnrId) && locs.Contains(hqTheniId) && locs.Contains(hqKovilId));
        }

        // 4. MDO selects All Headquarters -> 1 request, 1 location (their assigned HQ)
        using (var db = NewDb(cs))
        {
            var ctrl = NewController(db, mdoUserId, AppRole.MDO, stateId, regMaduraiId, hqTheniId, null, "MDO User");
            var hqOpts = OkValue<List<PubRequestLocationOption>>(ctrl.RequestHeadquarters(regMaduraiId).GetAwaiter().GetResult());
            Check.That("MDO sees All Headquarters option", hqOpts.Any(h => h.IsAll));
            var res = ctrl.Create(new PubUpsertDto
            {
                MaterialTypeId = matGeneralId,
                ProductId = prod1Id,
                Quantity = 5,
                StateId = stateId,
                RegionId = regMaduraiId,
                HeadquarterId = PublicityScope.AllSentinel,
                HeadquarterIds = new List<int> { hqTheniId },
                Submit = true
            }).GetAwaiter().GetResult();
            Check.That("MDO All HQ create succeeds", res is OkObjectResult);
            var newest = db.PublicityRequests.AsNoTracking().OrderByDescending(r => r.Id).First();
            Check.Equal("MDO All HQ stores 1 location", 1, db.PublicityRequestLocations.Count(l => l.RequestId == newest.Id));
        }

        // 5. Excel Import + Specific Product + All Headquarters -> 1 request, items once, 3 locations
        int bulkAllHqId;
        using (var db = NewDb(cs))
        {
            var ctrl = NewController(db, rmdUserId, AppRole.RMD, stateId, regMaduraiId, hqVnrId, new[] { hqVnrId, hqTheniId, hqKovilId }, "RMDOTN");
            using var ms = new MemoryStream();
            using (var wb = new XLWorkbook())
            {
                var ws = wb.Worksheets.Add("Items");
                ws.Cell(1, 1).Value = "Product";
                ws.Cell(1, 2).Value = "Quantity";
                ws.Cell(2, 1).Value = "Technical Grade Urea";
                ws.Cell(2, 2).Value = 12;
                ws.Cell(3, 1).Value = "DAP Gold";
                ws.Cell(3, 2).Value = 8;
                wb.SaveAs(ms);
            }
            ms.Position = 0;
            IFormFile excelFile = new FormFile(ms, 0, ms.Length, "file", "test.xlsx");
            var imported = OkValue<List<PubBulkImportRowDto>>(ctrl.ImportExcel(excelFile).GetAwaiter().GetResult());
            Check.Equal("Excel imported 2 rows", 2, imported.Count);
            Check.Equal("Excel row 1 matched Product 1", prod1Id, imported[0].ProductId);
            Check.Equal("Excel row 2 matched Product 2", prod2Id, imported[1].ProductId);

            var bulkRes = OkValue<PubBulkCreatedDto>(ctrl.CreateBulk(new PubBulkUpsertDto
            {
                MaterialTypeId = matSpecificId,
                StateId = stateId,
                RegionId = regMaduraiId,
                HeadquarterId = PublicityScope.AllSentinel,
                HeadquarterIds = new List<int> { hqVnrId, hqTheniId, hqKovilId },
                Submit = true,
                Items = imported.Select(r => new PubBulkItemDto { ProductId = r.ProductId, Quantity = r.Quantity }).ToList()
            }).GetAwaiter().GetResult());

            bulkAllHqId = bulkRes.Id;
            Check.Equal("Specific Product + All HQ total qty = 20 (12 + 8)", 20, bulkRes.TotalQuantity);
            Check.Equal("Specific Product + All HQ has 2 items", 2, bulkRes.Items.Count);
            Check.Equal("Specific Product + All HQ has 3 locations", 3,
                db.PublicityRequestLocations.Count(l => l.RequestId == bulkAllHqId));
        }

        // 6. Detail & List & HQ Filter & RM Review
        using (var db = NewDb(cs))
        {
            var rmdCtrl = NewController(db, rmdUserId, AppRole.RMD, stateId, regMaduraiId, hqVnrId, new[] { hqVnrId, hqTheniId, hqKovilId }, "RMDOTN");
            var detail = OkValue<PubDetailDto>(rmdCtrl.Get(allHqReqId).GetAwaiter().GetResult());
            Check.Equal("Detail returns 3 Locations", 3, detail.Locations.Count);
            Check.That("Detail Hq string includes all 3 HQs",
                detail.Hq.Contains("Virudhunagar") && detail.Hq.Contains("Theni") && detail.Hq.Contains("Kovilpatti"));

            // Filter by Kovilpatti (not the representative HQ) -> still finds allHqReqId!
            var filtered = OkValue<PubPageDto>(rmdCtrl.List(null, null, null, null, null, null, null, null, hqKovilId, null).GetAwaiter().GetResult());
            Check.That("Filtering by secondary HQ Kovilpatti finds multi-location request",
                filtered.Items.Any(x => x.Id == allHqReqId) && filtered.Items.Any(x => x.Id == bulkAllHqId));
            Check.Equal("Multi-location request appears once in List", 1, filtered.Items.Count(x => x.Id == allHqReqId));

            // RM Review: RM approves the 1 multi-location request once -> moves to SmdReview
            var rmCtrl = NewController(db, rmUserId, AppRole.RM, stateId, regMaduraiId, hqVnrId, null, "RM Madurai");
            var revRes = rmCtrl.Review(allHqReqId, new PubReviewDto { Action = "Approve", Remarks = "Approved by RM" }).GetAwaiter().GetResult();
            Check.That("RM approves multi-location request", revRes is OkObjectResult);
            var updated = db.PublicityRequests.AsNoTracking().First(r => r.Id == allHqReqId);
            Check.Equal("Stage moved to SmdReview", PublicityStage.SmdReview, updated.Stage);
        }

        // 7. Unauthorized HQ rejected
        using (var db = NewDb(cs))
        {
            var rmdCtrl = NewController(db, rmdUserId, AppRole.RMD, stateId, regMaduraiId, hqVnrId, new[] { hqVnrId, hqTheniId, hqKovilId }, "RMDOTN");
            var unauthRes = rmdCtrl.Create(new PubUpsertDto
            {
                MaterialTypeId = matGeneralId,
                ProductId = prod1Id,
                Quantity = 5,
                StateId = stateId,
                RegionId = regMaduraiId,
                HeadquarterId = PublicityScope.AllSentinel,
                HeadquarterIds = new List<int> { hqVnrId, hqTrichyId },
                Submit = true
            }).GetAwaiter().GetResult();
            Check.That("Unauthorized HQ in HeadquarterIds returns Forbid", unauthRes is ForbidResult);
        }

        // 8. Draft + Update with HeadquarterIds + Submit
        using (var db = NewDb(cs))
        {
            var rmdCtrl = NewController(db, rmdUserId, AppRole.RMD, stateId, regMaduraiId, hqVnrId, new[] { hqVnrId, hqTheniId, hqKovilId }, "RMDOTN");
            var draftRes = rmdCtrl.Create(new PubUpsertDto
            {
                MaterialTypeId = matGeneralId,
                ProductId = prod1Id,
                Quantity = 15,
                StateId = stateId,
                RegionId = regMaduraiId,
                HeadquarterId = PublicityScope.AllSentinel,
                HeadquarterIds = new List<int> { hqVnrId, hqTheniId },
                Submit = false
            }).GetAwaiter().GetResult();
            Check.That("Draft multi-location create succeeds", draftRes is OkObjectResult);
            var draftId = db.PublicityRequests.AsNoTracking().OrderByDescending(r => r.Id).First().Id;

            var updRes = rmdCtrl.Update(draftId, new PubUpsertDto
            {
                MaterialTypeId = matGeneralId,
                ProductId = prod1Id,
                Quantity = 18,
                StateId = stateId,
                RegionId = regMaduraiId,
                HeadquarterId = PublicityScope.AllSentinel,
                HeadquarterIds = new List<int> { hqVnrId, hqTheniId, hqKovilId },
                Submit = true
            }).GetAwaiter().GetResult();
            Check.That("Update + Submit multi-location Draft succeeds", updRes is OkObjectResult);
            var afterUpd = db.PublicityRequests.AsNoTracking().First(r => r.Id == draftId);
            Check.Equal("Draft moved to RmReview", PublicityStage.RmReview, afterUpd.Stage);
            Check.Equal("Locations updated to 3", 3, db.PublicityRequestLocations.Count(l => l.RequestId == draftId));
        }

        // 9. SMM All Regions -> 1 request spanning Madurai + Trichy, skips to AdminMdCsReview
        using (var db = NewDb(cs))
        {
            var smmCtrl = NewController(db, smmUserId, AppRole.SMM, stateId, regMaduraiId, hqVnrId, null, "SMM TN");
            var regions = OkValue<List<PubRequestLocationOption>>(smmCtrl.RequestRegions().GetAwaiter().GetResult());
            Check.That("SMM sees All Regions option", regions.Any(r => r.IsAll && r.Id == PublicityScope.AllSentinel));
            var hqs = OkValue<List<PubRequestLocationOption>>(smmCtrl.RequestHeadquarters(PublicityScope.AllSentinel).GetAwaiter().GetResult());
            Check.Equal("SMM All Regions sees All + 4 HQs", 5, hqs.Count);

            var res = smmCtrl.Create(new PubUpsertDto
            {
                MaterialTypeId = matGeneralId,
                ProductId = prod1Id,
                Quantity = 40,
                StateId = stateId,
                RegionId = PublicityScope.AllSentinel,
                HeadquarterId = PublicityScope.AllSentinel,
                HeadquarterIds = new List<int> { hqVnrId, hqTheniId, hqKovilId, hqTrichyId },
                Submit = true
            }).GetAwaiter().GetResult();
            Check.That("SMM All Regions create succeeds", res is OkObjectResult);
            var smmReq = db.PublicityRequests.AsNoTracking().OrderByDescending(r => r.Id).First();
            Check.Equal("SMM skips to AdminMdCsReview", PublicityStage.AdminMdCsReview, smmReq.Stage);
            Check.Equal("SMM All Regions has 4 locations", 4, db.PublicityRequestLocations.Count(l => l.RequestId == smmReq.Id));
        }
    }
}
