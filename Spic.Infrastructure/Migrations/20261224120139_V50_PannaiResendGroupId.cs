using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Spic.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class V50_PannaiResendGroupId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "ResendGroupId",
                table: "PannaiReceiptResendAttempts",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_PannaiReceiptResendAttempts_ResendGroupId",
                table: "PannaiReceiptResendAttempts",
                column: "ResendGroupId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PannaiReceiptResendAttempts_ResendGroupId",
                table: "PannaiReceiptResendAttempts");

            migrationBuilder.DropColumn(
                name: "ResendGroupId",
                table: "PannaiReceiptResendAttempts");
        }
    }
}
