-- Merges IFMS dealers that are saved twice (same external ID, same state, same name, no district),
-- which stops the upload with "multiple conflicting historical NULL-District IFMS dealer mappings".
-- Rows are moved to the older dealer (lowest Id). No dealer is deleted.
-- Every changed row is recorded in "IfmsDealerMergeLog" so it can be undone.
BEGIN;

CREATE TEMP TABLE merge_map ON COMMIT DROP AS
WITH links AS (
    SELECT "IfmsId" AS ext, "IfmsDealerId" AS dealer, "StateId" AS st, "DistrictId" AS dist FROM "DptReports"
    UNION ALL SELECT "IfmsId", "IfmsDealerId", "StateId", "DistrictId" FROM "SalesAndReceipts"
    UNION ALL SELECT "IfmsId", "IfmsDealerId", "StateId", "DistrictId" FROM "WholesalerStockAsOnTodays"
),
conflicts AS (
    SELECT array_agg(DISTINCT l.dealer ORDER BY l.dealer) AS dealers
    FROM links l
    JOIN "IfmsDealers" d ON d."Id" = l.dealer AND d."DistrictId" IS NULL AND d."StateId" = l.st
    WHERE l.dist IS NULL AND l.ext IS NOT NULL
    GROUP BY l.ext, l.st
    HAVING count(DISTINCT l.dealer) > 1
       AND count(DISTINCT upper(regexp_replace(d."Name", '[^a-zA-Z0-9]', '', 'g'))) = 1
)
SELECT u.dup, min(c.dealers[1]) AS keeper
FROM conflicts c
CROSS JOIN LATERAL unnest(c.dealers) AS u(dup)
WHERE u.dup <> c.dealers[1]
GROUP BY u.dup;

-- A dealer to be kept may itself be a duplicate of an older one: follow the chain to the oldest.
UPDATE merge_map m SET keeper = k.keeper FROM merge_map k WHERE m.keeper = k.dup;
UPDATE merge_map m SET keeper = k.keeper FROM merge_map k WHERE m.keeper = k.dup;

CREATE TABLE IF NOT EXISTS "IfmsDealerMergeLog" (
    "TableName" text NOT NULL, "ColumnName" text NOT NULL, "RowId" integer NOT NULL,
    "OldDealerId" integer NOT NULL, "NewDealerId" integer NOT NULL, "MergedAt" timestamp NOT NULL DEFAULT now()
);

-- DptReports
INSERT INTO "IfmsDealerMergeLog" SELECT 'DptReports', 'IfmsDealerId', t."Id", m.dup, m.keeper FROM "DptReports" t JOIN merge_map m ON t."IfmsDealerId" = m.dup;
UPDATE "DptReports" t SET "IfmsDealerId" = m.keeper FROM merge_map m WHERE t."IfmsDealerId" = m.dup;

-- SalesAndReceipts
INSERT INTO "IfmsDealerMergeLog" SELECT 'SalesAndReceipts', 'IfmsDealerId', t."Id", m.dup, m.keeper FROM "SalesAndReceipts" t JOIN merge_map m ON t."IfmsDealerId" = m.dup;
UPDATE "SalesAndReceipts" t SET "IfmsDealerId" = m.keeper FROM merge_map m WHERE t."IfmsDealerId" = m.dup;

-- WholesalerStockAsOnTodays
INSERT INTO "IfmsDealerMergeLog" SELECT 'WholesalerStockAsOnTodays', 'IfmsDealerId', t."Id", m.dup, m.keeper FROM "WholesalerStockAsOnTodays" t JOIN merge_map m ON t."IfmsDealerId" = m.dup;
UPDATE "WholesalerStockAsOnTodays" t SET "IfmsDealerId" = m.keeper FROM merge_map m WHERE t."IfmsDealerId" = m.dup;

-- SalesCompanySales
INSERT INTO "IfmsDealerMergeLog" SELECT 'SalesCompanySales', 'IfmsDealerId', t."Id", m.dup, m.keeper FROM "SalesCompanySales" t JOIN merge_map m ON t."IfmsDealerId" = m.dup;
UPDATE "SalesCompanySales" t SET "IfmsDealerId" = m.keeper FROM merge_map m WHERE t."IfmsDealerId" = m.dup;

-- SalesWholesalers (buyer and seller)
INSERT INTO "IfmsDealerMergeLog" SELECT 'SalesWholesalers', 'IfmsDealerId', t."Id", m.dup, m.keeper FROM "SalesWholesalers" t JOIN merge_map m ON t."IfmsDealerId" = m.dup;
UPDATE "SalesWholesalers" t SET "IfmsDealerId" = m.keeper FROM merge_map m WHERE t."IfmsDealerId" = m.dup;
INSERT INTO "IfmsDealerMergeLog" SELECT 'SalesWholesalers', 'IfmsWholesalerId', t."Id", m.dup, m.keeper FROM "SalesWholesalers" t JOIN merge_map m ON t."IfmsWholesalerId" = m.dup;
UPDATE "SalesWholesalers" t SET "IfmsWholesalerId" = m.keeper FROM merge_map m WHERE t."IfmsWholesalerId" = m.dup;

SELECT count(*) AS dealers_merged FROM merge_map;

COMMIT;
