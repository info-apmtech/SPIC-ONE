using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace Spic.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class V47_LibraryBrochureLanguages : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "LibraryLanguages",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Code = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    Name = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    SortOrder = table.Column<int>(type: "integer", nullable: false),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false),
                    IsDefault = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedBy = table.Column<string>(type: "text", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    UpdatedBy = table.Column<string>(type: "text", nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LibraryLanguages", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "LibraryContentDocuments",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ContentId = table.Column<int>(type: "integer", nullable: false),
                    LanguageId = table.Column<int>(type: "integer", nullable: false),
                    FilePath = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    FileName = table.Column<string>(type: "character varying(260)", maxLength: 260, nullable: false),
                    FileSize = table.Column<long>(type: "bigint", nullable: false),
                    IsDefault = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedBy = table.Column<string>(type: "text", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    UpdatedBy = table.Column<string>(type: "text", nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LibraryContentDocuments", x => x.Id);
                    table.ForeignKey(
                        name: "FK_LibraryContentDocuments_LibraryContents_ContentId",
                        column: x => x.ContentId,
                        principalTable: "LibraryContents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_LibraryContentDocuments_LibraryLanguages_LanguageId",
                        column: x => x.LanguageId,
                        principalTable: "LibraryLanguages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.InsertData(
                table: "LibraryLanguages",
                columns: new[] { "Id", "Code", "CreatedAt", "CreatedBy", "IsActive", "IsDefault", "Name", "SortOrder", "UpdatedAt", "UpdatedBy" },
                values: new object[,]
                {
                    { 1, "en", new DateTime(2026, 12, 17, 0, 0, 0, 0, DateTimeKind.Unspecified), "system", true, true, "English", 1, new DateTime(2026, 12, 17, 0, 0, 0, 0, DateTimeKind.Unspecified), "system" },
                    { 2, "hi", new DateTime(2026, 12, 17, 0, 0, 0, 0, DateTimeKind.Unspecified), "system", true, false, "Hindi", 2, new DateTime(2026, 12, 17, 0, 0, 0, 0, DateTimeKind.Unspecified), "system" },
                    { 3, "ta", new DateTime(2026, 12, 17, 0, 0, 0, 0, DateTimeKind.Unspecified), "system", true, false, "Tamil", 3, new DateTime(2026, 12, 17, 0, 0, 0, 0, DateTimeKind.Unspecified), "system" },
                    { 4, "te", new DateTime(2026, 12, 17, 0, 0, 0, 0, DateTimeKind.Unspecified), "system", true, false, "Telugu", 4, new DateTime(2026, 12, 17, 0, 0, 0, 0, DateTimeKind.Unspecified), "system" },
                    { 5, "ml", new DateTime(2026, 12, 17, 0, 0, 0, 0, DateTimeKind.Unspecified), "system", true, false, "Malayalam", 5, new DateTime(2026, 12, 17, 0, 0, 0, 0, DateTimeKind.Unspecified), "system" },
                    { 6, "kn", new DateTime(2026, 12, 17, 0, 0, 0, 0, DateTimeKind.Unspecified), "system", true, false, "Kannada", 6, new DateTime(2026, 12, 17, 0, 0, 0, 0, DateTimeKind.Unspecified), "system" },
                    { 7, "mr", new DateTime(2026, 12, 17, 0, 0, 0, 0, DateTimeKind.Unspecified), "system", true, false, "Marathi", 7, new DateTime(2026, 12, 17, 0, 0, 0, 0, DateTimeKind.Unspecified), "system" },
                    { 8, "bn", new DateTime(2026, 12, 17, 0, 0, 0, 0, DateTimeKind.Unspecified), "system", true, false, "Bengali", 8, new DateTime(2026, 12, 17, 0, 0, 0, 0, DateTimeKind.Unspecified), "system" }
                });

            migrationBuilder.CreateIndex(
                name: "IX_LibraryContentDocuments_ContentId_LanguageId",
                table: "LibraryContentDocuments",
                columns: new[] { "ContentId", "LanguageId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_LibraryContentDocuments_LanguageId",
                table: "LibraryContentDocuments",
                column: "LanguageId");

            migrationBuilder.CreateIndex(
                name: "IX_LibraryLanguages_Code",
                table: "LibraryLanguages",
                column: "Code",
                unique: true);
            // The identity sequence is moved past the seeded ids 1-8 by Npgsql itself (it emits a
            // setval after InsertData), so the first language added from the app gets id 9.
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "LibraryContentDocuments");

            migrationBuilder.DropTable(
                name: "LibraryLanguages");
        }
    }
}
