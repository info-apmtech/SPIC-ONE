using System.Security.Claims;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Spic.Infrastructure.Data;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;
using SpicAPI.Controllers;
using static SPIC.Core.Entities.EmployeeRegistration;

namespace SPIC.RegressionHarness;

/// <summary>
/// Focused tests for:
/// 1. Note Approval Document visibility &amp; backend download authorization (ADMIN-MD CS &amp; DGM-MD CS only).
/// 2. Conditional Damaged Condition proof upload on Acknowledgement (Submit vs Draft, Good vs Damaged).
/// </summary>
internal static class PublicityTrackingSecurityTests
{
    private sealed class StubEnv : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "SpicAPI";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = Path.GetTempPath();
        public string EnvironmentName { get; set; } = "Testing";
        public string ContentRootPath { get; set; } = Path.Combine(Path.GetTempPath(), "spic_pub_sec_test");
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    public static void Run()
    {
        Console.WriteLine("Publicity tracking security & damage proof");
        RunApiTests();
        RunSmdSmmLocationTests();
        RunUiSourceChecks();
    }

    private static AppDbContext NewInMemoryDb(string name)
    {
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(name)
            .Options;
        return new AppDbContext(opts);
    }

    private static PublicityController NewController(AppDbContext db, IWebHostEnvironment env, string userId, AppRole role,
        int stateId, int regionId, int hqId, string name)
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
        return new PublicityController(db, env)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth")) }
            }
        };
    }

    private static void RunApiTests()
    {
        var env = new StubEnv();
        var pubDir = Path.Combine(env.ContentRootPath, "Uploads", "Publicity");
        Directory.CreateDirectory(pubDir);
        var notePath = Path.Combine(pubDir, "note-approval.pdf");
        var dispPath = Path.Combine(pubDir, "dispatch-doc.pdf");
        File.WriteAllBytes(notePath, new byte[] { 0x25, 0x50, 0x44, 0x46 });
        File.WriteAllBytes(dispPath, new byte[] { 0x25, 0x50, 0x44, 0x46 });

        var dbName = $"PubSec_{Guid.NewGuid():N}";
        int reqId, dispatchId;

        using (var db = NewInMemoryDb(dbName))
        {
            var desigAdminMd = new Designation { Id = 1, Name = "ADMIN MD CS", IsActive = true, UpdatedBy = "test" };
            var desigDgmMd = new Designation { Id = 2, Name = "DGM MD CS", IsActive = true, UpdatedBy = "test" };
            var desigOther = new Designation { Id = 3, Name = "FINANCE", IsActive = true, UpdatedBy = "test" };
            db.Designations.AddRange(desigAdminMd, desigDgmMd, desigOther);

            db.Users.AddRange(
                new UserInfo { Id = "u-adminmd", UserName = "adminmd", Name = "Admin MD CS", Role = AppRole.CommonRole, DesignationId = 1, IsActive = true, Password = "t", UpdatedBy = "t" },
                new UserInfo { Id = "u-dgmmd", UserName = "dgmmd", Name = "DGM MD CS", Role = AppRole.CommonRole, DesignationId = 2, IsActive = true, Password = "t", UpdatedBy = "t" },
                new UserInfo { Id = "u-other", UserName = "other", Name = "Other Common", Role = AppRole.CommonRole, DesignationId = 3, IsActive = true, Password = "t", UpdatedBy = "t" },
                new UserInfo { Id = "u-rm", UserName = "rm", Name = "RM User", Role = AppRole.RM, IsActive = true, Password = "t", UpdatedBy = "t" },
                new UserInfo { Id = "u-rmd", UserName = "rmd", Name = "RMD User", Role = AppRole.RMD, IsActive = true, Password = "t", UpdatedBy = "t" }
            );

            var state = new State { Id = 26, StateName = "Tamil Nadu", StateCode = "TN", ZoneId = 1, IsActive = true, UpdatedBy = "t" };
            var region = new Region { Id = 29, RegionName = "Madurai", StateId = 26, IsActive = true, UpdatedBy = "t" };
            var hq = new Headquarter { Id = 93, HeadquarterName = "Virudhunagar", RegionId = 29, IsActive = true, UpdatedBy = "t" };
            db.States.Add(state);
            db.Regions.Add(region);
            db.Headquarters.Add(hq);

            var mat = new PublicityMaterialType { Id = 1, Name = "Banner", Category = PublicityMaterialCategory.General, IsActive = true };
            var prod = new Product { Id = 1, Name = "Urea", CategoryId = 1, IsActive = true, UpdatedBy = "t" };
            db.PublicityMaterialTypes.Add(mat);
            db.Products.Add(prod);

            var req = new PublicityRequest
            {
                Id = 10,
                IndentNo = "IND-2026-9001",
                MaterialTypeId = 1,
                ProductId = 1,
                Quantity = 10,
                OriginalQuantity = 10,
                StateId = 26,
                RegionId = 29,
                HeadquarterId = 93,
                CreatedByUserId = "u-rmd",
                CreatedByName = "RMD User",
                RequestedByUserId = "u-rmd",
                RequestedByName = "RMD User",
                Stage = PublicityStage.Acknowledgement,
                Status = PublicityStatus.AcknowledgementPending
            };
            db.PublicityRequests.Add(req);

            var disp = new PublicityDispatch
            {
                Id = 20,
                RequestId = 10,
                DispatchNo = "DSP-2026-9001",
                Kind = PublicityDispatchKind.Original,
                Quantity = 10,
                Status = PublicityDispatchStatus.Delivered,
                ResponsibleUserId = "u-rmd",
                ResponsibleName = "RMD User",
                CreatedByUserId = "u-adminmd",
                CreatedByName = "Admin MD CS"
            };
            db.PublicityDispatches.Add(disp);

            db.PublicityFiles.AddRange(
                new PublicityFile
                {
                    Id = 101,
                    RequestId = 10,
                    DispatchId = 20,
                    Kind = PublicityFileKind.NoteApproval,
                    FileName = "note-approval.pdf",
                    Path = "Publicity/note-approval.pdf",
                    UploadedByName = "Admin MD CS"
                },
                new PublicityFile
                {
                    Id = 102,
                    RequestId = 10,
                    DispatchId = 20,
                    Kind = PublicityFileKind.DispatchDocument,
                    FileName = "dispatch-doc.pdf",
                    Path = "Publicity/dispatch-doc.pdf",
                    UploadedByName = "Admin MD CS"
                }
            );
            db.SaveChanges();
            reqId = req.Id;
            dispatchId = disp.Id;
        }

        // 1. ADMIN-MD CS sees Note Approval Document & can download
        using (var db = NewInMemoryDb(dbName))
        {
            var ctrl = NewController(db, env, "u-adminmd", AppRole.CommonRole, 26, 29, 93, "Admin MD CS");
            var detail = ((OkObjectResult)ctrl.Get(reqId).GetAwaiter().GetResult()).Value as PubDetailDto;
            Check.That("ADMIN-MD CS sees NoteApproval in Detail Files", detail!.Files.Any(f => f.Kind == PublicityFileKind.NoteApproval));
            Check.That("ADMIN-MD CS sees NoteApproval in Dispatch Files", detail.Dispatches[0].Files.Any(f => f.Kind == PublicityFileKind.NoteApproval));
            var dl = ctrl.ViewFile("Publicity/note-approval.pdf", true).GetAwaiter().GetResult();
            Check.That("ADMIN-MD CS can download NoteApproval", dl is PhysicalFileResult);
        }

        // 2. DGM-MD CS sees Note Approval Document & can download
        using (var db = NewInMemoryDb(dbName))
        {
            var ctrl = NewController(db, env, "u-dgmmd", AppRole.CommonRole, 26, 29, 93, "DGM MD CS");
            var detail = ((OkObjectResult)ctrl.Get(reqId).GetAwaiter().GetResult()).Value as PubDetailDto;
            Check.That("DGM-MD CS sees NoteApproval in Detail Files", detail!.Files.Any(f => f.Kind == PublicityFileKind.NoteApproval));
            var dl = ctrl.ViewFile("Publicity/note-approval.pdf", false).GetAwaiter().GetResult();
            Check.That("DGM-MD CS can view NoteApproval", dl is PhysicalFileResult);
        }

        // 3. RM, RMD, and other CommonRole cannot see NoteApproval or download it, but still see DispatchDocument
        foreach (var (uid, role, label) in new[]
        {
            ("u-rm", AppRole.RM, "RM"),
            ("u-rmd", AppRole.RMD, "RMD"),
            ("u-other", AppRole.CommonRole, "Other CommonRole")
        })
        {
            using var db = NewInMemoryDb(dbName);
            var ctrl = NewController(db, env, uid, role, 26, 29, 93, label);
            var detail = ((OkObjectResult)ctrl.Get(reqId).GetAwaiter().GetResult()).Value as PubDetailDto;
            Check.That($"{label} cannot see NoteApproval in Detail Files", detail!.Files.All(f => f.Kind != PublicityFileKind.NoteApproval));
            Check.That($"{label} cannot see NoteApproval in Dispatch Files", detail.Dispatches[0].Files.All(f => f.Kind != PublicityFileKind.NoteApproval));
            Check.That($"{label} still sees DispatchDocument", detail.Dispatches[0].Files.Any(f => f.Kind == PublicityFileKind.DispatchDocument));
            var dlNote = ctrl.ViewFile("Publicity/note-approval.pdf", true).GetAwaiter().GetResult();
            Check.That($"{label} direct NoteApproval download is Forbidden", dlNote is ForbidResult);
            var dlDisp = ctrl.ViewFile("Publicity/dispatch-doc.pdf", true).GetAwaiter().GetResult();
            Check.That($"{label} DispatchDocument download still allowed", dlDisp is PhysicalFileResult);
        }

        // 4. Damaged Condition without image rejected on Submit; Draft allowed without image
        using (var db = NewInMemoryDb(dbName))
        {
            var ctrl = NewController(db, env, "u-rmd", AppRole.RMD, 26, 29, 93, "RMD User");
            var draftRes = ctrl.Acknowledge(dispatchId, new PubAckUpsertDto
            {
                ReceivedQty = 10,
                IsDamaged = true,
                DamagedQty = 2,
                Submit = false
            }).GetAwaiter().GetResult();
            Check.That("Save Draft in Damaged Condition succeeds without image", draftRes is OkObjectResult);

            var badSubmit = ctrl.Acknowledge(dispatchId, new PubAckUpsertDto
            {
                ReceivedQty = 10,
                IsDamaged = true,
                DamagedQty = 2,
                Submit = true
            }).GetAwaiter().GetResult();
            Check.That("Submit Damaged Condition without image returns BadRequest", badSubmit is BadRequestObjectResult);

            // Attach a PDF only (not an image) -> still rejected
            db.PublicityFiles.Add(new PublicityFile
            {
                Id = 103,
                RequestId = reqId,
                DispatchId = dispatchId,
                Kind = PublicityFileKind.AckPhoto,
                FileName = "damage-note.pdf",
                Path = "Publicity/damage-note.pdf",
                UploadedByName = "RMD User"
            });
            db.SaveChanges();
            var pdfOnlySubmit = ctrl.Acknowledge(dispatchId, new PubAckUpsertDto
            {
                ReceivedQty = 10,
                IsDamaged = true,
                DamagedQty = 2,
                Submit = true
            }).GetAwaiter().GetResult();
            Check.That("Submit Damaged Condition with PDF only (no image) returns BadRequest", pdfOnlySubmit is BadRequestObjectResult);

            // Good Condition submits without image
            var goodSubmit = ctrl.Acknowledge(dispatchId, new PubAckUpsertDto
            {
                ReceivedQty = 10,
                IsDamaged = false,
                DamagedQty = 0,
                Submit = true
            }).GetAwaiter().GetResult();
            Check.That("Submit Good Condition succeeds without image", goodSubmit is OkObjectResult);
        }

        // 5. Damaged Condition WITH image submits successfully
        var dbName2 = $"PubSecImg_{Guid.NewGuid():N}";
        using (var db = NewInMemoryDb(dbName2))
        {
            db.Users.Add(new UserInfo { Id = "u-rmd", UserName = "rmd", Name = "RMD User", Role = AppRole.RMD, IsActive = true, Password = "t", UpdatedBy = "t" });
            db.PublicityMaterialTypes.Add(new PublicityMaterialType { Id = 1, Name = "Banner", Category = PublicityMaterialCategory.General, IsActive = true });
            db.Products.Add(new Product { Id = 1, Name = "Urea", CategoryId = 1, IsActive = true, UpdatedBy = "t" });
            db.PublicityRequests.Add(new PublicityRequest
            {
                Id = 11, IndentNo = "IND-2026-9002", MaterialTypeId = 1, ProductId = 1, Quantity = 10, OriginalQuantity = 10,
                StateId = 26, RegionId = 29, HeadquarterId = 93, CreatedByUserId = "u-rmd", CreatedByName = "RMD User",
                Stage = PublicityStage.Acknowledgement, Status = PublicityStatus.AcknowledgementPending
            });
            db.PublicityDispatches.Add(new PublicityDispatch
            {
                Id = 21, RequestId = 11, DispatchNo = "DSP-2026-9002", Kind = PublicityDispatchKind.Original,
                Quantity = 10, Status = PublicityDispatchStatus.Delivered, ResponsibleUserId = "u-rmd", CreatedByUserId = "u-adminmd"
            });
            db.PublicityFiles.Add(new PublicityFile
            {
                Id = 104, RequestId = 11, DispatchId = 21, Kind = PublicityFileKind.AckPhoto,
                FileName = "broken-box.jpg", Path = "Publicity/broken-box.jpg", UploadedByName = "RMD User"
            });
            db.SaveChanges();

            var ctrl = NewController(db, env, "u-rmd", AppRole.RMD, 26, 29, 93, "RMD User");
            var res = ctrl.Acknowledge(21, new PubAckUpsertDto
            {
                ReceivedQty = 10,
                IsDamaged = true,
                DamagedQty = 2,
                Submit = true
            }).GetAwaiter().GetResult();
            Check.That("Submit Damaged Condition with valid image succeeds", res is OkObjectResult);
        }

        try { Directory.Delete(env.ContentRootPath, true); } catch { }
    }

    private static void RunSmdSmmLocationTests()
    {
        var env = new StubEnv();
        var dbName = $"PubSmdSmm_{Guid.NewGuid():N}";
        using (var db = NewInMemoryDb(dbName))
        {
            db.States.AddRange(
                new State { Id = 26, StateName = "Tamil Nadu", StateCode = "TN", ZoneId = 1, IsActive = true, UpdatedBy = "t" },
                new State { Id = 27, StateName = "Karnataka", StateCode = "KA", ZoneId = 1, IsActive = true, UpdatedBy = "t" }
            );
            db.Regions.AddRange(
                new Region { Id = 29, RegionName = "Madurai", StateId = 26, IsActive = true, UpdatedBy = "t" },
                new Region { Id = 30, RegionName = "Trichy", StateId = 26, IsActive = true, UpdatedBy = "t" },
                new Region { Id = 31, RegionName = "Bengaluru", StateId = 27, IsActive = true, UpdatedBy = "t" }
            );
            db.Headquarters.AddRange(
                new Headquarter { Id = 93, HeadquarterName = "Virudhunagar", RegionId = 29, IsActive = true, UpdatedBy = "t" },
                new Headquarter { Id = 95, HeadquarterName = "Theni", RegionId = 29, IsActive = true, UpdatedBy = "t" },
                new Headquarter { Id = 96, HeadquarterName = "Trichy HQ", RegionId = 30, IsActive = true, UpdatedBy = "t" },
                new Headquarter { Id = 97, HeadquarterName = "Bengaluru HQ", RegionId = 31, IsActive = true, UpdatedBy = "t" }
            );
            db.SaveChanges();
        }

        foreach (var (role, label) in new[] { (AppRole.SMD, "SMD"), (AppRole.SMM, "SMM") })
        {
            using var db = NewInMemoryDb(dbName);
            var ctrl = NewController(db, env, $"u-{label}", role, 26, 0, 0, label);
            var states = ((OkObjectResult)ctrl.RequestStates().GetAwaiter().GetResult()).Value as List<PubRequestLocationOption>;
            Check.That($"{label} RequestStates returns assigned state only", states!.Count == 1 && states[0].Id == 26);

            var regions = ((OkObjectResult)ctrl.RequestRegions().GetAwaiter().GetResult()).Value as List<PubRequestLocationOption>;
            Check.That($"{label} RequestRegions includes All Regions + TN regions only",
                regions!.Count == 3 && regions[0].IsAll && regions.Any(r => r.Id == 29) && regions.Any(r => r.Id == 30) && regions.All(r => r.Id != 31));

            var allHqs = ((OkObjectResult)ctrl.RequestHeadquarters(PublicityScope.AllSentinel).GetAwaiter().GetResult()).Value as List<PubRequestLocationOption>;
            Check.That($"{label} RequestHeadquarters(All) includes All Headquarters + all TN HQs",
                allHqs!.Count == 4 && allHqs[0].IsAll && allHqs.All(h => h.Id != 97));

            var maduraiHqs = ((OkObjectResult)ctrl.RequestHeadquarters(29).GetAwaiter().GetResult()).Value as List<PubRequestLocationOption>;
            Check.That($"{label} RequestHeadquarters(29) filters to Madurai HQs only",
                maduraiHqs!.Count == 3 && maduraiHqs[0].IsAll && maduraiHqs.Any(h => h.Id == 93) && maduraiHqs.Any(h => h.Id == 95) && maduraiHqs.All(h => h.Id != 96));
        }
    }

    private static void RunUiSourceChecks()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var detailsPath = Path.Combine(root, "SPIC.MauiBlazorApp", "SPIC.MauiBlazorApp.Shared", "Pages", "Publicity", "PublicityDetails.razor");
        var cardPath = Path.Combine(root, "SPIC.MauiBlazorApp", "SPIC.MauiBlazorApp.Shared", "Components", "Publicity", "PubDispatchCard.razor");
        var formPath = Path.Combine(root, "SPIC.MauiBlazorApp", "SPIC.MauiBlazorApp.Shared", "Pages", "Publicity", "PublicityForm.razor");

        var details = File.ReadAllText(detailsPath);
        var card = File.ReadAllText(cardPath);
        var form = File.ReadAllText(formPath);

        Check.That("PublicityDetails hides single-item upload behind @if (_ack.IsDamaged)", details.Contains("@if (_ack.IsDamaged)"));
        Check.That("PublicityDetails clears _ackFiles on OnGoodConditionSelected", details.Contains("OnGoodConditionSelected") && details.Contains("_ackFiles.Clear()"));
        Check.That("PublicityDetails validates damage image on submit", details.Contains("HasSingleItemDamageImage()"));
        Check.That("PublicityDetails hides multi-item Upload Proof behind @if (item.IsDamaged)", details.Contains("@if (item.IsDamaged)"));
        Check.That("PubDispatchCard restricts NoteApproval to IsAdminMdCs || IsDgmMdCs", card.Contains("Api.IsAdminMdCs || Api.IsDgmMdCs"));
        Check.That("PublicityForm removes pub-req from State/Region/HQ labels",
            !form.Contains("pub-req\" for=\"pr-state\"") && !form.Contains("pub-req\" for=\"pr-region\"") && !form.Contains("pub-req\" for=\"pr-hq\"") &&
            !form.Contains("pub-req\" for=\"prb-state\"") && !form.Contains("pub-req\" for=\"prb-region\"") && !form.Contains("pub-req\" for=\"prb-hq\""));
        Check.That("PublicityForm keeps pub-req on Material/Product/Quantity/RequestedBy",
            form.Contains("pub-req\" for=\"pr-qty\"") && form.Contains("pub-req\" for=\"prb-by\""));
        Check.That("PublicityForm defaults SMD/SMM to AllScopeSentinel and loads HQs for RegionId != 0",
            form.Contains("Api.Role is AppRole.SMD or AppRole.SMM") && form.Contains("_dto.RegionId != 0 ? await Api.RequestHeadquartersAsync(_dto.RegionId)"));
    }
}
