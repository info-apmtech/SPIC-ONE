using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Spic.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddUnavailabilityReasonMasterAndDays : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "UnavailabilityReasons",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ReasonName = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedBy = table.Column<string>(type: "text", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    UpdatedBy = table.Column<string>(type: "text", nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UnavailabilityReasons", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "JmdoTaskAllocationUnavailableDays",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    AllocationId = table.Column<int>(type: "integer", nullable: false),
                    Day = table.Column<int>(type: "integer", nullable: false),
                    UnavailableDate = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    UnavailabilityReasonId = table.Column<int>(type: "integer", nullable: false),
                    ReasonName = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_JmdoTaskAllocationUnavailableDays", x => x.Id);
                    table.ForeignKey(
                        name: "FK_JmdoTaskAllocationUnavailableDays_JmdoTaskAllocations_Alloc~",
                        column: x => x.AllocationId,
                        principalTable: "JmdoTaskAllocations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_JmdoTaskAllocationUnavailableDays_UnavailabilityReasons_Una~",
                        column: x => x.UnavailabilityReasonId,
                        principalTable: "UnavailabilityReasons",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_JmdoTaskAllocationUnavailableDays_AllocationId_Day",
                table: "JmdoTaskAllocationUnavailableDays",
                columns: new[] { "AllocationId", "Day" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_JmdoTaskAllocationUnavailableDays_UnavailabilityReasonId",
                table: "JmdoTaskAllocationUnavailableDays",
                column: "UnavailabilityReasonId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "JmdoTaskAllocationUnavailableDays");

            migrationBuilder.DropTable(
                name: "UnavailabilityReasons");
        }
    }
}
