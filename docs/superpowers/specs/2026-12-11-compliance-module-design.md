# Compliance module — design

Date: 2026-12-11. New module; nothing called Compliance / Certificate / Document Type exists in the repo today.
Source: the owner's Figma screenshots (configuration, add document ×5 types, state / central / government
approval, sample dashboard) and the conversation of 2026-12-10/11.

## Why

SPIC holds many statutory documents per state (AV Van License, State License, Retailer / Wholesaler License,
Insurance Certificate …). Each expires, needs renewing, and needs internal sign-off before it counts. Today this
is tracked outside SPIC ONE. The owner wants one place to define the document types, record each certificate,
push it through up to three approvals, renew it without re-keying, and let management see what is valid, expiring,
expired or stuck.

## Goals

- An admin defines a **document type** and chooses which fields its entry form shows.
- An admin configures, per document type, which approvals it needs (State / Central / Government), its reminder
  days and whether it is active.
- A creation executive records a certificate on **one** Add Document page whose fields follow the chosen type.
- Approvers work from one Approvals page with a tab per stage; a rejected certificate returns to its creator.
- A certificate is **renewed from the main list**, never re-created; every earlier version is kept.
- In-app and email notifications go to the creator, the approvers and a management "watcher" designation.
- Dashboards for the creation executive, the approval executive and management; a certificate details page; a
  report page with Excel export.

## Non-goals (this round)

- "New Product Endorsement" requests (product + several target states, seen on one screenshot's side panel).
  It is a different kind of record; to be designed separately.
- User-invented custom fields. The field list is fixed (see Approaches).
- WhatsApp / SMS notifications.
- Any production deployment or production migration (the owner runs those).

## Anti-goals (a failure even if it works)

- An employee approving a stage their designation does not hold, or a state approver seeing another state's
  certificates.
- A renewal overwriting or losing the previous certificate's dates, file or approval trail.
- A certificate showing as valid before its last required approval.
- Email trouble (SMTP down, missing address) blocking a submit or an approval.

## Constraints (from the codebase)

- Blazor pages in `SPIC.MauiBlazorApp/SPIC.MauiBlazorApp.Shared` (shared by web and phone hosts); API in
  `SpicAPI`; entities in `SPIC.Core/Entities`; EF Core + PostgreSQL via `Spic.Infrastructure/Data/AppDbContext.cs`.
- Exemplar small module: Unavailability Reason Master (`SpicAPI/Controllers/UnavailabilityReasonController.cs`,
  `Pages/UnavailabilityReasonMaster.razor`). Exemplar workflow + files + notifications + typed client: Publicity
  (`PublicityController.cs`, `Services/PublicityApi.cs`, `Components/Publicity/PubDrop.razor`,
  `PublicityNotification`).
- Permissions: append members to `enum PagePermission` (`SPIC.Core/Entities/Userinfo.cs`) **at the end**; menus
  are hand-registered in three places (`Layout/NavMenu.razor`, `Components/Shell/MobileSidebar.razor`,
  `Services/ShellNavigation.cs`). New CSS files are linked in the Web `App.razor` and the phone `index.html`.
- Migrations are EF timestamped, applied by hand. Local testing uses the local `spicone_dev` database only
  (never the appsettings server). Dry-run the migration locally before anything else.
- Email: MailKit over the shared `Alerts:Email` SMTP section (see `SpicAPI/Services/ContactUsMailService.cs`).
- Charts: Chart.js is already bundled (`wwwroot/lib/chartjs`, `Components/Metrics/MetricsChart.razor`).
- Tests: `SPIC.RegressionHarness` console checks (template: `GpsSettingsTests.cs`).

## Approaches

- **A. Fixed field catalogue with Show / Required per type (chosen — my call, the owner did not object).** Every
  field seen on the five screenshots is a known field; a document type ticks which ones it shows and which are
  required. Certificates are stored in ordinary typed columns, so lists, reports, expiry maths and state scoping
  are plain SQL.
- B. Fully dynamic form builder (custom fields stored as JSON). Most flexible, but reporting, validation and
  the State/Region/HQ cascades become much harder, and no screenshot needs it. Not chosen.
- C. One hard-coded form per licence type. Fast, but a new type would need a developer — the opposite of "document
  type creation". Not chosen.

## Roles and access

Three kinds of control, kept separate:

1. **Page permissions** (existing mechanism, granted per designation on the Designation screen; Admin and
   SuperAdmin always pass). New `PagePermission` members, appended at the end, module "Compliance":
   `ComplianceDashboard`, `ComplianceDocumentTypes`, `ComplianceConfiguration`, `ComplianceCertificates`
   (Entry = may create/renew — this is the "creation by role" the owner asked for), `ComplianceApprovals`,
   `ComplianceReports`.
2. **Approval designations** — a single global settings row (owner: "only 3 designations for approval, that's
   enough"): State approver designation, Central approver designation, Government approver designation, plus a
   fourth **Compliance watcher** designation for top management. Set in a "Approval & notification settings"
   card at the top of the Certificate Configuration page. An employee may act on a stage only if their
   designation equals that stage's designation (Admin/SuperAdmin may act on any stage). The same designation may
   be chosen for more than one stage; that employee then simply sees more tabs.
3. **State scope** (owner, 2026-12-11) — the State approver designation covers **all states** by default. The
   settings card has an optional "Limit State approver to states" multi-select (`ComplianceSettingStates`
   link table); when filled, State-stage approvers see and act only on certificates of those states (and on
   certificates with no state). Central, Government, watcher and Admin always see all states.
   **Creation side** (owner left it to me): a holder of Entry permission sees, edits-when-rejected and renews
   certificates of their own login state (claim `spic:state_id`; SpecialAdmin's assigned states), plus any
   they created and any with no state; a login with no state (0) sees all. Reject notifications still go to
   the creator.

## Data model (new tables, one migration `V43_Compliance`)

- `ComplianceDocumentTypes` — `Id`, `Name` (unique, case-insensitive), `Description?`, `DefaultReminderDays`,
  `RequiresStateApproval`, `RequiresCentralApproval`, `RequiresGovernmentApproval`, `IsActive`, audit columns.
- `ComplianceDocumentTypeFields` — `DocumentTypeId`, `FieldKey` (enum, stored as string), `IsVisible`,
  `IsRequired`, `SortOrder`; unique on (type, key). Field keys: `State`, `Region`, `HQ`, `Entity`, `Specialty`,
  `DateOfIssue`, `DateOfExpiry`, `ReminderDays`, `UploadDoc`, `Remarks`.
- `ComplianceSettings` — single row: `StateApproverDesignationId?`, `CentralApproverDesignationId?`,
  `GovernmentApproverDesignationId?`, `WatcherDesignationId?`.
- `ComplianceCertificates` — one row per **version**. `Id`, `CertificateGroupId` (same for every version of one
  certificate; equals the first version's Id), `VersionNo`, `PreviousVersionId?`, `IsRenewal`, `IsCurrent`,
  `DocumentTypeId`, `StateId?`, `RegionId?`, `HeadquarterId?`, `Entity?`, `Specialty?`, `DateOfIssue?`,
  `DateOfExpiry?`, `ReminderDays?`, `Remarks?`, `Status`, `CurrentStage?`, `SubmittedAt?`
  ("Submission of Renewal" date on the approval screens), `StateComments?`, `CentralComments?`,
  `GovernmentComments?`, `CheckList?`, `FeeReceiptNo?`, `RejectedStage?`, `RejectionReason?`,
  `CreatedByUserId`, audit columns. The required-approval flags are **copied onto the certificate when it is
  submitted** so later configuration changes do not re-route certificates already in flight.
- `ComplianceCertificateFiles` — `CertificateId`, `FileName`, `StoredPath`, `ContentType`, `SizeBytes`,
  `UploadedByUserId`, `UploadedAt`. Stored under `Uploads/Compliance/{certificateId}/…`, same rules as Publicity
  (10 MB, pdf/jpg/jpeg/png/webp/doc/docx, guarded download endpoint).
- `ComplianceCertificateHistory` — `CertificateId`, `Action` (Created, Submitted, Approved, Rejected,
  Resubmitted, Completed, RenewalStarted, FileAdded, FileRemoved, Edited), `Stage?`, `Comments?`, `ByUserId`,
  `ByName`, `At`.
- `ComplianceNotifications` — `TargetUserId`, `Title`, `Message`, `CertificateId`, `Type`, `CreatedAt`,
  `ReadAt?` (modelled on `PublicityNotification`).

**State, Region, HQ** come from the existing `States`, `Regions`, `Headquarters` tables and cascade (Region by
State, HQ by Region) — owner confirmed. **Entity** (owner, 2026-12-11) is the **dealer**: a searchable dropdown of `DealerRegistrations` showing
firm name with its SPIC dealer code and, where present, its GreenStar code (`DealerRegistration.cs`: `FirmName`,
`DealerCode`, `InGreenStar` and the GreenStar code field), narrowed by the chosen HQ / Region / State as far as
the dealer record allows. The certificate stores `EntityDealerId` plus a snapshot of the name and code (replacing
the free-text `Entity` column above).
**Specialty** (owner) is a new small master table `ComplianceSpecialties` (`Id`, `Name`, `IsActive`, audit
columns), managed from a "Specialties" tab on the Document Types page; the certificate stores `SpecialtyId`
(replacing the free-text `Specialty` column). The owner may change this later.

## Workflow

Status: `Draft` → `PendingState` → `PendingCentral` → `PendingGovernment` → `Approved`; `Rejected` from any
pending stage. A stage is skipped when its box is not ticked for the type. A type with no stage ticked is
`Approved` on submit.

- **Submit** (creator): validates the type's required fields, copies the approval flags, sets `SubmittedAt`,
  moves to the first required stage.
- **Approve** (stage approver): saves that stage's comments (Government also saves Check List and Fee Receipt
  No), moves to the next required stage. On the **last required stage** the button reads **"Approve & Complete"**
  and the certificate becomes `Approved`; otherwise it reads **"Approve"**. This replaces the mock-up's
  "Save and Close".
- **Reject** (any stage, comment required): status `Rejected`, goes back to the creator with the comments.
  The creator edits and **resubmits; the chain restarts from the first required stage** (my call).
- Approvers may view files and add or remove files while the certificate is at their stage (the mock-up shows
  view / delete / upload on the approval screen); every change is written to history.
- **Renew** (from the certificate list or details, on an `Approved` current version, and only when no renewal of
  it is already in progress): creates a new version pre-filled with type, state, region, HQ, entity, specialty;
  the user enters new issue / expiry dates, reminder days and uploads the new file; it runs the same approval
  chain. The old version stays `IsCurrent` until the renewal is fully approved, then the new one becomes current
  and the old one becomes history (my call). All versions stay viewable with their files and approval trail.
- **Derived validity** (not stored): for a current `Approved` version — `Expired` if expiry < today;
  `Expiring soon` if expiry − today ≤ reminder days; else `Valid`. `Pending` = any version awaiting approval.

## Notifications

In-app (bell + a Compliance notifications list) and email, sent on:

| Event | Goes to |
|---|---|
| Submitted / resubmitted / approved to next stage | approvers of the now-pending stage (state-scoped for State) |
| Approved at a stage | creator |
| Rejected | creator |
| Approved & completed | creator |
| Every event above | all employees of the watcher designation |
| Expiring soon (once, when it enters the reminder window) and Expired (once) | creator + watchers |

Email uses a new small `ComplianceMailService` on the shared `Alerts:Email` SMTP settings, to each recipient's
employee email. Sending is fire-and-log: a missing address or SMTP failure is logged and never fails the user's
action; with no SMTP host configured (local dev) emails are skipped and logged. Expiry notices come from a
daily hosted service in `SpicAPI` (same pattern as `TrackingRetentionCleanupService`), de-duplicated by flags on
the certificate.

## Pages

Sidebar: a new **Compliance** group (desktop `NavMenu`, `MobileSidebar`, `ShellNavigation`) with: Dashboard,
Certificates, Approvals, Reports, Document Types, Configuration. Each item shows only with its page permission.
Styling follows the screenshots (primary `#0b6b3a`, Inter, rounded cards, uppercase grey field labels, red
required asterisk) in one new `css/Compliance.css`.

1. **Document Types** `/Compliance/DocumentTypes` — list (name, visible fields as chips, default reminder,
   status) + "Add Document Type" side drawer: name, description, default reminder days, then the field
   checklist (Show / Required per field; Required disabled unless Show is on; no option lists — Entity is the dealer list, Specialty its own
   master), status. A second tab manages Specialties. Delete is blocked once certificates use the type (deactivate instead).
2. **Certificate Configuration** `/Compliance/Configuration` — top card "Approval & notification settings"
   (four designation pickers). Below, the grid from the screenshot: Document / Type · Approval Required
   (State, Central, Government checkboxes) · Reminder Days · Actions (edit icon unlocks the row, then saves;
   active toggle).
3. **Certificates** `/Compliance/Certificates` — matches the "Add New Document / Request" screenshots: left the
   form (type dropdown, then only that type's visible fields; Region filters by State, HQ by Region; drag-and-drop
   upload; Clear Form / Submit Document), right "Submitted Records & Status" cards for my recent submissions,
   below the paged table (type, state, issue, expiry, reminder, uploaded doc, remarks, status pill, actions:
   View, Edit — only Draft/Rejected and mine —, Renew, History). Filters: type, state, status, validity.
4. **Certificate details** `/Compliance/Certificates/{id}` — header with type, state, status and validity pill
   and a days-left counter; a stage stepper (only the stages this certificate needs) showing who approved when;
   details panel; files with preview/download; each stage's comments, check list, fee receipt no; version
   history (every earlier version, clickable); activity timeline; actions by role (Edit & Resubmit, Renew,
   or Approve/Reject for the pending-stage approver).
5. **Approvals** `/Compliance/Approvals` — tabs State / Central / Government (only the tabs my designation holds;
   count badge on each), sub-filter Pending / Approved by me / Rejected by me, table of certificates. Opening a
   row shows the approval screen from the screenshots: submitted details read-only, earlier stages' comments
   read-only, this stage's comment box (plus Check List and Fee Receipt No on Government), Reject and
   Approve / Approve & Complete.
6. **Dashboard** `/Compliance/Dashboard` — one page, content by who is looking:
   - **Creation executive:** KPI cards (My certificates, Valid, Expiring soon, Expired, Pending approval,
     Rejected – needs my action); "Needs my action" list (rejected + expiring, with Renew / Fix buttons); health
     donut; expiring-by-month line (next 6 months); my recent activity.
   - **Approval executive:** KPI cards (Pending with me per stage, Approved by me this month, Rejected by me
     this month, Oldest pending in days); "Waiting for my approval" queue with age and a Review button;
     pending-by-document-type bar; my recent decisions.
   - **Management (watcher / Admin):** the sample dashboard — Total, Valid, Expiring soon, Expired, Pending
     cards; Certificate Health donut; Validity Trend line; plus pending-by-stage funnel, state-wise table
     (valid / expiring / expired / pending per state) and "Certificates requiring attention". Read-only.
   - Filters: State, Document type, Validity. A person holding more than one role gets a view switcher.
7. **Reports** `/Compliance/Reports` — filter bar (date range on issue or expiry, state, document type, status,
   validity, created by) and tabs: Certificate register, Expiry report (next 30 / 60 / 90 days and expired),
   Approval turnaround (days spent at each stage), Renewal history. Each tab is a table with totals and Excel
   export through the existing `SpicDataTable` export.

## API

`ComplianceController` family under `api/Compliance/…` (`[Authorize]`), following the Unavailability Reason
permission helper for page permissions and adding the stage/state checks above on the server (never only in the
UI): document types CRUD + status; configuration list/update; settings get/put; certificates list (scoped),
get, create draft, update, submit, renew, files upload/delete/download, history; approvals queue per stage,
approve, reject; dashboard summary (per view); reports; notifications list / unread count / mark read.
A typed client `Services/ComplianceApi.cs` on the frontend (pattern: `PublicityApi.cs`).

## Testing

- `SPIC.RegressionHarness`: new `ComplianceTests.cs` — stage routing for every tick combination, "last stage ⇒
  Approve & Complete", reject → resubmit restarts, renewal keeps the old version current until approved,
  derived validity boundaries (today, reminder edge), designation and state authorisation rules, permission enum
  members appended at the end.
- Local run against `spicone_dev` with the migration applied; browser walk-through of all seven pages on desktop
  and phone width, with a seeded set of types matching the screenshots (AV Van, State, Retailer, Wholesaler,
  Insurance).

## Left to the builder

- Exact file split of the controller(s) and Razor components; reuse of `SpicDataTable`, `PageHeader`,
  `ConfirmDialog`, `ToastService`, `PubDrop`-style upload.
- Whether notifications reuse the existing bell component or add a Compliance entry to it.
- Index choices and column lengths.

## Builder notes (settled after the builder check)

Answered by the codebase:
- Designation: look up `Users.DesignationId` by `ClaimTypes.NameIdentifier`
  (`UnavailabilityReasonController.cs:22-41`). State: claim `spic:state_id` from `Employeelogin`
  (`TokenIssuer.cs:146-157`), read like `PublicityController.cs:4293`; SpecialAdmin's
  `spic:assigned_state_ids` counts as their states. To find recipients join `Users` to `Employeelogins` on
  `UserId` (`PublicityController.cs:4076-4079`).
- All user ids (`CreatedByUserId`, `ByUserId`, `UploadedByUserId`, `TargetUserId`) are the Identity user id
  string (max 100). Email is `UserInfo.Email` (nullable).
- Cascades: `Region.StateId`, `Headquarter.RegionId` (`Location.cs:57, 68`); validate them on the server.
- The header bell is Publicity-only today (`Layout/MainLayout.razor:111, 282, 294-296`,
  `PublicityNotificationState`).

My calls:
- State is **not** forced on when State approval is ticked (owner: no need). A certificate without a state is
  visible to every State approver.
- Admin/SuperAdmin can always act, so nothing can get stuck. Submit is refused with a clear message when a
  required stage has no designation set in settings.
- **Bell:** add a parallel `ComplianceNotificationState`; the badge shows the sum; clicking goes to the module
  that has unread items (Publicity first), and the Compliance group has its own Notifications list.
- `CertificateGroupId` is a Guid generated on the first version. Extra columns on the certificate:
  `ReqState/ReqCentral/ReqGovernment` (copied at submit), per stage `…ApprovedByUserId`, `…ApprovedByName`,
  `…ApprovedAt`, and `ExpiringNotifiedAt`, `ExpiredNotifiedAt`.
- Files removed by anyone after submit are soft-deleted (`IsDeleted`, `DeletedBy`, `DeletedAt`) and stay in the
  trail. A Draft (including a draft renewal) can be deleted by its creator; a Rejected renewal is edited and
  resubmitted like any other.
- Field rules are validated against the type's configuration as it is at submit time; later changes to a type do
  not invalidate existing certificates.
- "Today" for validity and the daily job is the India date (IST).
- Dashboard view: watcher or Admin → Management; holder of an approver designation → Approval; Entry permission
  on Certificates → Creation; more than one → switcher, in that order of default.
- Migration is named `V43_Compliance`. The mail service must skip-and-log when SMTP is not configured (do not
  copy `ContactUsMailService`'s throw).

## Open questions for the owner

None. New Product Endorsement is out of scope (owner, 2026-12-11).
