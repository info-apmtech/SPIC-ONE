using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Spic.Infrastructure.Data;

#nullable disable

namespace Spic.Infrastructure.Migrations
{
    // Written by hand (no Designer file), so the two attributes live here.
    [DbContext(typeof(AppDbContext))]
    [Migration("20261230120000_V56_ComplianceMultiSelectAndDealerId")]
    public partial class V56_ComplianceMultiSelectAndDealerId : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                ALTER TABLE "ComplianceCertificates" ADD "EntityCompany" integer NULL;
                ALTER TABLE "ComplianceCertificates" ADD "SpecialtyIds" integer[] NOT NULL DEFAULT '{}';
                ALTER TABLE "ComplianceCertificates" ADD "FertilizerProductIds" integer[] NOT NULL DEFAULT '{}';

                -- Keep what was chosen before. The old single-value columns stay in the table, unused.
                UPDATE "ComplianceCertificates" SET "SpecialtyIds" = ARRAY["SpecialtyId"] WHERE "SpecialtyId" IS NOT NULL;
                UPDATE "ComplianceCertificates" SET "FertilizerProductIds" = ARRAY["FertilizerProductId"] WHERE "FertilizerProductId" IS NOT NULL;

                -- Entity used to pick the dealer: give those types the DealerId field with the same settings.
                INSERT INTO "ComplianceDocumentTypeFields" ("DocumentTypeId", "FieldKey", "IsVisible", "IsRequired", "SortOrder")
                SELECT f."DocumentTypeId", 'DealerId', f."IsVisible", f."IsRequired", f."SortOrder"
                FROM "ComplianceDocumentTypeFields" f
                WHERE f."FieldKey" = 'Entity'
                  AND NOT EXISTS (SELECT 1 FROM "ComplianceDocumentTypeFields" d
                                  WHERE d."DocumentTypeId" = f."DocumentTypeId" AND d."FieldKey" = 'DealerId');
                """);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DELETE FROM "ComplianceDocumentTypeFields" WHERE "FieldKey" = 'DealerId';
                ALTER TABLE "ComplianceCertificates" DROP COLUMN "EntityCompany";
                ALTER TABLE "ComplianceCertificates" DROP COLUMN "SpecialtyIds";
                ALTER TABLE "ComplianceCertificates" DROP COLUMN "FertilizerProductIds";
                """);
        }
    }
}