using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Spic.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class V48_PannaiSeithi : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PannaiDispatchExclusions",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    BatchId = table.Column<int>(type: "integer", nullable: false),
                    SubscriptionId = table.Column<int>(type: "integer", nullable: false),
                    ExcludedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    ExcludedByName = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PannaiDispatchExclusions", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PannaiIssues",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    IssueMonth = table.Column<DateOnly>(type: "date", nullable: false),
                    Title = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    CreatedByName = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PannaiIssues", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PannaiPlans",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    FyStartYear = table.Column<int>(type: "integer", nullable: false),
                    Years = table.Column<int>(type: "integer", nullable: false),
                    Issues = table.Column<int>(type: "integer", nullable: false),
                    Price = table.Column<decimal>(type: "numeric(12,2)", precision: 12, scale: 2, nullable: false),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    CreatedByName = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PannaiPlans", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PannaiRegistrationCounters",
                columns: table => new
                {
                    FyStartYear = table.Column<int>(type: "integer", nullable: false),
                    RegionId = table.Column<int>(type: "integer", nullable: false),
                    LastSeq = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PannaiRegistrationCounters", x => new { x.FyStartYear, x.RegionId });
                });

            migrationBuilder.CreateTable(
                name: "PannaiSubscribers",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Name = table.Column<string>(type: "text", nullable: false),
                    FatherName = table.Column<string>(type: "text", nullable: true),
                    DoorStreet = table.Column<string>(type: "text", nullable: true),
                    VillagePost = table.Column<string>(type: "text", nullable: true),
                    District = table.Column<string>(type: "text", nullable: true),
                    Pincode = table.Column<string>(type: "text", nullable: true),
                    Mobile = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    CreatedByName = table.Column<string>(type: "text", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PannaiSubscribers", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PannaiDispatchBatches",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    IssueId = table.Column<int>(type: "integer", nullable: false),
                    RegionId = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    CreatedByName = table.Column<string>(type: "text", nullable: false),
                    DispatchedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    DispatchedByName = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PannaiDispatchBatches", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PannaiDispatchBatches_PannaiIssues_IssueId",
                        column: x => x.IssueId,
                        principalTable: "PannaiIssues",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PannaiReceiptStocks",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    StockNo = table.Column<string>(type: "text", nullable: false),
                    FyStartYear = table.Column<int>(type: "integer", nullable: false),
                    ReceiptCode = table.Column<string>(type: "text", nullable: false),
                    PlanId = table.Column<int>(type: "integer", nullable: false),
                    ReceiptFrom = table.Column<int>(type: "integer", nullable: false),
                    ReceiptTo = table.Column<int>(type: "integer", nullable: false),
                    ReceiptsPerBook = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    CreatedByUserId = table.Column<string>(type: "text", nullable: false),
                    CreatedByName = table.Column<string>(type: "text", nullable: false),
                    Remarks = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PannaiReceiptStocks", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PannaiReceiptStocks_PannaiPlans_PlanId",
                        column: x => x.PlanId,
                        principalTable: "PannaiPlans",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PannaiAllocations",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    AllocationNo = table.Column<string>(type: "text", nullable: false),
                    StockId = table.Column<int>(type: "integer", nullable: false),
                    ParentId = table.Column<int>(type: "integer", nullable: true),
                    Level = table.Column<int>(type: "integer", nullable: false),
                    ToUserId = table.Column<string>(type: "text", nullable: false),
                    ToName = table.Column<string>(type: "text", nullable: false),
                    ToRole = table.Column<int>(type: "integer", nullable: true),
                    StateId = table.Column<int>(type: "integer", nullable: true),
                    RegionId = table.Column<int>(type: "integer", nullable: true),
                    HqId = table.Column<int>(type: "integer", nullable: true),
                    ReceiptFrom = table.Column<int>(type: "integer", nullable: false),
                    ReceiptTo = table.Column<int>(type: "integer", nullable: false),
                    TargetDate = table.Column<DateOnly>(type: "date", nullable: true),
                    AllocatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    AllocatedByUserId = table.Column<string>(type: "text", nullable: false),
                    AllocatedByName = table.Column<string>(type: "text", nullable: false),
                    Remarks = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PannaiAllocations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PannaiAllocations_PannaiAllocations_ParentId",
                        column: x => x.ParentId,
                        principalTable: "PannaiAllocations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PannaiAllocations_PannaiReceiptStocks_StockId",
                        column: x => x.StockId,
                        principalTable: "PannaiReceiptStocks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PannaiRegionProposals",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    StateAllocationId = table.Column<int>(type: "integer", nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    CreatedByUserId = table.Column<string>(type: "text", nullable: false),
                    CreatedByName = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    SubmittedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    FinalizedByUserId = table.Column<string>(type: "text", nullable: true),
                    FinalizedByName = table.Column<string>(type: "text", nullable: true),
                    FinalizedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    Remarks = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PannaiRegionProposals", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PannaiRegionProposals_PannaiAllocations_StateAllocationId",
                        column: x => x.StateAllocationId,
                        principalTable: "PannaiAllocations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PannaiSubmissions",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    SubmissionNo = table.Column<string>(type: "text", nullable: false),
                    AllocationId = table.Column<int>(type: "integer", nullable: false),
                    RegionId = table.Column<int>(type: "integer", nullable: true),
                    SubmittedByUserId = table.Column<string>(type: "text", nullable: false),
                    SubmittedByName = table.Column<string>(type: "text", nullable: false),
                    SubmittedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    CollectedFrom = table.Column<int>(type: "integer", nullable: false),
                    CollectedTo = table.Column<int>(type: "integer", nullable: false),
                    BooksCollected = table.Column<int>(type: "integer", nullable: false),
                    CollectionAmount = table.Column<decimal>(type: "numeric(12,2)", precision: 12, scale: 2, nullable: false),
                    PaymentMethod = table.Column<int>(type: "integer", nullable: false),
                    PaymentDate = table.Column<DateOnly>(type: "date", nullable: false),
                    PaymentReference = table.Column<string>(type: "text", nullable: true),
                    BankName = table.Column<string>(type: "text", nullable: true),
                    PaymentBy = table.Column<string>(type: "text", nullable: true),
                    AccountedInFavourOf = table.Column<string>(type: "text", nullable: true),
                    CourierService = table.Column<string>(type: "text", nullable: false),
                    CourierNumber = table.Column<string>(type: "text", nullable: false),
                    CourierDate = table.Column<DateOnly>(type: "date", nullable: true),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    ReceivedCourierNo = table.Column<string>(type: "text", nullable: true),
                    ReceivedDate = table.Column<DateOnly>(type: "date", nullable: true),
                    ReceivedFrom = table.Column<int>(type: "integer", nullable: true),
                    ReceivedTo = table.Column<int>(type: "integer", nullable: true),
                    OfficeRemarks = table.Column<string>(type: "text", nullable: true),
                    ReviewedByUserId = table.Column<string>(type: "text", nullable: true),
                    ReviewedByName = table.Column<string>(type: "text", nullable: true),
                    ReviewedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    VerifiedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    RegistrationFrom = table.Column<string>(type: "text", nullable: true),
                    RegistrationTo = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PannaiSubmissions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PannaiSubmissions_PannaiAllocations_AllocationId",
                        column: x => x.AllocationId,
                        principalTable: "PannaiAllocations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PannaiRegionProposalLines",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ProposalId = table.Column<int>(type: "integer", nullable: false),
                    RegionId = table.Column<int>(type: "integer", nullable: false),
                    ProposedQty = table.Column<int>(type: "integer", nullable: false),
                    FinalQty = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PannaiRegionProposalLines", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PannaiRegionProposalLines_PannaiRegionProposals_ProposalId",
                        column: x => x.ProposalId,
                        principalTable: "PannaiRegionProposals",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PannaiFiles",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    SubmissionId = table.Column<int>(type: "integer", nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    FileName = table.Column<string>(type: "text", nullable: false),
                    Path = table.Column<string>(type: "text", nullable: false),
                    SizeBytes = table.Column<long>(type: "bigint", nullable: false),
                    UploadedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    UploadedByName = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PannaiFiles", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PannaiFiles_PannaiSubmissions_SubmissionId",
                        column: x => x.SubmissionId,
                        principalTable: "PannaiSubmissions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PannaiSubscriptions",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    SubmissionId = table.Column<int>(type: "integer", nullable: false),
                    ReceiptNo = table.Column<int>(type: "integer", nullable: false),
                    RegistrationNo = table.Column<string>(type: "text", nullable: false),
                    RegionId = table.Column<int>(type: "integer", nullable: false),
                    FyStartYear = table.Column<int>(type: "integer", nullable: false),
                    PlanId = table.Column<int>(type: "integer", nullable: false),
                    SubscriberId = table.Column<int>(type: "integer", nullable: true),
                    StartMonth = table.Column<DateOnly>(type: "date", nullable: true),
                    ValidTill = table.Column<DateOnly>(type: "date", nullable: true),
                    Type = table.Column<int>(type: "integer", nullable: true),
                    PreviousSubscriptionId = table.Column<int>(type: "integer", nullable: true),
                    EntryStatus = table.Column<int>(type: "integer", nullable: false),
                    EnteredByName = table.Column<string>(type: "text", nullable: true),
                    EnteredAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PannaiSubscriptions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PannaiSubscriptions_PannaiPlans_PlanId",
                        column: x => x.PlanId,
                        principalTable: "PannaiPlans",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PannaiSubscriptions_PannaiSubmissions_SubmissionId",
                        column: x => x.SubmissionId,
                        principalTable: "PannaiSubmissions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PannaiSubscriptions_PannaiSubscribers_SubscriberId",
                        column: x => x.SubscriberId,
                        principalTable: "PannaiSubscribers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PannaiDispatchLabels",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    IssueId = table.Column<int>(type: "integer", nullable: false),
                    SubscriptionId = table.Column<int>(type: "integer", nullable: false),
                    BatchId = table.Column<int>(type: "integer", nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    GeneratedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    GeneratedByName = table.Column<string>(type: "text", nullable: false),
                    PrintCount = table.Column<int>(type: "integer", nullable: false),
                    LastPrintedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    DispatchedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PannaiDispatchLabels", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PannaiDispatchLabels_PannaiSubscriptions_SubscriptionId",
                        column: x => x.SubscriptionId,
                        principalTable: "PannaiSubscriptions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PannaiAllocations_AllocationNo",
                table: "PannaiAllocations",
                column: "AllocationNo",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PannaiAllocations_Level_StateId_RegionId",
                table: "PannaiAllocations",
                columns: new[] { "Level", "StateId", "RegionId" });

            migrationBuilder.CreateIndex(
                name: "IX_PannaiAllocations_ParentId",
                table: "PannaiAllocations",
                column: "ParentId");

            migrationBuilder.CreateIndex(
                name: "IX_PannaiAllocations_StockId",
                table: "PannaiAllocations",
                column: "StockId");

            migrationBuilder.CreateIndex(
                name: "IX_PannaiAllocations_ToUserId",
                table: "PannaiAllocations",
                column: "ToUserId");

            migrationBuilder.CreateIndex(
                name: "IX_PannaiDispatchBatches_IssueId_RegionId",
                table: "PannaiDispatchBatches",
                columns: new[] { "IssueId", "RegionId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PannaiDispatchExclusions_BatchId_SubscriptionId",
                table: "PannaiDispatchExclusions",
                columns: new[] { "BatchId", "SubscriptionId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PannaiDispatchLabels_BatchId",
                table: "PannaiDispatchLabels",
                column: "BatchId");

            migrationBuilder.CreateIndex(
                name: "IX_PannaiDispatchLabels_IssueId_SubscriptionId",
                table: "PannaiDispatchLabels",
                columns: new[] { "IssueId", "SubscriptionId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PannaiDispatchLabels_SubscriptionId",
                table: "PannaiDispatchLabels",
                column: "SubscriptionId");

            migrationBuilder.CreateIndex(
                name: "IX_PannaiFiles_SubmissionId",
                table: "PannaiFiles",
                column: "SubmissionId");

            migrationBuilder.CreateIndex(
                name: "IX_PannaiIssues_IssueMonth",
                table: "PannaiIssues",
                column: "IssueMonth",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PannaiPlans_FyStartYear_Years",
                table: "PannaiPlans",
                columns: new[] { "FyStartYear", "Years" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PannaiReceiptStocks_PlanId",
                table: "PannaiReceiptStocks",
                column: "PlanId");

            migrationBuilder.CreateIndex(
                name: "IX_PannaiReceiptStocks_ReceiptCode_ReceiptFrom",
                table: "PannaiReceiptStocks",
                columns: new[] { "ReceiptCode", "ReceiptFrom" });

            migrationBuilder.CreateIndex(
                name: "IX_PannaiReceiptStocks_StockNo",
                table: "PannaiReceiptStocks",
                column: "StockNo",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PannaiRegionProposalLines_ProposalId_RegionId",
                table: "PannaiRegionProposalLines",
                columns: new[] { "ProposalId", "RegionId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PannaiRegionProposals_StateAllocationId",
                table: "PannaiRegionProposals",
                column: "StateAllocationId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PannaiSubmissions_AllocationId",
                table: "PannaiSubmissions",
                column: "AllocationId");

            migrationBuilder.CreateIndex(
                name: "IX_PannaiSubmissions_RegionId_Status",
                table: "PannaiSubmissions",
                columns: new[] { "RegionId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_PannaiSubmissions_SubmissionNo",
                table: "PannaiSubmissions",
                column: "SubmissionNo",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PannaiSubscribers_Mobile",
                table: "PannaiSubscribers",
                column: "Mobile");

            migrationBuilder.CreateIndex(
                name: "IX_PannaiSubscriptions_PlanId",
                table: "PannaiSubscriptions",
                column: "PlanId");

            migrationBuilder.CreateIndex(
                name: "IX_PannaiSubscriptions_RegionId_EntryStatus",
                table: "PannaiSubscriptions",
                columns: new[] { "RegionId", "EntryStatus" });

            migrationBuilder.CreateIndex(
                name: "IX_PannaiSubscriptions_RegistrationNo",
                table: "PannaiSubscriptions",
                column: "RegistrationNo",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PannaiSubscriptions_SubmissionId",
                table: "PannaiSubscriptions",
                column: "SubmissionId");

            migrationBuilder.CreateIndex(
                name: "IX_PannaiSubscriptions_SubscriberId",
                table: "PannaiSubscriptions",
                column: "SubscriberId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PannaiDispatchBatches");

            migrationBuilder.DropTable(
                name: "PannaiDispatchExclusions");

            migrationBuilder.DropTable(
                name: "PannaiDispatchLabels");

            migrationBuilder.DropTable(
                name: "PannaiFiles");

            migrationBuilder.DropTable(
                name: "PannaiRegionProposalLines");

            migrationBuilder.DropTable(
                name: "PannaiRegistrationCounters");

            migrationBuilder.DropTable(
                name: "PannaiIssues");

            migrationBuilder.DropTable(
                name: "PannaiSubscriptions");

            migrationBuilder.DropTable(
                name: "PannaiRegionProposals");

            migrationBuilder.DropTable(
                name: "PannaiSubmissions");

            migrationBuilder.DropTable(
                name: "PannaiSubscribers");

            migrationBuilder.DropTable(
                name: "PannaiAllocations");

            migrationBuilder.DropTable(
                name: "PannaiReceiptStocks");

            migrationBuilder.DropTable(
                name: "PannaiPlans");
        }
    }
}
