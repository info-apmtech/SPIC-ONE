using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Spic.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddNoteApprovalinCSR2 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "NoteApprovalAmount",
                table: "CSR2s",
                type: "numeric(18,2)",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "NoteApprovalDate",
                table: "CSR2s",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<byte[]>(
                name: "NoteApprovalFileData",
                table: "CSR2s",
                type: "bytea",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "NoteApprovalFileName",
                table: "CSR2s",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "NoteApprovalAmount",
                table: "CSR2s");

            migrationBuilder.DropColumn(
                name: "NoteApprovalDate",
                table: "CSR2s");

            migrationBuilder.DropColumn(
                name: "NoteApprovalFileData",
                table: "CSR2s");

            migrationBuilder.DropColumn(
                name: "NoteApprovalFileName",
                table: "CSR2s");
        }
    }
}
