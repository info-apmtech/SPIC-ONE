using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Spic.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class V53_WholesalerStock : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "WholesalerStocks",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    PeriodFrom = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    PeriodTo = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    SecondPeriodFrom = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    SecondPeriodTo = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    CompanyId = table.Column<int>(type: "integer", nullable: true),
                    PlantId = table.Column<int>(type: "integer", nullable: true),
                    ProductId = table.Column<int>(type: "integer", nullable: true),
                    IfmsProductId = table.Column<int>(type: "integer", nullable: true),
                    StateId = table.Column<int>(type: "integer", nullable: true),
                    DistrictId = table.Column<int>(type: "integer", nullable: true),
                    DealershipNatureId = table.Column<int>(type: "integer", nullable: true),
                    AgencyName = table.Column<string>(type: "text", nullable: true),
                    DealerRegistrationId = table.Column<int>(type: "integer", nullable: true),
                    IfmsDealerId = table.Column<int>(type: "integer", nullable: true),
                    IfmsId = table.Column<int>(type: "integer", nullable: true),
                    OpeningBalance = table.Column<decimal>(type: "numeric", nullable: false),
                    CompWsSale = table.Column<decimal>(type: "numeric", nullable: false),
                    CompWsSaleRcpt = table.Column<decimal>(type: "numeric", nullable: false),
                    ReceivedFromWs = table.Column<decimal>(type: "numeric", nullable: false),
                    ReceivedFromWsAck = table.Column<decimal>(type: "numeric", nullable: false),
                    WsRtSale = table.Column<decimal>(type: "numeric", nullable: false),
                    WsRtSaleRcpt = table.Column<decimal>(type: "numeric", nullable: false),
                    WsWsSale = table.Column<decimal>(type: "numeric", nullable: false),
                    WsWsSaleRcpt = table.Column<decimal>(type: "numeric", nullable: false),
                    TotalSalesByWs = table.Column<decimal>(type: "numeric", nullable: false),
                    StockTransferWsToRetailer = table.Column<decimal>(type: "numeric", nullable: false),
                    StockTransferWsToRetailerAck = table.Column<decimal>(type: "numeric", nullable: false),
                    BalanceWithWs = table.Column<decimal>(type: "numeric", nullable: false),
                    TotalAckToWs = table.Column<decimal>(type: "numeric", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    UpdatedBy = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WholesalerStocks", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_WholesalerStocks_PeriodTo_PeriodFrom",
                table: "WholesalerStocks",
                columns: new[] { "PeriodTo", "PeriodFrom" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "WholesalerStocks");
        }
    }
}
