# Brochure Sub-category and Per-language PDFs Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Brochures get a sub-category and one PDF per language, with languages in a `LibraryLanguages` master that admins can extend.

**Architecture:** Two new tables (`LibraryLanguages`, `LibraryContentDocuments`) behind new actions on a `partial` `LibraryController`. The old `LibraryContent.DocumentPath/Name/Size` stay and always mirror the brochure's default version; a brochure that has only the old fields is returned as a virtual "legacy" version in the default language until a version is uploaded.

**Tech Stack:** ASP.NET Core 8 API, EF Core + Npgsql, Blazor (MAUI hybrid + Web) shared pages, `SPIC.RegressionHarness` (InMemory EF, own `Check` runner).

**Spec:** `docs/superpowers/specs/2026-12-17-brochure-languages-design.md`

## Global Constraints
- Seed languages (Id, Code, Name, SortOrder, IsDefault): 1 en English 1 true, 2 hi Hindi 2, 3 ta Tamil 3, 4 te Telugu 4, 5 ml Malayalam 5, 6 kn Kannada 6, 7 mr Marathi 7, 8 bn Bengali 8.
- Language code: 2–10 chars, `[a-z0-9-]`, stored lower case, unique; name 1–60 chars, unique ignoring case.
- PDF only, 25 MB (`MaxDocumentBytes`), stored under `Uploads/Library/{id}/doc_{code}_{yyyyMMddHHmmssfff}.pdf`.
- Writes use `CanManageAsync()`; reads follow the content's status rule.
- Migration name `V47_LibraryBrochureLanguages`, additive only; dry-run on local `spicone_dev` before prod.

## Review Focus
1. Existing brochure (old `DocumentPath` only) opens in the form and on the page with its PDF as English (default) — test `LegacyShownAsDefaultVersion`.
2. Uploading a second language to a legacy brochure keeps the legacy PDF as the English row — test `LegacyMaterializedOnFirstUpload`.
3. Old app versions posting to `POST {id}/document` on a brochure with versions keep the mirror and the default row in step — test `OldDocumentEndpointUpdatesDefaultRow`.
4. Removing the default while other versions exist is refused (409); removing the last version clears the mirror — tests `RemoveDefaultRefused`, `RemoveLastClearsMirror`.
5. Two PDFs picked for two languages before the first save are both uploaded (files staged as bytes, not `IBrowserFile`) — checked by building and the form's staging code; no harness test (UI).

---

### Task 1: Entities, DbContext, migration

**Files:**
- Create: `SPIC.Core/Entities/LibraryLanguage.cs` (`LibraryLanguage`, `LibraryContentDocument`)
- Modify: `Spic.Infrastructure/Data/AppDbContext.cs` (config + `DbSet<LibraryLanguage> LibraryLanguages`, `DbSet<LibraryContentDocument> LibraryContentDocuments`, `HasData` seed with fixed `CreatedAt = 2026-12-17`)
- Create: migration `V47_LibraryBrochureLanguages` via `dotnet ef migrations add`

**Interfaces — Produces:**
- `LibraryLanguage { int Id; string Code; string Name; int SortOrder; bool IsActive; bool IsDefault; CreatedBy/CreatedAt/UpdatedBy/UpdatedAt }` — unique index on `Code`.
- `LibraryContentDocument { int Id; int ContentId; LibraryContent? Content; int LanguageId; LibraryLanguage? Language; string FilePath; string FileName; long FileSize; bool IsDefault; CreatedBy/CreatedAt/UpdatedBy/UpdatedAt }` — unique (ContentId, LanguageId); FK Content cascade, FK Language restrict.

- [ ] Add entities and config; `dotnet ef migrations add V47_LibraryBrochureLanguages`; check the generated Up() only creates the two tables, indexes and 8 seed rows (no unrelated model drift).
- [ ] `dotnet build SpicAPI` succeeds.

### Task 2: API — languages and brochure versions

**Files:**
- Modify: `SPIC.Core/DTOs/LibraryDtos.cs` (DTOs below, `Documents` on detail, route comments)
- Modify: `SpicAPI/Controllers/LibraryController.cs` (`partial`; detail fills `Documents`; old `document` upload keeps the default row in step)
- Create: `SpicAPI/Controllers/LibraryController.Languages.cs`
- Test: `SPIC.RegressionHarness/LibraryBrochureLanguageTests.cs` (+ call in `Program.cs`)

**Interfaces — Produces:**
- `LibraryLanguageDto { Id, Code, Name, SortOrder, IsActive, IsDefault }`, `LibraryLanguageCreateDto { Name, Code }`
- `LibraryDocumentVersionDto { Id (0 = legacy), LanguageId, LanguageCode, LanguageName, Path, FileName, Size, IsDefault, IsLegacy }`
- `LibraryContentDetailDto.Documents : List<LibraryDocumentVersionDto>` (default first, then language SortOrder)
- `GET api/Library/languages?includeInactive=` → `List<LibraryLanguageDto>`
- `POST api/Library/languages` → `LibraryLanguageDto` (403 / 400 / 409)
- `POST api/Library/{id}/documents/{languageId}` (multipart `file`) → `List<LibraryDocumentVersionDto>`
- `PATCH api/Library/{id}/documents/{languageId}/default` → `List<LibraryDocumentVersionDto>`
- `DELETE api/Library/{id}/documents/{languageId}` → `List<LibraryDocumentVersionDto>` (409 when default and others exist)

- [ ] Write tests (Check names): `SeededLanguages` (8, only `en` default), `CreateLanguage` (Admin creates Odia/`or`; duplicate code → 409; duplicate name other case → 409; bad code `"o r"` → 400; Staff without page → 403), `FirstVersionIsDefault` (+ mirror fields equal it), `MakeDefaultMovesMirror`, `RemoveDefaultRefused`, `RemoveLastClearsMirror`, `ReplaceDeletesOldFile`, `LegacyShownAsDefaultVersion`, `LegacyMaterializedOnFirstUpload`, `OldDocumentEndpointUpdatesDefaultRow`, `NonPdfRejected`.
- [ ] Run harness: the new checks fail (do not compile → missing types counts as failing).
- [ ] Implement; legacy materialisation: when no rows and `DocumentPath` set, the first write creates the default-language row from the old fields (unless that write is for the default language, which then replaces it).
- [ ] Run `dotnet run --project SPIC.RegressionHarness`: all new checks pass, no previously passing check fails.

### Task 3: Client service and draft

**Files:**
- Modify: `SPIC.MauiBlazorApp/.../Services/DigitalLibraryApi.cs`: `GetLanguagesAsync()`, `CreateLanguageAsync(LibraryLanguageCreateDto)`, `UploadDocumentVersionAsync(int id, int languageId, byte[] bytes, string fileName)`, `SetDefaultDocumentAsync(int id, int languageId)`, `DeleteDocumentVersionAsync(int id, int languageId)` — all following the file's no-throw / `LastError` policy.
- Modify: `.../Services/ContentDraft.cs`: `List<LibraryDocumentVersionDto> Documents` filled in `FromDto`.

### Task 4: Brochure form

**Files:** Modify `.../Pages/DigitalLibraryContentForm.razor` (+ `.razor.css`)
- Brochure basic info: Title | Category; Subcategory (same picker and "+ Add new sub-category…" as products, "Manage subcategories" link) | Tags; Short Description.
- Cards "Cover Image" and "Brochure PDFs by Language" (mockup): language select ending in "+ Add language…" (mini box: name + code → `CreateLanguageAsync`), upload box disabled until a language is chosen, "Uploaded versions" rows with Replace / Remove / Make default, "N of M languages uploaded", warning only when versions exist and none is default.
- Changes are staged in the page (`PdfVersionRow` list: existing dto or new bytes, IsDefault, Removed) and applied after the content save in order: uploads, make-default, removes. PDF bytes read on pick (25 MB limit).
- [ ] `dotnet build` the shared project.

### Task 5: Brochure page language picker

**Files:** Modify `.../Pages/DigitalLibraryDetail.razor` (+ css)
- With 2+ versions: language buttons; initial = version whose code equals `HelpLanguageState.Current`, else default. "Open brochure" opens the selected version. One version: unchanged look.
- [ ] Build; run Web app locally against local API and check form + page in the browser.

### Task 6: Verify
- [ ] Apply migration to local `spicone_dev` (`dotnet ef database update`), then `migrations script` for V47 to show the user the prod SQL.
- [ ] Harness green; Web build green.
