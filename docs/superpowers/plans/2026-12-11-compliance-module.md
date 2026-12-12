# Compliance Module Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Add a Compliance section to SPIC ONE: document-type setup, per-type approval configuration, certificate entry with a type-driven form, a three-stage approval chain, renewals with version history, notifications (in-app + email), dashboards, a details page and reports.

**Architecture:** New EF Core entities and one migration in the existing `AppDbContext`; pure workflow rules in a static class in `SPIC.Core` (unit-checked by the regression harness); thin API controllers under `api/Compliance/*` with one access-rules service; Blazor pages in the shared Razor library calling a typed `ComplianceApi` client. Everything follows the existing Unavailability Reason (small CRUD) and Publicity (workflow, files, notifications) modules.

**Tech Stack:** .NET 10, ASP.NET Core, EF Core + Npgsql (PostgreSQL), Blazor (shared RCL for Web + MAUI), Bootstrap 5.3 + Bootstrap Icons, Chart.js (bundled), MailKit.

**Spec:** `docs/superpowers/specs/2026-12-11-compliance-module-design.md` — read it fully before any task.

## Global Constraints

- **This is a live project.** Work only on the local branch `feature/compliance-module`. Never push, never deploy, never run `deploy/**` scripts, never touch any database except local `spicone_dev` (`Host=localhost;Port=5432;Database=spicone_dev;Username=postgres;Password=1234`). Always pass that connection string explicitly via `$env:ConnectionStrings__DefaultConnection`; never rely on `appsettings*.json` (it points at a real server).
- **Additive only.** Do not change the behaviour, schema or styling of any existing module. Existing files are touched only to register the new module: `AppDbContext.cs` (DbSets + config), `Userinfo.cs` (enum members appended at the very end of `PagePermission`), `Program.cs` (service registration), `NavMenu.razor`, `MobileSidebar.razor`, `ShellNavigation.cs`, `MainLayout.razor` (bell), Web `App.razor` and MAUI `wwwroot/index.html` (CSS link), `SPIC.RegressionHarness/Program.cs` (call the new tests).
- The migration must contain **only** `CreateTable` / `CreateIndex` for `Compliance*` tables. If `dotnet ef migrations add` emits anything else (drift from other branches), stop and report — do not hand-edit other tables into or out of the snapshot.
- All user ids are the Identity user id `string` (max 100). Timestamps follow the exemplar module (`timestamp without time zone`, `DateTime.Now` as `UnavailabilityReason` does).
- "Today" for validity is the India date (UTC+5:30).
- Server enforces every rule (permission, stage designation, state scope); the UI only mirrors it.
- Email never blocks or fails a user action; no SMTP host configured ⇒ skip and log.
- Primary colour `#0b6b3a`, font Inter; reuse `SpicDataTable`, `PageHeader`, `ConfirmDialog`, `ToastService`; new styles only in `wwwroot/css/Compliance.css`, all class names prefixed `cmp-`.
- Commit after every task on the feature branch with message prefix `feat(compliance):`, ending with the line `Co-Authored-By: Claude Fable 5.2 <noreply@anthropic.com>`.
- Build check for every task: `dotnet build SpicAPI` and `dotnet build SPIC.MauiBlazorApp/SPIC.MauiBlazorApp.Web` must end with `0 Error(s)`. Do not build the MAUI phone head.

## Review Focus

1. **Approver acts on a stage they do not hold** (direct API call with another stage's id) → 403; pinned in Task 1 (`CanActOnStage`) and Task 4 (server check).
2. **Type with no approval ticked** → submit goes straight to Approved; **type whose config changes while a certificate is in flight** → certificate keeps the flags copied at submit; pinned in Task 1.
3. **Renewal of a certificate that already has a renewal in progress, or of a non-current / non-approved version** → refused with a message; pinned in Task 1 (`CanRenew`) and Task 4.
4. **Certificate with no expiry date or no reminder days** (type hides those fields) → validity `NotApplicable`, never "Expired", excluded from expiry notices; pinned in Task 1.
5. **Upload abuse** — wrong extension, >10 MB, path traversal on download, file of a certificate the caller may not see → refused; pinned in Task 4 manual API checks.

---

## File Structure

| File | Responsibility |
|---|---|
| `SPIC.Core/Entities/Compliance.cs` | enums + all `Compliance*` entities |
| `SPIC.Core/Compliance/ComplianceWorkflow.cs` | pure rules: stage routing, labels, validity, renew/act checks |
| `SPIC.Core/DTOs/ComplianceDtos.cs` | every request/response DTO shared by API and UI |
| `Spic.Infrastructure/Migrations/*_V43_Compliance.cs` | tables |
| `SpicAPI/Services/Compliance/ComplianceAccess.cs` | who is the caller: permissions, designation, stages held, state scope, query filters |
| `SpicAPI/Services/Compliance/ComplianceNotifier.cs` | writes in-app notifications, queues email |
| `SpicAPI/Services/Compliance/ComplianceMailService.cs` | MailKit sender (skip-and-log) |
| `SpicAPI/Services/Compliance/ComplianceExpiryService.cs` | daily hosted job |
| `SpicAPI/Controllers/Compliance/ComplianceSetupController.cs` | document types, specialties, configuration, settings, lookups |
| `SpicAPI/Controllers/Compliance/ComplianceCertificatesController.cs` | certificates, files, history, renew |
| `SpicAPI/Controllers/Compliance/ComplianceApprovalsController.cs` | queues, approve, reject |
| `SpicAPI/Controllers/Compliance/ComplianceInsightsController.cs` | dashboard, reports, notifications |
| `…Shared/Services/ComplianceApi.cs` | typed HTTP client |
| `…Shared/Services/ComplianceNotificationState.cs` | bell polling state |
| `…Shared/Pages/Compliance/*.razor` | the pages (one file per page) |
| `…Shared/Components/Compliance/*.razor` | shared pieces: `CmpStatusPill`, `CmpStageStepper`, `CmpFileDrop`, `CmpCertificateForm`, `CmpApprovalPanel`, `CmpDonut`, `CmpLineChart` |
| `…Shared/wwwroot/css/Compliance.css`, `wwwroot/js/compliance-charts.js` | styles, Chart.js glue |
| `SPIC.RegressionHarness/ComplianceTests.cs` | rule checks |

(`…Shared` = `SPIC.MauiBlazorApp/SPIC.MauiBlazorApp.Shared`.)

---

### Task 1: Domain, pure workflow rules and harness tests

**Files:**
- Create: `SPIC.Core/Entities/Compliance.cs`, `SPIC.Core/Compliance/ComplianceWorkflow.cs`, `SPIC.RegressionHarness/ComplianceTests.cs`
- Modify: `SPIC.Core/Entities/Userinfo.cs` (append to `PagePermission`), `SPIC.RegressionHarness/Program.cs` (call `ComplianceTests.Run()` the way `GpsSettingsTests` is called)

**Interfaces — Produces:**

```csharp
namespace SPIC.Core.Entities;
public enum ComplianceStage { State = 1, Central = 2, Government = 3 }
public enum ComplianceStatus { Draft = 0, PendingState = 1, PendingCentral = 2, PendingGovernment = 3, Approved = 4, Rejected = 5 }
public enum ComplianceValidity { NotApplicable = 0, Valid = 1, ExpiringSoon = 2, Expired = 3 }
public enum ComplianceFieldKey { State, Region, HQ, Entity, Specialty, DateOfIssue, DateOfExpiry, ReminderDays, UploadDoc, Remarks }
public enum ComplianceHistoryAction { Created, Edited, Submitted, Approved, Rejected, Resubmitted, Completed, RenewalStarted, FileAdded, FileRemoved, Deleted }
public enum ComplianceNotificationType { ApprovalNeeded, StageApproved, Rejected, Completed, ExpiringSoon, Expired }
```

Entities (columns exactly as the spec's Data model + Builder notes; table names in parentheses):
`ComplianceDocumentType` (ComplianceDocumentTypes), `ComplianceDocumentTypeField` (…Fields), `ComplianceSpecialty` (ComplianceSpecialties), `ComplianceSetting` (ComplianceSettings; single row Id=1), `ComplianceSettingState` (ComplianceSettingStates: `StateId`), `ComplianceCertificate` (ComplianceCertificates), `ComplianceCertificateFile`, `ComplianceCertificateHistory`, `ComplianceNotification`.
`ComplianceCertificate` carries: `Guid CertificateGroupId`, `int VersionNo`, `int? PreviousVersionId`, `bool IsRenewal`, `bool IsCurrent`, `int DocumentTypeId`, `int? StateId`, `int? RegionId`, `int? HeadquarterId`, `int? EntityDealerId`, `string? EntityName`, `string? EntityCode`, `int? SpecialtyId`, `DateTime? DateOfIssue`, `DateTime? DateOfExpiry`, `int? ReminderDays`, `string? Remarks`, `ComplianceStatus Status`, `bool ReqState/ReqCentral/ReqGovernment`, `DateTime? SubmittedAt`, `string? StateComments/CentralComments/GovernmentComments/CheckList/FeeReceiptNo`, per stage `string? {Stage}ApprovedByUserId`, `string? {Stage}ApprovedByName`, `DateTime? {Stage}ApprovedAt`, `ComplianceStage? RejectedStage`, `string? RejectionReason`, `DateTime? ExpiringNotifiedAt`, `DateTime? ExpiredNotifiedAt`, `string CreatedByUserId`, `string? CreatedByName`, audit columns.
`PagePermission` gains, appended last, in this order, each with `[PageModule("Compliance")]`: `ComplianceDashboard, ComplianceDocumentTypes, ComplianceConfiguration, ComplianceCertificates, ComplianceApprovals, ComplianceReports`.

```csharp
namespace SPIC.Core.Compliance;
public static class ComplianceWorkflow
{
    public static ComplianceStage? FirstStage(bool reqState, bool reqCentral, bool reqGovernment);
    public static ComplianceStage? NextStage(ComplianceStage current, bool reqState, bool reqCentral, bool reqGovernment);
    public static bool IsLastStage(ComplianceStage current, bool reqState, bool reqCentral, bool reqGovernment);
    public static string ApproveLabel(ComplianceStage current, bool reqState, bool reqCentral, bool reqGovernment); // "Approve & Complete" | "Approve"
    public static ComplianceStatus StatusFor(ComplianceStage? pendingStage);   // null => Approved
    public static ComplianceStage? StageOf(ComplianceStatus status);           // pending statuses only, else null
    public static DateOnly IndiaToday(DateTime utcNow);
    public static ComplianceValidity ValidityOf(ComplianceStatus status, bool isCurrent, DateTime? expiry, int? reminderDays, DateOnly today);
    public static int? DaysLeft(DateTime? expiry, DateOnly today);
    public static bool CanRenew(ComplianceStatus status, bool isCurrent, bool hasOpenRenewal);
    public static bool CanEdit(ComplianceStatus status);                       // Draft or Rejected
    public static bool CanActOnStage(ComplianceStage stage, int? callerDesignationId, bool isAdmin,
        int? stateDesig, int? centralDesig, int? governmentDesig);
    public static bool StateInScope(int? certificateStateId, IReadOnlyCollection<int> limitStates); // empty limit or null cert state => true
    public static IReadOnlyList<string> MissingRequiredFields(IEnumerable<(ComplianceFieldKey Key, bool Visible, bool Required)> fields,
        Func<ComplianceFieldKey, bool> hasValue);
}
```

- [ ] **Step 1: Write the failing tests** in `ComplianceTests.cs` using the harness `Check.*` helpers (copy the style of `GpsSettingsTests.cs`). Assertions:
  - `FirstStage(true,true,true)==State`; `(false,true,true)==Central`; `(false,false,true)==Government`; `(false,false,false)==null`.
  - `NextStage(State,true,false,true)==Government`; `NextStage(Government,true,true,true)==null`; `NextStage(Central,true,true,false)==null`.
  - `IsLastStage(Central,true,true,false)` true; `IsLastStage(State,true,true,false)` false; `ApproveLabel` gives `"Approve & Complete"` / `"Approve"` for those two.
  - `StatusFor(null)==Approved`, `StatusFor(Central)==PendingCentral`; `StageOf(PendingGovernment)==Government`, `StageOf(Approved)==null`.
  - `IndiaToday(new DateTime(2026,12,10,19,0,0,Utc))==2026-12-11`.
  - Validity with today 2026-12-11: Approved+current, expiry 2026-12-10 → Expired; expiry 2026-12-11 → ExpiringSoon; expiry = today+30, reminder 30 → ExpiringSoon; today+31, reminder 30 → Valid; expiry null → NotApplicable; reminder null and expiry future → Valid; status PendingState → NotApplicable; isCurrent false → NotApplicable.
  - `CanRenew(Approved,true,false)` true; false for `(Approved,true,true)`, `(Approved,false,false)`, `(Rejected,true,false)`.
  - `CanActOnStage(Central, 7, false, 5, 7, 9)` true; `(State, 7, false, 5, 7, 9)` false; `(State, null, true, …)` true; stage designation null and not admin → false.
  - `StateInScope(3, [])` true; `(3,[3,4])` true; `(5,[3,4])` false; `(null,[3,4])` true.
  - `MissingRequiredFields`: visible+required+no value listed; hidden+required not listed.
  - The six new `PagePermission` members exist and `ComplianceReports` is the last enum value.
- [ ] **Step 2: Run** `dotnet run --project SPIC.RegressionHarness` → compile failure (types missing).
- [ ] **Step 3: Implement** the entities, enum members and `ComplianceWorkflow`.
- [ ] **Step 4: Run** the harness → all `Compliance` checks pass. Record (do not fix) any pre-existing failures in other suites; note that `GpsSettingsTests` has a known stale "last member" check.
- [ ] **Step 5: Commit.**

### Task 2: DbContext, migration, local dry run

**Files:** Modify `Spic.Infrastructure/Data/AppDbContext.cs`; Create migration `V43_Compliance`.

**Interfaces — Produces:** `DbSet`s named `ComplianceDocumentTypes, ComplianceDocumentTypeFields, ComplianceSpecialties, ComplianceSettings, ComplianceSettingStates, ComplianceCertificates, ComplianceCertificateFiles, ComplianceCertificateHistories, ComplianceNotifications`.

- [ ] **Step 1:** Add DbSets and fluent config: unique index on lower(`Name`) for document types and specialties; unique (`DocumentTypeId`,`FieldKey`); `FieldKey` and all enums stored as `string` for FieldKey, `int` for the rest; indexes on certificates (`CertificateGroupId`), (`Status`), (`StateId`), (`DateOfExpiry`), (`CreatedByUserId`); notifications (`TargetUserId`,`ReadAt`); FK certificate→type `Restrict`, files/history→certificate `Cascade`; no FK constraints to existing tables other than by plain int columns (keeps the migration additive and independent).
- [ ] **Step 2:** `dotnet ef migrations add V43_Compliance -p Spic.Infrastructure -s SpicAPI --context AppDbContext` (with the local connection env var set). Open the generated file: it must contain only `Compliance*` `CreateTable`/`CreateIndex`. Anything else ⇒ stop and report.
- [ ] **Step 3:** Check for pending earlier migrations locally: `dotnet ef migrations list --context AppDbContext -p Spic.Infrastructure -s SpicAPI`. Then `dotnet ef database update --context AppDbContext -p Spic.Infrastructure -s SpicAPI` against `spicone_dev`. Expected: `Done.` Verify with `psql` (or `dotnet ef dbcontext` query) that the nine tables exist.
- [ ] **Step 4:** Test `Down`: `dotnet ef database update <previous migration name>` then update forward again. Both succeed.
- [ ] **Step 5:** `dotnet ef migrations script <previous> V43_Compliance --idempotent -o docs/superpowers/plans/V43_Compliance.sql` so the owner can read the exact SQL before any production run. Commit.

### Task 3: DTOs, access service, setup API

**Files:** Create `SPIC.Core/DTOs/ComplianceDtos.cs`, `SpicAPI/Services/Compliance/ComplianceAccess.cs`, `SpicAPI/Controllers/Compliance/ComplianceSetupController.cs`; Modify `SpicAPI/Program.cs` (register `ComplianceAccess` scoped).

**Interfaces — Produces:**

```csharp
public sealed class ComplianceCaller { string UserId; string Name; bool IsAdmin; int? DesignationId; int StateId;
    IReadOnlyCollection<int> AssignedStateIds; IReadOnlyCollection<ComplianceStage> Stages; bool IsWatcher;
    IReadOnlyCollection<int> StateApproverLimit; }
public sealed class ComplianceAccess {
    Task<ComplianceCaller> CallerAsync(ClaimsPrincipal user);
    Task<bool> HasPageAsync(ClaimsPrincipal user, PagePermission page, string action); // View|Entry|Update|Delete
    IQueryable<ComplianceCertificate> VisibleCertificates(ComplianceCaller c, bool canEntry); // spec "Roles and access" 3
    bool CanSee(ComplianceCaller c, ComplianceCertificate cert, bool canEntry);
    Task<List<string>> ApproverUserIdsAsync(ComplianceStage stage, int? certificateStateId);
    Task<List<string>> WatcherUserIdsAsync();
}
```
Permission check logic copies `UnavailabilityReasonController.HasMasterPermissionAsync` (lines 29-51). State comes from claim `spic:state_id`; assigned states from `spic:assigned_state_ids` (see `TokenIssuer.cs:146-157, 220`).

Routes (all `[Authorize]`, base `api/Compliance`):
- `GET document-types` (View on DocumentTypes or Configuration), `GET document-types/active` (any authenticated; for dropdowns; includes field list), `GET document-types/{id}`, `POST`, `PUT {id}`, `PATCH {id}/status`, `DELETE {id}` (400 `{message}` when certificates exist).
- `GET specialties`, `GET specialties/active`, `POST`, `PUT {id}`, `PATCH {id}/status`.
- `GET configuration` → rows `{Id, Name, RequiresState, RequiresCentral, RequiresGovernment, ReminderDays, IsActive}`; `PUT configuration/{id}`.
- `GET settings` / `PUT settings` → `{StateApproverDesignationId, CentralApproverDesignationId, GovernmentApproverDesignationId, WatcherDesignationId, StateApproverStateIds[]}`; plus `GET lookups/designations`.
- `GET lookups/states`, `GET lookups/regions?stateId=`, `GET lookups/headquarters?regionId=`, `GET lookups/dealers?stateId=&q=` (top 30; returns `{Id, Name, Code, GreenStarCode}` from `DealerRegistrations`; read the entity to pick the right columns and only approved/active dealers).
- `GET me` → `{IsAdmin, IsWatcher, Stages[], CanEntry, Pages{…}}` so the UI can decide tabs and dashboard view.

DTO names: `CmpDocumentTypeDto`, `CmpDocumentTypeFieldDto`, `CmpDocumentTypeSaveDto`, `CmpSpecialtyDto`, `CmpConfigRowDto`, `CmpSettingsDto`, `CmpLookupDto {int Id; string Name; string? Code; string? Extra}`, `CmpMeDto`. A new document type with no field rows gets all ten keys created (visible defaults: State, DateOfIssue, DateOfExpiry, ReminderDays, UploadDoc, Remarks on and required except Remarks).

- [ ] **Step 1:** Implement. **Step 2:** Run the API locally (`dotnet run --project SpicAPI --urls http://localhost:5131` with the local connection string) and exercise every route with a real login token for a local admin user (see `tools/publicity-api-check/README.md` for how the existing scripts log in); save the calls as `tools/compliance-api-check/setup.http` or a script in the same style. Expected: create type → appears in configuration; duplicate name → 400; non-admin without permission → 403.
- [ ] **Step 3:** Commit.

### Task 4: Certificates, files and approvals API

**Files:** Create `ComplianceCertificatesController.cs`, `ComplianceApprovalsController.cs`; extend `ComplianceDtos.cs`.

**Interfaces — Consumes:** Task 1 workflow, Task 3 access. **Produces** routes:
- `GET certificates?typeId&stateId&status&validity&currentOnly&mine&page&pageSize` → `CmpPaged<CmpCertificateRowDto>`; `GET certificates/{id}` → `CmpCertificateDetailDto` (fields, files, stage trail, history, versions list, `Validity`, `DaysLeft`, and caller flags `CanEdit, CanRenew, CanApprove, ApproveLabel, PendingStage`).
- `POST certificates` (`CmpCertificateSaveDto {DocumentTypeId, StateId?, RegionId?, HeadquarterId?, EntityDealerId?, SpecialtyId?, DateOfIssue?, DateOfExpiry?, ReminderDays?, Remarks?, bool Submit}`) → creates Draft, or submits when `Submit` and no file is required; `PUT certificates/{id}`; `POST certificates/{id}/submit`; `DELETE certificates/{id}` (Draft, creator only); `POST certificates/{id}/renew` → new Draft version id.
- `POST certificates/{id}/files` (multipart `files`), `DELETE certificates/{id}/files/{fileId}` (soft delete after submit), `GET certificates/files/{fileId}` (stream; permission-checked through the owning certificate).
- `GET approvals?stage=&bucket=pending|approved|rejected&page` ; `GET approvals/counts` → `{State, Central, Government}` pending counts for the caller; `POST approvals/{id}/approve` `{Stage, Comments, CheckList?, FeeReceiptNo?}`; `POST approvals/{id}/reject` `{Stage, Comments}` (Comments required).

Rules: spec "Workflow" in full. Submit validates with `MissingRequiredFields` (UploadDoc has value when ≥1 live file), expiry ≥ issue, cascades valid (Region belongs to State, HQ to Region), stage designation configured for each required stage else 400. Approve/reject must match `StageOf(cert.Status)`, `CanActOnStage`, and `StateInScope` for the State stage; otherwise 403. On final approval of a renewal: previous version `IsCurrent=false`, new `IsCurrent=true`, in one transaction. File rules copy `PublicityController` (10 MB; pdf, jpg, jpeg, png, webp, doc, docx; storage `Uploads/Compliance/{certificateId}/{timestamp}_{safeName}`; path-traversal guard). Every state change writes a `ComplianceCertificateHistory` row and calls `IComplianceNotifier` (interface declared here with a no-op default registration; real implementation in Task 5):

```csharp
public interface IComplianceNotifier { Task OnEventAsync(ComplianceCertificate cert, ComplianceNotificationType type, ComplianceStage? stage, string actorName); }
```

- [ ] **Step 1:** Implement. **Step 2:** Script `tools/compliance-api-check/flow.*` runs, with local users: create type (State+Government ticked) → create + upload + submit → wrong-designation approve = 403 → State approve (label "Approve") → Government approve (label "Approve & Complete") → status Approved, validity computed → renew → second renew refused → reject renewal → edit + resubmit restarts at State → complete → old version not current. Also: `.exe` upload = 400; 11 MB = 400; file of an invisible certificate = 403/404. All expected results asserted by the script.
- [ ] **Step 3:** Commit.

### Task 5: Notifications, email, expiry job, dashboard and report API

**Files:** Create `ComplianceNotifier.cs`, `ComplianceMailService.cs`, `ComplianceExpiryService.cs`, `ComplianceInsightsController.cs`; Modify `Program.cs`.

**Produces:**
- `ComplianceNotifier : IComplianceNotifier` — recipients per the spec's Notifications table (via `ComplianceAccess.ApproverUserIdsAsync` / `WatcherUserIdsAsync` + creator), de-duplicated, never the actor themself; writes `ComplianceNotification` rows in the caller's `SaveChanges`; emails sent after commit on a background task, each wrapped in try/catch + log.
- `ComplianceMailService.TrySendAsync(IEnumerable<string> to, string subject, string htmlBody)` on options section `Alerts:Email` (reuse host/port/credentials/from like `ContactUsMailService`, but **return false and log** when host is empty; never throw).
- `ComplianceExpiryService : BackgroundService` registered like `TrackingRetentionCleanupService`: runs at start-up + every 24 h; for current Approved certificates sets `ExpiringNotifiedAt` / `ExpiredNotifiedAt` once and notifies creator + watchers. A config switch `Compliance:ExpiryJobEnabled` (default true) allows turning it off.
- Routes: `GET notifications?unreadOnly&page`, `GET notifications/unread-count`, `POST notifications/{id}/read`, `POST notifications/read-all`; `GET dashboard?view=creator|approver|management&stateId&typeId` → `CmpDashboardDto {Cards[], Health{Valid,ExpiringSoon,Expired,Pending}, ExpiryByMonth[6], PendingByStage, PendingByType[], StateWise[], Attention[], Queue[], RecentActivity[]}` (fields a view does not use are empty; server refuses a view the caller is not entitled to); `GET reports/register`, `reports/expiry?window=30|60|90|expired`, `reports/turnaround`, `reports/renewals` with the common filter set → row lists.

- [ ] **Step 1:** Harness additions: recipients rule as a pure function `ComplianceWorkflow.Recipients(type, creatorId, stageApprovers, watchers, actorId)` — tests: actor excluded; duplicates collapsed; `Rejected` → creator + watchers only; `ApprovalNeeded` → stage approvers + watchers. Run, fail, implement, pass.
- [ ] **Step 2:** Implement the rest; re-run `flow` script and assert notification rows per step and unread counts. With no SMTP configured the API log shows "Compliance mail skipped".
- [ ] **Step 3:** Commit.

### Task 6: Frontend foundation, menu, setup pages

**Files:** Create `Services/ComplianceApi.cs`, `wwwroot/css/Compliance.css`, `Pages/Compliance/ComplianceDocumentTypes.razor` (`/Compliance/DocumentTypes`), `Pages/Compliance/ComplianceConfiguration.razor` (`/Compliance/Configuration`), `Components/Compliance/CmpStatusPill.razor`; Modify `NavMenu.razor`, `MobileSidebar.razor`, `ShellNavigation.cs`, Web `App.razor`, MAUI `wwwroot/index.html`, DI registration where `PublicityApi` is registered (both hosts).

- `ComplianceApi` mirrors `PublicityApi` (`ApiClientBase`); one method per route from Tasks 3–5, names `GetDocumentTypesAsync`, `SaveDocumentTypeAsync`, … (method list = route list).
- Menu: new group "Compliance" (icon `bi-shield-check`) with items Dashboard, Certificates, Approvals, Reports, Document Types, Configuration — each bound to its `PagePermission`; registered identically in the three places; route guard works through `ShellNavigation.ResolvePermissionKey` (first URL segment is `Compliance`, so add explicit path→permission entries for the six routes the way multi-segment routes such as Publicity are handled — read how `RouteAccess.cs` resolves them).
- Document Types page: per the spec (list + drawer with field checklist, tab "Specialties"). Configuration page: settings card (4 designation pickers + state multi-select) and the grid from screenshot 1 (two-row header "APPROVAL REQUIRED › STATE / CENTRAL / GOVERNMENT", green checkboxes, "NN days" number box, edit icon toggling row edit, toggle switch green/red).
- [ ] **Step 1:** Implement. **Step 2:** Build both projects. **Step 3:** Run API (5131) + web (`.claude/launch.json` entry `spicone-web-local`, after `dotnet build`), log in as a local admin, create the five types from the screenshots with their field sets, set configuration; check both pages at desktop and 375 px width; no console errors. **Step 4:** Commit.

### Task 7: Certificates, details and approvals pages

**Files:** Create `Pages/Compliance/ComplianceCertificates.razor` (`/Compliance/Certificates`), `ComplianceCertificateDetails.razor` (`/Compliance/Certificates/{Id:int}`), `ComplianceApprovals.razor` (`/Compliance/Approvals`), `ComplianceApprovalReview.razor` (`/Compliance/Approvals/{Id:int}`), components `CmpCertificateForm`, `CmpFileDrop`, `CmpStageStepper`, `CmpApprovalPanel`.

Layout and copy follow the screenshots exactly ("Add New Document / Request", "Document / Application Type", "Submitted Records & Status", "Clear Form", "Submit Document", "State Approval" / "Central Approval" / "Government Approval", "STATE COMMENTS", "CENTRAL COMMENTS", "GOVERNMENT COMMENTS", "CHECK LIST", "FEE RECEIPT", "Submission of Renewal"). The form renders only the type's visible fields, required ones with the red asterisk; Region enabled after State, HQ after Region, Entity is a type-ahead on `lookups/dealers`. Button text on review comes from the server's `ApproveLabel`. Reject opens a confirm with mandatory comment. Renew opens the form pre-filled with a "Renewal of <type> — previous expiry dd-MM-yyyy" banner. Details page per the spec (stepper, versions, timeline).
- [ ] **Step 1:** Implement. **Step 2:** Build. **Step 3:** Browser walk-through with three local users (creator, state approver, government approver — set designations in settings): full flow incl. reject/resubmit and renew; verify the last-stage label; check 375 px width. **Step 4:** Commit.

### Task 8: Dashboard, reports, notifications bell

**Files:** Create `Pages/Compliance/ComplianceDashboard.razor` (`/Compliance/Dashboard`), `ComplianceReports.razor` (`/Compliance/Reports`), `ComplianceNotifications.razor` (`/Compliance/Notifications`), `Services/ComplianceNotificationState.cs`, `Components/Compliance/CmpDonut.razor`, `CmpLineChart.razor`, `wwwroot/js/compliance-charts.js`; Modify `Layout/MainLayout.razor` (bell: summed badge; click goes to Publicity notifications when it has unread, else Compliance).

Dashboard: three views per the spec with a view switcher shown only when the caller is entitled to more than one; KPI cards coloured as the sample (purple total, blue valid, amber expiring, green/red expired, pink pending); donut "Certificate Health" with centre "NN% VALID"; line "Validity Trend — certificates expiring by month"; attention table with "N days left" pills and Renew / View / Review links; state-wise table and pending-by-stage for management. Reports: four tabs on `SpicDataTable` with `ExportColumns` for Excel.
- [ ] **Step 1:** Implement. **Step 2:** Build. **Step 3:** Browser check of each view with seeded data (use the flow script to create ~25 certificates across states and validity bands); export one report and open the file; bell count changes after an approval. **Step 4:** Commit.

### Task 9: Whole-module verification and hand-over notes

- [ ] Run `dotnet build SpicOne.sln`-level builds named in Global Constraints, the regression harness, and both API check scripts from a clean local database state (drop and recreate only the `Compliance*` rows, never other tables).
- [ ] Regression spot-check: log in, open three existing pages (Dashboard, Publicity requests, Unavailability Reason Master) and the Designation screen (the six new permissions appear under "Compliance"); the existing bell still works for Publicity.
- [ ] `git diff --stat <base>..HEAD` — confirm only the files listed in Global Constraints were modified outside new files.
- [ ] Write `docs/compliance.md`: what was built, how to grant the permissions and set the four designations, the production steps the owner must run (migration script path, SMTP setting, uploads folder mapping `Uploads/Compliance`), and known limits. Commit.
