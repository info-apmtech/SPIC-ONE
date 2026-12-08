using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Spic.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ExtendWhatsAppNotificationsForWelfare : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<int>(
                name: "GuestHouseBookingId",
                table: "GuestHouseWhatsAppNotifications",
                type: "integer",
                nullable: true,
                oldClrType: typeof(int),
                oldType: "integer");

            migrationBuilder.AddColumn<int>(
                name: "CycleNo",
                table: "GuestHouseWhatsAppNotifications",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RecipientUserId",
                table: "GuestHouseWhatsAppNotifications",
                type: "character varying(450)",
                maxLength: 450,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "WelfareApplicationId",
                table: "GuestHouseWhatsAppNotifications",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_GuestHouseWhatsAppNotifications_WelfareApplicationId_Notifi~",
                table: "GuestHouseWhatsAppNotifications",
                columns: new[] { "WelfareApplicationId", "NotificationType", "CycleNo", "Recipient" },
                unique: true,
                filter: "\"WelfareApplicationId\" IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_GuestHouseWhatsAppNotifications_ExactlyOneModule",
                table: "GuestHouseWhatsAppNotifications",
                sql: "(\"GuestHouseBookingId\" IS NOT NULL AND \"WelfareApplicationId\" IS NULL) OR (\"GuestHouseBookingId\" IS NULL AND \"WelfareApplicationId\" IS NOT NULL)");

            migrationBuilder.AddForeignKey(
                name: "FK_GuestHouseWhatsAppNotifications_WelfareApplications_Welfare~",
                table: "GuestHouseWhatsAppNotifications",
                column: "WelfareApplicationId",
                principalTable: "WelfareApplications",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_GuestHouseWhatsAppNotifications_WelfareApplications_Welfare~",
                table: "GuestHouseWhatsAppNotifications");

            migrationBuilder.DropIndex(
                name: "IX_GuestHouseWhatsAppNotifications_WelfareApplicationId_Notifi~",
                table: "GuestHouseWhatsAppNotifications");

            migrationBuilder.DropCheckConstraint(
                name: "CK_GuestHouseWhatsAppNotifications_ExactlyOneModule",
                table: "GuestHouseWhatsAppNotifications");

            migrationBuilder.DropColumn(
                name: "CycleNo",
                table: "GuestHouseWhatsAppNotifications");

            migrationBuilder.DropColumn(
                name: "RecipientUserId",
                table: "GuestHouseWhatsAppNotifications");

            migrationBuilder.DropColumn(
                name: "WelfareApplicationId",
                table: "GuestHouseWhatsAppNotifications");

            migrationBuilder.AlterColumn<int>(
                name: "GuestHouseBookingId",
                table: "GuestHouseWhatsAppNotifications",
                type: "integer",
                nullable: false,
                defaultValue: 0,
                oldClrType: typeof(int),
                oldType: "integer",
                oldNullable: true);
        }
    }
}
