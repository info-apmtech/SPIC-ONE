-- Master records missing from the SPIC wholesale sales upload (Q4 SPIC.csv).
-- Safe to run more than once: a name that already exists is skipped.
BEGIN;

INSERT INTO "Companies" ("Name", "IsActive", "CreatedAt", "UpdatedAt", "UpdatedBy")
SELECT 'SPIC', true, now(), now(), 'admin'
WHERE NOT EXISTS (SELECT 1 FROM "Companies" WHERE upper(trim("Name")) = 'SPIC');

INSERT INTO "Plants" ("Name", "IsActive", "CreatedAt", "UpdatedAt", "UpdatedBy")
SELECT 'SPIC Tuticorin', true, now(), now(), 'admin'
WHERE NOT EXISTS (SELECT 1 FROM "Plants" WHERE upper(trim("Name")) = 'SPIC TUTICORIN');

INSERT INTO "DealershipNatures" ("Name", "IsActive", "CreatedAt", "UpdatedAt", "UpdatedBy")
SELECT 'HUB Retailer', true, now(), now(), 'admin'
WHERE NOT EXISTS (SELECT 1 FROM "DealershipNatures" WHERE upper(trim("Name")) = 'HUB RETAILER');

INSERT INTO "Units" ("Name", "IsActive", "CreatedAt", "UpdatedAt", "UpdatedBy")
SELECT '45 Kg Bag', true, now(), now(), 'admin'
WHERE NOT EXISTS (SELECT 1 FROM "Units" WHERE upper(trim("Name")) = '45 KG BAG');

-- Both districts are added under Andhra Pradesh. Change the state if your file says otherwise.
INSERT INTO "Districts" ("DistrictName", "StateId", "IsActive", "CreatedAt", "UpdatedAt", "UpdatedBy")
SELECT d.name, s."Id", true, now(), now(), 'admin'
FROM (VALUES ('Markapuram'), ('Polavaram')) AS d(name)
JOIN "States" s ON upper(trim(s."StateName")) = 'ANDHRA PRADESH'
WHERE NOT EXISTS (
    SELECT 1 FROM "Districts" x
    WHERE x."StateId" = s."Id" AND upper(trim(x."DistrictName")) = upper(d.name));

COMMIT;
