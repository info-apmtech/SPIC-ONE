using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Spic.Infrastructure.Data;

#nullable disable

namespace Spic.Infrastructure.Migrations
{
    // Written by hand (no Designer file), so the two attributes live here.
    [DbContext(typeof(AppDbContext))]
    [Migration("20261230060000_V55_ComplianceEmployeesAndFertilizer")]
    public partial class V55_ComplianceEmployeesAndFertilizer : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "FertilizerProductId",
                table: "ComplianceCertificates",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "CmpDocumentTypeEmployees",
                columns: table => new
                {
                    DocumentTypeId = table.Column<int>(type: "integer", nullable: false),
                    UserId = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CmpDocumentTypeEmployees", x => new { x.DocumentTypeId, x.UserId });
                });
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "CmpDocumentTypeEmployees");
            migrationBuilder.DropColumn(name: "FertilizerProductId", table: "ComplianceCertificates");
        }
    }
}
