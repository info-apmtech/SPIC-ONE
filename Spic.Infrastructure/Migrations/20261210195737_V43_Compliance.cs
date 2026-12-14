using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Spic.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class V43_Compliance : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ComplianceDocumentTypes",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Name = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    Description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    DefaultReminderDays = table.Column<int>(type: "integer", nullable: false),
                    RequiresStateApproval = table.Column<bool>(type: "boolean", nullable: false),
                    RequiresCentralApproval = table.Column<bool>(type: "boolean", nullable: false),
                    RequiresGovernmentApproval = table.Column<bool>(type: "boolean", nullable: false),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedBy = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    UpdatedBy = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    NormalizedName = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: true, computedColumnSql: "lower(\"Name\")", stored: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ComplianceDocumentTypes", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ComplianceNotifications",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    TargetUserId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Message = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    CertificateId = table.Column<int>(type: "integer", nullable: false),
                    Type = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    ReadAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ComplianceNotifications", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ComplianceSettings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    StateApproverDesignationId = table.Column<int>(type: "integer", nullable: true),
                    CentralApproverDesignationId = table.Column<int>(type: "integer", nullable: true),
                    GovernmentApproverDesignationId = table.Column<int>(type: "integer", nullable: true),
                    WatcherDesignationId = table.Column<int>(type: "integer", nullable: true),
                    UpdatedBy = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ComplianceSettings", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ComplianceSpecialties",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Name = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedBy = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    UpdatedBy = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    NormalizedName = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: true, computedColumnSql: "lower(\"Name\")", stored: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ComplianceSpecialties", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ComplianceCertificates",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    CertificateGroupId = table.Column<Guid>(type: "uuid", nullable: false),
                    VersionNo = table.Column<int>(type: "integer", nullable: false),
                    PreviousVersionId = table.Column<int>(type: "integer", nullable: true),
                    IsRenewal = table.Column<bool>(type: "boolean", nullable: false),
                    IsCurrent = table.Column<bool>(type: "boolean", nullable: false),
                    DocumentTypeId = table.Column<int>(type: "integer", nullable: false),
                    StateId = table.Column<int>(type: "integer", nullable: true),
                    RegionId = table.Column<int>(type: "integer", nullable: true),
                    HeadquarterId = table.Column<int>(type: "integer", nullable: true),
                    EntityDealerId = table.Column<int>(type: "integer", nullable: true),
                    EntityName = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    EntityCode = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    SpecialtyId = table.Column<int>(type: "integer", nullable: true),
                    DateOfIssue = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    DateOfExpiry = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    ReminderDays = table.Column<int>(type: "integer", nullable: true),
                    Remarks = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    ReqState = table.Column<bool>(type: "boolean", nullable: false),
                    ReqCentral = table.Column<bool>(type: "boolean", nullable: false),
                    ReqGovernment = table.Column<bool>(type: "boolean", nullable: false),
                    SubmittedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    StateComments = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    CentralComments = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    GovernmentComments = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    CheckList = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    FeeReceiptNo = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    StateApprovedByUserId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    StateApprovedByName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    StateApprovedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    CentralApprovedByUserId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    CentralApprovedByName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    CentralApprovedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    GovernmentApprovedByUserId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    GovernmentApprovedByName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    GovernmentApprovedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    RejectedStage = table.Column<int>(type: "integer", nullable: true),
                    RejectionReason = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    ExpiringNotifiedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    ExpiredNotifiedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    CreatedByUserId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    CreatedByName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    CreatedBy = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    UpdatedBy = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ComplianceCertificates", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ComplianceCertificates_ComplianceDocumentTypes_DocumentType~",
                        column: x => x.DocumentTypeId,
                        principalTable: "ComplianceDocumentTypes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ComplianceDocumentTypeFields",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    DocumentTypeId = table.Column<int>(type: "integer", nullable: false),
                    FieldKey = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    IsVisible = table.Column<bool>(type: "boolean", nullable: false),
                    IsRequired = table.Column<bool>(type: "boolean", nullable: false),
                    SortOrder = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ComplianceDocumentTypeFields", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ComplianceDocumentTypeFields_ComplianceDocumentTypes_Docume~",
                        column: x => x.DocumentTypeId,
                        principalTable: "ComplianceDocumentTypes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ComplianceSettingStates",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    SettingId = table.Column<int>(type: "integer", nullable: false),
                    StateId = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ComplianceSettingStates", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ComplianceSettingStates_ComplianceSettings_SettingId",
                        column: x => x.SettingId,
                        principalTable: "ComplianceSettings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ComplianceCertificateFiles",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    CertificateId = table.Column<int>(type: "integer", nullable: false),
                    FileName = table.Column<string>(type: "character varying(260)", maxLength: 260, nullable: false),
                    StoredPath = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    ContentType = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: true),
                    SizeBytes = table.Column<long>(type: "bigint", nullable: false),
                    UploadedByUserId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    UploadedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    IsDeleted = table.Column<bool>(type: "boolean", nullable: false),
                    DeletedBy = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    DeletedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ComplianceCertificateFiles", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ComplianceCertificateFiles_ComplianceCertificates_Certifica~",
                        column: x => x.CertificateId,
                        principalTable: "ComplianceCertificates",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ComplianceCertificateHistories",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    CertificateId = table.Column<int>(type: "integer", nullable: false),
                    Action = table.Column<int>(type: "integer", nullable: false),
                    Stage = table.Column<int>(type: "integer", nullable: true),
                    Comments = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    ByUserId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    ByName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    At = table.Column<DateTime>(type: "timestamp without time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ComplianceCertificateHistories", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ComplianceCertificateHistories_ComplianceCertificates_Certi~",
                        column: x => x.CertificateId,
                        principalTable: "ComplianceCertificates",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ComplianceCertificateFiles_CertificateId",
                table: "ComplianceCertificateFiles",
                column: "CertificateId");

            migrationBuilder.CreateIndex(
                name: "IX_ComplianceCertificateHistories_CertificateId",
                table: "ComplianceCertificateHistories",
                column: "CertificateId");

            migrationBuilder.CreateIndex(
                name: "IX_ComplianceCertificates_CertificateGroupId",
                table: "ComplianceCertificates",
                column: "CertificateGroupId");

            migrationBuilder.CreateIndex(
                name: "IX_ComplianceCertificates_CreatedByUserId",
                table: "ComplianceCertificates",
                column: "CreatedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_ComplianceCertificates_DateOfExpiry",
                table: "ComplianceCertificates",
                column: "DateOfExpiry");

            migrationBuilder.CreateIndex(
                name: "IX_ComplianceCertificates_DocumentTypeId",
                table: "ComplianceCertificates",
                column: "DocumentTypeId");

            migrationBuilder.CreateIndex(
                name: "IX_ComplianceCertificates_StateId",
                table: "ComplianceCertificates",
                column: "StateId");

            migrationBuilder.CreateIndex(
                name: "IX_ComplianceCertificates_Status",
                table: "ComplianceCertificates",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_ComplianceDocumentTypeFields_DocumentTypeId_FieldKey",
                table: "ComplianceDocumentTypeFields",
                columns: new[] { "DocumentTypeId", "FieldKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ComplianceDocumentTypes_NormalizedName",
                table: "ComplianceDocumentTypes",
                column: "NormalizedName",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ComplianceNotifications_TargetUserId_ReadAt",
                table: "ComplianceNotifications",
                columns: new[] { "TargetUserId", "ReadAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ComplianceSettingStates_SettingId",
                table: "ComplianceSettingStates",
                column: "SettingId");

            migrationBuilder.CreateIndex(
                name: "IX_ComplianceSpecialties_NormalizedName",
                table: "ComplianceSpecialties",
                column: "NormalizedName",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ComplianceCertificateFiles");

            migrationBuilder.DropTable(
                name: "ComplianceCertificateHistories");

            migrationBuilder.DropTable(
                name: "ComplianceDocumentTypeFields");

            migrationBuilder.DropTable(
                name: "ComplianceNotifications");

            migrationBuilder.DropTable(
                name: "ComplianceSettingStates");

            migrationBuilder.DropTable(
                name: "ComplianceSpecialties");

            migrationBuilder.DropTable(
                name: "ComplianceCertificates");

            migrationBuilder.DropTable(
                name: "ComplianceSettings");

            migrationBuilder.DropTable(
                name: "ComplianceDocumentTypes");
        }
    }
}
