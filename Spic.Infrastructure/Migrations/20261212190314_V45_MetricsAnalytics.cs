using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Spic.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class V45_MetricsAnalytics : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int[]>(
                name: "DurationHistogram",
                table: "AppRouteDaily",
                type: "integer[]",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "MaxDurationMs",
                table: "AppRouteDaily",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "P50DurationMs",
                table: "AppRouteDaily",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "P99DurationMs",
                table: "AppRouteDaily",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<long>(
                name: "TotalDurationMs",
                table: "AppRouteDaily",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.CreateTable(
                name: "AppEndpointStatusDaily",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Day = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    App = table.Column<int>(type: "integer", nullable: false),
                    Route = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: false),
                    StatusCode = table.Column<int>(type: "integer", nullable: false),
                    Count = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AppEndpointStatusDaily", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AppUserDaily",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Day = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    App = table.Column<int>(type: "integer", nullable: false),
                    UserId = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: false),
                    UserName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    Role = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Requests = table.Column<int>(type: "integer", nullable: false),
                    PageViews = table.Column<int>(type: "integer", nullable: false),
                    LastAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AppUserDaily", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AppUserRouteDaily",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Day = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    App = table.Column<int>(type: "integer", nullable: false),
                    UserId = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: false),
                    Route = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: false),
                    Hits = table.Column<int>(type: "integer", nullable: false),
                    LastAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AppUserRouteDaily", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AppRequestLogs_DurationMs",
                table: "AppRequestLogs",
                column: "DurationMs");

            migrationBuilder.CreateIndex(
                name: "IX_AppEndpointStatusDaily_Day_App_Route_StatusCode",
                table: "AppEndpointStatusDaily",
                columns: new[] { "Day", "App", "Route", "StatusCode" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AppUserDaily_Day_App_UserId",
                table: "AppUserDaily",
                columns: new[] { "Day", "App", "UserId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AppUserDaily_UserId_Day",
                table: "AppUserDaily",
                columns: new[] { "UserId", "Day" });

            migrationBuilder.CreateIndex(
                name: "IX_AppUserRouteDaily_Day_App_UserId_Route",
                table: "AppUserRouteDaily",
                columns: new[] { "Day", "App", "UserId", "Route" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AppUserRouteDaily_UserId_Day",
                table: "AppUserRouteDaily",
                columns: new[] { "UserId", "Day" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AppEndpointStatusDaily");

            migrationBuilder.DropTable(
                name: "AppUserDaily");

            migrationBuilder.DropTable(
                name: "AppUserRouteDaily");

            migrationBuilder.DropIndex(
                name: "IX_AppRequestLogs_DurationMs",
                table: "AppRequestLogs");

            migrationBuilder.DropColumn(
                name: "DurationHistogram",
                table: "AppRouteDaily");

            migrationBuilder.DropColumn(
                name: "MaxDurationMs",
                table: "AppRouteDaily");

            migrationBuilder.DropColumn(
                name: "P50DurationMs",
                table: "AppRouteDaily");

            migrationBuilder.DropColumn(
                name: "P99DurationMs",
                table: "AppRouteDaily");

            migrationBuilder.DropColumn(
                name: "TotalDurationMs",
                table: "AppRouteDaily");
        }
    }
}
