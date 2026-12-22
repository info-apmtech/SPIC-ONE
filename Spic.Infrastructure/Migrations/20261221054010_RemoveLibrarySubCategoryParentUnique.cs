using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Spic.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class RemoveLibrarySubCategoryParentUnique : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_LibraryCategories_Kind_NormalizedName",
                table: "LibraryCategories");

            migrationBuilder.CreateIndex(
                name: "IX_LibraryCategories_Kind_NormalizedName",
                table: "LibraryCategories",
                columns: new[] { "Kind", "NormalizedName" },
                unique: true,
                filter: "\"ParentCategoryId\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_LibraryCategories_Kind_ParentCategoryId_NormalizedName",
                table: "LibraryCategories",
                columns: new[] { "Kind", "ParentCategoryId", "NormalizedName" },
                unique: true,
                filter: "\"ParentCategoryId\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_LibraryCategories_Kind_NormalizedName",
                table: "LibraryCategories");

            migrationBuilder.DropIndex(
                name: "IX_LibraryCategories_Kind_ParentCategoryId_NormalizedName",
                table: "LibraryCategories");

            migrationBuilder.CreateIndex(
                name: "IX_LibraryCategories_Kind_NormalizedName",
                table: "LibraryCategories",
                columns: new[] { "Kind", "NormalizedName" },
                unique: true);
        }
    }
}
