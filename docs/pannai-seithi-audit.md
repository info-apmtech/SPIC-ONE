# Pannai Seithi: design and code audit, with the requirement gap matrix

**Date:** 2026-12-19
**Status:** Phase 1 and Phase 2 of the master prompt. This was a read-only audit; no source code was changed.
**Inputs:**
- the 42 design screenshots (the WhatsApp zip of 19 Dec)
- the current `Satham` branch at `08d15dea`
- the final client requirements prompt

---

## 1. The key finding

The master prompt assumes that many flows already exist and only need updating. These include Process for Dispatch, the Subscriber Report Expired tab, dispatch status and Receipt ID generation.

**In the code, none of these exist.** They exist only as designs. The whole Pannai Seithi implementation today is:

| File | What it is |
|---|---|
| `Pages/PannaiSeithi/PannaiSeithiReceipts.razor` | Field-staff "My Receipts – Allocation List". Mock data. |
| `Pages/PannaiSeithi/PannaiSeithiSubmissions.razor` | Field-staff "Courier Submissions" list. Mock data. |
| `Pages/PannaiSeithi/PannaiSeithiSubmit.razor` | Field-staff "Submit Sales & Courier Details" form and success screen. Mock data. |
| `Pages/PannaiSeithi/PannaiSeithiSubmissionDetails.razor` | Field-staff submission details. The verify button is inside the employee's own page. Mock data. |
| `Services/PannaiSeithiMockState.cs`, `PannaiSeithiModels.cs` | In-memory state for each session. Its header says not to wire it to an API until the entities have been designed and approved. |
| `RouteAccess.cs:403-414` | All 4 routes are open to every signed-in user. No permission keys exist. |

The module does not yet have any of the following:
- an entity
- a table
- a migration
- an API controller
- an API client
- an Office ID page
- an RM, SMM, ADMIN SAS, HOD or State MDO page
- a subscriber, registration, dispatch or label feature

So for every role except the field-staff pages, the job is a new build to the approved designs, not an update.

---

## 2. Role mapping: the requirement roles compared with the roles that exist

How the app models people:
- Each person has an `AppRole` enum value.
- Each person has a `Designation` with a `RoleAccess` CSV of `PagePermission` tokens.
- Location scope comes from `Employeelogin` (state, region and HQ ids, which are also in the JWT claims).
- **There is no reporting-manager link.** Hierarchy is worked out from role plus shared location; see `PublicityController.GetAuthorizedPeopleAsync`.

| Requirement role | Exists today as | Proposal |
|---|---|---|
| ADMIN SAS | **Does not exist.** SAS is only a page group. | New designation, gated by the new `PagePermission.PannaiSeithiAdmin` |
| HOD MD&CS | **Does not exist** under this name. `AppRole.MDHOD` and `MDAdmin` exist. | `AppRole.MDHOD`, **or** a designation with `PannaiSeithiHod`. Needs your decision. |
| State MDO | **Not a role.** The state-level MDO is `AppRole.SMD`. | `AppRole.SMD`, scoped to its own state |
| SMM | `AppRole.SMM` (state scope) | As is |
| RM | `AppRole.RM` (region scope) | As is |
| RMDO | `AppRole.RMD`. "RMDO" is only a display label. | As is, label "RMDO" |
| MO / JMDO | `AppRole.MO` / `AppRole.JMDO` (HQ scope) | As is |
| Office ID | **Does not exist.** | New designation, gated by `PagePermission.PannaiSeithiOffice`, scoped to its region(s) |

The server will enforce every action. The approach copies the Publicity module: role and location scoping, with designation-grid checks for the non-AppRole roles.

---

## 3. Design inventory (42 screens)

| Role | Screens in the designs | In code? |
|---|---|---|
| **RMDO / MO / JMDO** | My Receipts list; Courier Submissions list; Submit form; Submission Successful; Submission Details (pending and verified versions); My Report (3 tabs: Receipt & Collection, Payment Collection, Courier & Verification); Payment Details drawer | First 5 are a mock. My Report is not built. |
| **RM** | RM Dashboard; Receipt Management (Employee Allocations / Stock Received from SMM tabs); SMM Stock Allocation Details; Allocate Receipts to Employees; Allocation Success; Employee Receipt Details (expandable allocation → submissions); Collection & Courier Submission Details with timeline | None |
| **SMM** | SMM Dashboard (2 versions); Receipt Management (RM Allocations / Stock Received from ADMIN / Collection & Courier Submissions); RM Submission Details; Allocate Receipts to RM; Allocations Saved | None |
| **Office ID** | Dashboard with expiry alert; Collection & Courier Submissions; Employee Collection & Courier Details; Submission Details & Verification (match table); Verified + Registration Numbers Generated; Subscriber Data Entry list; Subscriber Data Entry per submission (Tamil); entry form with Renewal/Expired, Existing Active and New popups; Subscription Payment & Registration Report; Process for Dispatch – Subscription Review; Collection Performance Report; Subscriber Data Entry Report (All / Active / Expiring / Expired tabs); Receipt Tracking (region and employee views) with Allocation Flow and Employee drawers | None |
| **ADMIN SAS, HOD MD&CS, State MDO** | **No screens supplied.** The Allocation Flow drawer only shows their figures. | None |

**Missing from the designs, but required by the prompt:**
- **Dispatch Labels Preview & Print.** There is no screenshot. I need the label size and fields, or a sample label.
- **"Existing Subscriber Report → Expired tab".** No screen with this name was supplied. Per the 2026-12-19 instruction it is built as its own page (`/PannaiSeithiSubscribers`, tabs All / Active / Expiring Soon / Expired / Custom Date), and View All Expired opens `/PannaiSeithiSubscribers?tab=expired`. The Subscriber Data Entry Report is a separate page.
- **Stock creation by ADMIN SAS.** The designs show "Total Stock 1,20,000", but no screen for entering receipt books.

---

## 4. Design corrections needed (problems found in the screenshots)

| # | Screen | Problem | Correction |
|---|---|---|---|
| D1 | All field, RM and SMM screens | Sales wording: "Sold", "Total Sold", "Sales Progress", "Sold Receipt Range", "Submit Sales & Courier Details", "Allocation vs Sales" | Use the client's terms: Collected & Submitted, Collected Receipt Range, Collection Details, Collection Progress. Button: "Submit Collection & Courier Details". |
| D2 | Process for Dispatch – Subscription Review | A red **Remove** button on every row | Replace with a **Select to Exclude** checkbox. The batch is excluded only for this issue. The footer "Selected to Exclude: N" stays. |
| D3 | Subscription Payment & Registration Report | The plan column says "1 year (6 **Books**)" | Change to "1 Year (6 Issues)" |
| D3a | Same report | Has Total Forms (30/30) and Label Generated, but no **Current Issue Labels** or **Dispatch Status** summary | Add those 2 cards. Remove any Books Allocation / Total Books cards from the Reports & Dispatch summary only. |
| D4 | Subscriber Data Entry Report | The "Status" column shows "88.0%". The status values are shown under the Subscription Type column. | Subscription Type = New / Additional / Renewal. Status = Active / Expiring / Expired. |
| D5 | Process for Dispatch summary cards | Two cards are both labelled "Expired" (0-30 days and 60+ days). The tabs say "31-60+". The badges say "0-79 Days". | Built with the two bands the cards and tabs share: **Expired 0-30 Days** and **Expired 31+ Days**. "60+" and "0-79" appear only once each and are treated as typos. No other band is invented. **Still to confirm with the client.** |
| D6 | Entry popups | The "View Exciting" typo; "Keep It Up & Continue" is unclear | "View Existing"; "Keep Existing & Continue" |
| D7 | SMM Dashboard, second version | Different shell, sidebar and icon style | **Not dropped** (2026-12-19 instruction). The app-shell version is the layout; its RM Summary (Submission %) and Recent Submissions with an RM column are included as sections. **Which SMM layout is final is still to confirm.** |
| D8 | Office ID and RM dashboards | KPI typos such as "10,0000"; "6,00 Receipts"; total does not equal submitted + pending | The live build calculates every figure from the records, so they will always reconcile |
| D9 | Several screens | Sidebars differ between screens: Purchases vs Request Form, and Settings expanded or not | The real app shell is used. This does not affect the build. |

---

## 5. Requirement gap matrix

**Class keys:**
- **P** = already correct, preserve
- **UI** = UI update
- **L** = logic update
- **NEW** = new role view
- **BE** = backend validation
- **V** = needs a business rule confirmed

### 5.1 Data foundation (all roles)

| Requirement | Current | Action | Class |
|---|---|---|---|
| Persistent allocations, submissions, subscribers and dispatch | In-memory mock | New entities and a V48 migration (see §6). Replace `PannaiSeithiMockState` with `PannaiSeithiApi`. | BE, L |
| Server-side permissions on every action | None: routes open to everyone | New `PagePermission` keys, `RouteAccess` gating and controller checks for each action | BE |
| A receipt range can't be assigned twice; can't over-allocate | A mock check exists only for submissions | Child range must lie inside the parent's remaining range and must not overlap a sibling. Enforced in a serializable transaction. | BE |
| Uploads (payment proof, courier proof) | File names only | Copy the Publicity upload pattern: `Uploads/PannaiSeithi/{id}`, a size and extension allow-list, and a `?access_token` path in `Program.cs` | BE |

### 5.2 By role

| Role | Page | Current | Final requirement | Gap | Class |
|---|---|---|---|---|---|
| ADMIN SAS | Dashboard | — | Total / Allocated / Collected / Pending forms; role-wise and region-wise progress; targets | Whole page | NEW |
| ADMIN SAS | Stock and plan setup | — | FY, plan configuration by year (1/2/3 years = 6/12/18 issues, price), receipt code (e.g. SPC26), receipt book ranges | Whole page; the price must come from configuration | NEW, V |
| ADMIN SAS | Allocate to HOD | — | Range and quantity, target date, history | Whole page. Reuses the "Allocate Receipts to RM" template. | NEW, BE |
| HOD MD&CS | Receipt Management + Allocate to State MDO | — | View allocations received, allocate to State MDO, balance, history | Whole pages (SMM template) | NEW, BE |
| State MDO | Regional proposal | — | Propose quantities per region and submit to SMM; not final | Whole page plus a proposal entity (Draft → Submitted → Finalized) | NEW, BE |
| SMM | Receipt Management (3 tabs), Allocate to RM, RM Submission Details, Dashboard | Designs only | Review and edit the State MDO proposal, finalize, allocate ranges to RM, monitor | Build the designs **plus** a "Regional Proposal" review step that is not in the designs | NEW, UI, BE |
| RM | Dashboard, Receipt Management (2 tabs), Allocate to Employees, Employee Receipt Details, Submission Details | Designs only | Allocate to MO / RMDO / JMDO in own region; track; can't over-allocate | Build the designs; scope employees to the RM's region | NEW, BE |
| RMDO / MO / JMDO | My Receipts, Submissions, Submit, Details | Mock UI, Sales wording | Collection wording; live data; FY, plan, target and days left; multiple ranges shown as a summary | Wire to the API; rename the wording (D1); remove the employee-side "Verify & Confirm" from the employee page | UI, L, BE |
| RMDO / MO / JMDO | My Report (3 tabs) | — | Collection, payment and courier reports | Whole page | NEW |
| Office ID | Collection & Courier Submissions, Employee Details, Verification | — | Verify received courier no., date and range against what was submitted; match table | Whole pages; verification moves here from the employee page | NEW, BE |
| Office ID | Registration numbers | — | Region-wise, e.g. `26SLM01…`, unique and safe under concurrent requests | Counter row per (FY, region) with an advisory lock; format to be confirmed | NEW, BE, V |
| Office ID | Subscriber Data Entry (Tamil) | — | Entry for each receipt; checks: new / existing active / expired → renewal / additional; mobile number match warns but never merges | Whole page plus the subscriber and subscription entities | NEW, BE |
| Office ID | Subscription start month | — | Office ID chooses the start month; plan gives the issue count | Issue calendar needed | V |
| Office ID | Dashboard expiry alert → "View All Expired" | — | Opens the Existing Subscriber Report, Expired tab | Route `/PannaiSeithiSubscribers?tab=expired` | NEW |
| Office ID | Subscription Payment & Registration Report | — | Region tabs, filters, cards, table, Process for Dispatch, export; Current Issue Labels and Dispatch Status cards | Whole page with D3/D3a | NEW |
| Office ID | Process for Dispatch – Subscription Review | — | Last 3 years; eligibility; Select to Exclude (this batch only); never delete | Whole page with D2/D5 | NEW, BE |
| Office ID | Dispatch Labels Preview & Print | — (no design) | One label per subscriber per issue; reprint doesn't change counts; Labels Generated → Dispatched | Whole page; needs the label format | NEW, BE, V |
| Office ID | Collection Performance Report, Subscriber Data Entry Report, Receipt Tracking + Allocation Flow | — | Reports | Whole pages | NEW |
| All | No permanent delete | — | Expiry and exclusion never delete history | No delete endpoints for subscribers or subscriptions; exclusion is a per-batch row | BE |

---

## 6. Proposed schema (V48, adds new tables only; no existing table changes)

| Table | Purpose |
|---|---|
| `PannaiPlan` | FY, years (1/2/3), issues (6/12/18), price, active |
| `PannaiReceiptStock` | ADMIN SAS stock: FY, receipt code (SPC26), range from/to, receipts per book (50) |
| `PannaiAllocation` | One row per hand-off, linked to its parent allocation: stage (Admin→HOD→StateMDO→SMM→RM→Field); from and to user; state / region / HQ; range; target date. Child ranges must lie inside the parent and must not overlap siblings. |
| `PannaiRegionProposal` (+ lines) | State MDO's proposed quantity per region → SMM edits and finalizes |
| `PannaiSubmission` (+ files) | Field collection: collected range, amount, payment and courier details, status (Submitted / Clarification / Verified) and verification fields |
| `PannaiRegistrationCounter` | (FY, region) → next number, incremented under a lock |
| `PannaiSubscriber` | Name, father's name, address, district, PIN, mobile (Tamil text). Never merged automatically. |
| `PannaiSubscription` | Subscriber, receipt no., registration no., plan, start month, type (New / Additional / Renewal), linked to the previous subscription for renewals |
| `PannaiIssue` | Issue calendar: one issue every 2 months |
| `PannaiDispatchBatch` / `PannaiDispatchExclusion` | One batch per issue and region; excluded subscriptions for that batch only |
| `PannaiDispatchLabel` | **Unique on (SubscriptionId, IssueId).** Stores print count and status (LabelsGenerated / Dispatched). Reprinting increments the print count only. |

The migration is dry-run on the local `spicone_dev` database first. It is not run on production without your explicit go-ahead.

---

## 7. Business rules: what was decided and what is still open (updated 2026-12-19)

Decided from the designs, the code or the 2026-12-19 instructions, and built:

| Rule | How it is built |
|---|---|
| Role mapping | HOD MD&CS = `AppRole.MDHOD` (labelled "DGM-MD CS" in Publicity) **or** the new `PannaiSeithiHod` grant; State MDO = `SMD`; RMDO = `RMD`; ADMIN SAS = new `PannaiSeithiAdmin` grant; Office ID = new `PannaiSeithiOffice` grant. No `AppRole` change. The three new `PagePermission` keys are appended at the end of the enum. |
| Plans | 1 / 2 / 3 years = 6 / 12 / 18 issues (enforced). Price entered per FY by ADMIN SAS; nothing hardcoded. A plan used by receipt stock can only be deactivated. |
| Issue calendar | Entered by ADMIN SAS as data (`PannaiIssue`). The server refuses an issue closer than two months to another. No months are assumed. |
| Registration number | From the designs: FY 2-digit year + `Region.RegionCode` + sequence, at least 2 digits (26SLM01 … 26SLM100). One per verified receipt, atomic per (FY, region). If the region has no RegionCode, verification stops with a clear message; no code is invented. |
| Valid Till | Subscription date + plan years (design: 14 Apr 2023 → 14 Apr 2026). |
| Issue eligibility | A subscription receives an issue when the issue month falls between its subscription date and Valid Till, and it has fewer labels than its plan's issue count. |
| Exclusion | Select to Exclude, per (issue, region) batch only; locked once the batch is dispatched; never deletes. |
| Labels | Unique on (subscription, issue); regenerating never duplicates; reprint only increments the print count; a batch can be marked dispatched only after every label is printed. |

Still open (built as configuration or flagged, never guessed):

1. **"Last three years" basis** for Process for Dispatch: server setting `PannaiSeithi:ReviewWindowYears` (unset = no filter; the page shows a note). Confirm whether it counts from Valid Till or the subscription date (built: Valid Till).
2. **Expiring Soon window**: server setting `PannaiSeithi:ExpiringSoonDays` (unset = tab shows "not configured").
3. **Expiry bands**: built as 0-30 / 31+ days (see D5). Confirm.
4. **Dispatch label print layout**: provisional layout; needs the label size, sheet and fields.
5. **Which SMM dashboard is final** (see D7).
6. **Region codes** (SLM, CBE, …) must be entered in the Region master before Office ID can verify in that region.
7. **1-year and 2-year prices**: entered by ADMIN SAS; nothing is assumed.
8. **HOD hand-off**: built as ADMIN SAS allocating a range to the HOD, which the HOD then allocates to State MDOs. Confirm that "HOD Approved Qty" in the flow drawer means this.
9. **Start month correction**: the subscription date entered by Office ID drives Valid Till and issue eligibility and is independent of the verification date. It cannot be changed after the entry is completed. Decide whether Office ID may correct it (and until when).
10. **Proof uploads required?** The Submit design does not mark payment / courier proof as required, so a submission without proofs is accepted. If required, the flow needs a finalise step (proofs are uploaded after the submission row is created).
11. **Payment Status "Received"** (My Report design) has no field in the schema. Needs a definition and, if stored, a migration.
12. **Per-allocation Received Date** (Office designs) has no field; not shown.
13. **Days Left amber threshold** on Verification: only green / red (overdue) are built.
14. **Office ID "Stock Received" card**: built as forms received by Office ID in verified submissions (stated on the card). Confirm.
15. **Office dashboard header selectors** ("10071", "10090" in the design): meaning unknown, not built.
16. **"State MDO Allocation No."** replaces the design's "Admin Allocation No." on SMM screens, because the SMM receives from the State MDO allocation. Confirm the label.
