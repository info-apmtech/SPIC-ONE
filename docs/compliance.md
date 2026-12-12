# Compliance module — hand-over notes

Written 2026-12-11 for the owner. Branch `feature/compliance-module` (local commits only — nothing has been pushed,
deployed or run against production).

Words used in this note:

- **Certificate** — one statutory document (a licence, an insurance certificate …) recorded in SPIC ONE.
- **Document type** — the kind of certificate (AV Van License, State License …). It decides which fields the form shows.
- **Designation** — the existing job title on the Designation screen. Page permissions are ticked per designation.
- **API** — the SPIC ONE server program (`SpicAPI`). **Web app** — the browser front end.
- **Migration** — the database change script that creates the new tables.

---

## 1. What was built

A new **Compliance** group in the side menu with these pages:

| Page | Address | What it is for |
|---|---|---|
| Dashboard | `/Compliance/Dashboard` | Cards, charts and lists. Three views: creator, approver, management. |
| Certificates | `/Compliance/Certificates` | Add a certificate (form follows the document type), see "my recent records", the full list with filters, Edit / Renew / History. |
| Certificate details | `/Compliance/Certificates/{id}` | Everything about one certificate: stages, files, comments, versions, activity. |
| Approvals | `/Compliance/Approvals` | One tab per approval stage you hold (State / Central / Government), with Pending / Approved by me / Rejected by me. |
| Approval review | `/Compliance/Approvals/{id}` | The approval screen: details read-only, earlier comments, your comment box, Reject and Approve / Approve & Complete. |
| Reports | `/Compliance/Reports` | Register, Expiry, Pending approvals, Approval turnaround, Renewal history. Excel export on each. |
| Document Types | `/Compliance/DocumentTypes` | Create document types and choose their fields; a second tab for Specialties. |
| Configuration | `/Compliance/Configuration` | Who approves (four designations), optional state limit, and per type: which approvals, reminder days, active. |
| Notifications | `/Compliance/Notifications` | The Compliance notification list (the header bell also leads here). |

The flow in one line: **create → submit → State → Central → Government approval (only the stages the type needs) →
Approved → reminders before expiry → Renew → the new version runs the same approvals.**

Screenshots (local test data):

| | |
|---|---|
| ![Dashboard](compliance-screens/01-dashboard.jpg) | ![Certificates](compliance-screens/02-certificates.jpg) |
| Dashboard (management view) | Certificates: form, recent records, list |
| ![Certificate details](compliance-screens/03-certificate-details.jpg) | ![Approvals](compliance-screens/04-approvals.jpg) |
| Certificate details | Approvals |
| ![Approval review](compliance-screens/05-approval-review.jpg) | ![Document types](compliance-screens/06-document-types.jpg) |
| Approval review | Document Types |
| ![Configuration](compliance-screens/07-configuration.jpg) | ![Reports](compliance-screens/08-reports.jpg) |
| Configuration | Reports |

---

## 2. How it works

### Document types and fields

A document type has a name, a description, default reminder days and an active switch. It then ticks, for each of
these ten fields, **Show** and **Required** (Required needs Show):

State · Region · HQ · Entity · Specialty · Date of issue · Date of expiry · Reminder days · Upload document · Remarks

- **State / Region / HQ** come from the existing location masters. Region is filtered by State, HQ by Region, and the
  server refuses a Region or HQ that belongs to another state.
- **Entity** is the dealer (searchable; shows firm name, SPIC dealer code and GreenStar code). Only active dealers with a code.
- **Specialty** is a small list kept on the Document Types page (Specialties tab).
- **Upload document**: PDF, JPG, JPEG, PNG, WEBP, DOC, DOCX; at most 10 MB per file. The server also checks the file's
  real content, not only its name.
- A type that is already used by certificates cannot be deleted — switch it off instead.

### Configuration (which approvals)

On the Configuration page, each document type has three boxes: **State**, **Central**, **Government**, plus reminder
days and an active switch. The boxes are copied onto a certificate **when it is submitted**, so changing them later does
not re-route certificates that are already waiting. A type with no box ticked is approved at once on submit.

### The three approval stages

1. **Submit** — the server checks the type's required fields and sends the certificate to its first needed stage.
2. **Approve** — the approver of that stage writes a comment (Government also fills Check List and Fee Receipt No).
   - If more stages follow, the button says **Approve** and the certificate moves on.
   - On the last needed stage the button says **Approve & Complete** and the certificate becomes **Approved**.
3. **Reject** — any stage, a reason is required. The certificate goes **back to its creator** with the reason. The
   creator fixes it and resubmits; the approvals **start again from the first needed stage**.

Who may act on a stage: only employees whose designation is set for that stage in Configuration (Admin and SuperAdmin
may act on every stage, so nothing can get stuck). Approvers may view, add and remove files while the certificate is at
their stage; every change is kept in the history.

### Renewal and versions

- **Renew** is on the list and on the details page of an Approved, current certificate (only if no renewal is already
  open). It creates a new version pre-filled with type, state, region, HQ, entity and specialty. The user adds the new
  dates and the new file and submits. It runs the same approvals.
- The old version stays the current one until the renewal is fully approved. Then the new one becomes current and the
  old one becomes history. Nothing is overwritten: every version keeps its dates, files and approval trail, and the
  details page lists all versions.

### Validity and reminders

Worked out every time from the India date (not stored):

- **Expired** — the expiry date is before today.
- **Expiring soon** — the expiry date is within the reminder days (expiry − today ≤ reminder days).
- **Valid** — otherwise.
- A certificate without an expiry date has no validity ("not applicable"). A certificate is never "valid" before its
  last approval.
- "% valid" everywhere = Valid ÷ (Valid + Expiring soon + Expired) of current, approved certificates.

A daily job sends **one** "expiring soon" notice when a certificate enters its reminder window and **one** "expired"
notice when it expires (to the creator and the watchers). It is **off by default** (see section 4).

### Notifications (in-app and email)

| Event | Who is told |
|---|---|
| Submitted, resubmitted, or approved on to the next stage | the approvers of the stage now waiting (State stage: only those whose state limit covers the certificate) |
| Approved at a stage | the creator |
| Rejected | the creator |
| Approved & completed | the creator |
| Expiring soon / expired (daily job) | the creator |
| Every event above | all employees of the **watcher** designation |

- In-app: the header bell shows Publicity + Compliance unread together. A click opens Publicity if Publicity has unread,
  otherwise the Compliance notifications list. The top-bar **Alerts** link is unchanged (Publicity only).
- Email goes to each person's employee email over the existing `Alerts:Email` SMTP settings. Email is **off by default**
  (see section 4). A missing address or an SMTP failure is only logged; it never stops a submit or an approval.

### The watcher

A fourth designation, set in Configuration, meant for top management. Watchers see every certificate in every state
(read-only), get the management dashboard, and receive every notification.

---

## 3. Setting it up after deployment

Do these as an Admin, in this order.

### Step 1 — grant the page permissions (Designation screen)

Open **Designation**, edit a designation, type "Compliance" in the page search box. Six rows appear:

| Row | View | Entry | Update | Delete |
|---|---|---|---|---|
| Compliance Dashboard | open the dashboard | – | – | – |
| Compliance Document Types | see document types and specialties | create them | edit them, switch them on/off | delete an unused type |
| Compliance Configuration | see the Configuration page | – | change approvals, reminder days, active switch, the four designations, the state limit | – |
| Compliance Certificates | see the list and details | **create, submit, renew**, delete own drafts | edit own Draft / Rejected certificates | (not used) |
| Compliance Approvals | open the Approvals page | – | – | – |
| Compliance Reports | open the reports | – | – | – |

Suggested grants:

- **Creation executive** — Certificates View + Entry + Update; Dashboard View; Reports View if wanted.
- **Approver designations** — Approvals View; Dashboard View; Reports View if wanted. (Approving itself comes from
  Step 2, not from a tick here.)
- **Watcher (management)** — Dashboard View + Reports View.
- **Compliance admin** — every tick on Document Types and Configuration.

Admin and SuperAdmin pass every page check without ticks. Anyone with no Compliance tick does not see the Compliance
menu and the app makes no Compliance calls for them.

### Step 2 — choose the approvers (Configuration page, top card)

"Approval & notification settings": pick the **State approver**, **Central approver**, **Government approver** and
**Watcher** designations. The same designation may hold more than one stage (that person then sees more tabs). A
submit is refused with a clear message while a needed stage has no designation.

Optional: **Limit State approver to states**. Empty = the State approver covers all states. If you pick states, State
approvers see and act only on certificates of those states (and on certificates with no state). Central, Government,
watcher and Admin always see every state.

What the API returns for a certificate outside the limit: for a State approver with no other route to it, the
certificate is left out of lists, queues and counts, and opening, approving or rejecting it returns **404** (not
found, because it is not visible to them). If the same person can still see it another way, for example because
their designation also holds the Central stage, then a State-stage approve or reject returns **403** (not allowed).

### Step 3 — create document types and specialties

On **Document Types**: add each type, tick its fields (Show / Required) and default reminder days. Add specialties on
the Specialties tab. Then on **Configuration** tick the approval boxes per type.

---

## 4. Going live — steps for the owner

None of these were done. Run them yourself, in this order, in a quiet hour. Email and the expiry job stay **off**
until the very last step, so nobody gets a test email and no real certificate is stamped while you are testing.

1. **Back up the production database** (your usual backup job / `pg_dump`). Confirm the backup file exists.
2. **Dry-run the database script on a copy first.** Restore the backup (or a recent dump) into a scratch database
   and run `docs/superpowers/plans/V43_Compliance.sql` against that copy. It must finish without errors; run it a
   second time and confirm it does nothing. Only then go on to step 3.
3. **Apply the database script** `docs/superpowers/plans/V43_Compliance.sql` to the production database (for example
   with `psql -f`, or your usual SQL tool).
   - It creates 9 new tables, all named `Compliance…`, with their indexes, and records the migration
     `20261210195737_V43_Compliance` in `__EFMigrationsHistory`.
   - It is **additive**: it does not change or drop any existing table or column.
   - It is **idempotent**: every step checks the migration record first, so running it twice does nothing the second time.
   - It assumes the earlier migration `20261204065005_ExtendWhatsAppNotificationsForWelfare` is already applied (it is
     the one before it). Check with
     `SELECT "MigrationId" FROM "__EFMigrationsHistory" ORDER BY 1 DESC LIMIT 3;`
4. **Deploy the API and the web app** the usual way (and the phone app when you next release it). Do **not** add the
   two Compliance settings yet.
5. **Files folder**: files are saved under `PrivateUploads/Compliance/{certificateId}/` inside the API's content
   folder — the **private** upload root the farmer leaf photos already use (`PrivateUploads/FarmerLeaf/...`), not the
   shared `Uploads` folder. The generic file routes (`api/DealerFile/view`, `api/DealerFile/delete`,
   `api/Community/file`, ...) only reach `Uploads`, so they can never serve or delete a Compliance file; Compliance files
   are reached only through the Compliance routes, which check the certificate's visibility. The root is resolved
   exactly like the leaf photos: `FarmerPortal:LeafPhotoRoot` if set (refused when it points inside `Uploads` or
   `wwwroot`), else `<content root>/PrivateUploads`. In Azure that is the `api-private` Azure Files share mounted at
   `/app/PrivateUploads` (`infra/azure/main.bicep`), already in place for the farmer portal, so nothing new is needed
   there. On any other host (for example the IIS preview server) make sure `PrivateUploads` next to the API is on a
   persistent disk and writable by the app pool. The `Compliance` sub-folder is created automatically on the first
   upload. Include it in your file backups.
6. **Do Section 3** (permissions, approvers, document types).
7. **10-minute smoke test** (email and the expiry job are still off):
   - [ ] As Admin, the Compliance menu shows six items; the Dashboard opens without error.
   - [ ] Designation screen: the six "Compliance …" rows appear; tick and save a test designation.
   - [ ] Configuration: set the four designations; save; reload; they stay.
   - [ ] Document Types: add a test type named **"TEST - ignore"** (State + dates + upload), tick State approval on
         Configuration.
   - [ ] As a creator: add a certificate of that type with a small PDF, put **"TEST - ignore"** in its remarks, submit;
         it shows "Pending – State".
   - [ ] As the State approver: the Approvals State tab shows it; Approve & Complete; the creator's bell shows 1.
   - [ ] Certificate details show the stage, the file opens, the history lists every step.
   - [ ] Renew it; the new version is a draft; delete the draft.
   - [ ] Reports → Register → Excel export downloads.
   - [ ] API log: `Compliance mail skipped` lines appear — that is correct, email is still off.
   - [ ] Existing pages still open: Dashboard, Publicity, Alerts.
   - [ ] **The test certificate stays in production.** Only a Draft can be deleted; a submitted or approved
         certificate cannot be removed in the app. That is why it is named "TEST - ignore". Switch the "TEST - ignore"
         document type **off** (a type that has certificates cannot be deleted), so nobody can pick it again. If you
         want no trace at all, stop the smoke test while the certificate is still a Draft and delete it then. The
         approval steps are then not tested.
8. **Last step: turn on email and the expiry job.** Do this only after the smoke test passed and the test certificate
   is dealt with. Whoever runs the deployment adds two settings to the **production API's environment variables**:
   - `Compliance__EmailEnabled=true` turns Compliance email on.
   - `Compliance__ExpiryJobEnabled=true` turns the daily expiring / expired notices on.

   Production configuration comes from environment variables set by `infra/azure/main.bicep` on the API container app
   (see `docs/azure-deployment.md`). A value typed into the container app by hand is wiped by the next infra deploy, so
   add these two entries there, the same way the farmer-portal settings were added (see `docs/farmer-portal.md`,
   "Infra"). Then restart or redeploy the API.

   Both are **off by default**. Reason: the shared settings file holds a real SMTP server and a real database address,
   so a developer's machine must never send real email or stamp real certificates by accident. Without these two
   settings the module still works fully; it just sends no email and no expiry notices.

   Email uses the existing **`Alerts:Email`** section (host, port, StartTLS, user name, from address) and the password
   from the environment variable **`Alerts__Email__Password`**, exactly like the Contact Us email. If that section already
   works in production for Contact Us, nothing else is needed. Each recipient needs an email address on their user
   record.

   After this step, check the API log: there should be no more `Compliance mail skipped` lines, and on the next day
   `Compliance expiry scan for …` appears once.

### Rollback

Work in this order:

1. **Put the previous API and web build back** (redeploy the last release before Compliance). If you cannot do that
   quickly, at least **untick every Compliance permission** on the Designation screen and switch the two settings from
   step 8 off. Nobody can then reach the module; Admin and SuperAdmin still can.
2. **Leave the tables in place** unless there is a real reason to remove them. Empty or unused tables do no harm, and
   the old build simply ignores them.
3. Only if you must remove them: **take a fresh backup first.** Dropping the Compliance tables deletes **all**
   Compliance data: every certificate, the file records, approvals and history, notifications, document types and
   settings. Without a backup this cannot be undone. The uploaded files under `PrivateUploads/Compliance/` stay on disk; remove
   them separately if wanted.
   ```sql
   BEGIN;
   DROP TABLE "ComplianceCertificateFiles", "ComplianceCertificateHistories", "ComplianceNotifications",
              "ComplianceCertificates", "ComplianceDocumentTypeFields", "ComplianceDocumentTypes",
              "ComplianceSettingStates", "ComplianceSettings", "ComplianceSpecialties";
   DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210195737_V43_Compliance';
   COMMIT;
   ```
   Or restore the backup from step 1 (this also undoes everything else written since then).

---

## 5. Decisions made for you

Each of these changes behaviour. If you disagree, the "how to change" column says what it takes.

| Decision | How to change it |
|---|---|
| State is **not forced on** when State approval is ticked; a certificate with no state is visible to every State approver. | Tick State as Required on the document type. |
| A creator (Entry or Update on Certificates) sees certificates of **their own login state**, the ones they created, and ones with no state; a login with no state sees all. | Code change in `ComplianceAccess.VisiblePredicate`. |
| **"Entry or Update"** both count as the creation side (they see the creator's list). Only **Entry** may create, submit, renew or delete a draft; Update alone can only edit the person's own Draft/Rejected certificates. | Grant only View if someone must just read. |
| **Renew** is allowed to any Entry holder who can see the certificate (not only its creator). Edit / resubmit / delete stay with the creator (and Admin for edit). | Code change in `ComplianceCertificateService`. |
| A rejected certificate **restarts from the first needed stage** on resubmit. | Code change in the workflow rules. |
| The old version stays current until the renewal is **fully approved**. | Code change. |
| **"% valid"** = Valid ÷ (Valid + Expiring soon + Expired) of current approved certificates; pending is not a validity (it has its own funnel). The donut has only those three slices. | Small UI change if you prefer pending in the donut. |
| **File links** carry the sign-in token in the address (`?access_token=`), as the Publicity, Sample Collection, Community and Lab file links already do. Links are hardened (`noopener noreferrer`, `no-referrer`). | Recommendation: change all modules together to short-lived download links. |
| **Email and the expiry job are off** until you set the two settings in Section 4 (step 8). | Set the settings. |
| **Approval turnaround** = days spent **at each stage** (from the previous stage's approval, or from submission for the first) plus total days. It measures the latest round only. | Code change in the reports service. |
| **Bell**: one badge for Publicity + Compliance; a click opens Publicity first if it has unread, otherwise Compliance. The Alerts link is unchanged. | UI change in `MainLayout.razor`. |
| Reports **"Created by"** filter is built from the creators in the rows already loaded (client side). If a report hits its 5,000-row cap, the list of creators may be partial. | Needs a user-lookup API. |
| Lookups (states, dealers, active types) need at least one Compliance permission (so a farmer or a dealer login cannot list dealers). | – |
| A **deactivated designation** grants no approver stage and no watcher status. | – |
| **Stale approve** (the certificate already moved on) returns a clear "no longer pending at this stage" message. | – |
| The six Compliance permissions are **six separate rows** on the Designation screen (not one grouped "module" row), so each page can be granted on its own. | – |
| The **Notifications page** (Compliance → bell) has **no permission of its own**. Anyone holding any Compliance page permission can open it, and each person sees only their own notifications. | Code change: add a seventh Compliance permission and check it on the page and API. |
| The **active switch on the Configuration page** is allowed by **Configuration Update**, not by Document Types Update. (The switch on the Document Types page still needs Document Types Update.) | Code change in `ComplianceSetupController`. |

---

## 6. Known limits and suggested follow-ups

### Top 5

1. **File links with the token in the address** (app-wide, see Section 5). Suggest one change for all modules:
   short-lived, single-use download links.
2. **No database guard against two "current" versions** of one certificate. The server prevents it with row locks; a
   unique index would make it impossible. Needs a small new migration.
3. **No state but a Region/HQ given** → the certificate is saved without a state and is visible to every State approver.
   Suggest deriving the state from the Region/HQ.
4. **Email is "fire and forget"**: a message being sent when the API restarts is lost (it is only a notice; the in-app
   notification is kept). The expiry notice is sent at most once: if the API stops at the wrong moment, one notice can be
   lost rather than repeated.
5. **Time zone**: "Approved by me this month" and history times use the server clock. If the server is not on India time,
   the first few hours of a month can be counted in the wrong month.

### Others (lower priority)

- Deleting a draft renewal leaves a "Renewal started" line in the old version's history.
- Editing an old draft whose state/region/HQ was later switched off is refused until a new one is chosen.
- Admin cannot delete another person's draft (only the creator can).
- Reports: totals are shown for the rows returned (cap 5,000); the total chips do not follow the "Created by" filter;
  the Excel export has more columns than the screen.
- Dashboard: with a Validity filter, rejected items drop out of "Needs attention" while the Rejected card still counts them.
- The daily expiry job runs about seven queries per certificate — fine for hundreds, slow for many thousands.
- Bell polling keeps running for about 30 minutes on a disconnected browser tab (same as Publicity).
- Accessibility: the document-type drawer has no focus trap; report tabs have no tab-panel roles.
- The Approvals page shows "You are not an approver" for a user who has the page but no stage (by design).
- The check scripts need the shared local QA users; the setup check leaves a deactivated test specialty behind.
- Not a Compliance issue, but seen while testing: on the **local development database only**, the Designations id
  sequence was behind the table (rows had been added there by hand), so saving a new designation failed until the
  sequence was re-synced. That re-sync was a local-only fix and **must not be run on production**. Production was
  not checked and there is no sign of the problem there. If a designation save ever fails with "Something went
  wrong" on production, ask a developer to look at the API log first rather than changing sequences.

### Not tested — be aware

- The **phone (MAUI) app** was not run. Its menu, styles and bell registration match the web app, but nobody opened it.
- **Real email** was never sent (no test SMTP server). Only the "skipped" and "failed" paths were exercised.
- The amber / red **age pills** on the approver queue were never seen with real data (all test items were a day old).
- State limits were tested with one extra **local test state** only, and SpecialAdmin "assigned states" only by rule
  checks, not with a real SpecialAdmin login.
- Load: tested with about 30 certificates, not thousands.

---

## 7. For developers

### Where the code lives

| Part | Files |
|---|---|
| Entities, enums | `SPIC.Core/Entities/Compliance.cs`; permissions appended to `PagePermission` in `SPIC.Core/Entities/Userinfo.cs` |
| Pure rules (stages, validity, renew) | `SPIC.Core/Compliance/ComplianceWorkflow.cs` |
| DTOs | `SPIC.Core/DTOs/ComplianceDtos.cs` |
| Migration | `Spic.Infrastructure/Migrations/20261210195737_V43_Compliance.cs`; SQL `docs/superpowers/plans/V43_Compliance.sql` |
| API | `SpicAPI/Controllers/Compliance/*` (Setup, Certificates, Approvals, Insights) and `SpicAPI/Services/Compliance/*` (access rules, certificate service, notifier, mail, expiry job, insights) |
| Web pages | `SPIC.MauiBlazorApp/SPIC.MauiBlazorApp.Shared/Pages/Compliance/*`, components in `Components/Compliance/*`, client `Services/ComplianceApi.cs`, bell `Services/ComplianceNotificationState.cs`, styles `wwwroot/css/Compliance.css`, charts `wwwroot/js/compliance-charts.js` |
| Rule tests | `SPIC.RegressionHarness/ComplianceTests.cs` |
| API checks | `tools/compliance-api-check/` |

### Running the checks (local database only)

Start the API against the local database (never the appsettings server), with email and the job off:

```
export ConnectionStrings__DefaultConnection="Host=localhost;Port=5432;Database=spicone_dev;Username=postgres;Password=<local>"
dotnet run --project SpicAPI --no-launch-profile --urls http://localhost:5131
```

Then:

```
python tools/compliance-api-check/compliance_setup_check.py    --base http://localhost:5131
python tools/compliance-api-check/compliance_flow_check.py     --base http://localhost:5131
python tools/compliance-api-check/compliance_insights_check.py --base http://localhost:5131
python tools/compliance-api-check/compliance_scope_check.py    --base http://localhost:5131 --other-state <second state id>
python tools/compliance-api-check/compliance_expiry_check.py   seed | verify | verify --again | cleanup   (see its header)
python tools/compliance-api-check/compliance_seed_demo.py      --base http://localhost:5131   (demo data, once)
```

Every script refuses a non-local address and removes what it creates (except the demo seed).
Regression harness: `dotnet run --project SPIC.RegressionHarness` — the Compliance section must be all PASS. Nine
non-Compliance checks fail (PageAuthorization and GpsSettings). As far as observed they fail with and without this
branch's Compliance changes: this branch does not touch those tests or the code they check. They were not re-run on
the Satham branch itself.

### Local test users (local development database only)

These accounts exist **only in the local development database `spicone_dev`**. They are not in production and must not
be created there. Their password is not written in this document. They were created by hand in the local database
during development:
- Task 3 created the first users.
- Task 9 created `qa.cmpupd` and `qa.cmpnostage`.

The SQL used is recorded in the task reports under `.superpowers/sdd/2026-12-11-compliance-module/`, which are not
committed. Each check script's header (`tools/compliance-api-check/*.py`) lists the users it needs. The scripts read
the shared local QA password from `--password`.

| User | Designation | Role in tests |
|---|---|---|
| `qa.admin` | Admin role | everything, every stage |
| `qa.cmpentry` | QA Compliance Entry | creator (Certificates View/Entry), state 1 |
| `qa.cmpappr` | QA Compliance Approver | State (and Central) approver |
| `qa.cmpgov` | QA Compliance Gov Approver | Government approver |
| `qa.cmpwatch` | QA Compliance Watcher | watcher |
| `qa.cmpupd` | QA Compliance Update Only | Certificates View + Update, no Entry |
| `qa.cmpnostage` | QA Compliance Approvals No Stage | Approvals page, no stage |
| `qa.mo` | QA All Pages | no Compliance access |

### Status-code contract (all routes under `api/Compliance/…`)

| Code | Meaning |
|---|---|
| 200 | done; body is the result |
| 400 `{ "message": "…" }` | a rule was broken (missing required field, wrong cascade, stale stage, bad file …); the message is shown to the user |
| 401 | not signed in |
| 403 | signed in but not allowed (no page permission, stage not held, or a State action on a certificate outside the State limit that the user can still see through another stage) |
| 404 | not found **or not visible to you** (the API does not reveal certificates you may not see) |

## 8. Help Centre

**What was added (2026-12-11).** A Help Desk guide for Compliance in English, Tamil, Telugu, Marathi and Hindi (`SPIC.Core/HelpContent/compliance/`), with a flow diagram, statuses, roles, FAQ, one section per screen, screenshots (`wwwroot/help/compliance/images/`) and guided tours on Dashboard, Certificates, Approvals, Reports and Configuration. It appears in **What's New** with the note "New module: track licences and certificates…". The guide is in the **Administration** category.

**Who sees it.** Anyone who can open at least one Compliance page (any of the six permissions `ComplianceDashboard`, `ComplianceDocumentTypes`, `ComplianceConfiguration`, `ComplianceCertificates`, `ComplianceApprovals`, `ComplianceReports`). Each section shows only if the user can open its page; the "add" and "renew" sections also need `ComplianceCertificates` Entry. No code registry was needed — the folder is picked up automatically.

**Tour markers.** To point the tours at the right parts of the screen, `data-help="cmp-…"` attributes were added to the Compliance pages and two components. They are attributes only; no behaviour or style changed.

**Steps for the owner after deploying (production only — not done here):**
1. Warm the "Listen" audio clips: as an admin, `POST /api/Help/audio/warm`. Needs the Azure Speech resource that is still pending for the whole Help Centre.
2. The Tamil, Telugu, Marathi and Hindi texts were written by the assistant and are marked "ok", not "reviewed". Give a native speaker for each language the Help review grant and ask them to check and approve the Compliance guide in `/Help/Review`.
3. If you later rename a button or heading on a Compliance page, update the bold name in `guide.en.md`, re-run `help-tools shoot --module compliance` and re-import the translations (see `docs/help-desk.md`).
