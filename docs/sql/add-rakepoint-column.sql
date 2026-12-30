START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261229094406_V52_WarehouseReconRakePoint') THEN
    ALTER TABLE "WarehouseDistrictGlobalStockReconciliations" ADD "RakePointId" integer;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261229094406_V52_WarehouseReconRakePoint') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261229094406_V52_WarehouseReconRakePoint', '10.0.16');
    END IF;
END $EF$;
COMMIT;

