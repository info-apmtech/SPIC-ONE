using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Spic.Infrastructure.Data;

#nullable disable

namespace Spic.Infrastructure.Migrations
{
    // Written by hand (no Designer file), so the two attributes live here.
    [DbContext(typeof(AppDbContext))]
    [Migration("20261231060000_V57_CreditLimitSalesSdwaProductGroup")]
    public partial class V57_CreditLimitSalesSdwaProductGroup : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SdwaProductGroup",
                table: "DealerCreditLimitSalesData",
                type: "text",
                nullable: true);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SdwaProductGroup",
                table: "DealerCreditLimitSalesData");
        }
    }
}
