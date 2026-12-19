START TRANSACTION;
DO $EF$
BEGIN
    IF EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261219100654_V48_PannaiSeithi') THEN
    DROP TABLE "PannaiDispatchBatches";
    END IF;
END $EF$;
DO $EF$
BEGIN
    IF EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261219100654_V48_PannaiSeithi') THEN
    DROP TABLE "PannaiDispatchExclusions";
    END IF;
END $EF$;
DO $EF$
BEGIN
    IF EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261219100654_V48_PannaiSeithi') THEN
    DROP TABLE "PannaiDispatchLabels";
    END IF;
END $EF$;
DO $EF$
BEGIN
    IF EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261219100654_V48_PannaiSeithi') THEN
    DROP TABLE "PannaiFiles";
    END IF;
END $EF$;
DO $EF$
BEGIN
    IF EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261219100654_V48_PannaiSeithi') THEN
    DROP TABLE "PannaiRegionProposalLines";
    END IF;
END $EF$;
DO $EF$
BEGIN
    IF EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261219100654_V48_PannaiSeithi') THEN
    DROP TABLE "PannaiRegistrationCounters";
    END IF;
END $EF$;
DO $EF$
BEGIN
    IF EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261219100654_V48_PannaiSeithi') THEN
    DROP TABLE "PannaiIssues";
    END IF;
END $EF$;
DO $EF$
BEGIN
    IF EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261219100654_V48_PannaiSeithi') THEN
    DROP TABLE "PannaiSubscriptions";
    END IF;
END $EF$;
DO $EF$
BEGIN
    IF EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261219100654_V48_PannaiSeithi') THEN
    DROP TABLE "PannaiRegionProposals";
    END IF;
END $EF$;
DO $EF$
BEGIN
    IF EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261219100654_V48_PannaiSeithi') THEN
    DROP TABLE "PannaiSubmissions";
    END IF;
END $EF$;
DO $EF$
BEGIN
    IF EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261219100654_V48_PannaiSeithi') THEN
    DROP TABLE "PannaiSubscribers";
    END IF;
END $EF$;
DO $EF$
BEGIN
    IF EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261219100654_V48_PannaiSeithi') THEN
    DROP TABLE "PannaiAllocations";
    END IF;
END $EF$;
DO $EF$
BEGIN
    IF EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261219100654_V48_PannaiSeithi') THEN
    DROP TABLE "PannaiReceiptStocks";
    END IF;
END $EF$;
DO $EF$
BEGIN
    IF EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261219100654_V48_PannaiSeithi') THEN
    DROP TABLE "PannaiPlans";
    END IF;
END $EF$;
DO $EF$
BEGIN
    IF EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261219100654_V48_PannaiSeithi') THEN
    DELETE FROM "__EFMigrationsHistory"
    WHERE "MigrationId" = '20261219100654_V48_PannaiSeithi';
    END IF;
END $EF$;
COMMIT;

