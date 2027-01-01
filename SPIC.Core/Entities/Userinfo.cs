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
        SubDealerEmployeeMaster,SDWA,SDWAAdmin,GuestHouse,GuestHouseBooking,Rooms,RoomDetails,GuestDetails,Payment, MyBookings,BookingPreview,BookingDetails,FrontOffice,GenerateBill, SDWADealerReport,RoomBookingReport, BillList, LogisticsReport, DealerStateSummary,
        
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

        
        FarmDashboard, IfmsAutoImport, ProgramMaster, SanctionNumberSequence, RMDHQMapping,

        
        Activities, Farmers, Alerts,
        StartDocumentation, DemoDetails, TreatmentDetails,
        Treatment01, Treatment02, TreatmentDemoDetails,GHAdmin,

        
        PlantDealerNatureMaster, ExpenseInformation, TeamTracking, CSRExceedingDaySetting, GpsSettings, BudgetAllocations, BudgetReallocations, productRateManagement, FifteenDaysEntry,

        // Publicity Material Tracking (2026-11-08, docs/publicity-tracking-plan.md): RMDO raises and
        // acknowledges (PublicityRequest); approvers and MD CS admins review, dispatch and resolve
        // exceptions (PublicityReview). Appended at the END.
        [PageModule("Publicity")] PublicityRequest,
        [PageModule("Publicity")] PublicityReview,
        PublicityDeliveryAddresses, PublicityMaterialMaster,
        ProductRateApprovals, FarmProductMaster, SalesTracking, InventorySummary, IncomeSummary, ExpenseSummary,

        HelpTranslationReview,
        UnavailabilityReasonMaster,
        PlantDetection,

        // Compliance module (2026-12-11). Appended at the END.
        // No [PageModule]: on the Designation screen a module collapses into ONE row (its first page) whose ticks
        // grant every page of the module, so the six Compliance pages could not be granted separately (e.g. Entry
        // on Certificates without Entry on Document Types). Each is its own row, all named "Compliance ...".
        ComplianceDashboard,
        ComplianceDocumentTypes,
        ComplianceConfiguration,
        ComplianceCertificates,
        ComplianceApprovals,
        ComplianceReports,
        ComplianceRenewals,
        // Notification service admin screen (2026-12-13). Appended at the END. No [PageModule].
        NotificationAdmin,
        // Usage summary (management) and developer analysis pages over the telemetry rollups
        // (2026-12-13, V45_MetricsAnalytics). Appended at the END; no [PageModule] so each is its own
        // row on the Designation screen and can be granted separately from the "Metrics" key.
        UsageSummary,
        DeveloperMetrics,
        CSRReport,
        // Pannai Seithi (2026-12-19, docs/pannai-seithi-audit.md). Appended at the END; no [PageModule]
        // so each is its own grantable row on the Designation screen. These identify the three
        // Pannai Seithi roles that have no AppRole of their own (ADMIN SAS, Office ID) plus an explicit
        // HOD MD&CS grant (AppRole.MDHOD is honoured as HOD too). SMD (State MDO), SMM, RM and the
        // field roles are identified by their AppRole, as in the Publicity module.
        PannaiSeithiAdmin,
        PannaiSeithiHod,
        PannaiSeithiOffice,
        // Issue Tracker (docs/issue-tracker.md). Appended at the END; no [PageModule] so it is its own
        // row on the Designation screen. Grants raising and tracking one's own issues while signed in.
        // Admin / SuperAdmin have it by role; only SuperAdmin sees all issues and changes status.
        IssueTracker
    }
}
                                                                                                                                                                                                                                                                                                                                                                                                                            