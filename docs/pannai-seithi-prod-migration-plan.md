# Pannai Seithi: production database plan for V48 (prepared 2026-12-19, NOT executed)

Nothing in this document has been run against production. It is the plan to follow once the module is approved for release.

## 1. Current state

| | State |
|---|---|
| Local `spicone_dev` | **Updated.** `20261219100654_V48_PannaiSeithi` applied (latest row of `__EFMigrationsHistory`, EF 10.0.16). 14 tables, 41 indexes (14 primary keys + 27; 11 of the 27 unique), 12 foreign keys, exactly as the migration defines. `dotnet ef migrations has-pending-model-changes`: "No changes have been made to the model since the last migration." The API reads and writes real records (API suites 73/73 and 39/39). |
| Production | **Pending (not verified by query).** Last production migration: V43-V47 with release `bd1ff272` on 2026-12-18. V48 exists only in the uncommitted `Satham` checkout, so it cannot be in production. Confirm with the read-only query in §2. |
| Additional migration | **None required.** The entities and `AppDbContext` have not changed since V48. |

## 2. Read-only production check (run by the owner)

```sql
SELECT "MigrationId" FROM "__EFMigrationsHistory" ORDER BY "MigrationId" DESC LIMIT 3;
SELECT count(*) AS pannai_tables FROM pg_tables WHERE schemaname = 'public' AND tablename LIKE 'Pannai%';
SELECT "Id", "RegionName", "RegionCode" FROM "Regions" ORDER BY "Id";  -- region codes Office ID verification needs
```

Expected before release: the latest row is `20261217122816_V47_LibraryBrochureLanguages`, and `pannai_tables` = 0. If V47 is not the latest, stop and re-plan, because the scripts below assume V47.

## 3. What V48 changes

- It creates 14 new `Pannai*` tables, with their indexes and foreign keys. The foreign keys only link Pannai tables to each other.
- It does not alter, drop or backfill any existing table. It has no data seeding and no raw SQL.
- It does not lock existing tables, so live users are not affected while it runs. The new tables are empty, so the index builds are instant.
- **Rollback** (`Down`) drops only the 14 Pannai tables. Run it before Pannai has live data, or after exporting those tables.

## 4. Prerequisites

1. **Approval:** client sign-off that the module may go live, despite the open business rules in `pannai-seithi-audit.md` §7 (items 1-16).
2. **Commit:** the Pannai work committed and merged to the release branch.
3. **Region codes:** a `RegionCode` (e.g. SLM, CBE) for every region that will verify submissions. Without one, verification in that region stops with a clear message. These are data entries, not part of the migration.
4. **Grants** on the Designation screen after deploy:
   - `PannaiSeithiAdmin` (ADMIN SAS)
   - `PannaiSeithiOffice` (Office ID)
   - `PannaiSeithiHod`, optional, since `AppRole.MDHOD` already counts as HOD
5. **Office ID locations:** each Office ID user needs a location row (state / region). An Office ID with no location sees nothing.
6. **Optional settings:** `PannaiSeithi:ReviewWindowYears` and `PannaiSeithi:ExpiringSoonDays`. Leave them unset until the rules are decided.
7. **Uploads folder:** the API writes proofs under `Uploads/PannaiSeithi/{id}`. It must be on the persistent Azure Files mount, as Publicity uploads are.
8. **Docker:** Docker Desktop running, and the usual local `docker build -f SpicAPI/Dockerfile` pre-test. No new project or native package was added.

## 5. Backup, migrate, deploy (owner runs each step)

1. **Dry run.** Locally, run `dotnet ef migrations list --context AppDbContext` against the release commit. The only pending migration must be V48.
2. **Backup.** Run `az containerapp job start --name caj-spicone-dbbackup-prd --resource-group rg-spicone-prod`. Then confirm the new dump in blob `stspiconebkprdp657hv` / `pg-dumps`, using `--auth-mode login`. Azure point-in-time restore (35 days) is the second layer.
3. **Read-only check.** Run the queries in §2.
4. **Migrate.** Apply `deploy/sql/V48_PannaiSeithi.sql` in one session. It is idempotent: each step checks `__EFMigrationsHistory`, so a second run does nothing. It was regenerated today and matches the migration byte for byte. Alternatively, run `dotnet ef database update 20261219100654_V48_PannaiSeithi --context AppDbContext` with the production connection string.
5. **Verify.**
   - `pannai_tables` = 14.
   - The latest history row is V48.
   - The Pannai index count is 41: `SELECT count(*) FROM pg_indexes WHERE tablename LIKE 'Pannai%'`.
6. **Deploy the app.** Run the usual `deploy.ps1` release with `-WebApiBaseUrl https://api.spicone.in/`.
   - Migrate first, then deploy. The running app ignores the new tables. The new app needs them only on Pannai pages.
7. **After deploy.**
   - Enter the grants and region codes.
   - Sign in as ADMIN SAS and open the Pannai dashboard, which should be empty.
   - Create the FY plan, issues and receipt stock only when the business is ready.

## 6. Rollback

| Situation | Action |
|---|---|
| App problem, schema fine | Redeploy the previous image tag. The extra empty tables do no harm. |
| Remove the schema, no Pannai data yet | Run `deploy/sql/V48_PannaiSeithi_rollback.sql` (idempotent). It drops only the 14 Pannai tables and V48's history row. Or run `dotnet ef database update 20261217122816_V47_LibraryBrochureLanguages --context AppDbContext`. |
| Remove the schema after Pannai data exists | First `pg_dump -t '"Pannai*"'` to keep the data, then roll back as above. Never restore the whole-database backup for this: it would undo every other module's writes since the backup. |

**Rehearsed locally on 2026-12-19**, on a throwaway clone of `spicone_dev` (since dropped):
- Rollback to V47 removed exactly the 14 tables. Other data was unchanged (`AppUsers` 74 → 74).
- Re-applying V48 recreated the 14 tables and all 41 indexes.
