ALTER TABLE "CSR1" ADD COLUMN IF NOT EXISTS "LocationName" character varying(200);
ALTER TABLE "CSR1" ADD COLUMN IF NOT EXISTS "CoverageArea" character varying(20);
INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
SELECT '20270102000000_V59_Csr1LocationTextAndCoverage', '10.0.0'
WHERE NOT EXISTS (SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20270102000000_V59_Csr1LocationTextAndCoverage');
