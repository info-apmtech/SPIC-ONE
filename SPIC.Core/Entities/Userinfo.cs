using Microsoft.AspNetCore.Identity;
using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace SPIC.Core.Entities
{
    public class UserInfo : IdentityUser
    {
        public required string? Name { get; set; }
        public int? DesignationId { get; set; }
        public Designation? Designation { get; set; }
        public AppRole Role { get; set; }
        public required string Password { get; set; }
        public DateTime CreatedAt { get; set; }
        public string? CreatedBy { get; set; }
        public DateTime UpdatedAt { get; set; } = DateTime.Now;
        public required string UpdatedBy { get; set; }
        public bool IsActive { get; set; }
    }
    public class Designation
    {
        public int Id { get; set; }
        public required string Name { get; set; }
        public string? RoleAccess { get; set; }
        public bool IsActive { get; set; } = true;
        public string? CreatedBy { get; set; }
        public DateTime CreatedAt { get; set; }
        public string? UpdatedBy { get; set; }
        public DateTime UpdatedAt { get; set; } = DateTime.Now;
    }
    public enum AppRole
    {
        Admin, CorporateAdmin, Director, AVP, SMD, SMM, RM, RMD, MDO, MO, JMDO, Dealer, Farmer, SpecialAdmin, SuperAdmin, CommonRole, MDAdmin, MDHOD
    }
    public enum PagePermission
    {
        [PageModule("DealerRegistration")] Dashboard,
        [PageModule("DealerRegistration")] Register,
        [PageModule("DealerRegistration")] Experience,
        [PageModule("DealerRegistration")] AnnualSales,
        [PageModule("DealerRegistration")] Warehouse,
        [PageModule("DealerRegistration")] MarketDetails,
        [PageModule("DealerRegistration")] Companies,
        [PageModule("DealerRegistration")] Proprietor,
        [PageModule("DealerRegistration")] SalesPlaning,
        [PageModule("DealerRegistration")] Investment,
        [PageModule("DealerRegistration")] CreditLimit,
        [PageModule("DealerRegistration")] CreditLimitForGreenStar,
        [PageModule("DealerRegistration")] Enclosures,
        [PageModule("DealerRegistration")] FinalSubmission,
        [PageModule("DealerRegistration")] DealershipPDF,
        [PageModule("DealerRegistration")] SavedDealerReview,
        Designation, 
        [PageModule("Employee Management")] EmployeeManagement, 
        [PageModule("Employee Management")] EmployeeRegistration, 
        dealerreviewlist, CreditLimitSales, LocationMaster, Agriculture, Logistics, Financial, Relationship, Schemes,
        CompanySales, SalesReport, AgeingReport, Acknowledgement, LiquidationCycle, BudgetSubmissions, WelfareSchemes, SDWADashboard, Purchases, Rewards, CropAdvice, YieldPrediction, DiseaseDetection,
        [OpenToAll] Community, [OpenToAll] Notifications, [OpenToAll] Profile, CSR1Create, [OpenToAll] CSR1Management, [OpenToAll] TopRankingDistrict, [OpenToAll] TopRankingRetailers, [OpenToAll] TopRankingWholesalers, [OpenToAll] ProductWiseStockAvailability, [OpenToAll] StockDetails, [OpenToAll] SubDealerRegistration, [OpenToAll] SubDealerList, [OpenToAll] SchemeApproval,
        SubDealerEmployeeMaster,SDWA,SDWAAdmin,GuestHouse,GuestHouseBooking,Rooms,RoomDetails,GuestDetails,Payment, MyBookings,BookingPreview,BookingDetails,FrontOffice,GenerateBill,BillList,LogisticsReport, DealerStateSummary,
        // Appended at the END on purpose: ApplicationPage seed ids are enum-index based (see AppDbContext).
        // OpenToAll: the product opens the read-only Digital Library to every signed-in user.
        // Adding/editing CONTENT still needs the DigitalLibrary page permission (checked inside
        // the pages), which is why it is still configurable on a designation. Flagged rather than
        // special-cased so PageAuthorization can treat it as data - see OpenToAllAttribute.
        [PageModule("Digital Library")] [OpenToAll] DigitalLibrary,
        [PageModule("SAS")] SampleCollection,
        [PageModule("SAS")] ConsignmentHistory,
        IfmsRelaySetup,
        SchemeOverview,
        AddScheme,
        WinnerPopUp,
        WinnerDetails,
        Luckydraw,
        LuckyDrawList,
        SelectPurchasedProducts,
        Scanproduct,
        QRScanner,
        BudgetOverview,
        BudgetingManagements,
        CSR2,
        FinalReportCSRView,
        RMDValidationQueue,
        MOSubmissionValidation,
        RMApprovalStatus,
        SMMApprovals,
        AVPApprovals,
        ReportDashboard,
        ReportsCenter,
        ContactUs,
        LogisticsMaster,
        UserProfile,
        // Lab portal (version 2, 2026-09-27): coordinator pages, then the analyst page.
        [PageModule("SAS Lab")] LabDashboard,
        [PageModule("SAS Lab")] LabConsignments,
        [PageModule("SAS Lab")] LabAnalysis,
        [PageModule("SAS Lab")] LabReports,
        [PageModule("SAS Lab")] LabTestEntry,
        [PageModule("SAS Lab")] LabTracking,
        [PageModule("SAS")] SasPaymentApproval,
        [PageModule("SAS")] SasPaymentVerification,
        // Usage / error metrics page (2026-09-28, docs/metrics-telemetry-plan.md). Normal CanAccess rule.
        [PageModule("Administration")] Metrics,
        // MD Portal - Annual Budgeting master. Appended at the END on purpose.
        AnnualBudgeting, StateBudgetManagement,
        
        // Added for menu permissions
        FieldDashboard, FieldReports, MdoDashboard, AllocationRequests, AllocationRequestReview, TaskMonitoring,
        PerformanceTracker, TargetAchievement, FarmerData, MdoReports, SdwaCompanyMaster,
        GuestHouseCancellations, DemoDocumentation, SalesAudit, ExtensionRequests, MarkAttendance, TasksAllocation,

        // Pages whose menus were previously shown by a ROLE check only, so the Designation
        // permission grid could not control them. They now have a PagePermission member like
        // every other normal page; Admin / SuperAdmin keep reaching them through the role bypass.
        // Appended at the END on purpose: ApplicationPage seed ids are enum-index based
        // (see AppDbContext).
        FarmDashboard, IfmsAutoImport, ProgramMaster, SanctionNumberSequence, RMDHQMapping,

        // Menu-authorization standard (2026-10-07). Nine normal menus that were shown by an
        // open route or a role check only, so no Designation could grant or revoke them.
        // Appended at the END on purpose: ApplicationPage seed ids are enum-index based
        // (see AppDbContext) - inserting in the middle would renumber every later row.
        Activities, Farmers, Alerts,
        StartDocumentation, DemoDetails, TreatmentDetails,
        Treatment01, Treatment02, TreatmentDemoDetails,GHAdmin,

        // Plant / Dealer Nature master (2026-10-16): these two lookup tables had no admin UI at
        // all, so Excel bulk-upload rows referencing a new Plant/Dealer Nature could never be
        // entered ahead of time. Appended at the END on purpose - see the comment above.
        PlantDealerNatureMaster, ExpenseInformation, TeamTracking, CSRExceedingDaySetting, GpsSettings, BudgetAllocations, BudgetReallocations, productRateManagement, FifteenDaysEntry,

        // Farm Operations approval workflow (2026-10-31): Farm Admin's two pages, separate from
        // productRateManagement (Farm Office's request/catalog page) so the two roles can be
        // granted Entry (request) vs Update (approve/manage) independently. Appended at the END.
       

        // Publicity Material Tracking (2026-11-08, docs/publicity-tracking-plan.md): RMDO raises and
        // acknowledges (PublicityRequest); approvers and MD CS admins review, dispatch and resolve
        // exceptions (PublicityReview). Appended at the END.
        // No shared PageModule tag: unlike a parent/sub-page module, these two are independent,
        // mutually-exclusive permissions (RMDO gets Request only; RM/SMD/SMM/ADMIN-MD CS/DGM-MD CS
        // get Review only - never both), so they must NOT be grouped as a Designation.razor
        // parent+child pair, where the child never gets its own row and only toggles via the parent.
        PublicityRequest, PublicityReview, PublicityDeliveryAddresses, PublicityMaterialMaster,
        ProductRateApprovals, FarmProductMaster, SalesTracking, InventorySummary, IncomeSummary, ExpenseSummary,
        // Help Desk (2026-11-16): native speakers who check machine-translated guides at /Help/Review.
        // Appended at the END.
        HelpTranslationReview,
        UnavailabilityReasonMaster
    }
}
                                                                                                                                                                                                                                                                                                                                                                                                                            