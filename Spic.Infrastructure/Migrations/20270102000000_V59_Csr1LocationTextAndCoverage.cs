using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Spic.Infrastructure.Data;

#nullable disable

namespace Spic.Infrastructure.Migrations
{
    /// <inheritdoc />
    [DbContext(typeof(AppDbContext))]
    [Migration("20270102000000_V59_Csr1LocationTextAndCoverage")]
    public partial class V59_Csr1LocationTextAndCoverage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(name: "LocationName", table: "CSR1", type: "character varying(200)", maxLength: 200, nullable: true);
            migrationBuilder.AddColumn<string>(name: "CoverageArea", table: "CSR1", type: "character varying(20)", maxLength: 20, nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "LocationName", table: "CSR1");
            migrationBuilder.DropColumn(name: "CoverageArea", table: "CSR1");
        }
    }
}
