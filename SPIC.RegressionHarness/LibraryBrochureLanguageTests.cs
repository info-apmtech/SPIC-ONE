using System.Security.Claims;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;
using Spic.Infrastructure.Data;
using SpicAPI.Controllers;

namespace SPIC.RegressionHarness;

/// <summary>
/// Brochure languages (V47): the language master and one PDF per brochure per language, through
/// the real LibraryController actions on an InMemory database with a temp Uploads folder.
/// </summary>
internal static class LibraryBrochureLanguageTests
{
	private const int En = 1, Hi = 2, Ta = 3;

	public static void Run()
	{
		Console.WriteLine("Library brochure languages (V47)");
		SeededLanguages();
		CreateLanguage();
		FirstVersionIsDefault();
		MakeDefaultMovesMirror();
		RemoveDefaultRefused();
		RemoveLastClearsMirror();
		ReplaceDeletesOldFile();
		LegacyShownAsDefaultVersion();
		LegacyMaterializedOnFirstUpload();
		OldDocumentEndpointUpdatesDefaultRow();
		NonPdfRejected();
		DraftStaging();
	}

	/// <summary>The form's staging rules (ContentDraft): first PDF default, default not removable while others remain.</summary>
	private static void DraftStaging()
	{
		var draft = new SPIC.MauiBlazorApp.Shared.Services.ContentDraft();
		var ta = new LibraryLanguageDto { Id = Ta, Code = "ta", Name = "Tamil" };
		var hi = new LibraryLanguageDto { Id = Hi, Code = "hi", Name = "Hindi" };

		draft.StagePdf(ta, "ta.pdf", new byte[] { 1 });
		draft.StagePdf(hi, "hi.pdf", new byte[] { 2, 2 });
		Check.That("DraftStaging: first staged is default", draft.PdfVersions is [{ LanguageId: Ta, IsDefault: true }, { LanguageId: Hi, IsDefault: false, Size: 2 }]);
		Check.That("DraftStaging: default not removable while others remain", !draft.RemovePdf(Ta) && draft.PdfVersions.Count == 2);

		draft.MakePdfDefault(Hi);
		Check.That("DraftStaging: unsaved removal leaves no delete call", draft.RemovePdf(Ta) && draft.RemovedPdfLanguageIds.Count == 0);

		draft.LoadPdfVersions(new[]
		{
			new LibraryDocumentVersionDto { LanguageId = En, LanguageCode = "en", LanguageName = "English", FileName = "old.pdf", IsDefault = true, IsLegacy = true },
			new LibraryDocumentVersionDto { LanguageId = Ta, LanguageCode = "ta", LanguageName = "Tamil", FileName = "ta.pdf" }
		});
		Check.That("DraftStaging: loaded versions have no changes", !draft.HasPdfChanges && draft.SavedDefaultLanguageId == En);
		Check.That("DraftStaging: saved removal queues a delete", draft.RemovePdf(Ta) && draft.RemovedPdfLanguageIds is [Ta] && draft.HasPdfChanges);
	}

	private static void SeededLanguages()
	{
		using var db = NewDb();
		var list = OkValue<List<LibraryLanguageDto>>(Library(db, Root(), "Admin").GetLanguages(false).Result);
		Check.Equal("SeededLanguages: 8 languages", 8, list?.Count ?? 0);
		Check.Equal("SeededLanguages: order", "en,hi,ta,te,ml,kn,mr,bn", string.Join(",", list?.Select(l => l.Code) ?? Array.Empty<string>()));
		Check.Equal("SeededLanguages: only English default", "en", string.Join(",", list?.Where(l => l.IsDefault).Select(l => l.Code) ?? Array.Empty<string>()));
	}

	private static void CreateLanguage()
	{
		using var db = NewDb();
		var admin = Library(db, Root(), "Admin");

		var created = OkValue<LibraryLanguageDto>(admin.CreateLanguage(new LibraryLanguageCreateDto { Name = " Odia ", Code = "OR" }).Result);
		Check.That("CreateLanguage: admin adds Odia", created is { Name: "Odia", Code: "or", SortOrder: 9, IsDefault: false });

		Check.That("CreateLanguage: duplicate code 409",
			admin.CreateLanguage(new LibraryLanguageCreateDto { Name = "Oriya", Code = "or" }).Result is ConflictObjectResult);
		Check.That("CreateLanguage: duplicate name other case 409",
			admin.CreateLanguage(new LibraryLanguageCreateDto { Name = "tamil", Code = "tam" }).Result is ConflictObjectResult);
		Check.That("CreateLanguage: bad code 400",
			admin.CreateLanguage(new LibraryLanguageCreateDto { Name = "Urdu", Code = "o r" }).Result is BadRequestObjectResult);
		Check.That("CreateLanguage: empty name 400",
			admin.CreateLanguage(new LibraryLanguageCreateDto { Name = " ", Code = "ur" }).Result is BadRequestObjectResult);
		Check.That("CreateLanguage: staff without the page 403",
			Library(db, Root(), "Staff").CreateLanguage(new LibraryLanguageCreateDto { Name = "Urdu", Code = "ur" }).Result is ObjectResult { StatusCode: 403 });
	}

	private static void FirstVersionIsDefault()
	{
		using var db = NewDb();
		var root = Root();
		var id = Brochure(db);
		var lib = Library(db, root, "Admin");

		var versions = OkValue<List<LibraryDocumentVersionDto>>(lib.UploadDocumentVersion(id, Ta, Pdf("ta.pdf")).Result);
		var content = db.LibraryContents.AsNoTracking().Single(c => c.Id == id);
		Check.That("FirstVersionIsDefault: Tamil is default", versions is [{ LanguageCode: "ta", IsDefault: true }]);
		Check.That("FirstVersionIsDefault: mirror = Tamil", content.DocumentPath == versions?[0].Path && content.DocumentName == "ta.pdf" && content.DocumentSize == 4);
		Check.That("FirstVersionIsDefault: file on disk", File.Exists(Full(root, versions?[0].Path)));
	}

	private static void MakeDefaultMovesMirror()
	{
		using var db = NewDb();
		var id = Brochure(db);
		var lib = Library(db, Root(), "Admin");
		lib.UploadDocumentVersion(id, Ta, Pdf("ta.pdf")).Wait();
		var afterHi = OkValue<List<LibraryDocumentVersionDto>>(lib.UploadDocumentVersion(id, Hi, Pdf("hi.pdf")).Result);
		Check.That("MakeDefaultMovesMirror: second upload not default", afterHi?.Single(v => v.LanguageId == Hi).IsDefault == false);

		var versions = OkValue<List<LibraryDocumentVersionDto>>(lib.SetDefaultDocument(id, Hi).Result);
		var content = db.LibraryContents.AsNoTracking().Single(c => c.Id == id);
		Check.That("MakeDefaultMovesMirror: Hindi default, listed first", versions is [{ LanguageId: Hi, IsDefault: true }, { LanguageId: Ta, IsDefault: false }]);
		Check.Equal("MakeDefaultMovesMirror: mirror = Hindi", "hi.pdf", content.DocumentName);
	}

	private static void RemoveDefaultRefused()
	{
		using var db = NewDb();
		var id = Brochure(db);
		var lib = Library(db, Root(), "Admin");
		lib.UploadDocumentVersion(id, Ta, Pdf("ta.pdf")).Wait();
		lib.UploadDocumentVersion(id, Hi, Pdf("hi.pdf")).Wait();

		Check.That("RemoveDefaultRefused: 409", lib.DeleteDocumentVersion(id, Ta).Result is ConflictObjectResult);
		var versions = OkValue<List<LibraryDocumentVersionDto>>(lib.DeleteDocumentVersion(id, Hi).Result);
		Check.That("RemoveDefaultRefused: non-default removed", versions is [{ LanguageId: Ta }]);
	}

	private static void RemoveLastClearsMirror()
	{
		using var db = NewDb();
		var root = Root();
		var id = Brochure(db);
		var lib = Library(db, root, "Admin");
		var path = OkValue<List<LibraryDocumentVersionDto>>(lib.UploadDocumentVersion(id, Ta, Pdf("ta.pdf")).Result)![0].Path;

		var versions = OkValue<List<LibraryDocumentVersionDto>>(lib.DeleteDocumentVersion(id, Ta).Result);
		var content = db.LibraryContents.AsNoTracking().Single(c => c.Id == id);
		Check.That("RemoveLastClearsMirror: no versions", versions is { Count: 0 });
		Check.That("RemoveLastClearsMirror: mirror cleared", content.DocumentPath is null && content.DocumentName is null && content.DocumentSize is null);
		Check.That("RemoveLastClearsMirror: file deleted", !File.Exists(Full(root, path)));
	}

	private static void ReplaceDeletesOldFile()
	{
		using var db = NewDb();
		var root = Root();
		var id = Brochure(db);
		var lib = Library(db, root, "Admin");
		var first = OkValue<List<LibraryDocumentVersionDto>>(lib.UploadDocumentVersion(id, Ta, Pdf("ta-v1.pdf")).Result)![0].Path;
		Thread.Sleep(5); // the stored name carries a millisecond stamp
		var second = OkValue<List<LibraryDocumentVersionDto>>(lib.UploadDocumentVersion(id, Ta, Pdf("ta-v2.pdf")).Result)!;

		Check.That("ReplaceDeletesOldFile: one Tamil row", second is [{ LanguageId: Ta, FileName: "ta-v2.pdf", IsDefault: true }]);
		Check.That("ReplaceDeletesOldFile: old file gone", !File.Exists(Full(root, first)) && File.Exists(Full(root, second[0].Path)));
	}

	private static void LegacyShownAsDefaultVersion()
	{
		using var db = NewDb();
		var root = Root();
		var id = Brochure(db, legacyPath: "Library/LEGACY/old.pdf");
		Write(root, "Library/LEGACY/old.pdf");

		var detail = OkValue<LibraryContentDetailDto>(Library(db, root, "Staff").GetDetail(id).Result);
		Check.That("LegacyShownAsDefaultVersion: one legacy English default",
			detail?.Documents is [{ Id: 0, IsLegacy: true, IsDefault: true, LanguageCode: "en", Path: "Library/LEGACY/old.pdf", FileName: "old.pdf" }]);
		Check.Equal("LegacyShownAsDefaultVersion: no rows written", 0, db.LibraryContentDocuments.Count());
	}

	private static void LegacyMaterializedOnFirstUpload()
	{
		using var db = NewDb();
		var root = Root();
		var id = Brochure(db, legacyPath: "Library/LEGACY/old.pdf");
		Write(root, "Library/LEGACY/old.pdf");

		var versions = OkValue<List<LibraryDocumentVersionDto>>(Library(db, root, "Admin").UploadDocumentVersion(id, Ta, Pdf("ta.pdf")).Result);
		var content = db.LibraryContents.AsNoTracking().Single(c => c.Id == id);
		Check.That("LegacyMaterializedOnFirstUpload: English row keeps the old PDF as default",
			versions is [{ LanguageId: En, IsDefault: true, Path: "Library/LEGACY/old.pdf", IsLegacy: false }, { LanguageId: Ta, IsDefault: false }]);
		Check.Equal("LegacyMaterializedOnFirstUpload: mirror unchanged", "Library/LEGACY/old.pdf", content.DocumentPath);
		Check.That("LegacyMaterializedOnFirstUpload: old file kept", File.Exists(Full(root, "Library/LEGACY/old.pdf")));
	}

	private static void OldDocumentEndpointUpdatesDefaultRow()
	{
		using var db = NewDb();
		var root = Root();
		var id = Brochure(db);
		var lib = Library(db, root, "Admin");
		lib.UploadDocumentVersion(id, Ta, Pdf("ta.pdf")).Wait();
		lib.UploadDocumentVersion(id, Hi, Pdf("hi.pdf")).Wait();
		Thread.Sleep(5);

		var file = OkValue<LibraryFileDto>(lib.UploadDocument(id, Pdf("from-old-app.pdf")).Result);
		var row = db.LibraryContentDocuments.AsNoTracking().Single(d => d.ContentId == id && d.IsDefault);
		var content = db.LibraryContents.AsNoTracking().Single(c => c.Id == id);
		Check.That("OldDocumentEndpointUpdatesDefaultRow: default (Tamil) row points at the new file",
			row.LanguageId == Ta && row.FilePath == file?.Path && row.FileName == "from-old-app.pdf");
		Check.That("OldDocumentEndpointUpdatesDefaultRow: mirror = default row", content.DocumentPath == row.FilePath);
		Check.Equal("OldDocumentEndpointUpdatesDefaultRow: still two versions", 2, db.LibraryContentDocuments.Count(d => d.ContentId == id));
	}

	private static void NonPdfRejected()
	{
		using var db = NewDb();
		var id = Brochure(db);
		var lib = Library(db, Root(), "Admin");
		Check.That("NonPdfRejected: .docx 400", lib.UploadDocumentVersion(id, Ta, Pdf("ta.docx")).Result is BadRequestObjectResult);
		Check.That("NonPdfRejected: unknown language 400", lib.UploadDocumentVersion(id, 999, Pdf("x.pdf")).Result is BadRequestObjectResult);
		Check.That("NonPdfRejected: staff 403", Library(db, Root(), "Staff").UploadDocumentVersion(id, Ta, Pdf("x.pdf")).Result is ObjectResult { StatusCode: 403 });

		var longName = new string('a', 300) + ".pdf";
		var versions = OkValue<List<LibraryDocumentVersionDto>>(lib.UploadDocumentVersion(id, Ta, Pdf(longName)).Result);
		Check.That("LongFileName: stored name fits the 260-character column", versions is [{ FileName.Length: <= 260 }] && versions[0].FileName.EndsWith(".pdf"));
	}

	// ------------------------------------------------------------------ helpers

	private static AppDbContext NewDb()
	{
		var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
			.UseInMemoryDatabase(Guid.NewGuid().ToString())
			.ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
			.Options);
		db.Database.EnsureCreated(); // applies the HasData language seed
		return db;
	}

	private static int Brochure(AppDbContext db, string? legacyPath = null)
	{
		var c = new LibraryContent
		{
			Kind = LibraryContentKind.Brochure,
			Status = LibraryContentStatus.Published,
			Title = "Pump series",
			DocumentPath = legacyPath,
			DocumentName = legacyPath is null ? null : Path.GetFileName(legacyPath),
			DocumentSize = legacyPath is null ? null : 3
		};
		db.LibraryContents.Add(c);
		db.SaveChanges();
		db.ChangeTracker.Clear();
		return c.Id;
	}

	private static string Root()
	{
		var root = Path.Combine(Path.GetTempPath(), "spic-libdocs-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(root);
		return root;
	}

	private static string Full(string root, string? rel) =>
		Path.Combine(root, "Uploads", (rel ?? "").Replace('/', Path.DirectorySeparatorChar));

	private static void Write(string root, string rel)
	{
		var full = Full(root, rel);
		Directory.CreateDirectory(Path.GetDirectoryName(full)!);
		File.WriteAllBytes(full, new byte[] { 1, 2, 3 });
	}

	private static IFormFile Pdf(string name)
	{
		var bytes = new byte[] { 0x25, 0x50, 0x44, 0x46 }; // "%PDF"
		return new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", name);
	}

	private static LibraryController Library(AppDbContext db, string root, string role) =>
		new(db, new Env(root), NullLogger<LibraryController>.Instance) { ControllerContext = Ctx(role) };

	private static ControllerContext Ctx(string role)
	{
		var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, "u1"), new(ClaimTypes.Name, "u1"), new(ClaimTypes.Role, role) };
		return new ControllerContext
		{
			HttpContext = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test", ClaimTypes.Name, ClaimTypes.Role))
			}
		};
	}

	private static T? OkValue<T>(IActionResult result) where T : class => (result as OkObjectResult)?.Value as T;

	private sealed class Env : IWebHostEnvironment
	{
		public Env(string root) { ContentRootPath = root; WebRootPath = Path.Combine(root, "wwwroot"); }
		public string ApplicationName { get; set; } = "test";
		public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
		public string ContentRootPath { get; set; }
		public string EnvironmentName { get; set; } = "Test";
		public string WebRootPath { get; set; }
		public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
	}
}
