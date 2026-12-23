# SAS / Pannai Seithi Role Integration — Read-Only Investigation Report

**Status:** the original investigation below (sections 0–7) was read-only and is kept verbatim for history. "UPDATE 4" (immediately below) is the most recent round — profile dropdown now shows "Role (Designation)". "UPDATE 3" below that covers designation renaming (Farm Admin → SAS Admin, Farm Office → Office ID). "UPDATE 2" below that covers dashboard tabs/missing menu/sidebar text wrapping. "UPDATE — Implementation" is the first implementation round. Read UPDATE 4 first.

---

## UPDATE 4 — Profile dropdown: show designation alongside role

**Confirmation of prior round:** client confirmed SAS Admin / Office ID designation renaming is working correctly and all existing permissions/workflows are unaffected.

### 1. Component identified

The top-right profile dropdown is `SPIC.MauiBlazorApp.Shared/Components/Shell/TopbarUserMenu.razor` — a single shared component (no separate mobile implementation; it's the same markup restyled via `@media (max-width: 768px)`/`(max-width: 390px)` CSS blocks already in the same file). Confirmed `MobileSidebar.razor` and `MoreSheet.razor` only use `LoginState.UserRole` for menu-visibility *logic* (gating which links render), never for a displayed name/role card — so there was no second place to change.

### 2. Existing bindings checked

- `Shell.UserName` / `Shell.UserRole` — plain strings on the scoped `ShellSession` service (`Services/ShellSession.cs`), populated once by parsing the JWT's `name`/`role` claims (`LoadFromToken`, called from `MainLayout`), e.g. `UserRole = "CommonRole"`.
- `LoginState.DesignationName` — already existed, already reliably populated on every relevant path: fresh login (`SessionPersistence.cs:93`, set immediately from the live login response), page refresh/session restoration (`SessionPersistence.cs:128,164`, `MainLayout.razor:515-519`, `Welcome.razor:203`, all restoring from `SessionStore`/`SessionKeys.DesignationName`), and cleared on logout (`SessionPersistence.cs:135`). `TopbarUserMenu.razor` already injects `LoginState` and already re-renders on `LoginState.OnChange` (line 708, pre-existing) — so no new subscription, loading, or caching logic was needed.

### 3. Change made

One line of markup + one computed property, in `TopbarUserMenu.razor` only:
```csharp
private string RoleWithDesignation =>
    string.IsNullOrWhiteSpace(LoginState.DesignationName)
        ? Shell.UserRole
        : $"{Shell.UserRole} ({LoginState.DesignationName})";
```
The existing single `<div class="reference-user-role">@Shell.UserRole</div>` line now renders `@RoleWithDesignation` instead — still exactly one line, still gated behind the same pre-existing `@if (!string.IsNullOrWhiteSpace(Shell.UserRole))` check. No new element, no second line, no hardcoded role/designation string anywhere — the format is fully dynamic from whatever `Shell.UserRole`/`LoginState.DesignationName` resolve to for the signed-in account, so it applies identically to every user (SAS Admin, Office ID, HOD, SMM, JMDO, Admin, everyone), exactly as required.

Behavior:
| Signed-in as | `Shell.UserRole` | `LoginState.DesignationName` | Displayed |
|---|---|---|---|
| FarmAdmin | `CommonRole` | `SAS Admin` | `CommonRole (SAS Admin)` |
| FarmOffice | `CommonRole` | `Office ID` | `CommonRole (Office ID)` |
| Any other employee | their role | their designation | `{Role} ({Designation})` |
| Account with no designation | their role | *(empty/null)* | `{Role}` — no parentheses rendered at all |

### 4. CSS — no change needed

`.reference-user-role` already has `white-space: normal; overflow-wrap: anywhere;` (and the mobile breakpoints already resize font/max-width responsively) — this already wraps a longer combined string at word boundaries first, overflowing to a second visual line only when needed, without enlarging the dropdown's fixed width or touching the avatar/background/logout button. Confirmed by reading the existing rules before deciding not to touch them, per "preserve the existing profile dropdown design."

### 5. Files modified

| File | Change |
|---|---|
| `SPIC.MauiBlazorApp/SPIC.MauiBlazorApp.Shared/Components/Shell/TopbarUserMenu.razor` | Added `RoleWithDesignation` computed property; changed one markup binding from `@Shell.UserRole` to `@RoleWithDesignation` |

No other file touched this round — no CSS, no `LoginState.cs`, no `ShellSession.cs`, no controller, DTO, or database change.

### 6. Build and test results

- `dotnet build SPIC.MauiBlazorApp.Shared.csproj -c Release`: **0 errors**, 93 warnings (all pre-existing, unrelated).
- **Not performed — explicitly flagged:** no live login was done to visually confirm the rendered text for SAS Admin, Office ID, a no-designation account, or on mobile viewport widths. The binding was verified by full code-path tracing (confirmed `DesignationName` populates correctly on login/refresh/session-restore, confirmed the component already re-renders on change, confirmed no other render path needs updating) and a clean build, not by rendering in a browser.

### 7. Git diff summary (this round)

```
 SPIC.MauiBlazorApp/SPIC.MauiBlazorApp.Shared/Components/Shell/TopbarUserMenu.razor | 12 +++++++++++-
 1 file changed, 11 insertions(+), 1 deletion(-)
```
Exactly one file, exactly the computed property and its one call site. No unrelated functionality, permission, or database change in this round.

### 8. Remaining risks / unverified items (this round)

1. Live visual verification not performed (see Build/Test section above) — recommend a quick login check as SAS Admin, Office ID, and one designation-less account.
2. If any other screen in the app independently re-displays "role + designation" using its own separate binding (rather than this shared component), it was not found by this search and would need to be reported separately — none were found during this investigation.

---

## UPDATE 3 — Designation renaming (Farm Admin → SAS Admin, Farm Office → Office ID)

**Confirmation of prior round's fix:** the client confirmed menu visibility, role-based dashboards, and existing workflows are now working correctly for both FarmAdmin and FarmOffice logins (UPDATE 2's permission grant and dashboard-tab reasoning holds).

### 1. Database records verified before renaming

Read-only query against `spicone` (`103.14.121.144:30001`, not `spiconelive`) before any change:
```
Id=25  Name='Farm Admin'   IsActive=True   RoleAccess: 32 tokens (Farm set + PannaiSeithiAdmin.*)
Id=26  Name='Farm Office'  IsActive=True   RoleAccess: 28 tokens (Farm set + PannaiSeithiOffice.*)
```
No existing designation was already named "SAS Admin" or "Office ID" (checked, zero rows) — no naming collision. Employees holding these designations, confirmed unchanged throughout: exactly one user per designation (`FarmAdmin`→25, `FarmOffice`→26), both `Role=15` (`CommonRole`), both with `StateId=RegionId=HeadquartersId=0` (no geography — same as UPDATE 2's finding, untouched).

### 2. Rename applied (same `Id`, same `RoleAccess`, same `IsActive`, same employee mappings)

Took a fresh `pg_dump` backup (`_backups/spicone_pre_designation_rename_20261221_120101.dump`, verified via `pg_restore -l`), then ran, inside one transaction with a programmatic pre-commit integrity check (`RoleAccess`/`IsActive` compared before vs. after, abort-and-rollback if either changed):
```sql
UPDATE "Designations" SET "Name" = 'SAS Admin' WHERE "Id" = 25;
UPDATE "Designations" SET "Name" = 'Office ID' WHERE "Id" = 26;
```
**Before → after, verified post-commit:**
| Id | Name before | Name after | IsActive | RoleAccess |
|---|---|---|---|---|
| 25 | Farm Admin | **SAS Admin** | unchanged (True) | unchanged (same 32 tokens, confirmed byte-for-byte) |
| 26 | Farm Office | **Office ID** | unchanged (True) | unchanged (same 28 tokens, confirmed byte-for-byte) |

Also confirmed unchanged: total `Designations` row count (30, same as before — an `UPDATE` on 2 existing rows, no insert/delete), the two employees' `DesignationId`/`AppRole`/`IsActive` (`AppUsers` table), and their `Employeelogins` geography (`StateId/RegionId/HeadquartersId` still `0/0/0`, untouched). No migration was created or needed — `Designation.Name` is a plain data column, not a schema element.

### 3. Codebase reference review — what was and wasn't changed, and why

Searched the entire solution for `FarmAdmin`, `FarmOffice`, `Farm Admin`, `Farm Office`, `ADMIN SAS`, `SAS Admin`, `Office ID` (not a blind global replace — each hit reviewed individually before deciding).

**Confirmed: no code anywhere branches on the designation's literal name string.** All authorization is via `Designation.RoleAccess` tokens (`PannaiSeithiAdmin`/`PannaiSeithiOffice`/`ProductRateApprovals`/etc.) resolved through `RoleAccessPermissions.HasPage()`, never a `Designation.Name == "Farm Admin"` style comparison. This means **the rename alone, with zero code changes, already correctly updates every normal-path user-facing display** of the designation name: the Designation Management grid, the Employee Registration designation-selection dropdown, and anywhere `LoginState.DesignationName` is shown generically — all of these read `Designation.Name` live from the database, not a hardcoded string.

**Updated (comment-only / content-only, no logic changes), since these describe the renamed designations by name for documentation accuracy:**
| File | What changed |
|---|---|
| `SpicAPI/Controllers/FarmProductController.cs` | 8× `Farm Admin`→`SAS Admin`, 6× `Farm Office`→`Office ID` in `///`/`//` doc comments only (class doc + 7 inline comments describing which role needs which permission) |
| `Spic.Infrastructure/Data/AppDbContext.cs` | 1 comment: `(Farm Admin / Farm Office)` → `(SAS Admin / Office ID)` |
| `SPIC.Core/Entities/FarmProduct.cs` | 2 doc comments (plus one "A"→"An" grammar fix created by the substitution) |
| `SPIC.MauiBlazorApp.Shared/Services/FarmProductIcons.cs` | 1 comment |
| `SPIC.MauiBlazorApp.Shared/Pages/Sas/farm/ProductRateManagement.razor`, `ProductRateApprovals.razor`, `FarmProductMaster.razor` | 1 doc-comment block each (`@* ... *@`), describing which role the page is for |
| `SPIC.Core/HelpContent/farm-operations/guide.{en,hi,mr,ta,te}.md` | 15× `Farm Admin`→`SAS Admin`, 6× `Farm Office`→`Office ID` per file (identical counts across all 5 languages, confirming these are parallel-structured files). These are genuinely user-facing — rendered inside the in-app Help Desk for the Farm Operations topic. The non-English files embed the role names as untouched English proper nouns inline in native-script sentences (confirmed before editing), so this was a literal string substitution, not a translation — no grammar/wording in the surrounding Hindi/Marathi/Tamil/Telugu text was touched. |

**Deliberately left unchanged, with reasoning:**
- `SpicAPI/Controllers/FarmReportController.cs:352` — `currentUserName = "Farm Office";`, a last-resort runtime fallback used only when *both* `User.Identity?.Name` and the submitted DTO's author field are empty (an edge case that essentially never fires for a real logged-in user, since `Identity.Name` is always populated). Editing this touches live Farm-workflow submission logic for a label that will almost never actually render — left alone per "Do not change the existing Farm workflow."
- `SPIC.MauiBlazorApp.Shared/Pages/Sas/farm/FifteenDaysEntry.razor:2493-2494,3361` and `FarmDashboard.razor:733` — similar generic placeholder fallbacks (`"Farm Officer"`, `"Rajesh Kumar (Farm Officer)"`, `SubmittedBy = LoginState.DesignationName ?? "Farm Office"`, `DisplayName => ... ?? "Farm Office"`), all gated behind "no designation/username at all" conditions, not tied to our two specific renamed records, and all inside the protected Farm module. The real path — `LoginState.DesignationName` itself — already resolves to "SAS Admin"/"Office ID" live from the database for the two actual users; these fallbacks only matter for a hypothetical designation-less account, which neither `FarmAdmin` nor `FarmOffice` is.
- **"ADMIN SAS"** — the Pannai Seithi module's own long-standing internal role display label (dashboard title "ADMIN SAS Dashboard", tab label, `PannaiSeithiApi.Views()`'s `("admin", "ADMIN SAS")` entry, numerous `PannaiSeithiController.cs` comments) was investigated and **deliberately left untouched**. It is a distinct, independent, pre-existing Pannai Seithi concept — the *view name* for whoever holds the `PannaiSeithiAdmin` permission token, completely decoupled from which `Designation` happens to hold that token. It never read "Farm Admin" or "Farm Office" to begin with, so the client's instruction "update applicable designation names and user-facing labels to SAS Admin and Office ID" does not apply to it — renaming it would be a much larger, unrequested change touching dashboard titles/breakdown labels across the entire Pannai Seithi module, explicitly against "do not redesign or refactor the existing working functionality."
- Internal permission tokens (`PannaiSeithiAdmin`, `PannaiSeithiOffice`, `ProductRateApprovals`, `FarmProductMaster`, `productRateManagement`), the `AppRole` enum, API routes (`/FarmProductMaster`, `/ProductRateApprovals`, etc.), class names (`FarmProductController`, `FarmReportController`, `FarmProduct` entity), and the "Farm" menu label itself (SAS > **Farm** > ...) — none renamed, per explicit restriction. The Farm *module* keeps its name; only the two *designations* (who holds the permissions) were renamed.

### 4. Build and test results

- `dotnet build SpicAPI.csproj -c Release`: **0 errors**, 188 warnings (all pre-existing `CA1416` platform-reachability notices in unrelated PDF-conversion code, untouched this round).
- `dotnet build SPIC.MauiBlazorApp.Shared.csproj -c Release`: **0 errors**, 93 warnings (all pre-existing `CS0414` unused-field notices, untouched this round).
- **Not performed — explicitly flagged:** no live login as `FarmAdmin`/`FarmOffice` was done after the rename. Per UPDATE 2's finding, `Designation.RoleAccess`/`DesignationName` are cached in session storage at login — **an already-logged-in session must log out and back in** to see the new designation name reflected in `LoginState.DesignationName`, the Designation Management grid refresh, and anywhere else it's displayed. A page refresh alone is not sufficient.
- Not performed: visual confirmation of the Designation Management grid and Employee Registration dropdown actually rendering "SAS Admin"/"Office ID" in a browser (expected to work automatically since both read `Designation.Name` live, but not personally observed).
- Not performed: opening the Help Desk Farm Operations guide in the app to visually confirm the updated lane titles/text render correctly in all 5 languages (content was reviewed as a diff, not rendered).

### 5. Git diff summary (this round)

```
 SPIC.Core/Entities/FarmProduct.cs                              |  4 +--
 SPIC.Core/HelpContent/farm-operations/guide.en.md              | 38 ++++++------
 SPIC.Core/HelpContent/farm-operations/guide.hi.md              | 38 ++++++------
 SPIC.Core/HelpContent/farm-operations/guide.mr.md              | 38 ++++++------
 SPIC.Core/HelpContent/farm-operations/guide.ta.md              | 38 ++++++------
 SPIC.Core/HelpContent/farm-operations/guide.te.md              | 38 ++++++------
 .../Pages/Sas/farm/FarmProductMaster.razor                     |  2 +-
 .../Pages/Sas/farm/ProductRateApprovals.razor                  |  4 +--
 .../Pages/Sas/farm/ProductRateManagement.razor                 |  4 +--
 .../Services/FarmProductIcons.cs                                |  2 +-
 Spic.Infrastructure/Data/AppDbContext.cs                        |  2 +-
 SpicAPI/Controllers/FarmProductController.cs                    | 22 ++++----
 12 files changed, 115 insertions(+), 115 deletions(-)
```
Every line in every file above is a comment or Markdown help-content line — confirmed by reading each diff hunk individually, not inferred. No controller logic, DTO, entity schema, enum, permission token, route, or class name changed. `NavMenu.razor` and the two CSS files are unchanged from the prior round (not re-touched this round). The only database change is the two `Designations.Name` `UPDATE`s above, backed up first and integrity-checked in-transaction before commit.

### 6. Remaining risks / unverified items (this round)

1. Live login/visual verification not performed (see Build/Test section) — same session-cache caveat as UPDATE 2 applies here too.
2. If any other part of the application (outside the files searched) displays a designation name from a source other than `Designation.Name` — e.g. a hardcoded report template, an exported PDF/Excel header, or a third-party integration — it was not found by this search and would need a separate report if discovered.
3. The hardcoded Farm-workflow fallback strings listed under "deliberately left unchanged" will still display the literal text "Farm Office"/"Farm Officer" in the rare edge case where a user has no `DesignationName`/`UserName` at all — this is pre-existing behavior, not introduced or worsened by this round, but now technically inconsistent with the renamed designation if that edge case is ever hit for these two specific users (which it won't be, since both have a `DesignationName` and `UserName` set).

---

## UPDATE 2 — Corrections round (dashboard tabs / missing menu / sidebar text wrapping)

### Issue 1 — ADMIN SAS / Office ID dashboard tabs

**Root cause: no code defect.** `PannaiSeithiDashboard.razor:76` only renders the tab bar `@if (_views.Count > 1)`, and `_views` (`PannaiSeithiApi.Views(_me)`, `PannaiSeithiApi.cs:43-54`) is built purely from the caller's own `PsMeDto` flags (`IsAdminSas`/`IsHod`/`IsStateMdo`/`IsSmm`/`IsRm`/`IsField`/`IsOffice`). A designation holding **exactly one** Pannai Seithi permission token produces a `_views` list of length 1 → **no tab bar renders at all**, and `_view` is set via `PannaiSeithiApi.DefaultView(_me)` (`:40-41`) straight to that one view. The two tabs the client observed only appear for an account holding **both** `PannaiSeithiAdmin` and `PannaiSeithiOffice` (or `AppRole.Admin`/`SuperAdmin`, which bypasses both `IsAdminSasAsync()` and `IsOfficeAsync()` via their `IsSuper()` OR-clause, `PannaiSeithiController.cs:95-96,101-102`) — almost certainly how this was originally observed (tested with an Admin/SuperAdmin account, which legitimately holds both, exactly the case the client asked to be preserved and reported separately rather than silently restricted).
**Fix applied: none required.** Once Farm Admin holds only `PannaiSeithiAdmin` and Farm Office holds only `PannaiSeithiOffice` (Issue 2's grant, applied this round), both automatically land directly on their single dashboard with no tab selector — verified by code trace, not by changing any dashboard code.
**URL/query tampering:** already blocked both ways before this round, no change made. Client: `PannaiSeithiDashboard.razor:479` — `_view = _views.Any(v => v.View == requested) ? requested : DefaultView(_me)` — a `?view=office` request from a user whose `_views` is only `[admin]` is silently ignored, falling back to the default. Server: `Dashboard()` (`PannaiSeithiController.Dispatch.cs:285-286`) independently 403s any `view` not in that caller's own `allowed` list, computed fresh server-side every request — the client-side fallback is a UX nicety, never the actual gate.
**Admin/SuperAdmin dual-view behavior — reported, not changed:** an account with `AppRole.Admin`/`SuperAdmin` (or any designation explicitly granted both `PannaiSeithiAdmin` and `PannaiSeithiOffice`) will continue to see both tabs and can switch between them — this is existing, intentional multi-role behavior, left completely untouched per the explicit instruction not to silently remove it.

### Issue 2 — Pannai Seithi menu missing for FarmAdmin/FarmOffice

**Root cause, confirmed by direct read-only query against `spicone` (host `103.14.121.144:30001`, not `spiconelive`):** `Designation.Id=25` ("Farm Admin") and `Id=26` ("Farm Office") still held **zero** `PannaiSeithi*` tokens — the grant proposed in the first implementation round (UPDATE below) was reported but never applied. `PannaiSeithiAccess.Menu(loginState)` (and the server-side `IsAdminSasAsync()`/`IsOfficeAsync()` it mirrors) correctly returned empty for both users, so `PannaiMenu.Count > 0` was false and the Pannai Seithi `<li>` never rendered in `NavMenu.razor`'s SAS block — this is the existing, correct gate working exactly as designed on an ungranted designation, not a bug in `NavMenu.razor`, `PannaiSeithiAccess.cs`, or the sidebar visibility conditions.

Confirmed `FarmAdmin`/`FarmOffice` are real `Designation` rows (not `AppRole` values) — same finding as the first round, re-verified fresh this round rather than assumed.

**Permission caching / authentication refresh behavior — investigated, one operational note:** `Designation.RoleAccess` is fetched once at login and cached client-side in session storage (`ISessionStore`/`SessionKeys.RoleAccess`), restored into `LoginState.AllowedPages` by `PageGuard.razor:27-30`, `MainLayout.razor:435/506`, and `SessionPersistence.cs:92/127/163` — it is **not** re-fetched from the server on every page navigation. **Consequence: an already-logged-in `FarmAdmin`/`FarmOffice` session will not see the new Pannai Seithi menu until that session logs out and back in** (a page refresh alone reloads the cached session value, not a fresh server lookup). This is pre-existing, standard behavior, unrelated to any bug — flagged here only so the validation step isn't mistaken for a failure.

**Grant applied this round** (approved explicitly before execution): took a verified `pg_dump` backup (`_backups/spicone_pre_pannai_farm_grant_20261221_114332.dump`, 14.67 MB, listable via `pg_restore -l`), then ran, inside a single transaction:
```sql
UPDATE "Designations" SET "RoleAccess" = "RoleAccess" || ',PannaiSeithiAdmin.View,PannaiSeithiAdmin.Entry,PannaiSeithiAdmin.Update,PannaiSeithiAdmin.Delete' WHERE "Id"=25;
UPDATE "Designations" SET "RoleAccess" = "RoleAccess" || ',PannaiSeithiOffice.View,PannaiSeithiOffice.Entry,PannaiSeithiOffice.Update,PannaiSeithiOffice.Delete' WHERE "Id"=26;
```
Verified post-commit: exactly these two designations now hold any `PannaiSeithi*` token (`SELECT "Id","Name" FROM "Designations" WHERE "RoleAccess" ILIKE '%PannaiSeithi%'` → `[(25,'Farm Admin'),(26,'Farm Office')]`); total `Designations` row count unchanged at 30 (an `UPDATE` on two existing rows, no insert/delete); no `PannaiSeithiHod` token added to either, per the explicit restriction. Existing Farm tokens on both rows are untouched — confirmed by diffing the full before/after `RoleAccess` strings, the only change is the appended suffix.

**No code change was needed for the menu to appear** — `NavMenu.razor`'s `PannaiMenu.Count > 0` gate (from the first round) and `PannaiSeithiAccess.Menu()` already do exactly the right thing once the designation holds the token; this was purely a missing data grant, now applied.

### Issue 3 — Sidebar text wrapping and alignment

**Root cause, confirmed by direct inspection — a regression introduced by the first implementation round (UPDATE below), isolated and reproducible:** before that round, "Pannai Seithi" and "Publicity" were each their own **single-level** collapsible group (one `.submenu-list` of indentation). Nesting them inside SAS made their items **two levels deep** (`SAS`'s own `.submenu-list` → "Pannai Seithi"/"Publicity"'s own nested `.submenu-list`), and the shared submenu CSS (`SettingTreeLayout.css`, which loads after `Layout.css` and wins for the desktop sidebar; `Layout.css`'s own `.offcanvas-body .submenu-link` wins on mobile by higher specificity) had only ever been built for one level — it stacks a flat `margin: 0 0 16px 28px` on the `<ul>` plus `padding: 10px 0 10px 24px` on each link, unconditionally, at every depth. A confirmed line-by-line scan of the entire file found **no other group in the application nests a second `.submenu-list` inside a `.submenu-item`** — SAS's three children are the only place this ever happens, so the squeeze was isolated to exactly the labels the client listed (all Pannai Seithi/Publicity submenu items).

Combined with the existing `word-break: break-word` rule on `.submenu-link` (both `SettingTreeLayout.css:67` and `Layout.css`'s offcanvas variant), the doubled indentation left so little width for the label that even short, common words ("Dashboard") were forced to split mid-character rather than wrap at a word boundary — `break-word`'s actual browser behavior breaks anywhere necessary to avoid overflow, not just between words.

**Fix applied (two minimal, reusable CSS changes, no per-menu-name rules, no Razor/markup change):**
1. `SettingTreeLayout.css` `.submenu-link` and `Layout.css` `.offcanvas-body .submenu-link`: replaced `word-break: break-word` with `overflow-wrap: break-word; word-break: normal;` — wraps at whole-word boundaries first, only breaking a single word mid-character as a last resort if that one word alone cannot fit the full line width. This alone fixes the majority of the reported cases.
2. `SettingTreeLayout.css`: added `.submenu-list .submenu-list { margin: 0 0 8px 14px; }` and `.submenu-list .submenu-list .submenu-link { padding-left: 14px; }` (plus the offcanvas equivalents, `0 0 6px 12px` / `padding-left: 10px`) — keyed purely off CSS nesting depth via a descendant selector, so it automatically applies to *any* current or future two-level group and never matches the existing one-level groups (Compliance, Schemes, Settings, Subsidy, SDWA, MD Portal, JMDO, Sales Audit, DemoDocumentation) — confirmed none of those nest a second `.submenu-list`, so none of them are affected by this change.

**Preserved, unchanged, confirmed by inspection:** icon size/shrink (`.SideBariconimg` already carries `flex-shrink: 0` globally, untouched), chevron alignment (`.chevron-icon`'s own rules, untouched), active-state highlighting (`.submenu-link.active`, untouched), the curved tree-line connector decorators (`.submenu-item::before`/`::after`, untouched — they draw correctly at the new smaller offset since they're relative to each item, not a fixed pixel value), the tablet responsive breakpoint block, and the offcanvas/mobile sidebar panel width. No sidebar width adjustment was needed — the margin-stacking fix alone recovered enough width that a global width change wasn't necessary, avoiding any risk to main-content alignment.
**Not verified in a live browser** — this was confirmed by full CSS rule tracing (specificity, load order, selector matching) and a clean build, not by rendering the sidebar at each breakpoint. Flagged explicitly below.

### Files modified this round

| File | Change |
|---|---|
| `SPIC.MauiBlazorApp/SPIC.MauiBlazorApp.Shared/wwwroot/css/SettingTreeLayout.css` | `.submenu-link` word-wrap fix; new `.submenu-list .submenu-list` (+ offcanvas variant) second-level indent reduction |
| `SPIC.MauiBlazorApp/SPIC.MauiBlazorApp.Shared/wwwroot/css/Layout.css` | `.offcanvas-body .submenu-link` word-wrap fix (same reasoning, higher-specificity mobile rule) |
| *(database, not a file)* `Designations.RoleAccess` for `Id=25` and `Id=26` | Issue 2's grant, applied after explicit approval |

**No `.razor`, `.cs`, controller, DTO, entity, or migration file was touched this round.** `NavMenu.razor` is unchanged from the first implementation round (its `AnySasAccessible`/`PannaiMenu.Count > 0`/`AnyPublicityAccessible` gates already needed no modification for any of these three issues).

### Build and test results

- `dotnet build SPIC.MauiBlazorApp.Shared.csproj -c Release`: **0 errors**, 2 warnings (both pre-existing: `NU1903` advisory, unrelated). CSS files are static assets — the build confirms no Razor/C# regression, not that the CSS renders correctly.
- **Not performed — explicitly flagged, not claimed as resolved:**
  1. No live login as `FarmAdmin` or `FarmOffice` was performed, before or after the permission grant. Recommended check: log out/in as each (session-cache note above), confirm "SAS > Pannai Seithi" now appears, confirm it shows only the single correct dashboard (ADMIN SAS for Farm Admin, Office ID for Farm Office) with no tab bar, and confirm attempting `?view=` the other one redirects back to the authorized view.
  2. No live browser check of the sidebar at desktop/tablet/mobile/collapsed widths was performed — the CSS fix is verified by rule tracing and build only.
  3. No check that an existing Admin/SuperAdmin test account still sees both tabs correctly (expected to be unaffected, since nothing in `PannaiSeithiDashboard.razor`, `PannaiSeithiApi.cs`, or `PannaiSeithiController.cs` was touched this round — but not personally observed).

### Git diff summary (this round)

```
 SPIC.MauiBlazorApp/SPIC.MauiBlazorApp.Shared/wwwroot/css/Layout.css            |  4 +-
 SPIC.MauiBlazorApp/SPIC.MauiBlazorApp.Shared/wwwroot/css/SettingTreeLayout.css | 38 ++++++++++++++++++++---
```
`NavMenu.razor`'s diff is unchanged from the prior round (not re-touched). No controller, DTO, entity, or migration file appears in this round's diff. The only database change is the two `Designations.RoleAccess` `UPDATE`s above, backed up first and verified after.

### Remaining risks / unverified items (this round)

1. Live login verification (both the permission grant and the CSS fix) has not been performed — see Build/Test section.
2. The already-logged-in-session caching behavior means a tester who doesn't log out/in first may incorrectly conclude the permission grant "didn't work."
3. If any designation besides `Id=25`/`26` is later granted both `PannaiSeithiAdmin` and `PannaiSeithiOffice` (intentionally or by mistake), it will see both dashboard tabs again — this is correct, existing, by-design behavior (not a defect), but worth knowing if a future tester is confused by it.

---

## UPDATE — Implementation (revised requirements)

### What changed from the original ask

The original ask (sections 0–7 below) proposed moving Pannai Seithi's menu under SAS and reusing "FarmAdmin"/"FarmOffice" permissions, pending confirmation that those designations actually exist. The revised requirements:

1. Keep the existing SAS Farm module (business logic, approvals, designations) **completely untouched**.
2. **Confirmed** `FarmAdmin`/`FarmOffice` are real `Designation` rows (not a hardcoded `AppRole`) — verified directly against the `spicone` dev/staging database (read-only query, no production `spiconelive` access). Grant them the existing `PannaiSeithiAdmin`/`PannaiSeithiOffice` permission tokens — **proposed only, not yet applied** (see "Permission change awaiting approval" below).
3. Keep the entire existing Pannai Seithi workflow (HOD/State MDO/SMM/RM/Field/Admin/SuperAdmin) completely unchanged.
4. Reorganize the sidebar: SAS → Farm / Pannai Seithi / Publicity (in that order), each independently expandable, removing the old standalone Pannai Seithi and Publicity entries.
5. SAS parent menu visible to anyone authorized for at least one of the three children; nesting a module under SAS must not grant access to the others.
6. Publicity gets sidebar relocation only — zero change to its controllers, services, permissions, workflows, or data.

### Verified FarmAdmin / FarmOffice designation details (read-only query against `spicone`, host `103.14.121.144:30001`, **not** `spiconelive`)

```sql
SELECT "Id","Name","IsActive","RoleAccess" FROM "Designations" WHERE "RoleAccess" ILIKE '%productRateManagement%' OR ...
```

| Designation | Id | Active | Current `RoleAccess` tokens |
|---|---|---|---|
| **Farm Admin** | 25 | true | `FarmDashboard.*`, `FifteenDaysEntry.*`, `ProductRateApprovals.*`, `FarmProductMaster.*`, `InventorySummary.*`, `IncomeSummary.*`, `ExpenseSummary.*` (28 tokens) |
| **Farm Office** | 26 | true | `FarmDashboard.*`, `productRateManagement.*`, `FifteenDaysEntry.*`, `InventorySummary.*`, `IncomeSummary.*`, `ExpenseSummary.*` (24 tokens) |

Confirms the client's terminology exactly matches real `Designation.Name` values — no ambiguity, no "IT Admin"-style superuser designation was conflated in (that one was separately found holding nearly every token in the system, including unrelated modules, and was correctly excluded).

**Users currently holding these designations** (exactly one each):
| DesignationId | UserName | AppRole (`Employeelogins.Role`) | StateId/RegionId/HeadquartersId | ZoneId |
|---|---|---|---|---|
| 25 (Farm Admin) | `FarmAdmin` | `15` = `CommonRole` | 0 / 0 / 0 | 0 |
| 26 (Farm Office) | `FarmOffice` | `15` = `CommonRole` | 0 / 0 / 0 | 0 |

Neither user holds `AppRole.Admin`/`SuperAdmin`/`SMD`/`SMM`/`RM`/`MDHOD` — so granting them `PannaiSeithiAdmin`/`PannaiSeithiOffice` activates **only** the designation-based ADMIN SAS / Office ID paths in `PannaiSeithiController.cs` (`IsAdminSasAsync()`/`IsOfficeAsync()`), never any geography-scoped role (`IsStateMdo()`, `IsSmm()`, `IsRm()`, `IsField()` all remain false for these users) — exactly the "do not automatically grant HOD permissions to FarmAdmin" and "no duplicate/unnecessary AppRole" requirements.

**Geography scope verified — FarmOffice has none set** (`StateId=0, RegionId=0, HeadquartersId=0, RegionIds=null, HeadquartersIds=null`). Checked the exact code this flows into: `PannaiSeithiController.cs:118-131` (`OfficeRegionIdsAsync`) —
```csharp
/// Regions an Office ID user works on: null = all regions, granted ONLY to ADMIN SAS /
/// Admin / SuperAdmin. Otherwise the user's own region claims, else the regions of their state
/// claim, else NONE - a Office ID login with no location set sees nothing until one is set.
private async Task<List<int>?> OfficeRegionIdsAsync()
{
    if (_officeRegionsLoaded) return _officeRegions;
    _officeRegionsLoaded = true;
    if (IsSuper() || await IsAdminSasAsync()) return _officeRegions = null;
    var regions = MyRegionIds();
    if (regions.Count > 0) return _officeRegions = regions;
    var state = MyStateId();
    if (state > 0) return _officeRegions = await _db.Regions.AsNoTracking().Where(r => r.StateId == state).Select(r => r.Id).ToListAsync();
    return _officeRegions = new List<int>();   // <- empty list, NOT null: "sees nothing", never "sees everything"
}
```
Since the `FarmOffice` user would hold `PannaiSeithiOffice` (not `PannaiSeithiAdmin`), the `IsAdminSasAsync()` short-circuit at line 125 does **not** apply to it — it falls through to the empty-list branch. `OfficeCoversRegionAsync` (`:133-138`) then does `scope is null || scope.Contains(r)`; an empty list makes `Contains` always false, so **zero regions are covered** — verified, not assumed. **No code change was needed here** — this safety guarantee already existed. Practical consequence: granting `PannaiSeithiOffice` to the Farm Office designation today would let that user see the Office-ID dashboard/menu but **operate on nothing** until a State or Region is actually assigned to them (via `Employeelogins`) — this is a required follow-up **data** decision for whoever approves the permission grant, not a code gap.

### Permission change awaiting approval (not yet applied)

Per the explicit restriction "do not automatically update shared designation records without showing the affected users and obtaining approval" and "provide the exact existing and proposed permission values separately," here is the exact change, **not yet executed**:

**Farm Admin (Designation.Id = 25)** — add 4 tokens (`PannaiSeithiAdmin.*`), nothing else touched, nothing removed:
- Existing (28 tokens): `FarmDashboard.View,FarmDashboard.Entry,FarmDashboard.Update,FarmDashboard.Delete,FifteenDaysEntry.View,FifteenDaysEntry.Entry,FifteenDaysEntry.Update,FifteenDaysEntry.Delete,ProductRateApprovals.View,ProductRateApprovals.Entry,ProductRateApprovals.Update,ProductRateApprovals.Delete,FarmProductMaster.View,FarmProductMaster.Entry,FarmProductMaster.Update,FarmProductMaster.Delete,InventorySummary.View,InventorySummary.Entry,InventorySummary.Update,InventorySummary.Delete,IncomeSummary.View,IncomeSummary.Entry,IncomeSummary.Update,IncomeSummary.Delete,ExpenseSummary.View,ExpenseSummary.Entry,ExpenseSummary.Update,ExpenseSummary.Delete`
- Proposed (32 tokens, = existing + `,PannaiSeithiAdmin.View,PannaiSeithiAdmin.Entry,PannaiSeithiAdmin.Update,PannaiSeithiAdmin.Delete`)
- **No** `PannaiSeithiHod` token included — per the explicit "do not automatically grant HOD permissions to FarmAdmin."
- Effect: this designation's one current user (`FarmAdmin`) gains ADMIN SAS access — Plans/Issues/Receipt Stock management, Hod-level allocation, admin dashboard view — with zero change to any existing Farm token.

**Farm Office (Designation.Id = 26)** — add 4 tokens (`PannaiSeithiOffice.*`), nothing else touched, nothing removed:
- Existing (24 tokens): `FarmDashboard.View,FarmDashboard.Entry,FarmDashboard.Update,FarmDashboard.Delete,productRateManagement.View,productRateManagement.Entry,productRateManagement.Update,productRateManagement.Delete,FifteenDaysEntry.View,FifteenDaysEntry.Entry,FifteenDaysEntry.Update,FifteenDaysEntry.Delete,InventorySummary.View,InventorySummary.Entry,InventorySummary.Update,InventorySummary.Delete,IncomeSummary.View,IncomeSummary.Entry,IncomeSummary.Update,IncomeSummary.Delete,ExpenseSummary.View,ExpenseSummary.Entry,ExpenseSummary.Update,ExpenseSummary.Delete`
- Proposed (28 tokens, = existing + `,PannaiSeithiOffice.View,PannaiSeithiOffice.Entry,PannaiSeithiOffice.Update,PannaiSeithiOffice.Delete`)
- Effect: this designation's one current user (`FarmOffice`) gains Office ID access — Verify Collections, Clarification requests, Subscriber Data Entry, Subscription registration/renewal, Dispatch processing, Label generation/printing, applicable dashboard/reports — **but sees zero data until a State/Region is assigned** to this user's `Employeelogins` row (see geography finding above). **This geography assignment is a separate, explicit data decision not included in this change** — flag to the business owner before or immediately after granting the permission, otherwise the Farm Office user will see an empty Office ID dashboard and conclude the grant "didn't work."

All 4 action-suffix tokens (`View/Entry/Update/Delete`) are proposed per page for visual consistency with every other token already in these two CSVs and with the Designation screen's per-action checkbox grid — functionally, `RoleAccessPermissions.HasPage()` only checks for the presence of *any* action token for that page (`RoleAccessPermissions.cs:43-49`), so a single token would technically suffice, but a half-ticked checkbox row would look inconsistent/broken in the `/Designation` UI.

**This permission change has NOT been applied to the database.** Say the word and it will be executed as a single `UPDATE "Designations" SET "RoleAccess" = '<proposed>' WHERE "Id" = 25/26` per designation, with a pre-backup, exactly like prior migration tickets in this session.

### Updated Pannai Seithi workflow (unchanged logic, two new entry designations)

```
ADMIN SAS (AppRole.Admin/SuperAdmin bypass, OR Designation→PannaiSeithiAdmin — now including Farm Admin, pending approval)
  → HOD (AppRole.MDHOD, OR Designation→PannaiSeithiHod — unchanged, NOT granted to Farm Admin)
    → State MDO (AppRole.SMD)
      → SMM (AppRole.SMM)
        → RM (AppRole.RM)
          → Field (AppRole.MO/RMD/MDO/JMDO)
            → Office ID (Designation→PannaiSeithiOffice — now including Farm Office, pending approval, geography permitting)
              → Subscriber Entry → Dispatch
```
Every status transition, allocation validation, registration-number sequence, subscription calculation, and dispatch rule inside `PannaiSeithiController.cs` and its four partials is **byte-for-byte unchanged** — zero lines touched in any controller, DTO, or entity this turn. The only thing that changes (once the permission grant above is approved and applied) is *which designations* can enter the ADMIN SAS / Office ID doors — the doors and everything behind them are identical.

### Files modified and why

| File | Change | Reason |
|---|---|---|
| `SPIC.MauiBlazorApp/SPIC.MauiBlazorApp.Shared/Layout/NavMenu.razor` | Removed the two standalone "Pannai Seithi" and "Publicity" collapsible blocks (previously top-level siblings of SAS). Widened the SAS wrapper's gate from `loginState.IsAdmin && AnyFarmAccessible` to a new `AnySasAccessible` (`AnyFarmAccessible \|\| PannaiMenu.Count > 0 \|\| AnyPublicityAccessible`). Nested Farm / Pannai Seithi / Publicity as three independently-gated, independently-toggled `<li>` children inside SAS, in that exact order. Removed the now-dead `IsAdmin`-only flat `FarmMenuLinks` fallback (Farm now always renders nested under SAS for whoever can see it, fixing the pre-existing inconsistency where non-admin Farm designation holders saw a flat list instead of "SAS > Farm" — this was flagged as an open question in the original investigation's §6). Added `TogglePannaiMenu()` (mirrors `ToggleFarmMenu`'s auto-open-parent behavior) and updated `TogglePublicityMenu()` the same way. | This is the entire code change required by Requirement 4/5 — no controller, DTO, entity, or other Razor file needed touching. |

No other file was touched. `SPIC.MauiBlazorApp.Shared/Services/PannaiSeithiAccess.cs`, `RouteAccess.cs`, every Pannai Seithi/Publicity/Farm controller, DTO, and entity are byte-for-byte unchanged (confirmed via `git diff --stat`, see Build/Test section).

**Deliberately NOT touched:** `SPIC.MauiBlazorApp.Shared/Components/Shell/MobileSidebar.razor` — it has its own independent, duplicate `AnyFarmAccessible`/`FarmMenuLinks` properties (not shared with `NavMenu.razor`) and has never exposed Pannai Seithi or Publicity menus at all on that surface; touching it would be new scope beyond "the standalone Pannai Seithi and Publicity menu entries" the client asked to deduplicate (those only ever existed in `NavMenu.razor`).

### Build and regression test results

- `dotnet build SPIC.MauiBlazorApp.Shared.csproj -c Release`: **0 errors**, 149 warnings, all pre-existing and unrelated (confirmed by content — `CS0414` unused-field, `CS8618`/`CS8602`/`CS8604` nullability, none in `NavMenu.razor`).
- **Not performed, and explicitly flagged per the instruction not to claim role-based verification from a build alone:** no live login as `FarmAdmin`, `FarmOffice`, or any Pannai Seithi role was performed in this turn. The sidebar code change was verified by full read-through and diff review, not by rendering it in a browser under each role. A live check is recommended before considering this done:
  1. Log in as the existing `FarmAdmin`/`FarmOffice` users (no permission change applied yet) — confirm Farm renders nested under "SAS > Farm" exactly as before, with identical Farm functionality, and that neither currently sees a Pannai Seithi or Publicity entry (since neither holds those tokens yet).
  2. Log in as an existing Pannai Seithi-only role (e.g., an `AppRole.SMD`/State MDO account) — confirm "SAS > Pannai Seithi" now appears (previously a top-level "Pannai Seithi" entry) with identical submenu items/links, and that **no** "Farm" or "Publicity" child appears for this user.
  3. Log in as an existing Publicity-only designation — confirm "SAS > Publicity" now appears with identical submenu items/links (Publicity Request / Review / Material Master / Delivery Addresses, per whatever that designation already holds), and no Farm/Pannai Seithi child appears.
  4. Confirm a user with zero access to all three sees no "SAS" entry at all.
  5. Confirm expand/collapse of each child is independent (opening Pannai Seithi doesn't collapse Farm or Publicity, and vice versa).
  6. After the permission grant (once approved) — log in as `FarmAdmin`/`FarmOffice` again and confirm the new Pannai Seithi child now appears with exactly the ADMIN SAS / Office ID menu items, and that Farm's own menu/behavior is still byte-for-byte identical.

### Git diff summary (confirms unrelated functionality untouched)

```
 SPIC.MauiBlazorApp/SPIC.MauiBlazorApp.Shared/Layout/NavMenu.razor | 231 +++++++++------------
 1 file changed, 94 insertions(+), 137 deletions(-)
```
Only `NavMenu.razor` changed. No controller, DTO, entity, migration, `MobileSidebar.razor`, `ShellNavigation.cs`, `PannaiSeithiAccess.cs`, or `RouteAccess.cs` file was modified. No database write was executed (the only DB activity this turn was read-only `SELECT`s against `spicone`, confirmed via `current_database()`; `spiconelive` was never connected to).

### Remaining risks / unverified items

1. **No live-login verification performed** (see Build/Test section) — this is the single biggest open item before calling this "done."
2. **Permission grant not yet applied** — awaiting explicit approval on the exact before/after `RoleAccess` values shown above.
3. **FarmOffice's missing geography** will make its new Pannai Seithi Office access functionally empty (zero regions) until a State/Region is assigned — a business decision, not a code defect, but will look like "nothing happens" to whoever tests it first if not communicated.
4. **Search-bar auto-expand behavior**: Farm's `ShowFarmExpanded` auto-opens on a matching search term (`AnyFarmItemMatches`); Pannai Seithi's and Publicity's own `ShowPannaiExpanded`/`ShowPublicityExpanded` do not (this was already true before this change, for both — not a regression, just worth knowing it's inconsistent across the three new siblings).
5. **MobileSidebar.razor was not updated** — if the client expects the same Farm/Pannai Seithi/Publicity grouping on the mobile MAUI app's sidebar, that is a separate, not-yet-scoped follow-up (today that surface only has Farm, ungrouped, and never had Pannai Seithi/Publicity at all).

---

## Original read-only investigation (history — see UPDATE above for current status)

## 0. Critical finding — please read before anything else

**`FarmAdmin` and `FarmOffice` do not exist anywhere in the SPIC ONE codebase** as an `AppRole` enum value, a `PagePermission` enum value, a seeded `Designation` row, or any other code identifier. A case-insensitive search across every `.cs`, `.razor`, `.sql`, and `.json` file in the repository for `FarmAdmin`, `FarmOffice`, `Farm Admin`, `Farm Office` returns **zero code hits** — every occurrence found is a free-text *comment* or a UI *display-string fallback* using "Farm Admin"/"Farm Office" as an informal descriptive label, never as a reusable identifier:

- `SPIC.Core/Entities/FarmProduct.cs:25,43` — doc comments
- `Spic.Infrastructure/Data/AppDbContext.cs:1486` — doc comment
- `SpicAPI/Controllers/FarmProductController.cs:7-20` — class doc comment (quoted in full in §1.5)
- `SPIC.MauiBlazorApp.Shared/Pages/Sas/farm/FarmDashboard.razor:733` — `private string DisplayName => ... ?? "Farm Office";` (a fallback label shown when `LoginState.UserName` is empty — not a role check)
- `.../Pages/Sas/farm/ProductRateApprovals.razor:9-10`, `ProductRateManagement.razor:9,12`, `FarmProductMaster.razor:9` — doc comments
- `SpicAPI/Controllers/FarmReportController.cs:352,716,894` — comments/display fallback

**What this means for the client's requirement #3** ("the existing SAS designations FarmAdmin and FarmOffice will also handle Pannai Seithi operations"): there is no existing designation pair by that exact name to "also handle" anything. What exists instead is a **permission-token pattern**: whichever `Designation` row(s) an administrator has granted the tokens `productRateManagement.Entry` (submit) and `ProductRateApprovals.Update`/`FarmProductMaster.Update` (approve/manage) are *informally called* "Farm Office" and "Farm Admin" in comments and display text. The actual Designation row names are whatever an administrator typed into the Designation screen (`/Designation`) — not discoverable from code, only from the live `Designations` table data.

**Action needed before role mapping can be finalized:** confirm with the client/owner (a) the exact `Designation.Name` value(s) currently in use for what they call "FarmAdmin"/"FarmOffice" (a DB query, not a code change, would answer this — not run as part of this read-only investigation), and (b) whether they want Pannai Seithi responsibilities granted to those *same* Designation rows (by adding new `PagePermission` tokens to their existing `RoleAccess` CSV), or whether they actually want distinct new designations. The rest of this report proceeds on the basis that "reuse FarmAdmin/FarmOffice" means "grant the relevant Pannai Seithi `PagePermission` tokens to whichever Designation(s) already hold the Farm product-rate tokens" — the only interpretation the current codebase supports without inventing new concepts.

---

## Part 1 — Existing SAS portal investigation

### 1.1 All existing SAS menu and submenu structures

There are **two unrelated things both labelled "SAS"** in `SPIC.MauiBlazorApp/SPIC.MauiBlazorApp.Shared/Layout/NavMenu.razor`:

**(A) Flat "SAS Portal" items** (sample collection / consignment / lab / payments) — each its own top-level `NavLink`, not grouped under a collapsible header:

```razor
@* NavMenu.razor:64-78 *@
@if (loginState.UserRole != AppRole.JMDO && loginState.CanSeeMenu(nameof(PagePermission.SampleCollection)))
{
    <NavLink ... href="/SampleCollection">Sample Collection</NavLink>
}
@if (loginState.UserRole != AppRole.JMDO && loginState.CanSeeMenu(nameof(PagePermission.ConsignmentHistory)))
{
    <NavLink ... href="/ConsignmentHistory">Consignment History</NavLink>
}
```
Lines 154-210 add SAS Lab (`LabDashboard`, `LabConsignments`, `LabAnalysis`, `LabTestEntry`, `LabReports`, `LabTracking`) and Payments (`SasPaymentApproval`, `SasPaymentVerification`), all gated by `loginState.HasPageStrict(...)` (no Admin bypass). Lines 266-285 add a Farmer-only "My Samples / My Reports / Payments" set.

**(B) The actual collapsible "SAS" menu group** (`NavMenu.razor:1248-1285`) — this is the one the client means when they say "existing SAS menu":

```razor
@if (loginState.IsAdmin && AnyFarmAccessible)
{
    <div class="settings-menu-wrapper">
        <a ... class="nav-link ... @MatchClass(\"SAS\")" @onclick="ToggleSasMenu">
            <i class="bi bi-diagram-3 ..."></i> SAS <i class="bi ... chevron-icon"></i>
        </a>
        @if (ShowSasExpanded)
        {
            <ul class="submenu-list">
                <li class="submenu-item">
                    <a ... class="@SubmenuLinkClass(\"Farm\")" @onclick="ToggleFarmMenu">
                        <i class="bi bi-tree ..."></i> Farm <i class="bi ... chevron-icon"></i>
                    </a>
                    @if (ShowFarmExpanded) { <ul class="submenu-list">@FarmMenuItems</ul> }
                </li>
            </ul>
        }
    </div>
}
else
{
    @FarmMenuLinks
}
```

**Key structural fact:** today "SAS" is a one-item collapsible group whose only child is "Farm", and the whole nested "SAS > Farm" structure renders **only when `loginState.IsAdmin` is true** (`IsAdmin` = `Admin`/`SuperAdmin`/`CorporateAdmin`/`Director`/`AVP`, `LoginState.cs:137`). For every other role — including the actual Farm Admin/Farm Office designation-holders this menu is built for — the same items render as a **flat, non-collapsible list** (`FarmMenuLinks`, line 1284), never nested under a "SAS" header at all.

Gate property (`NavMenu.razor:2005-2013`):
```csharp
private bool AnyFarmAccessible =>
    loginState.CanSeeMenu(PagePermission.FarmDashboard)
    || loginState.CanSeeMenu(PagePermission.productRateManagement)
    || loginState.CanSeeMenu(PagePermission.ProductRateApprovals)
    || loginState.CanSeeMenu(PagePermission.FarmProductMaster)
    || loginState.CanSeeMenu(PagePermission.FifteenDaysEntry)
    || loginState.CanSeeMenu(PagePermission.InventorySummary)
    || loginState.CanSeeMenu(PagePermission.IncomeSummary)
    || loginState.CanSeeMenu(PagePermission.ExpenseSummary);
```

Farm submenu items (`FarmMenuItems`/`FarmMenuLinks`, lines 1478-1574), each individually gated by its own `CanSeeMenu(PagePermission.X)`:

| Label | Route | Gate |
|---|---|---|
| Farm Operations | `/FarmDashboard` | `PagePermission.FarmDashboard` |
| Product & Rate Management | `/ProductRateManagement` | `PagePermission.productRateManagement` |
| Pending Approvals | `/ProductRateApprovals` | `PagePermission.ProductRateApprovals` |
| Product Master | `/FarmProductMaster` | `PagePermission.FarmProductMaster` |
| 15-Day Report / Finance Summary | `/FifteenDaysEntry`, `/FinanceSummary` | `PagePermission.FifteenDaysEntry` |
| Inventory Summary | `/InventorySummary` | `PagePermission.InventorySummary` |
| Income Summary | `/IncomeSummary` | `PagePermission.IncomeSummary` |
| Expense Summary | `/ExpenseSummary` | `PagePermission.ExpenseSummary` |

Toggle/active-state code (`NavMenu.razor:2028-2061`):
```csharp
private bool ShowSasExpanded => isSasOpen || AnyFarmItemMatches;
private bool ShowFarmExpanded => isFarmOpen || AnyFarmItemMatches;
private void ToggleSasMenu() { isSalesAuditOpen = false; isSasOpen = !isSasOpen; if (!isSasOpen) isFarmOpen = false; }
private void ToggleFarmMenu() { isSalesAuditOpen = false; if (!isSasOpen) isSasOpen = true; isFarmOpen = !isFarmOpen; }
```

**Pannai Seithi's current placement** — an unrelated, already-separate collapsible group, a **top-level sibling** of SAS, not nested inside it (`NavMenu.razor:80-108`):
```razor
@* Pannai Seithi (2026-12-19): one collapsible group; items come from PannaiSeithiAccess.Menu *@
@if (PannaiMenu.Count > 0)
{
    <div class="settings-menu-wrapper">
        <a ... @onclick="() => ShowPannaiExpanded = !ShowPannaiExpanded">
            <i class="bi bi-newspaper ..."></i> Pannai Seithi <i class="bi ... chevron-icon"></i>
        </a>
        @if (ShowPannaiExpanded)
        {
            <ul class="submenu-list">
                @foreach (var item in PannaiMenu)
                {
                    <li class="submenu-item"><NavLink href="@item.Href" ...>@item.Label</NavLink></li>
                }
            </ul>
        }
    </div>
}
```
`PannaiMenu` (`NavMenu.razor:1420`): `private List<PannaiSeithiAccess.MenuItem> PannaiMenu => PannaiSeithiAccess.Menu(loginState);`

It sits visually between "Consignment History" (line 72-78) and "Publicity" (line 110+) — adjacent to but outside the SAS group.

**Implication:** "move Pannai Seithi under SAS" means nesting it as a second child (alongside "Farm") inside the block at `NavMenu.razor:1248`. But that whole wrapper is gated `loginState.IsAdmin && AnyFarmAccessible` — visible only to Admin/SuperAdmin/CorporateAdmin/Director/AVP, **not** to the actual Farm Admin/Farm Office designation-holders (who get the flat fallback list instead). Any such move must reconcile two different gating models: the `IsAdmin`-bypass collapsible wrapper vs. the pure `PannaiSeithiAccess.Menu`/`CanSeeMenu` union Pannai Seithi uses today. This is addressed in Part 6.

### 1.2 SAS-related Razor pages

All under `SPIC.MauiBlazorApp/SPIC.MauiBlazorApp.Shared/Pages/Sas/`:

| File | Route(s) | Purpose |
|---|---|---|
| `SampleCollectionList.razor` | `/SampleCollection` | List/manage soil-water sample collections |
| `SampleCollectionNew.razor` | sub-route | Create a new sample collection |
| `SampleCollectionDetails.razor` | detail route | View one collection's detail |
| `SampleSummaryDrawer.razor` | component | Summary side-drawer |
| `SamplePayment.razor` (+.js) | payment route | Pay for a paid sample collection |
| `NewFarmerDialog.razor` | dialog | Add a new SAS farmer record inline |
| `ConsignmentHistory.razor` | `/ConsignmentHistory` | List/history of sample consignments |
| `ConsignmentDetails.razor`, `ConsignmentSubmitted.razor`, `ConsignmentUpload.razor` | detail/confirm/upload routes | Consignment sub-flows |
| `Payments/PaymentList.razor` | `/Sas/Payments` | Payment approval/verification list |
| `Payments/PaymentDetails.razor`, `PaymentFarmerView.razor`, `PaymentTimeline.razor`, `ApprovedDialog.razor`, `ApprovePaymentDialog.razor`, `ConfirmReceivedDialog.razor`, `PaymentProof.razor` (+.js), `PayModal.razor`, `ReasonDialog.razor`, `PaymentLabels.cs` | detail/component | Payment workflow UI pieces |
| `Farmer/MySamples.razor`, `MyReports.razor`, `FarmerSamples.cs`, `ReportDownloadButton.razor` | `/Sas/MySamples`, `/Sas/MyReports` | Farmer's own sample/report self-service views |
| **`farm/FarmDashboard.razor`** | `/FarmDashboard` | **Farm Operations dashboard** — this and the five below are the real "SAS > Farm" submenu target |
| **`farm/ProductRateManagement.razor`** | `/ProductRateManagement` | Farm Office: submit New Product / Rate Change requests |
| **`farm/ProductRateApprovals.razor`** | `/ProductRateApprovals` | Farm Admin: approve/reject those requests |
| **`farm/FarmProductMaster.razor`** | `/FarmProductMaster` | Farm Admin: manage product master catalog directly |
| **`farm/FifteenDaysEntry.razor`**, `FifteenDayReportReview.razor` | `/FifteenDaysEntry` | 15-day farm activity report entry/review |
| **`farm/FinanceSummary.razor`**, `InventorySummary.razor`, `IncomeSummary.razor`, `ExpenseSummary.razor` | `/FinanceSummary`, `/InventorySummary`, `/IncomeSummary`, `/ExpenseSummary` | Farm financial/inventory summary reports |

**Important distinction:** the farmer self-service portal (`SPIC.MauiBlazorApp.Shared/Pages/FarmerPortal/*`, routed `/farmer/*`, gated `loginState.UserRole == AppRole.Farmer`) is a completely **separate** module from the SAS "Farm" (livestock/orchard rate) submenu under `Pages/Sas/farm/*`. Do not conflate the two.

### 1.3 SAS-related controllers, services, APIs

**Controllers:**
- `SpicAPI/Controllers/SasController.cs` — SAS Portal (farmers, sample collections, payments, consignments, photos, lab). Class doc (`:13-26`):
  ```
  Roles
    WRITE  (create / edit / submit / pay / consign) : MDO, JMDO, Admin, CorporateAdmin
    REVIEW (approve payments, consignment status, lab results) : Admin, CorporateAdmin
    Farmer : reads only the collections that carry their own farmer record
    everyone else holding the page : reads everything, writes nothing
  ```
  Class-level `[Authorize]` only (`:27`); no `[Authorize(Roles=...)]`. Gating is in-method via `IsWriter()`/`IsReviewer()` against:
  ```csharp
  private static readonly AppRole[] WriteRoles = { AppRole.MDO, AppRole.JMDO, AppRole.Admin, AppRole.CorporateAdmin };
  ```
  Representative endpoints: `GET lookups`, `GET/POST/PUT farmers`, `PATCH farmers/{id}/link` (reviewer-only), `GET/POST/PUT/DELETE collections`, `POST collections/{id}/submit`, `POST collections/{id}/payment[/proof]`, `PATCH payments/{id}/status` (reviewer-only), `GET/POST consignments`, `POST/DELETE consignments/{id}/photos`, `PATCH consignments/{id}/status` (reviewer-only).
- `SpicAPI/Controllers/SasPaymentsController.cs` — separate controller backing `SasPaymentApproval`/`SasPaymentVerification`.
- `SpicAPI/Controllers/FarmProductController.cs` — the "Farm" submodule API (full detail in §1.5-1.9 below).
- `SpicAPI/Controllers/FarmReportController.cs` — 15-day/income/expense report endpoints.

**Client-side services** (`SPIC.MauiBlazorApp.Shared/Services/`): `SasApi.cs`, `SasModels.cs`, `SasPaymentApi.cs`.

**Authorization pattern note:** `SasController` gates by hard-coded `AppRole` arrays; `FarmProductController` gates 100% by `Designation.RoleAccess` tokens, with **no `AppRole` check anywhere**. These are two different authorization architectures living side-by-side under one "SAS" umbrella — worth normalizing if Pannai Seithi (which uses the `PagePermission`-designation model) is folded in.

### 1.4 FarmAdmin / FarmOffice — what they are, exactly

Covered fully in §0 above. Restated precisely:
- No `AppRole.FarmAdmin`/`AppRole.FarmOffice` exists in `SPIC.Core/Entities/Userinfo.cs:35-38`:
  ```csharp
  public enum AppRole { Admin, CorporateAdmin, Director, AVP, SMD, SMM, RM, RMD, MDO, MO, JMDO, Dealer, Farmer, SpecialAdmin, SuperAdmin, CommonRole, MDAdmin, MDHOD }
  ```
- No `PagePermission.FarmAdmin`/`FarmOffice` exists in the enum (`Userinfo.cs:39-161`).
- No `Designation` row is seeded with that literal name in any migration.
- "Farm Admin" = whichever Designation(s) hold `ProductRateApprovals.Update` and/or `FarmProductMaster.Update`.
- "Farm Office" = whichever Designation(s) hold `productRateManagement.Entry`.

### 1.5 How these designations are assigned to employees

Two independent authorization axes on `UserInfo` (`SPIC.Core/Entities/Userinfo.cs:11-23`):
```csharp
public class UserInfo : IdentityUser
{
    public int? DesignationId { get; set; }
    public Designation? Designation { get; set; }
    public AppRole Role { get; set; }
    ...
}
```
- `UserInfo.Role` (`AppRole`) — coarse, used for role-literal checks.
- `UserInfo.DesignationId → Designation.RoleAccess` (CSV of `Page.Action` tokens) — fine-grained, used for `CanSeeMenu`/`CanAccess`/`HasPageStrict`.

`Designation` entity (`Userinfo.cs:24-34`):
```csharp
public class Designation
{
    public int Id { get; set; }
    public required string Name { get; set; }
    public string? RoleAccess { get; set; }
    public bool IsActive { get; set; } = true;
    ...
}
```

Employee master vs. login (`SPIC.Core/Entities/EmployeeRegistration.cs`):
```csharp
public class EmployeeInformation { ... }  // :11 — name/phone/email master, no auth fields
public class Employeelogin               // :33 — ties a UserId to AppRole + geography + EmployeeInformationID
{
    public string UserId { get; set; }
    public AppRole Role { get; set; }
    public int ZoneId, StateId, RegionId, HeadquartersId { get; set; }
    public int[]? RegionIds { get; set; }
    public int[]? HeadquartersIds { get; set; }
    public int EmployeeInformationID { get; set; }
}
```

**Assignment flow:** Employee master row created → `Employeelogin` created (sets `Role` + geography, and at creation time supplies `DesignationId` per `EmployeeLoginCreateRequest`) → that `DesignationId` resolves via `Designation.RoleAccess` to page/action grants.

**Designation management UI:** `SPIC.MauiBlazorApp.Shared/Pages/Designation.razor` (`/Designation`) builds a permission grid from `Enum.GetValues<PagePermission>()` grouped by `[PageModule]`, and serializes ticked boxes into `Designation.RoleAccess` as a CSV (`:440`):
```csharp
_model.RoleAccess = string.Join(",", selectedTokens.Concat(preservedTokens).Distinct(StringComparer.OrdinalIgnoreCase));
```
Backed by `SpicAPI/Controllers/DesignationController.cs` (plain CRUD over `Designation`), doc comment (`:7-11`):
```
Designation CRUD. The permission grid it backs is built entirely from the
PagePermission enum and persisted as Designation.RoleAccess; there is no
normalized page/permission table any more.
```
**There is no separate `DesignationPermission` join table** — permissions live as a denormalized CSV string column on `Designation`.

### 1.6 Existing menu visibility conditions

Primitives used across `NavMenu.razor`:
- `loginState.CanSeeMenu(PagePermission.X)` — standard designation-grant check (with Admin-type bypass per module rules).
- `loginState.HasPageStrict(PagePermission.X)` — designation-only, **no** Admin/CorporateAdmin bypass (used for SAS Lab + Payment entries).
- `loginState.UserRole != AppRole.JMDO` — explicit role-literal carve-out layered on several SAS entries.
- `loginState.IsAdmin` — role-literal bypass (`Admin, SuperAdmin, CorporateAdmin, Director, AVP`) gating the "SAS" collapsible wrapper.
- `PannaiSeithiAccess.Menu(loginState)` — Pannai Seithi's own dedicated static helper, not `CanSeeMenu`.

### 1.7 Existing API authorization and data access permissions

`SasController` — class-level `[Authorize]` only; representative in-method checks:
```csharp
// :201-202
if (!IsWriter()) return Forbid403("You are not allowed to add farmers.");
// :359-360
if (!IsReviewer()) return Forbid403("Only Admin and Corporate Admin can link a farmer to a login.");
// :915-916
if (!IsReviewer()) return Forbid403("Only Admin and Corporate Admin can review payments.");
// :1305-1306
if (!IsReviewer()) return Forbid403("Only Admin and Corporate Admin can move a consignment.");
```

`FarmProductController` — class-level `[Authorize]` only (`:22`); class doc (`:7-20`, quoted in full):
```
Farm Operations: livestock/orchard product catalog + the Farm Office -> Farm Admin
request/approval workflow. Three client pages consume this:
  - ProductRateManagement.razor (Farm Office): submit/track requests, needs productRateManagement.Entry
  - ProductRateApprovals.razor (Farm Admin): approve/reject, needs ProductRateApprovals.Update
  - FarmProductMaster.razor (Farm Admin): manage the master catalog, needs FarmProductMaster.Update
Every write is enforced server-side via the SAME Designation.RoleAccess primitive the rest of
the API already uses for this purpose ... Client-side button hiding is a UX nicety only, never
the actual gate.
```
Permission-resolution helpers (`:519-553`):
```csharp
private async Task<Designation?> GetDesignationAsync() { ... user.DesignationId ... }
private async Task<bool> UserHasAnyAsync(params PagePermission[] pages) =>
    designation != null && pages.Any(p => RoleAccessPermissions.HasPage(designation.RoleAccess, p));
private async Task<bool> UserHasActionAsync(PagePermission page, string action) { ... }
```

### 1.8 Complete FarmAdmin responsibilities (inferred from code — `FarmProductController.cs`)

Gated by `ProductRateApprovals.Update` or `FarmProductMaster.Update`:
- **Approve** a pending request — `Approve(int id, ...)` (`:328-382`): `if (!await UserHasActionAsync(PagePermission.ProductRateApprovals, "Update")) return Forbidden();` — creates/updates the `FarmProduct` row, sets `Status = Approved`.
- **Reject** — `Reject(int id, ...)` (`:384-405`): same gate, requires `RejectionReason`.
- **Edit the master catalog directly** — `EditProduct(int id, ...)` (`:428-434`): gated by `FarmProductMaster.Update` OR `productRateManagement.Update`/`.Entry` (Farm Office can also reach this one endpoint — see note below).
- **Soft-delete a product** — `DeleteProduct(int id)` (`:473-477`): `FarmProductMaster.Update` only.
- **View rate history** — `GetRateHistory(int id)` (`:491-495`): `FarmProductMaster` OR `ProductRateApprovals`.
- **Delete a pending request** (queue cleanup) — `DeleteRequest(int id)` (`:407-414`): any of `productRateManagement.Delete`/`.Entry` or `ProductRateApprovals.Update`.
- **View** products/requests lists — via `UserHasAnyAsync` unions.

### 1.9 Complete FarmOffice responsibilities (inferred from code)

Gated by `productRateManagement.Entry`:
- **Submit** a New-Product or Rate-Change request — `SubmitRequest(...)` (`:196-252`): `Status = Pending` on create.
- **Edit their own pending (or rejected) request** — `UpdateRequest(int id, ...)` (`:259-279`): gated by `productRateManagement.Update`/`.Entry`; editing a Rejected request resets it to Pending.
- **View** products and own requests.
- Can also directly edit a product if holding `.Update`/`.Entry` on `productRateManagement` (shared endpoint with Farm Admin, see §1.8).
- **Cannot** approve/reject (no `ProductRateApprovals`/`FarmProductMaster` check in any Farm-Office code path) and **cannot** delete a product.

### 1.10 Existing SAS approval workflows

**(A) Farm product rate workflow** (`FarmProductRateRequest`, `SPIC.Core/Entities/FarmProduct.cs:17-22,48-80`):
```csharp
public enum FarmRequestStatus { Pending, Approved, Rejected }
public enum FarmRequestType { NewProduct, RateChange }
public enum FarmProductGroup { LiveStock, Orchard }
```
Transitions: `Pending` created by Farm Office (`SubmitRequest`) → `Approved` or `Rejected` by Farm Admin (`Approve`/`Reject`) → a Farm-Office edit of a `Rejected` request resets it to `Pending`. Only a `Pending` request can be approved/rejected.

**(B) SAS sample-collection/payment/consignment workflow** (`SPIC.Core/Entities/SampleCollection.cs:13-32`):
```csharp
public enum SampleCollectionStatus { Draft, Collected, PendingPayment, PendingApproval, ReadyForConsignment, Dispatched, InTransit, DeliveredToLab, TestInProgress, Completed }
public enum SamplePaymentStatus { Pending, Approved, Rejected }
public enum SampleFinanceStatus { NotForwarded, AwaitingVerification, Verified, Mismatch }
public enum ConsignmentStatus { PendingPickup, Dispatched, InTransit, Delivered, Completed }
```
`SetPaymentStatus` (`SasController.cs:912-979`) and `SetConsignmentStatus` (`:1302+`) drive these, both Reviewer-only (Admin/CorporateAdmin).

**Conclusion:** two separate state machines exist — SAS core gates by `AppRole`, the Farm submodule gates by `Designation.RoleAccess` — and neither uses Pannai-Seithi-style named `PagePermission` role tokens the way Pannai Seithi does for its own ADMIN SAS/HOD/Office roles (§2.1).

### 1.11 Database tables for designation/permission mapping

| Entity / concept | Key columns | File:line |
|---|---|---|
| `UserInfo` (`AspNetUsers`) | `Id`, `DesignationId`, `Role` (AppRole), `Name`, `IsActive` | `Userinfo.cs:11-23` |
| `Designation` | `Id`, `Name`, `RoleAccess` (CSV), `IsActive` | `Userinfo.cs:24-34` |
| `AppRole` (enum, not a table) | 18 members (see §1.4) | `Userinfo.cs:35-38` |
| `PagePermission` (enum, not a table) | ~190 members incl. Farm, SAS, Pannai Seithi tokens | `Userinfo.cs:39-161` |
| `EmployeeInformation` | `Id`, `EmployeeCode`, `Name`, phone/email | `EmployeeRegistration.cs:11-32` |
| `Employeelogin` | `UserId`, `Role`, `ZoneId`/`StateId`/`RegionId`/`HeadquartersId`, `RegionIds[]`/`HeadquartersIds[]`, `EmployeeInformationID` | `EmployeeRegistration.cs:33-68` |
| `RoleAccessPermissions` (static helper, not a table) | `ParseTokens`, `HasPage`, `KeyFor`, `NormalizePageKey` | `SPIC.Core/Entities/RoleAccessPermissions.cs:14-82` |
| `LoginState` (client session cache, not a DB entity) | `UserRole`, `DesignationName`, `AllowedPages`, `CanSeeMenu`, `CanAccess`, `HasPageStrict`, `IsAdmin` | `SPIC.MauiBlazorApp.Shared/Services/LoginState.cs:137,185-311` |

**Resolution chain:** `UserInfo.DesignationId → Designation.RoleAccess (CSV) → RoleAccessPermissions.HasPage/HasAction(pageKey, action) → PagePermission`. There is **no normalized `DesignationPermission` join table** (explicitly removed per `DesignationController.cs`'s doc comment).

---

## Part 2 & 3 — Existing Pannai Seithi portal investigation and complete workflow

### 2.1 Role model actually implemented

Comment block, `SpicAPI/Controllers/PannaiSeithiController.cs:18-24`:
```
ADMIN SAS  = PagePermission.PannaiSeithiAdmin on the Designation (Admin/SuperAdmin bypass)
HOD MD&CS  = AppRole.MDHOD, or PagePermission.PannaiSeithiHod on the Designation
State MDO  = AppRole.SMD (state claim)       SMM = AppRole.SMM (state claim)
RM         = AppRole.RM (region claims)      field = MO / RMD (RMDO) / MDO / JMDO
Office ID  = PagePermission.PannaiSeithiOffice (scoped to its region / state claims, if any)
```

Server helpers (`PannaiSeithiController.cs:51-171`):
```csharp
private bool IsSuper() => MyRole() is AppRole.Admin or AppRole.SuperAdmin;                       // :56
private bool IsStateMdo() => MyRole() == AppRole.SMD;                                            // :57
private bool IsSmm() => MyRole() == AppRole.SMM;                                                  // :58
private bool IsRm() => MyRole() == AppRole.RM;                                                    // :59
private bool IsField() => MyRole() is AppRole r && FieldRoles.Contains(r);                        // :60
private static readonly AppRole[] FieldRoles = { AppRole.MO, AppRole.RMD, AppRole.MDO, AppRole.JMDO }; // :44
private async Task<bool> IsAdminSasAsync() =>
    IsSuper() || RoleAccessPermissions.HasPage(await MyRoleAccessAsync(), PagePermission.PannaiSeithiAdmin); // :95-96
private async Task<bool> IsHodAsync() =>
    MyRole() == AppRole.MDHOD || RoleAccessPermissions.HasPage(await MyRoleAccessAsync(), PagePermission.PannaiSeithiHod); // :98-99
private async Task<bool> IsOfficeAsync() =>
    IsSuper() || RoleAccessPermissions.HasPage(await MyRoleAccessAsync(), PagePermission.PannaiSeithiOffice); // :101-102
```
Client mirror, `PannaiSeithiAccess.cs:15-22` (identical rules).

**Four distinct kinds of "role-like" tokens — do not conflate them:**

**(a) Real `AppRole` members used by Pannai Seithi:** `SMD` (State MDO), `SMM`, `RM`, `RMD` (RMDO), `MO`, `MDO`, `JMDO`, `MDHOD` (HOD), plus bypass `Admin`/`SuperAdmin`.

**(b) `PagePermission` members as designation grants** (`Userinfo.cs:158-160`, deliberately **not** tagged `[PageModule]` per the comment at `:153-157` — "so each is its own grantable row on the Designation screen"): `PannaiSeithiAdmin`, `PannaiSeithiHod`, `PannaiSeithiOffice`.

**(c) Dashboard "view" string literals — NOT roles**, pure display-view selectors (`PannaiSeithiController.Dispatch.cs:273-288`):
```csharp
var allowed = new List<string>();
if (await IsAdminSasAsync()) allowed.Add("admin");
if (await IsHodAsync()) allowed.Add("hod");
if (IsStateMdo()) allowed.Add("state");
if (IsSmm()) allowed.Add("smm");
if (IsRm()) allowed.Add("rm");
if (IsField()) allowed.Add("field");
if (await IsOfficeAsync()) allowed.Add("office");
if (IsSuper()) allowed = new() { "admin", "hod", "state", "smm", "rm", "field", "office" };
```
These 7 strings only select which dashboard branch renders; they carry no independent authorization weight.

**(d) `PannaiLevel` — allocation hierarchy stage, NOT a user role** (`SPIC.Core/Entities/PannaiSeithi.cs:14`):
```csharp
public enum PannaiLevel { Hod = 1, State = 2, Rm = 3, Field = 4 }
```
Tags each `PannaiAllocation` row with which hand-off stage it represents, independent of the receiving user's actual `AppRole`/`PagePermission`.

Other workflow-state enums (not roles): `PannaiProposalStatus{Draft,Submitted,Finalized}`, `PannaiSubmissionStatus{Pending,Clarification,Verified}`, `PannaiEntryStatus{NotStarted,InProgress,Complete}`, `PannaiLabelStatus{LabelsGenerated,Dispatched}`, `PannaiSubscriptionType{New,Additional,Renewal}`, `PannaiPaymentMethod{OnlineTransfer,Cheque,DemandDraft}`, `PannaiFileKind{PaymentProof,CourierProof}` (`PannaiSeithi.cs:16-30`).

### 2.2 Entities (`SPIC.Core/Entities/PannaiSeithi.cs`)

| Entity | Line | Key fields | Purpose |
|---|---|---|---|
| `PannaiPlan` | 34-44 | `FyStartYear, Years, Issues, Price, IsActive` | Year-wise subscription plan |
| `PannaiReceiptStock` | 48-63 | `StockNo, FyStartYear, ReceiptCode, PlanId, ReceiptFrom/To, ReceiptsPerBook` | Receipt books created by ADMIN SAS |
| `PannaiAllocation` | 65-90 | `AllocationNo, StockId, ParentId, Level, ToUserId/Name/Role, StateId/RegionId/HqId, ReceiptFrom/To, TargetDate` | One hand-off row; tree via `ParentId` |
| `PannaiRegionProposal` (+Lines) | 95-119 | `StateAllocationId, Status, Lines[{RegionId, ProposedQty, FinalQty}]` | State MDO's region split; SMM finalises |
| `PannaiSubmission` | 123-165 | `AllocationId, CollectedFrom/To, BooksCollected, CollectionAmount, PaymentMethod/Date/Reference/BankName/PaymentBy, CourierService/Number/Date, Status, ReceivedFrom/To, RegistrationFrom/To` | Field collection + courier + Office review fields |
| `PannaiFile` | 167-177 | `SubmissionId, Kind, Path, SizeBytes` | Payment/courier proof uploads |
| `PannaiRegistrationCounter` | 181-186 | `FyStartYear, RegionId, LastSeq` | Atomic per-(FY,region) sequence |
| `PannaiSubscriber` | 188-201 | `Name, FatherName, address fields, Mobile` | Person record, never auto-merged |
| `PannaiSubscription` | 206-228 | `SubmissionId, ReceiptNo, RegistrationNo, RegionId, FyStartYear, PlanId, SubscriberId, StartMonth, ValidTill, Type, PreviousSubscriptionId, EntryStatus` | One verified receipt = one registration = one subscription; never deleted |
| `PannaiIssue` | 232-239 | `IssueMonth, Title` | Magazine issue calendar, bi-monthly |
| `PannaiDispatchBatch` | 242-252 | `IssueId, RegionId, DispatchedAt` | One dispatch run per (issue, region) |
| `PannaiDispatchExclusion` | 256-263 | `BatchId, SubscriptionId` | "Select to Exclude", batch-scoped only |
| `PannaiDispatchLabel` | 267-280 | `IssueId, SubscriptionId, BatchId, Status, PrintCount` | Unique per (subscriber, issue) |

### 2.3 End-to-end workflow, traced in procedural order

**(1) Plan → Issue → Receipt Stock (ADMIN SAS setup)**
- `POST plans` (`PannaiSeithiController.cs:206-222`), gate `IsAdminSasAsync()`. Validation (`:248-254`): FY 2000-2100; `Years` ∈ {1,2,3}; `Issues = Years*6` (computed, not entered); `Price>0`; duplicate (FY,Years) → 409.
- `PUT plans/{id}` (`:224-246`): if the plan is already referenced by a stock, only `IsActive` may change (409 otherwise, `:236`).
- `POST issues` (`:261-276`), gate `IsAdminSasAsync()`: refuses duplicate month and anything within 2 months of an existing issue.
- `POST stocks` (`:402-434`), gate `IsAdminSasAsync()`: validates `ReceiptCode` (2-20 chars), `ReceiptFrom<=ReceiptTo`, max 1,000,000 receipts/entry, `ReceiptsPerBook` 1-1000, plan active + same FY. Runs inside a serializable transaction with an advisory lock (`pg_advisory_xact_lock`), checks overlapping ranges under the same `ReceiptCode` (409 on clash). `StockNo = "PSS{id:D4}"`.

**(2) Receipt allocation hierarchy** (`PannaiAllocation.Level`, `CreateAllocations`, `:605-716`)

| Level | Who may create | Receiver validated as | Range checked against |
|---|---|---|---|
| `Hod` | `IsAdminSasAsync()` (:632) | `AppRole.MDHOD` OR `PannaiSeithiHod` grant (:637-638) | parent `PannaiReceiptStock` range |
| `State` | `IsSuper() \|\| (IsHodAsync() && parent.ToUserId==me)` (:656) | `Employeelogin` with `Role==SMD`, `StateId>0` (:657-658) | parent HOD allocation's range |
| `Rm` | `IsSuper() \|\| (IsSmm() && parent.StateId==MyStateId())` (:664) | `Employeelogin` `Role==RM`, same state (:668); **requires the region proposal to be `Finalized`** (409 otherwise, :666-667); capped at the region's `FinalQty` minus already-allocated (:671-675) | parent State allocation's range |
| `Field` | `IsSuper() \|\| (IsRm() && parent.ToUserId==me)` (:682) | `Employeelogin` with `FieldRoles.Contains(Role)`, same `RegionId` (:683-684) | parent RM allocation's range |

Shared validation (`:700-705`): new range must lie fully inside the parent's range; must not overlap any sibling allocation (serializable transaction + advisory lock; 409 with the clashing `AllocationNo` on conflict). `AllocationNo = "PSA{id:D5}"`.

Read scoping (`ScopedAllocationsAsync`, `:455-476`): ADMIN SAS/HOD see all; State MDO/SMM see their state from State level down; RM sees own regions from RM level down; Office ID sees its regions read-only from RM level down; field staff see only their own (`a.ToUserId == me`).

**(3) Region-wise proposal** (`PannaiRegionProposal`, `:720-828`)
- Save (`PUT proposals/{stateAllocationId}`, `:750-776`): gate `IsSuper() || (IsStateMdo() && a.ToUserId==Uid())`. Lines validated against the state allocation's total. Refuses edits once `Status != Draft` (409). `submit=true` → `Status=Submitted`.
- Finalize (`POST proposals/{stateAllocationId}/finalize`, `:779-815`): gate `IsSuper() || (IsSmm() && a.StateId==MyStateId())`. Requires `Submitted` (409 if still Draft); refuses double-finalize. SMM may adjust each region's `FinalQty` independently. Sets `Status=Finalized`.
- This `FinalQty` is the hard cap used later for Level=Rm allocation (§2.3-2).

**(4) Field collection submission** (`PannaiSubmission`, `PannaiSeithiController.Submissions.cs`)
- `POST submissions` (`:90-115`): only the allocation's holder (`alloc.ToUserId != Uid()` → 403). Validation (`:141-157`): range inside the Field allocation; `BooksCollected>=0`; `CollectionAmount>0`; `PaymentDate` not future; payment/courier fields required. Overlap check against other submissions under the same allocation. `SubmissionNo = "PSC{id:D5}"`.
- `PUT submissions/{id}` (`:119-139`): only the original submitter, only while `Status != Verified` (409 otherwise). Forces `Status=Pending` on save (corrected submission re-enters the review queue).
- Status transitions: `Pending → Clarification` (Office requests more info) `→ Pending` (submitter corrects) `→ Verified` (terminal).
- `POST submissions/{id}/review` (`:186-250`) = Office verification. Gate `OfficeCoversRegionAsync(s.RegionId)`. `Clarification` requires `Remarks`. `Verify` requires `ReceivedCourierNo`, `ReceivedDate`, and a `ReceivedFrom/To` range within `CollectedFrom/To`; requires the Field allocation's region to have a non-empty `RegionCode` (409 "...Region Code in the Region master..." otherwise); refuses double-issuance. Registration numbers minted via raw-SQL `INSERT ... ON CONFLICT ... DO UPDATE` against `PannaiRegistrationCounters` keyed `(FyStartYear, RegionId)` — format `{FY%100:00}{RegionCode}{seq:00}` e.g. `26SLM01`. One `PannaiSubscription` row created per receipt, `EntryStatus=NotStarted`.

**(5) Subscriber registration + subscription** (`PannaiSeithiController.Subscribers.cs`)
- Triggered the instant a submission is Verified (one `PannaiSubscription` per receipt, `SubscriberId=null`, `EntryStatus=NotStarted`).
- `GET subscribers/by-mobile` (`:139-164`), Office-only: normalizes the mobile, lists subscribers with that mobile holding a `Complete` subscription, flags `HasActive`/`RenewableSubscriptionId`.
- `PUT subscriptions/{id}/entry` (`:173-278`), Office-only, scoped by region. Four entry modes (`PsEntryMode`): `New` (409 if mobile already registered elsewhere), `KeepExistingAndContinue` (separate subscriber, no merge), `Additional` (links existing subscriber, `Type=Additional`), `Renewal` (links existing subscriber + a specific expired, not-yet-renewed subscription, `Type=Renewal`). `SaveAsDraft=true` → `EntryStatus=InProgress`; else `Complete`. `ValidTill = StartMonth + Plan.Years`. A `Complete` entry can only have contact details corrected afterward, never its subscriber link/type.

**(6) Dispatch** (`PannaiSeithiController.Dispatch.cs`)
- Eligibility (`ReviewRowsAsync`, `:21-50`): `EntryStatus==Complete` subscriptions in region; optional `PannaiSeithi:ReviewWindowYears` filter by `ValidTill`. Per-row ineligibility reasons: "Entry incomplete", "Starts after this issue", "Expired before this issue", "All {N} issues already labelled".
- `POST dispatch/exclude` (`:101-130`): refuses excluding an already-labelled subscription for this issue; refuses any change once the batch is dispatched.
- `POST dispatch/generate` (`:134-152`): one label per eligible, non-excluded, not-already-labelled subscriber. Idempotent.
- `POST dispatch/labels/print` (`:177-189`): increments `PrintCount`/`LastPrintedAt` only.
- `POST dispatch/dispatched` (`:191-210`): requires labels to exist and every label `PrintCount>0` (409 otherwise); sets every label `Status=Dispatched`, batch `DispatchedAt`/`DispatchedByName`. Terminal — later exclude/generate on this batch refused (409 "already dispatched").

**(7) Dashboards/reporting** — `GET dashboard` (`Dashboard()`, `PannaiSeithiController.Dispatch.cs:273-288`) computes allowed views from the 7 role-check helpers, defaults to the first, 403s a disallowed `view`. Dispatches to `OfficeDashboardAsync()` (view="office") or `AllocationDashboardAsync(view, receiptCode, stateId)` (all others), which scopes `PannaiAllocation` by level per view and builds role-specific KPIs, a breakdown table, an RM "ByRole" table (view=="rm" only), and the last 8 recent submissions with a derived `RmName` (walked up the `ParentId` chain to the nearest `Level.Rm` ancestor — never stored). `OfficeDashboardAsync()` reports Allocated Stock/Stock Received/Submitted/Pending Submission/Pending Verification/Verified/Entries/Active/Expired/Current Issue Labels, scoped by `OfficeRegionIdsAsync()`. Note: "Stock Received" is explicitly flagged in-code as an **unconfirmed business rule** ("no confirmed definition for Office ID... an open business rule", `:493-494`).

### 2.4 Per-page report

All routes confirmed via `@page` grep; all gating confirmed via `PannaiSeithiAccess.Decide` (`:31-48`) and `RouteAccess.cs:410-411`.

| Page (file) | Route | Client call → endpoint | Client gate (`PannaiSeithiAccess.Decide`) | Server gate | Scoping |
|---|---|---|---|---|---|
| `PannaiSeithiDashboard.razor` | `/PannaiSeithiDashboard` | `DashboardAsync` → `GET dashboard` | `AnyRole(l)` | per-view check, §2.3-7 | per view |
| `PannaiSeithiSetup.razor`(+.css) | `/PannaiSeithiSetup` | Plans/Issues/Stocks CRUD → `GET/POST plans/issues/stocks` | `IsAdminSas(l)` | `IsAdminSasAsync()`; stock read also allows HOD (:394) | global |
| `PannaiSeithiAllocations.razor`(+.css), `PsAllocateFlow.razor`, `PsAllocUi.cs`, `PsAllocDetail.razor`, `PsAllocEmployee.razor`, `PsAllocKpi.razor` | `/PannaiSeithiAllocations` | `AllocationsAsync`/`CreateAllocationsAsync` → `GET/POST allocations` | `Allocator(l)` = AdminSas\|Hod\|StateMdo\|Smm\|Rm | level-specific create gate (§2.3-2) | `ScopedAllocationsAsync` |
| `PannaiSeithiProposal.razor`(+.css) | `/PannaiSeithiProposal` | `ProposalAsync`/`SaveProposalAsync`/`FinalizeProposalAsync` | `IsStateMdo \|\| IsSmm \|\| IsSuper` | StateMdo owns save (own alloc); Smm owns finalize (own state) | own state |
| `PannaiSeithiReceipts.razor` | `/PannaiSeithiReceipts` | `AllocationsAsync(level=Field, mine=true)` | `IsField \|\| IsSuper` | `a.ToUserId==me` | own allocations |
| `PannaiSeithiSubmit.razor` | `/PannaiSeithiSubmit` | `CreateSubmissionAsync`/`UpdateSubmissionAsync`/`UploadAsync` | `IsField \|\| IsSuper` | own submission/allocation only | own data |
| `PannaiSeithiMyReport.razor` | `/PannaiSeithiMyReport` | `SubmissionsAsync(mine)`/`AllocationsAsync(mine)` | `IsField \|\| IsSuper` | same | own data |
| `PannaiSeithiSubmissions.razor` | `/PannaiSeithiSubmissions` | `SubmissionsAsync` → `GET submissions` | `AnyRole(l)` | `ScopedSubmissionsAsync` | caller's scope |
| `PannaiSeithiSubmissionDetails.razor` | `/PannaiSeithiSubmissionDetails` | `SubmissionAsync(id)` | `AnyRole(l)` | `ScopedSubmissionsAsync` | same |
| `PannaiSeithiVerification.razor` | `/PannaiSeithiVerification` | `ReviewAsync` → `POST submissions/{id}/review`; `OfficeEmployeesAsync`/`OfficeEmployeeAsync` | `IsOffice(l)` | `OfficeCoversRegionAsync` | Office region scope |
| `PannaiSeithiEntry.razor` | `/PannaiSeithiEntry` | `ByMobileAsync`/`SaveEntryAsync`/`EntryListAsync` | `IsOffice(l)` | `IsOfficeAsync()` + region scope | Office region scope |
| `PannaiSeithiSubscribers.razor` | `/PannaiSeithiSubscribers`, `/PannaiSeithiDataEntryReport` | `SubscriptionsAsync`/`...FilteredAsync` | `ReportReader(l)` | `ScopedSubscriptionsAsync` | `ReadableRegionIdsAsync` |
| `PannaiSeithiPaymentReport.razor` | `/PannaiSeithiPaymentReport` | `PaymentRegistrationAsync`/`...FilteredAsync` | `ReportReader(l)` = IsOffice\|AdminSas\|Hod\|StateMdo\|Smm\|Rm | `ScopedSubmissionsAsync` | caller's scope |
| `PannaiSeithiLabels.razor`(+.css) | `/PannaiSeithiLabels` | `LabelsAsync`/`RecordPrintAsync` | `IsOffice(l)` | `OfficeCoversRegionAsync` | Office region scope |
| `PannaiSeithiDispatch.razor`(+.css) | `/PannaiSeithiDispatch` | `DispatchReviewAsync`/`ExcludeAsync`/`GenerateLabelsAsync`/`MarkDispatchedAsync` | `IsOffice(l)` | `OfficeCoversRegionAsync` | Office region scope |
| `PannaiSeithiTracking.razor` | `/PannaiSeithiTracking` | `AllocationFlowAsync`, `OfficeEmployeesAsync`/`...Async` | `ReportReader(l)` | `ReadableRegionIdsAsync` | reader's scope |
| `PannaiSeithiPerformance.razor` | `/PannaiSeithiPerformance` | `OfficeEmployeesAsync` | `ReportReader(l)` | `ScopedFieldAllocationsAsync` | reader's scope |

**Asymmetry flagged:** `"pannaiseithisubmissions"`/`"pannaiseithisubmissiondetails"` resolve to `AnyRole(l)` (broader than `ReportReader`, which is explicit per-role) — worth normalizing if these move under a unified SAS-style grant scheme.

### 2.5 NavMenu placement today (confirmed)

`NavMenu.razor:80-108` — standalone collapsible "Pannai Seithi" group, built entirely from `PannaiSeithiAccess.Menu(loginState)` (`PannaiSeithiAccess.cs:53-78`), which orders items by workflow stage (comment `:52`): Dashboard → Plans/Issues/Stock → Receipt Allocation → Region-wise Allocation → (field-only: My Receipts/Submissions/My Report) → Verify Collections → Subscriber Data Entry → Existing Subscribers → Process for Dispatch → Payment Report → Collection Performance → Receipt Tracking.

`RouteAccess.cs:410-411` calls the same `PannaiSeithiAccess.Decide(firstSegment, LoginState)` for direct-URL gating — menu and route guard are confirmed in parity (no divergence found).

---

## Part 4 — Complete role-wise permission matrix

| Role / token | Kind | Dashboard view(s) | Setup (Plans/Issues/Stock) | Allocations | Proposal | Submit (field) | Verify (Office) | Entry (Office) | Dispatch (Office) | Reports |
|---|---|---|---|---|---|---|---|---|---|---|
| ADMIN SAS (`PagePermission.PannaiSeithiAdmin`) | designation grant | admin | Full CRUD | Create Level=Hod; view all | — | — | — | — | — | Yes |
| HOD MD&CS (`AppRole.MDHOD` or `PannaiSeithiHod`) | AppRole or designation grant | hod | Read stocks only | Create Level=State (own) | — | — | — | — | — | Yes |
| State MDO (`AppRole.SMD`) | AppRole | state | — | Receive Level=State; view own state | Save (own) | — | — | — | — | Yes |
| SMM (`AppRole.SMM`) | AppRole | smm | — | Create Level=Rm (own state, after proposal Finalized) | Finalize (own state) | — | — | — | — | Yes |
| RM (`AppRole.RM`) | AppRole | rm | — | Create Level=Field (own); view own regions | — | — | — | — | — | Yes |
| Field (`AppRole.MO/RMD/MDO/JMDO`) | AppRole | field | — | Receive Level=Field; view own | — | Create/edit own submissions | — | — | — | own data only |
| Office ID (`PagePermission.PannaiSeithiOffice`) | designation grant | office | — | Read own regions (Rm level down) | — | — | Verify/Clarify submissions in region | Subscriber entry (New/Additional/Renewal/Keep) | Exclude/Generate/Print/Dispatch labels | Yes |
| Super (`AppRole.Admin`/`SuperAdmin`) | AppRole bypass | all 7 | Full | Full, any level | Full | Full | Full | Full | Full | Full |
| FarmAdmin | **does not exist** (§0) | n/a | n/a | n/a | n/a | n/a | n/a | n/a | n/a | n/a |
| FarmOffice | **does not exist** (§0) | n/a | n/a | n/a | n/a | n/a | n/a | n/a | n/a | n/a |

**Separately, the Farm module's own matrix** (not Pannai Seithi, included for completeness since it's the basis of the client's "FarmAdmin/FarmOffice" terminology):

| Designation (by granted tokens) | Submit rate/product request | Approve/reject | Edit master catalog | Delete product | View |
|---|---|---|---|---|---|
| "Farm Office" (`productRateManagement.Entry`) | Yes | No | Yes (shared endpoint) | No | Yes |
| "Farm Admin" (`ProductRateApprovals.Update`/`FarmProductMaster.Update`) | No | Yes | Yes | Yes | Yes |

---

## Part 5 — Proposed role integration (recommendation, not yet implemented)

**Caveat:** everything below is provisional until §0's open question (exact Designation names, and whether the client truly means "reuse the same Designation rows" vs. "create new ones") is answered by the client/owner.

- **Pannai Seithi responsibilities recommended for "FarmAdmin"-equivalent designation(s):** the ADMIN SAS set (`PagePermission.PannaiSeithiAdmin` — Plans/Issues/Stock setup, Hod-level allocation) and/or the HOD set (`PannaiSeithiHod`), by granting those existing `PagePermission` tokens to the same Designation row(s) that currently hold `ProductRateApprovals.Update`/`FarmProductMaster.Update`. This mirrors the Farm module's own "admin tier" semantics (approve/manage) most closely.
- **Pannai Seithi responsibilities recommended for "FarmOffice"-equivalent designation(s):** the Office ID set (`PagePermission.PannaiSeithiOffice` — Verify Collections, Subscriber Data Entry, Dispatch), by granting that token to the Designation row(s) that hold `productRateManagement.Entry`. This mirrors Farm Office's "operational/data-entry tier" semantics.
- **Can existing ADMIN SAS and Office permissions be reused as-is?** Yes — mechanically, granting `PannaiSeithiAdmin`/`PannaiSeithiHod`/`PannaiSeithiOffice` to the Farm designations is additive (one more CSV token on `Designation.RoleAccess`) and requires zero controller/entity change, since `RoleAccessPermissions.HasPage` already treats any Designation holding the token as authorized, regardless of what else that Designation holds.
- **Roles that must be retained unchanged:** `AppRole.SMD` (State MDO), `AppRole.SMM`, `AppRole.RM`, and the field-role set (`MO`/`RMD`/`MDO`/`JMDO`) — these are geography-/hierarchy-driven and have no Farm-module equivalent; nothing in the client's request implies changing them.
- **Does any existing role mapping become unnecessary?** Not necessarily — if the Farm designations take over ADMIN SAS/HOD/Office duties, the standalone `PannaiSeithiAdmin`/`PannaiSeithiHod`/`PannaiSeithiOffice` grants on any *other* designation that currently holds them would become redundant only if the client wants a hard handover (single owner). If multiple designations should retain access (shared responsibility), no token becomes unnecessary — they'd simply coexist. **This is a business decision, not a code fact** — flagged in Part 11.
- **Changes required in menu visibility, API authorization, service methods, designation permissions:**
  - **Designation permissions:** additive only — add `PannaiSeithiAdmin`/`PannaiSeithiHod`/`PannaiSeithiOffice` tokens to the target Designation(s)' `RoleAccess` CSV via the existing `/Designation` screen. No entity/migration change.
  - **API authorization:** none needed — `IsAdminSasAsync()`/`IsHodAsync()`/`IsOfficeAsync()` already check `RoleAccessPermissions.HasPage(..., PagePermission.PannaiSeithi*)` regardless of which Designation holds the token.
  - **Service methods:** none needed — `PannaiSeithiAccess.cs` mirrors the server checks exactly; no new conditional branches required for a different Designation name.
  - **Menu visibility:** requires Part 6's structural change (nesting Pannai Seithi's menu items inside the SAS collapsible group) — detailed below.
- **How are existing users and historical records affected?** Not at all by the permission-token reuse itself — no existing `PannaiAllocation`/`PannaiSubmission`/`PannaiSubscription` row references a Designation or AppRole directly; they store `ToUserId`/`SubmittedByUserId`/etc. (user IDs), so historical data is unaffected by who currently holds which Designation. Any user whose current Designation already holds `PannaiSeithiOffice`/`Admin`/`Hod` would be unaffected (dual grant, not a transfer) unless the client later chooses to revoke the old designation's grant, which IS a potential access change for whoever holds that Designation today — flagged in Part 9 (Impact Analysis).
- **Database changes required:** none for the permission-reuse itself (`Designation.RoleAccess` is a free-text CSV column, no schema change needed to add a token). A schema change would only be needed if the client instead wants genuinely new, separate `PagePermission` enum members (e.g., `FarmAdminPannai`) — not recommended given the reuse request, and in any case enum additions don't require a migration (no backing table).
- **Preventing unauthorized access via direct URLs/API requests:** already structurally enforced today — `RouteAccess.cs:410-411` calls the exact same `PannaiSeithiAccess.Decide()` used for menu building, so a direct URL to any `/PannaiSeithi*` route is blocked identically to the menu's own visibility rule; and every controller endpoint re-checks authorization server-side independent of the client (`IsAdminSasAsync()`/`IsOfficeAsync()`/etc., never trusting the client's menu state). This pattern needs no new code for the proposed reuse — it already prevents a Farm-only designation from reaching Pannai Seithi routes unless explicitly granted the `PannaiSeithi*` token, and vice versa.

### Existing vs. proposed designation mapping (illustrative — pending client confirmation of real Designation names)

| Pannai Seithi responsibility | Current grant | Proposed grant |
|---|---|---|
| Plans/Issues/Stock setup, Hod-level allocation | `PannaiSeithiAdmin` token on whichever Designation(s) currently hold it | same token, **additionally** granted to the Designation(s) informally called "Farm Admin" (holding `ProductRateApprovals.Update`/`FarmProductMaster.Update`) |
| State-level allocation receipt | `AppRole.SMD` holders (unchanged) | unchanged |
| Region proposal / RM allocation | `AppRole.SMM`/`AppRole.RM` holders (unchanged) | unchanged |
| Field collection | `AppRole.MO/RMD/MDO/JMDO` holders (unchanged) | unchanged |
| Verify Collections, Subscriber Entry, Dispatch | `PannaiSeithiOffice` token on whichever Designation(s) currently hold it | same token, **additionally** granted to the Designation(s) informally called "Farm Office" (holding `productRateManagement.Entry`) |

---

## Part 6 — Proposed navigation

Target structure:
```
SAS
 ├─ Farm
 │   └─ (all existing Farm submenus, unchanged)
 └─ Pannai Seithi
     └─ (all existing Pannai Seithi submenus, designation-based access unchanged)
```

### Exact files requiring modification (menu relocation only — not yet done)

1. **`SPIC.MauiBlazorApp/SPIC.MauiBlazorApp.Shared/Layout/NavMenu.razor`**
   - Remove the standalone Pannai Seithi block (`:80-108`).
   - Add a second `<li class="submenu-item">` sibling to "Farm" inside the SAS collapsible wrapper (`:1248-1285`), rendering `@PannaiMenu` the same way `FarmMenuItems` renders today, with its own `isPannaiOpen`/`ShowPannaiExpanded`-equivalent toggle state so Farm and Pannai Seithi remain **independently** expandable (the client's explicit requirement #2).
   - **Critical fix required for requirement "users with valid Pannai Seithi permissions can access the SAS parent menu without automatically gaining access to Farm":** today the entire SAS wrapper is gated `loginState.IsAdmin && AnyFarmAccessible` (`:1248`). A Pannai-Seithi-only user (e.g., an Office ID designation with no Farm grant and not `IsAdmin`) would **not** see the SAS header at all under the current gate — they'd need the gate widened to `(loginState.IsAdmin && AnyFarmAccessible) || PannaiMenu.Count > 0` (or equivalent), and the "Farm" child specifically must stay independently gated by `AnyFarmAccessible` so a Pannai-only user sees "SAS > Pannai Seithi" but not "SAS > Farm". This is a structural change to the visibility boolean, not just a cut-paste of markup, and needs explicit design sign-off since it changes who sees the "SAS" label at all (today only `IsAdmin` users see it; tomorrow any Pannai Seithi role-holder would too).
2. **`SPIC.MauiBlazorApp/SPIC.MauiBlazorApp.Shared/Services/PannaiSeithiAccess.cs`** — likely unchanged for menu *content* (its `Menu()` method already returns the right items), but should be reviewed if the menu-rendering helper functions (`SubmenuLinkClass`, `MatchClass`, `IsFarmSectionActive`-equivalent) need a parallel `IsPannaiSectionActive()` for the active-state highlighting to work the same way Farm's does.
3. **No change needed** to `RouteAccess.cs` — it already gates by the same `PannaiSeithiAccess.Decide()` regardless of menu nesting, so moving the menu visually does not change URL-level protection.
4. **No change needed** to any controller, DTO, entity, or the Farm module's own files — confirmed no Farm code references the Pannai Seithi menu block or vice versa.

---

## Part 7 — Final report summary

### 7.1 Existing SAS workflow
Two independent systems under one "SAS" umbrella: (a) SAS Portal proper (sample collection → payment → consignment → lab, role-literal `AppRole` gated, `SasController`), and (b) the "Farm" submodule (livestock/orchard product rate requests: Farm Office submits → Farm Admin approves/rejects, 100% `Designation.RoleAccess`-gated, `FarmProductController`). Both sit under the visual "SAS" collapsible menu, but only "Farm" is currently nested inside it; the rest are flat top-level items.

### 7.2 Existing Pannai Seithi workflow
Plan → Issue → Receipt Stock (ADMIN SAS) → hierarchical allocation Hod→State→Rm→Field (each level permission- and range-validated) → region proposal (State MDO drafts, SMM finalizes, caps RM-level allocation) → field collection submission → Office verification (mints registration numbers, creates subscriptions) → subscriber data entry (Office, 4 modes: New/Keep/Additional/Renewal) → dispatch (Office: exclude → generate labels → print → mark dispatched) → role-scoped dashboards throughout. Full detail in Part 2/3 above.

### 7.3 Complete role-wise permission matrix
See Part 4.

### 7.4 Page-wise and API-wise authorization details
See Part 2.4 (pages) and Part 1.3/1.7, Part 2.1/2.3 (APIs) for exact endpoints and gates.

### 7.5 Existing versus proposed designation mapping
See Part 5's mapping table. **Provisional** pending the client confirming the real Designation names behind "FarmAdmin"/"FarmOffice" (§0).

### 7.6 Proposed combined workflow diagram
```
SAS (menu, today: IsAdmin-gated; proposed: widen to (IsAdmin&&Farm) || Pannai)
 ├─ Farm  [unchanged workflow: Farm Office submits rate/product request → Farm Admin approves/rejects]
 └─ Pannai Seithi  [unchanged workflow: ADMIN SAS/HOD setup+allocate → State MDO/SMM propose+finalize
                     → RM/Field allocate+collect → Office verify+enter+dispatch]
     (proposed overlay only: grant PannaiSeithiAdmin/Hod to the "Farm Admin" designation(s),
      grant PannaiSeithiOffice to the "Farm Office" designation(s) — workflow logic itself untouched)
```

### 7.7 Exact files requiring changes (when implementation is approved)
- `SPIC.MauiBlazorApp/SPIC.MauiBlazorApp.Shared/Layout/NavMenu.razor` (menu nesting + visibility gate widening)
- Possibly `SPIC.MauiBlazorApp/SPIC.MauiBlazorApp.Shared/Services/PannaiSeithiAccess.cs` (active-state helper parity only, not access logic)
- **No** changes to `PannaiSeithiController.cs` or its partials, `FarmProductController.cs`, `RouteAccess.cs`, any entity, or any DTO.
- The Designation→permission grant itself is a **data change** via the existing `/Designation` UI (`DesignationController.cs` CRUD), not a code file change.

### 7.8 Database changes, if required
**None required.** `Designation.RoleAccess` is a pre-existing free-text CSV column; adding tokens to it is a data update via the existing Designation screen, not a schema/migration change. No new tables, columns, enum members (beyond what already exists), or migrations are needed for the role-reuse as scoped.

### 7.9 Impact analysis
- **Positive:** zero controller/entity/DTO risk — the proposed change is purely additive at the Designation-grant level plus a menu-rendering change.
- **Risk — menu gate widening:** changing the SAS wrapper's visibility condition (`loginState.IsAdmin && AnyFarmAccessible` → something that also admits Pannai-only users) is the one place behavior genuinely changes for users who don't hold `IsAdmin` today. This must be tested against every existing role combination (see Part 7.10) to confirm Farm-only, Pannai-only, both, and neither all render correctly and that non-authorized items never appear.
- **Risk — Designation dual-grant:** if "Farm Admin"/"Farm Office" are the exact same Designation rows some other users already share for unrelated reasons, granting Pannai Seithi tokens to them would give those *other* users Pannai Seithi access too, as a side effect — this needs a live query of who currently holds those Designation rows before granting anything (explicitly out of scope for this read-only report).
- **No impact** expected on Dealer, CSR, Compliance, Publicity, or any other module — none of their code references `PannaiSeithiAccess`, `FarmProductController`, or the SAS NavMenu block.

### 7.10 Regression testing plan
1. **Menu rendering, all combinations:** (a) `IsAdmin` + Farm access + Pannai access, (b) `IsAdmin` + Farm only, (c) `IsAdmin` + Pannai only, (d) non-admin Farm-designation holder (today: flat list — confirm still correct post-change), (e) non-admin Pannai-only holder (today: separate top-level block — confirm it now appears correctly nested under SAS without granting Farm visibility), (f) a user with neither (SAS header must not appear at all).
2. **Direct-URL access control, unchanged behavior expected:** hit every `/PannaiSeithi*` and `/Farm*`/`/ProductRate*` route directly as each role above; confirm `RouteAccess.cs` gating is unaffected by the menu change (it should be, since it doesn't read menu state).
3. **API authorization, unchanged behavior expected:** re-run existing Pannai Seithi API test coverage (controller-level authorization checks) with no production-config change — confirm `IsAdminSasAsync()`/`IsHodAsync()`/`IsOfficeAsync()` still evaluate identically for all existing Designation/AppRole holders.
4. **New dual-grant scenario:** once a Farm designation is granted a Pannai Seithi token (data change, not code), log in as that designation and confirm: (a) the expected new Pannai Seithi pages become visible and functional, (b) existing Farm pages/behavior are completely unchanged, (c) no unrelated module becomes newly visible.
5. **Historical data integrity:** confirm existing `PannaiAllocation`/`PannaiSubmission`/`PannaiSubscription` records display identically before/after (they key off user IDs, not Designation names, so this should be a no-op — verify, don't assume).
6. **Farm module regression:** full existing Farm workflow (submit → approve/reject → edit catalog → 15-day report) re-tested unchanged, per the explicit restriction "Do not change the existing SAS Farm functionality."

### 7.11 Unconfirmed business requirements requiring management approval

1. **The exact identity of "FarmAdmin"/"FarmOffice"** — these do not exist as named code entities (§0); management must confirm the actual `Designation.Name` value(s) in the live database that this request refers to, before any permission grant can be made.
2. **Scope of reuse** — whether ALL of ADMIN SAS + HOD + Office responsibilities should go to the Farm designations, or only a subset (e.g., maybe Farm Admin should only get Office-tier Pannai Seithi access, not full setup/admin access) — the client's requirement #4 ("we need to understand the complete existing workflow before deciding the revised role mapping") suggests this is still open.
3. **Whether existing Pannai Seithi role-holders (if any already exist, distinct from Farm designations) retain or lose access** once Farm designations are granted the same tokens — a coexistence-vs-handover decision.
4. **The SAS menu visibility gate widening** (§6, item 1) is a genuine behavior change (today non-`IsAdmin` Pannai-Seithi-eligible users don't see a "SAS" header at all) — needs explicit sign-off since it changes what "SAS" visually means for a new class of users.
5. **The Office dashboard's "Stock Received" definition** is already flagged in-code as an open business rule (`PannaiSeithiController.Dispatch.cs:493-494`) — unrelated to this task but surfaced during investigation; flagging per the instruction to report findings faithfully.
6. **The pre-existing menu-permission asymmetry** between `"pannaiseithisubmissions"`'s `AnyRole` gate and other pages' explicit `ReportReader` gate (§2.4) — not caused by this change, but worth a decision on whether to normalize it while touching this area.

---

*End of read-only investigation. No implementation has been performed. Awaiting approval before any menu, permission, or database change.*

---

## 8. UI Enhancements Implemented (2026-12-21)

Two UI-only enhancements were applied to the Pannai Seithi portal with zero changes to KPI calculations, API endpoints, database schema, permissions, roles, or Farm/Publicity modules.

### 8.1 ADMIN SAS Dashboard — 4 × 2 KPI Card Grid
- **Before:** `PannaiSeithiDashboard.razor` applied `pub-kpis--3` (3 cards per row on desktop) to `admin`, `hod`, `state`, and `field` views; `office` used `.pub-kpis` (4 cols) and `smm`/`rm` used `pub-kpis--5` (5 cols).
- **After:** Added `IsAdmin => _view == "admin"` and `.psd-kpis--admin` in `PannaiSeithiDashboard.razor.css`:
  - Desktop (`>= 1200px`): `repeat(4, minmax(0, 1fr))` — 8 KPI cards in two balanced rows (`4 × 2`).
  - Tablet (`< 1200px`): `repeat(2, minmax(0, 1fr))`.
  - Mobile (`< 576px`): `minmax(0, 1fr)`.
- Office ID, SMM/RM, HOD, State, and Field dashboard layouts are unchanged.

### 8.2 Existing `<Skeleton>` Loader Reused Across Pannai Seithi
- **Component reused:** `SPIC.MauiBlazorApp.Shared/Components/DataDisplay/Skeleton.razor` (and `Skeleton.razor.css`) — globally imported via `_Imports.razor`, matching `Dashboard.razor`, `SDWADashboard.razor`, and `SpicDataTable.razor`.
- **Pages updated (replacing plain loading text / hourglass icons with `<Skeleton>`):**
  1. `PannaiSeithiDashboard.razor` — Full dashboard skeleton (header, responsive KPI grid matching 8-card 4×2 for ADMIN SAS / 4 for Office / 5 for SMM & RM, chart/overall cards, summary table) + `try/finally` around `LoadAsync()` so `_loading` always clears on exception.
  2. `PannaiSeithiReceipts.razor` — 3-card KPI skeleton + table skeleton.
  3. `PannaiSeithiSubmissions.razor` — Table skeleton.
  4. `PannaiSeithiSubmissionDetails.razor` — Card skeleton.
  5. `PannaiSeithiSubmit.razor` — Card skeleton.
  6. `PannaiSeithiMyReport.razor` — 3-card KPI skeleton + table skeleton; text skeleton for payment proof files.
  7. `PannaiSeithiEntry.razor` — Card skeleton for submission load.
  8. `PannaiSeithiVerification.razor` — Card skeletons for employee detail and submission detail loads (table already uses `SpicDataTable IsLoading`).
  9. `PannaiSeithiPerformance.razor` — Table skeleton for region totals (main table already uses `SpicDataTable IsLoading`).
  10. `PannaiSeithiTracking.razor` — Text/table/card skeletons for employee chart, region summary tab, and employee detail drawer.
- **Pages already using `<Skeleton>` (directly or via `SpicDataTable IsLoading`):**
  - `PannaiSeithiSetup.razor`, `PannaiSeithiAllocations.razor`, `PannaiSeithiProposal.razor`, `PannaiSeithiDispatch.razor`, `PannaiSeithiLabels.razor`, `PsAllocDetail.razor`, `PsAllocEmployee.razor`, `PannaiSeithiPaymentReport.razor`, `PannaiSeithiSubscribers.razor`.
