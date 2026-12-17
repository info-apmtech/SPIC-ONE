using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Spic.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddReceiptDetailsINcompliance : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "DirectRenewalCompletedAt",
                table: "ComplianceCertificates",
                type: "timestamp without time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "DirectRenewalNewCertificateId",
                table: "ComplianceCertificates",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "DirectRenewalReceiptAmount",
                table: "ComplianceCertificates",
                type: "numeric(18,2)",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "DirectRenewalReceiptDate",
                table: "ComplianceCertificates",
                type: "timestamp without time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DirectRenewalRemarks",
                table: "ComplianceCertificates",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DirectRenewalCompletedAt",
                table: "ComplianceCertificates");

            migrationBuilder.DropColumn(
                name: "DirectRenewalNewCertificateId",
                table: "ComplianceCertificates");

            migrationBuilder.DropColumn(
                name: "DirectRenewalReceiptAmount",
                table: "ComplianceCertificates");

            migrationBuilder.DropColumn(
                name: "DirectRenewalReceiptDate",
                table: "ComplianceCertificates");

            migrationBuilder.DropColumn(
                name: "DirectRenewalRemarks",
                table: "ComplianceCertificates");
        }
    }
}
