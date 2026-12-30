using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Spic.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class V51_PannaiReceiptCopyUploads : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<int>(
                name: "SubmissionId",
                table: "PannaiFiles",
                type: "integer",
                nullable: true,
                oldClrType: typeof(int),
                oldType: "integer");

            migrationBuilder.AddColumn<int>(
                name: "AllocationId",
                table: "PannaiFiles",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ReceiptNo",
                table: "PannaiFiles",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_PannaiFiles_AllocationId_ReceiptNo",
                table: "PannaiFiles",
                columns: new[] { "AllocationId", "ReceiptNo" });

            migrationBuilder.AddForeignKey(
                name: "FK_PannaiFiles_PannaiAllocations_AllocationId",
                table: "PannaiFiles",
                column: "AllocationId",
                principalTable: "PannaiAllocations",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_PannaiFiles_PannaiAllocations_AllocationId",
                table: "PannaiFiles");

            migrationBuilder.DropIndex(
                name: "IX_PannaiFiles_AllocationId_ReceiptNo",
                table: "PannaiFiles");

            migrationBuilder.DropColumn(
                name: "AllocationId",
                table: "PannaiFiles");

            migrationBuilder.DropColumn(
                name: "ReceiptNo",
                table: "PannaiFiles");

            migrationBuilder.AlterColumn<int>(
                name: "SubmissionId",
                table: "PannaiFiles",
                type: "integer",
                nullable: false,
                defaultValue: 0,
                oldClrType: typeof(int),
                oldType: "integer",
                oldNullable: true);
        }
    }
}
