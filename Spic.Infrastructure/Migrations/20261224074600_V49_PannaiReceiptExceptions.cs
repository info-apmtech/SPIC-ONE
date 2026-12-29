using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Spic.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class V49_PannaiReceiptExceptions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PannaiSubscriptions_SubmissionId",
                table: "PannaiSubscriptions");

            migrationBuilder.AddColumn<int>(
                name: "RegistrationSeq",
                table: "PannaiSubscriptions",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "PannaiReceiptExceptions",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    SubmissionId = table.Column<int>(type: "integer", nullable: false),
                    ReceiptNo = table.Column<int>(type: "integer", nullable: false),
                    Reason = table.Column<int>(type: "integer", nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    RaisedByUserId = table.Column<string>(type: "text", nullable: false),
                    RaisedByName = table.Column<string>(type: "text", nullable: false),
                    RaisedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    Remarks = table.Column<string>(type: "text", nullable: true),
                    ResolvedByUserId = table.Column<string>(type: "text", nullable: true),
                    ResolvedByName = table.Column<string>(type: "text", nullable: true),
                    ResolvedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    CancelledByUserId = table.Column<string>(type: "text", nullable: true),
                    CancelledByName = table.Column<string>(type: "text", nullable: true),
                    CancelledAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    CancellationReason = table.Column<string>(type: "text", nullable: true),
                    CurrentAttemptCount = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PannaiReceiptExceptions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PannaiReceiptExceptions_PannaiSubmissions_SubmissionId",
                        column: x => x.SubmissionId,
                        principalTable: "PannaiSubmissions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PannaiReceiptResendAttempts",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ExceptionId = table.Column<int>(type: "integer", nullable: false),
                    AttemptNo = table.Column<int>(type: "integer", nullable: false),
                    ResponseType = table.Column<int>(type: "integer", nullable: false),
                    EmployeeRemarks = table.Column<string>(type: "text", nullable: true),
                    ResendCourierNo = table.Column<string>(type: "text", nullable: true),
                    ResendCourierDate = table.Column<DateOnly>(type: "date", nullable: true),
                    ProofFileId = table.Column<int>(type: "integer", nullable: true),
                    SentByUserId = table.Column<string>(type: "text", nullable: false),
                    SentByName = table.Column<string>(type: "text", nullable: false),
                    SentAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    ReviewOutcome = table.Column<int>(type: "integer", nullable: true),
                    ReviewedByUserId = table.Column<string>(type: "text", nullable: true),
                    ReviewedByName = table.Column<string>(type: "text", nullable: true),
                    ReviewedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    ReviewRemarks = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PannaiReceiptResendAttempts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PannaiReceiptResendAttempts_PannaiFiles_ProofFileId",
                        column: x => x.ProofFileId,
                        principalTable: "PannaiFiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PannaiReceiptResendAttempts_PannaiReceiptExceptions_Excepti~",
                        column: x => x.ExceptionId,
                        principalTable: "PannaiReceiptExceptions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PannaiSubscriptions_SubmissionId_ReceiptNo",
                table: "PannaiSubscriptions",
                columns: new[] { "SubmissionId", "ReceiptNo" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PannaiReceiptExceptions_SubmissionId",
                table: "PannaiReceiptExceptions",
                column: "SubmissionId");

            migrationBuilder.CreateIndex(
                name: "IX_PannaiReceiptExceptions_SubmissionId_ReceiptNo",
                table: "PannaiReceiptExceptions",
                columns: new[] { "SubmissionId", "ReceiptNo" },
                unique: true,
                filter: "\"Status\" <> 5");

            migrationBuilder.CreateIndex(
                name: "IX_PannaiReceiptResendAttempts_ExceptionId_AttemptNo",
                table: "PannaiReceiptResendAttempts",
                columns: new[] { "ExceptionId", "AttemptNo" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PannaiReceiptResendAttempts_ProofFileId",
                table: "PannaiReceiptResendAttempts",
                column: "ProofFileId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PannaiReceiptResendAttempts");

            migrationBuilder.DropTable(
                name: "PannaiReceiptExceptions");

            migrationBuilder.DropIndex(
                name: "IX_PannaiSubscriptions_SubmissionId_ReceiptNo",
                table: "PannaiSubscriptions");

            migrationBuilder.DropColumn(
                name: "RegistrationSeq",
                table: "PannaiSubscriptions");

            migrationBuilder.CreateIndex(
                name: "IX_PannaiSubscriptions_SubmissionId",
                table: "PannaiSubscriptions",
                column: "SubmissionId");
        }
    }
}
