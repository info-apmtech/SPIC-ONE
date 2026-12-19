# Pannai Seithi: implementation and verification report (2026-12-19)

Branch `Satham`, uncommitted. Nothing is deployed, migrated in production or pushed.
Design decisions and the open business rules are in [pannai-seithi-audit.md](pannai-seithi-audit.md) §7.

## 1. Role mapping (verified against the code)

| Requirement role | How the app identifies it | Scope | Source checked |
|---|---|---|---|
| ADMIN SAS | New `PagePermission.PannaiSeithiAdmin` on the user's Designation (Admin / SuperAdmin bypass) | All | `PageAuthorization.RoleModels`, `RoleAccessPermissions.HasPage` |
| HOD MD&CS | `AppRole.MDHOD`, or new `PannaiSeithiHod` grant | All | `AppRole` enum; Publicity labels MDHOD "DGM-MD CS" |
| State MDO | `AppRole.SMD` | Own state (`spic:state_id`) | `TokenIssuer` claims |
| SMM | `AppRole.SMM` | Own state | same |
| RM | `AppRole.RM` | Own regions (`spic:region_id` + `spic:region_ids`) | same |
| MO / RMDO / JMDO (+ MDO) | `AppRole.MO` / `RMD` / `JMDO` / `MDO` | Own allocations only | same |
| Office ID | New `PannaiSeithiOffice` grant | Its region claims, else its state's regions, else all | — |

No `AppRole` value was added or changed. The three new `PagePermission` keys are appended after `CSRReport`, so existing stored values keep their meaning. They appear on the Designation screen as normal rows.

## 2. What was built

### Backend
- `SPIC.Core/Entities/PannaiSeithi.cs`: 14 new entities.
- `Spic.Infrastructure/Migrations/20261219100654_V48_PannaiSeithi.cs`: **additive only** (14 `CreateTable`, 27 `CreateIndex`; the only drops are in `Down`). Reviewable SQL: `deploy/sql/V48_PannaiSeithi.sql` (idempotent).
- `SpicAPI/Controllers/PannaiSeithiController*.cs` (4 partial files): setup, allocations, proposals, submissions, Office ID review, files, subscribers, dispatch, reports, dashboards.
- `SpicAPI/Program.cs`: `/api/PannaiSeithi/file` added to the `?access_token` list (proof links).

### Frontend
- `Services/PannaiSeithiApi.cs` (typed client) and `Services/PannaiSeithiAccess.cs` (one rule table for routes and menu).
- `RouteAccess`: the old "open to everyone" Pannai rule is replaced by role checks. Nav: new "Pannai Seithi" group.
- Pages: see §4.
- Removed: the in-memory prototype (`PannaiSeithiMockState`, `PannaiSeithiModels`) and its DI registrations.

## 3. Database validation (local only)

- Applied V48 to local `spicone_dev` (V47 was the latest applied); all 14 tables created.
- **Not** run against production or any server.
- Local-only test users were added to `spicone_dev` (`qa.sas`, `qa.ps.hod`, `qa.ps.smd`, `qa.ps.smm`, `qa.office`, `qa.office.kl`, `qa.rm.kl`), and the local test region "South Region" got RegionCode `SLM`.

## 4. API test results (local API on spicone_dev): 73 / 73 passed (first pass; see §6 for the second suite)

| # | Scenario | Result |
|---|---|---|
| 01-03 | ADMIN SAS, HOD (MDHOD) and Office ID identified correctly | Pass |
| 04-06b | Only ADMIN SAS configures plans; years limited to 1/2/3; 3 years = 18 issues, 1 year = 6 | Pass |
| 07-08 | Receipt stock created; overlapping stock under the same code refused | Pass |
| 09-13 | Admin → HOD (receiver must be HOD), overlap refused, HOD → State MDO, out-of-range refused | Pass |
| 14-21 | SMM blocked until the proposal is final; SMM cannot write the State MDO proposal; over-total and other-state regions refused; SMM finalises with changed quantity; RM allocation capped at the region's final quantity | Pass |
| 22-23 | Other-region RM cannot allocate; RM → MO / RMDO / JMDO | Pass |
| 24-26 | Direct URL / API access: MO sees only its own allocation; MO and other-region RM get 404 on others | Pass |
| 27-30 | Submission only by the allocation holder; range inside allocation; overlapping range refused | Pass |
| 31-39 | Office ID of another region and RM cannot verify; clarification needs remarks; corrected submission returns to Pending; verification blocked while the region has no code; verify issues `<FY><Region><seq>` numbers once; verified submission locked | Pass |
| 40-51 | 30 unique registrations; Tamil entry; Valid Till = date + 3 years; existing-mobile choice enforced; renewal linked to the expired subscription and only once; additional; keep-existing; draft; other-region Office blocked; Expired tab keeps expired + shows renewal; other-region RM sees none | Pass |
| 52-63 | Only ADMIN SAS adds issues; bi-monthly enforced; eligibility by validity; Select to Exclude for this batch only; label generation idempotent; excluded subscription untouched; print required before dispatch; reprint changes only print count; dispatched batch locked; report shows dispatch status and current issue labels | Pass |
| 64-66 | Seven role dashboards load; MO cannot open the ADMIN SAS dashboard; Office cannot read stock | Pass |

Test script: kept outside the repo (scratchpad `ps_api_test.py`).

## 5. Build and UI checks

| Check | Result |
|---|---|
| `SpicAPI` build | Succeeded |
| `SPIC.MauiBlazorApp.Web` build (includes Shared) | Succeeded, after 2 compile fixes (a loop variable named `code` in Receipts; a month input in Setup) |
| `SPIC.MauiBlazorApp` MAUI build, Windows target | Succeeded. Android / iOS targets not built. |
| "Sales" / "Sold" / "6 Books" / "Remove" wording in the Pannai pages and API | None found |

Browser walk-through (local web app against the local API and `spicone_dev`), no console errors on any page:

| Role (local test user) | Pages opened | Result |
|---|---|---|
| Office ID (`qa.office`) | Dashboard → View All Expired; Existing Subscriber Report; Verify Collections; Process for Dispatch; Payment & Registration Report | Live figures. View All Expired opens the Existing Subscriber Report, Expired tab. Expiring Soon shows "Not configured". Dispatch shows the review-window note, Excluded / Already Labelled counts and the dispatched-batch lock. |
| Office ID | `/PannaiSeithiSetup`, `/PannaiSeithiAllocations` typed directly | Redirected away; menu shows only Office pages |
| SMM (`qa.ps.smm`) | Receipt Management, Region-wise Allocation, SMM Dashboard | Live figures; proposed 300 → final 250 → 200 to RM shown; RM Summary and Recent Submissions present |
| SMM | `/PannaiSeithiVerification` typed directly | Redirected away |
| MO (`qa.mo`) | My Receipts, Submission Details | Collection wording; plan shown as "3 Years (18 Issues)"; no verify button on the employee page |
| MO | `/PannaiSeithiAllocations` typed directly | Redirected away |
| ADMIN SAS (`qa.sas`) | Setup (plans / issues / stock), ADMIN SAS Dashboard | Live figures |

Fix made during the walk-through: the dashboard "Collected & Submitted" hint said "of allocated" but is measured against received forms; it now says "of received forms".

Not exercised in the browser (covered by the API tests in §4 only): creating allocations, the proposal submit / finalise buttons, submission entry with file upload, the verification dialog, subscriber entry popups, label printing. The HOD, State MDO and RM pages were not opened in the browser.

## 6. Final design matching and end-to-end verification (second pass, 2026-12-19)

**Design match.** All 42 approved screenshots are mapped row by row in `pannai-seithi-design-match.md` (role, screen, page/state, what matched, what was missing, what was corrected, what is still open). The Office ID Dashboard screenshot was matched last (4 design cards with book footers, role chart, donut, region-wise summary, recent submissions; the earlier Office figures kept in a compact "Verification & Subscribers" row).

**Security fixes.**
- Office ID with no location now sees nothing (it used to fall back to all regions). Unrestricted scope is only for ADMIN SAS / Admin / SuperAdmin.
- Proof files are no longer reachable with `?access_token=` (the `Program.cs` allow-list entry was removed; `Program.cs` is back to HEAD). Proofs are fetched with the header token and opened as a blob.
- Uploads: unknown proof type refused; each file's content is checked (PDF / PNG / JPEG / WEBP signature), not just its extension.
- Server checks Bank Name and Payment By on submission (starred in the design).
- New Office endpoints (`office/employees`, `office/employees/{id}`, `office/submission-counts`, `office/entry-list`, `office/allocation-flow`) use the same scope helpers; a field user or location-less Office ID gets an empty result.

**API tests (local API on spicone_dev).** `ps_api_test.py` 73 / 73 and `ps_api_test2.py` 39 / 39, both re-run after the last change. The second suite covers: HOD and State MDO roles; RMDO / JMDO scope; fake PDF refused; another user cannot upload; Office in the region can download, other-region Office and JMDO get 404, `?access_token` gets 401; location-less Office sees nothing; 3 parallel verifications give 30 unique, gap-free registration numbers tied to the right receipts; 3 parallel verifications of one submission give 200 / 409 / 409 and only one set of numbers; the selected start month (not the registration date) drives Valid Till and issue eligibility.

**Browser tests (web host, local API, local DB).** Every role was signed in and driven through the whole chain: ADMIN SAS (plan, receipt stock, allocate to HOD, flow drawer) → HOD (allocate to State MDO; Setup and Verification refused) → State MDO (region proposal draft + submit) → SMM (finalise 200; a 250 allocation refused with the finalised-quantity message; allocate to RM) → RM (one flow to MO / RMDO / JMDO; employee details) → RMDO (submission with payment and courier proof; proof opens as a blob; no `access_token` in any link; My Report) → JMDO (sees only own allocation; cannot open RMDO's allocation or submission) → Office ID (clarification without remarks refused; verify → registrations 63SLM01-63SLM10; entry: new expired subscriber, renewal panel, additional subscription, separate person, draft; Expired tab; Data Entry and Payment reports; Performance; Tracking; Process for Dispatch with Select to Exclude → excluded subscriber gets no label and stays in the subscriber list; print twice → label count unchanged, reprint count 11; mark dispatched) → Office ID of another region (sees none of it). No console errors. A second browser pass re-checked every fix below.

**Bugs found in the browser and fixed:** stale route build (Performance / Tracking redirected); renewal pre-filled a back-dated subscription date (now blank, previous Valid Till shown as a hint); Select to Exclude enabled on ineligible rows; dispatched batch still read "Ready for Dispatch"; default issue was the latest (far-future) one, now the current issue; Verification summary had no "Enter Collection Details"; courier date vs received date wrongly flagged as a mismatch; duplicate serial columns on 7 pages; Save Plan enabled only on blur; Receipt Code pre-filled "SPC98"; allocation flow drawer skipped State MDO / SMM / RM; Collected % and Pending Forms used different bases on different screens; book counts inconsistent in the allocate flow; one wrong FY header for an employee with several codes; SMM screens said "Received from ADMIN" (now State MDO) and "Region Region"; State MDO option showed region / HQ instead of state; drawers opened under the top bar (close button unreachable); text fields on Submit only committed on blur; doubled required asterisks; doubled "10 MB" hint; name and role chip run together.

## 7. Not done / needs a decision

See audit §7 "Still open" (items 1-16). Also:
- Production: V48 is not applied; the three new grants must be given to the right Designations; Region Codes must be filled in. Nothing was deployed.
- Android / iOS builds were not run on a device; the MAUI Windows target builds. Label printing in the Android app is untested.
- The shared upload chip (`PublicityApi.Size`, used by Publicity too) shows files under 1 KB as "1 KB"; left unchanged so Publicity is not touched.
- The API `Books` field on allocation rows still rounds up (20 receipts = "1"); the allocate flow shows full books + receipts. Which form is wanted everywhere needs a decision.
- Role naming: users with `AppRole.MDO` show as "MDO" in most tables and as "MO" in some; the designs only have MO / RMDO / JMDO. Whether `MDO` is the designs' "MO" needs confirmation before relabelling.
- No automated UI tests exist for this module.

## 8. Git diff summary (uncommitted, branch `Satham`)

- **Modified (14):** `Userinfo.cs` (3 enum keys appended), `AppDbContext.cs` + model snapshot, `RouteAccess.cs` (one Pannai rule call), `NavMenu.razor`, Web `Program.cs` and `MauiProgram.cs` (DI), the 4 earlier field pages, `.claude/launch.json` (local preview entry only). `SpicAPI/Program.cs` is back to HEAD.
- **Deleted (2):** `PannaiSeithiMockState.cs`, `PannaiSeithiModels.cs`.
- **New:** entity + 3 DTO files, 5 controller files, V48 migration + designer, `deploy/sql/V48_PannaiSeithi.sql`, 3 API client files, `PannaiSeithiAccess.cs`, 15 pages + 6 allocation components with scoped CSS, three docs.
- No new migration: the entities and `AppDbContext` have not changed since V48.
- No other SPIC ONE module was changed.
