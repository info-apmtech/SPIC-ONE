using SPIC.Core.Entities;

namespace SPIC.MauiBlazorApp.Shared.Services;

/// <summary>
/// One navigable destination used by the responsive shell (phone bottom tab bar,
/// "More" sheet and tablet rail).
/// </summary>
/// <param name="Key">Stable identifier; equals the first URL segment of <paramref name="Href"/> so the
/// active tab can be resolved from <c>NavigationManager.Uri</c>.</param>
/// <param name="Label">Full label as shown in the sidebar / More sheet.</param>
/// <param name="Icon">bootstrap-icons class, e.g. <c>bi-speedometer2</c>.</param>
/// <param name="Href">Absolute app path, e.g. <c>/Dashboard</c>.</param>
/// <param name="PermissionKey">Key passed to <see cref="LoginState.CanSeeMenu(string)"/>. PageGuard gates a
/// route by its first URL segment, so this is normally the same as <paramref name="Key"/>; it differs
/// only where NavMenu.razor historically uses another key (e.g. StockReport → SalesReport).</param>
public sealed record ShellTab(string Key, string Label, string Icon, string Href, string PermissionKey)
{
    /// <summary>
    /// Optional extra visibility rule that REPLACES the plain <c>CanSeeMenu(PermissionKey)</c> check.
    /// Only use it to RESTRICT (a role that must never see the page - e.g. a Dealer on SchemeApproval,
    /// which PageGuard hard-blocks on the route too) or for pages that are not Designation-controlled
    /// at all (Admin / SuperAdmin-only features such as Data Explorer). Everything else must stay a
    /// plain entry with no Rule so menu visibility comes from the Designation alone.
    /// </summary>
    public Func<LoginState, bool>? Rule { get; init; }

    /// <summary>Group heading used by the More sheet (null = top-level item).</summary>
    public string? Group { get; init; }

    /// <summary>Short label (about 10 characters) for the tab bar / rail; falls back to <see cref="Label"/>.</summary>
    public string? ShortLabel { get; init; }

    /// <summary>
    /// More-sheet-only destination: accessible users find it in the "More" sheet and the
    /// tablet rail never lists it, and it is excluded from the phone bottom tab bar's
    /// priority/fallback fill. Used for pages grouped only for menu purposes (e.g. the
    /// Schemes parent) that must not steal a bottom-tab or rail slot by role priority.
    /// </summary>
    public bool MoreOnly { get; init; }

    public string TabLabel => ShortLabel ?? Label;
}

/// <summary>
/// Single source of truth for the responsive shell's navigation: which destinations exist,
/// who may see them, and which four belong in a role's phone tab bar.
///
/// NOTE ON DUPLICATION: NavMenu.razor (desktop sidebar + #mobileSidebar offcanvas) still carries
/// its own hard-coded link list with accordions, SVG icons and search-highlighting. Rewriting it to
/// consume this list was judged too risky for the live desktop UI, so the list below MIRRORS
/// NavMenu.razor. When a link is added to NavMenu.razor, add it here too (same href / label /
/// permission condition).
/// </summary>
public static class ShellNavigation
{
    public const int MaxPhoneTabs = 4;
    public const int MaxRailItems = 7;

    // ---------------------------------------------------------------------------------------------
    // Group headings (More sheet)
    // ---------------------------------------------------------------------------------------------
    public const string GroupSubsidy = "Subsidy Management System";
    public const string GroupMdPortal = "MD Portal";
    public const string GroupSdwa = "SDWA";
    public const string GroupSettings = "Settings";
    public const string GroupAdminTools = "Admin tools";
    public const string GroupGuestHouse = "Guest House";
    public const string GroupApprovals = "Approvals & Reports";
    public const string GroupSchemes = "Schemes";
    public const string GroupDemoDocumentation = "Demo Documentation";
    public const string GroupJmdoPortal = "JMDO Portal";
    public const string GroupMdoPortal = "MDO Portal";
    public const string GroupCompliance = "Compliance";

    // ---- Compliance (2026-12-11): every route is /Compliance/{Page}; RouteAccess maps the second
    //      segment to the candidate key below, so each page answers to its own PagePermission. ----
    public const string ComplianceSegment = "Compliance";

    /// <summary>The six Compliance page keys (= PagePermission names), menu order.</summary>
    public static readonly IReadOnlyList<string> ComplianceKeys = new[]
    {
        nameof(PagePermission.ComplianceDashboard), nameof(PagePermission.ComplianceCertificates),
        nameof(PagePermission.ComplianceApprovals), nameof(PagePermission.ComplianceReports),
        nameof(PagePermission.ComplianceDocumentTypes), nameof(PagePermission.ComplianceConfiguration)
    };

    /// <summary>Candidate / permission key of /Compliance/{second} (unknown or empty = the dashboard).</summary>
    public static string ComplianceKeyFor(string secondSegment) => secondSegment.ToLowerInvariant() switch
    {
        "certificates" => nameof(PagePermission.ComplianceCertificates),
        "approvals" => nameof(PagePermission.ComplianceApprovals),
        "reports" => nameof(PagePermission.ComplianceReports),
        "documenttypes" => nameof(PagePermission.ComplianceDocumentTypes),
        "configuration" => nameof(PagePermission.ComplianceConfiguration),
        _ => nameof(PagePermission.ComplianceDashboard)
    };

    // Admin-only helper for the entries that are deliberately not Designation-controlled.
    private static bool IsAdmin(LoginState s) => s.UserRole is AppRole.Admin;

    // ---------------------------------------------------------------------------------------------
    // CANDIDATE LIST (ordered). Order matters twice:
    //   1. It is the fall-through order used by GetPhoneTabs when a role-priority item is not
    //      accessible to the current user.
    //   2. It is the display order inside the More sheet (grouped by Group, groups in first-seen order).
    // ---------------------------------------------------------------------------------------------
    public static readonly IReadOnlyList<ShellTab> Candidates = new List<ShellTab>
    {
        // ---- top level (mirrors NavMenu.razor) ----
        new("Dashboard", "Dashboard", "bi-speedometer2", "/Dashboard", nameof(PagePermission.Dashboard))
        {
            // Designation-controlled like every other menu. The old `UserRole != AppRole.Dealer`
            // term was a MENU-only restriction: PageGuard has no Dealer rule for /Dashboard, so a
            // Dealer holding PagePermission.Dashboard has always been able to open the route.
            // Dropping it makes the entry obey business rule 3 (Designation decides) with no
            // change to route authorization.
            Rule = s => s.CanSeeMenu(PagePermission.Dashboard)
        },

        new("SubDealerList", "Sub Dealer Master", "bi-people-fill", "/SubDealerList", nameof(PagePermission.SubDealerList))
        {
            ShortLabel = "Sub Dealers"
        },

        new("DigitalLibrary", "Digital Library", "bi-collection-play", "/DigitalLibrary", "DigitalLibrary")
        {
            ShortLabel = "Library",
            // Menu visibility goes through CanSeeMenu: the route stays open to every signed-in
            // user (PageAuthorization.OpenAccessPages) but the entry follows the Designation, so an
            // administrator can switch it off. Same decision NavMenu / MobileSidebar use; PageGuard
            // keeps using CanAccess for the route itself.
            Rule = s => s.CanSeeMenu(PagePermission.DigitalLibrary)
        },

        new("Community", "Knowledge Community", "bi-people-fill", "/Community", "Community")
        {
            ShortLabel = "Community",
            // Live module: the PagePermission key exists, so the designation decides the MENU entry
            // (CanSeeMenu, mirroring NavMenu). The route stays open to every signed-in user
            // (product decision 2026-09-20).
            Rule = s => s.CanSeeMenu(PagePermission.Community)
        },

        // ---- Farmer call-back requests (farmer portal Task 2): ROLE-gated staff page for JMDO / MDO /
        //      RM / RMD (their own requests) and Admin (view all), like its RouteAccess rule. More sheet
        //      only, so it never takes a phone tab or rail slot from a role's own destinations. ----
        new(FarmerRequestsKey, "Farmer Call-backs", "bi-telephone-inbound", "/" + FarmerRequestsKey, FarmerRequestsKey)
        {
            ShortLabel = "Call-backs", MoreOnly = true,
            Rule = ShowFarmerRequests
        },

        // ---- SAS portal (page-permission gated; write actions are checked inside the pages) ----
        new("SampleCollection", "Sample Collection", "bi-droplet-half", "/SampleCollection", nameof(PagePermission.SampleCollection))
        {
            ShortLabel = "Samples", Group = "SAS Portal",
            Rule = s => s.CanSeeMenu(PagePermission.SampleCollection)
        },
        new("ConsignmentHistory", "Consignment History", "bi-box-seam", "/ConsignmentHistory", nameof(PagePermission.ConsignmentHistory))
        {
            ShortLabel = "Consignments", Group = "SAS Portal",
            Rule = s => s.CanSeeMenu(PagePermission.ConsignmentHistory)
        },

        // ---- Publicity Material Tracking (2026-11-08): RMDO requests, reviewers / MD CS review ----
        new("PublicityRequest", "Publicity Request", "bi-megaphone", "/PublicityRequest/new", nameof(PagePermission.PublicityRequest))
        {
            ShortLabel = "Publicity", Group = "Publicity",
            Rule = s => s.CanSeeMenu(PagePermission.PublicityRequest)
        },
        new("PublicityReview", "Publicity Review", "bi-clipboard2-check", "/PublicityReview", nameof(PagePermission.PublicityReview))
        {
            ShortLabel = "Publicity Review", Group = "Publicity",
            Rule = s => s.CanSeeMenu(PagePermission.PublicityReview)
        },

        // ---- SAS Lab portal (version 2, 2026-09-27) and payments: DESIGNATION only ----
        // Rule = HasPageStrict: the Admin / CorporateAdmin roles do NOT bypass these (product decision 2026-09-27).
        new("LabDashboard", "Lab Dashboard", "bi-speedometer", "/Lab", nameof(PagePermission.LabDashboard))
        {
            ShortLabel = "Lab", Group = "SAS Lab",
            Rule = s => s.HasPageStrict(PagePermission.LabDashboard)
        },
        new("LabConsignments", "Consignment Details", "bi-boxes", "/Lab/Consignments", nameof(PagePermission.LabConsignments))
        {
            ShortLabel = "Consignments", Group = "SAS Lab",
            Rule = s => s.HasPageStrict(PagePermission.LabConsignments)
        },
        new("LabAnalysis", "Analysis Tracking", "bi-clipboard2-pulse", "/Lab/Analysis", nameof(PagePermission.LabAnalysis))
        {
            ShortLabel = "Analysis", Group = "SAS Lab",
            Rule = s => s.HasPageStrict(PagePermission.LabAnalysis)
        },
        new("LabReports", "Lab Reports", "bi-file-earmark-bar-graph", "/Lab/Reports", nameof(PagePermission.LabReports))
        {
            ShortLabel = "Reports", Group = "SAS Lab",
            Rule = s => s.HasPageStrict(PagePermission.LabReports)
        },
        new("LabTestEntry", "Test Value Entry", "bi-pencil-square", "/Lab/TestEntry", nameof(PagePermission.LabTestEntry))
        {
            ShortLabel = "Test Entry", Group = "SAS Lab",
            Rule = s => s.HasPageStrict(PagePermission.LabTestEntry)
        },
        new("LabTracking", "Lab Tracking", "bi-binoculars", "/Lab/Tracking", nameof(PagePermission.LabTracking))
        {
            ShortLabel = "Lab Tracking", Group = "SAS Lab",
            Rule = s => s.HasPageStrict(PagePermission.LabTracking)
        },
        new("SasPaymentApproval", "Payment Approval", "bi-cash-coin", "/Sas/Payments", nameof(PagePermission.SasPaymentApproval))
        {
            ShortLabel = "Payments", Group = "SAS Portal",
            Rule = s => s.HasPageStrict(PagePermission.SasPaymentApproval)
        },
        new("SasPaymentVerification", "Payment Verification", "bi-patch-check", "/Sas/Payments", nameof(PagePermission.SasPaymentVerification))
        {
            ShortLabel = "Verification", Group = "SAS Portal",
            Rule = s => s.HasPageStrict(PagePermission.SasPaymentVerification)
        },
        new("SasPaymentHistory", "Payment History", "bi-clock-history", "/Sas/Payments/History", nameof(PagePermission.SasPaymentVerification))
        {
            ShortLabel = "History", Group = "SAS Portal",
            Rule = s => s.HasPageStrict(PagePermission.SasPaymentVerification)
        },
        // ---- Farmer portal (docs/farmer-portal.md): ROLE-gated like the /farmer routes in RouteAccess,
        //      so a self signed-up farmer (no designation) gets them and staff never do. ----
        new(FarmerHomeKey, "Home", "bi-house-door-fill", LoginState.FarmerLandingPath, FarmerHomeKey)
        {
            Rule = s => s.UserRole == AppRole.Farmer
        },
        new(FarmerProfileKey, "My Profile", "bi-person-circle", "/farmer/profile", FarmerHomeKey)
        {
            ShortLabel = "Profile",
            Rule = s => s.UserRole == AppRole.Farmer
        },
        // Farmer portal Task 4 (More sheet first: the main farmer tool).
        new(FarmerFertilizerKey, "Fertilizer advice", "bi-flower2", "/farmer/fertilizer", FarmerHomeKey)
        {
            ShortLabel = "Fertilizer",
            Rule = s => s.UserRole == AppRole.Farmer
        },
        // Farmer portal Task 5 (More sheet, after the fertilizer tool).
        new(FarmerAssistantKey, "Ask SPIC AI", "bi-stars", "/farmer/assistant", FarmerHomeKey)
        {
            ShortLabel = "SPIC AI",
            Rule = s => s.UserRole == AppRole.Farmer
        },
        // Farmer portal Task 6 (More sheet, after Ask SPIC AI).
        new(FarmerLeafCheckKey, "Leaf check", "bi-camera", "/farmer/leaf-check", FarmerHomeKey)
        {
            ShortLabel = "Leaf check",
            Rule = s => s.UserRole == AppRole.Farmer
        },
        // Farmer portal Task 7 (More sheet, after Leaf check).
        new(FarmerYieldKey, "Harvest forecast", "bi-graph-up-arrow", "/farmer/yield", FarmerHomeKey)
        {
            ShortLabel = "Harvest",
            Rule = s => s.UserRole == AppRole.Farmer
        },
        // Farmer portal Task 2: More sheet entries (the farmer tab bar / rail stay their priority list).
        new(FarmerDealersKey, "Dealers near me", "bi-shop", "/farmer/dealers", FarmerHomeKey)
        {
            ShortLabel = "Dealers",
            Rule = s => s.UserRole == AppRole.Farmer
        },
        new(FarmerTeamKey, "My SPIC team", "bi-people-fill", "/farmer/team", FarmerHomeKey)
        {
            ShortLabel = "SPIC team",
            Rule = s => s.UserRole == AppRole.Farmer
        },
        new(FarmerMyRequestsKey, "My call-back requests", "bi-clock-history", "/farmer/requests", FarmerHomeKey)
        {
            ShortLabel = "My requests",
            Rule = s => s.UserRole == AppRole.Farmer
        },
        // Farmer portal Task 3: More sheet entries (the farmer tab bar / rail stay their priority list).
        new(FarmerTrendsKey, "Trends in my area", "bi-cloud-sun", "/farmer/trends", FarmerHomeKey)
        {
            ShortLabel = "Trends",
            Rule = s => s.UserRole == AppRole.Farmer
        },
        new(FarmerCommunityKey, "Community near me", "bi-chat-square-text", "/farmer/community", FarmerHomeKey)
        {
            ShortLabel = "Community",
            Rule = s => s.UserRole == AppRole.Farmer
        },

        // Farmer pages (v1 SampleCollection key; the API scopes to the farmer's own samples).
        // The `UserRole == AppRole.Farmer` term is KEPT deliberately: it is a true business
        // authorization, not a menu restriction - SasController rejects a non-Farmer outright
        // (account.Role != AppRole.Farmer), so these three destinations only exist for a Farmer.
        // The permission half of the condition already goes through CanSeeMenu. My Samples / My Reports
        // also show for a farmer whose account is linked to a SAS farmer record (FarmerSasLinked) -
        // RouteAccess opens those two routes to every Farmer; Payments still needs the designation.
        new("SasMySamples", "My Samples", "bi-droplet-half", "/Sas/MySamples", nameof(PagePermission.SampleCollection))
        {
            ShortLabel = "Samples", Group = "SAS Portal",
            Rule = s => s.UserRole == AppRole.Farmer && (s.CanSeeMenu(PagePermission.SampleCollection) || s.FarmerSasLinked)
        },
        new("SasMyReports", "My Reports", "bi-file-earmark-text", "/Sas/MyReports", nameof(PagePermission.SampleCollection))
        {
            ShortLabel = "Reports", Group = "SAS Portal",
            Rule = s => s.UserRole == AppRole.Farmer && (s.CanSeeMenu(PagePermission.SampleCollection) || s.FarmerSasLinked)
        },
        new("SasMyPayments", "Payments", "bi-wallet2", "/Sas/Payments", nameof(PagePermission.SampleCollection))
        {
            ShortLabel = "Payments", Group = "SAS Portal",
            Rule = s => s.UserRole == AppRole.Farmer && s.CanSeeMenu(PagePermission.SampleCollection)
        },

        // ---- shell hubs (phone destinations). Each hub only LINKS to pages the user can already
        //      open, so PageGuard keeps the ROUTE open for every signed-in user with a designation.
        //      The MENU entries are Designation-controlled through their own PagePermission
        //      members (added for the menu-authorization standard), so an administrator can now
        //      grant or revoke them like any other menu. ----
        new("Activities", "My Activities", "bi-clipboard2-pulse-fill", "/Activities", nameof(PagePermission.Activities))
        {
            ShortLabel = "Activities", Rule = s => s.CanSeeMenu(PagePermission.Activities)
        },
        new("Farmers", "Farmers", "bi-flower2", "/Farmers", nameof(PagePermission.Farmers))
        {
            Rule = s => s.CanSeeMenu(PagePermission.Farmers)
        },
        new("Alerts", "Alerts", "bi-bell-fill", "/Alerts", nameof(PagePermission.Alerts))
        {
            // Also reachable from the bell in the phone/tablet top bar. The route stays open to
            // every signed-in user (PageAuthorization.OpenAccessRoutes); the MENU entry follows
            // PagePermission.Alerts so the bell can actually be switched on or off per Designation.
            Rule = s => s.CanSeeMenu(PagePermission.Alerts)
        },
        new("AskAI", "Ask SPIC AI", "bi-stars", "/DigitalLibrary/chat", "DigitalLibrary")
        {
            // Also reachable from the sparkle icon in the phone/tablet top bar. The chat is part of
            // the DigitalLibrary page, so it follows the same CanSeeMenu decision as that page.
            ShortLabel = "Ask AI",
            Rule = s => s.CanSeeMenu(PagePermission.DigitalLibrary)
        },
        // Category master behind the content forms (admin page; PageGuard treats
        // /DigitalLibrary/categories like /DigitalLibrary/add). Own key so it is never confused
        // with the Library tab in Find / ActiveKey; the permission is the DigitalLibrary page.
        new("LibraryCategories", "Library Categories", "bi-tags", "/DigitalLibrary/categories", "DigitalLibrary")
        {
            ShortLabel = "Categories", Group = "Digital Library",
            Rule = s => s.CanSeeMenu(PagePermission.DigitalLibrary)
        },

        // ---- role-specific quick destinations (pages reachable today but not listed in NavMenu) ----
        new("SDWADashboard", "Dealer Dashboard", "bi-house-door-fill", "/SDWADashboard", nameof(PagePermission.SDWADashboard))
        {
            ShortLabel = "Home", Group = GroupSdwa,
            // Was `UserRole == AppRole.Dealer || CanAccess(...)`. The Dealer role bypass is
            // replaced by the PagePermission grant (see the Dealer designation backfill script):
            // every existing Dealer designation receives SDWADashboard before this rule ships.
            // PageGuard is untouched and still lets a Dealer reach the ROUTE (see its own Dealer
            // block), so the route stays open even for a designation that has not been backfilled.
            Rule = s => s.CanSeeMenu(PagePermission.SDWADashboard)
        },
        new("WelfareSchemes", "Welfare Schemes", "bi-gift-fill", "/WelfareSchemes", nameof(PagePermission.WelfareSchemes))
        {
            ShortLabel = "Schemes", Group = GroupSdwa,
            // Same conversion as SDWADashboard: Dealer role bypass -> PagePermission grant.
            Rule = s => s.CanSeeMenu(PagePermission.WelfareSchemes)
        },
        // Book a Room is its own permission (GuestHouseBooking). PagePermission.GuestHouse now belongs only to
        // Guest House Master (the GuestHouseMaster entry below). Every booking route alias in RouteAliases
        // resolves through THIS entry, so the whole booking flow follows this one key.
        new("GuestHouse", "Book a Room", "bi-building", "/GuestHouse", nameof(PagePermission.GuestHouseBooking))
        {
            ShortLabel = "Book a Room", Group = GroupGuestHouse
        },
        new("MyBookings", "My Bookings", "bi-calendar-check-fill", "/MyBookings", nameof(PagePermission.MyBookings))
        {
            ShortLabel = "Bookings", Group = GroupGuestHouse
        },
        new("SchemeApproval", "Scheme Approval", "bi-check2-square", "/SchemeApproval", nameof(PagePermission.SchemeApproval))
        {
            ShortLabel = "Approvals", Group = GroupSdwa,
            // The Designation decides the entry (no Director term - that was a menu restriction
            // and PageGuard still lets a Director open the approval ROUTES as its own documented
            // server-side capability).
            //
            // The `UserRole != AppRole.Dealer` term is KEPT deliberately: it is a true business
            // authorization, not a menu restriction. PageGuard itself hard-redirects every Dealer
            // away from /SchemeApproval to /SDWADashboard ("must NEVER reach the SchemeApproval
            // page"), so a menu shown here would be a link the route guard rejects.
            Rule = s => s.UserRole != AppRole.Dealer
                        && s.CanSeeMenu(PagePermission.SchemeApproval),
            MoreOnly = true
        },
        new("SMMApprovals", "SMM Approvals", "bi-clipboard2-check-fill", "/SMMApprovals", nameof(PagePermission.SMMApprovals))
        {
            ShortLabel = "Approvals", Group = GroupApprovals, MoreOnly = true
        },
        new("AVPApprovals", "AVP Approvals", "bi-patch-check-fill", "/AVPApprovals", nameof(PagePermission.AVPApprovals))
        {
            ShortLabel = "Approvals", Group = GroupApprovals, MoreOnly = true
        },
        new("RMDValidationQueue", "RMD Validation Queue", "bi-list-check", "/RMDValidationQueue", nameof(PagePermission.RMDValidationQueue))
        {
            ShortLabel = "Queue", Group = GroupMdPortal
        },
        new("ReportsCenter", "Reports Center", "bi-bar-chart-fill", "/ReportsCenter", nameof(PagePermission.ReportsCenter))
        {
            ShortLabel = "Reports", Group = GroupApprovals
        },
        new("Logistics", "Logistics", "bi-truck", "/Logistics", nameof(PagePermission.Logistics))
        {
            ShortLabel = "Logistics", Group = GroupSettings
        },
        new("LogisticsMaster", "Logistics Master", "bi-box-seam-fill", "/LogisticsMaster", nameof(PagePermission.LogisticsMaster))
        {
            ShortLabel = "Master", Group = GroupSettings
        },
        new("LogisticsReport", "Logistics Report", "bi-file-earmark-spreadsheet", "/LogisticsReport", nameof(PagePermission.LogisticsReport))
        {
            ShortLabel = "Reports", Group = GroupApprovals
        },
        new("UserProfile", "User Profile", "bi-person-fill", "/UserProfile", nameof(PagePermission.UserProfile))
        {
            ShortLabel = "Profile"
        },
        new("Designation", "Designation", "bi-gear-fill", "/Designation", nameof(PagePermission.Designation))
        {
            ShortLabel = "Settings", Group = GroupSettings
        },

        // ---- admin tools (mirrors NavMenu.razor) ----
        new("IfmsAutoImport", "IFMS Auto Import", "bi-cloud-upload-fill", "/IfmsAutoImport", "IfmsAutoImport")
        {
            // No Rule: Admin / SuperAdmin reach it through the role bypass, every other role
            // through its Designation (PagePermission.IfmsAutoImport).
            Group = GroupAdminTools
        },
        new("DataExplorer", "Data Explorer", "bi-database-fill", "/DataExplorer", "DataExplorer")
        {
            // Allowed for SuperAdmin or configured CorporateAdmin only; Admin is strictly denied.
            Group = GroupAdminTools, Rule = s => SPIC.Core.DTOs.DataExplorerAuthorization.IsAuthorized(s.UserRole, s.UserId, s?.GetDataExplorerAuthorizedId())
        },
        new("IfmsLogins", "IFMS Logins", "bi-sim-fill", "/IfmsLogins", nameof(PagePermission.IfmsRelaySetup))
        {
            Group = GroupAdminTools
        },
        // Metrics (NavMenu: Settings accordion). MoreOnly: never takes a tab-bar / rail slot.
        new("Metrics", "Metrics", "bi-activity", "/Metrics", nameof(PagePermission.Metrics)) { Group = GroupAdminTools, MoreOnly = true },
        // Notification service admin screen (NavMenu: Settings accordion). MoreOnly like Metrics.
        new("NotificationAdmin", "Notifications", "bi-bell", "/NotificationAdmin", nameof(PagePermission.NotificationAdmin)) { Group = GroupAdminTools, MoreOnly = true },
        // Usage Summary (management) and Developer Metrics (2026-12-13): route prefix == PagePermission member.
        new("UsageSummary", "Usage Summary", "bi-people", "/UsageSummary", nameof(PagePermission.UsageSummary)) { Group = GroupAdminTools, MoreOnly = true },
        new("DeveloperMetrics", "Developer Metrics", "bi-speedometer2", "/DeveloperMetrics", nameof(PagePermission.DeveloperMetrics)) { Group = GroupAdminTools, MoreOnly = true },

        // ---- Subsidy Management System accordion ----
        new("StockReport", "Stock Report", "bi-table", "/StockReport", nameof(PagePermission.SalesReport)) { Group = GroupSubsidy },
        new("CompanySales", "Pending Acknowledgement", "bi-hourglass-split", "/CompanySales", nameof(PagePermission.CompanySales)) { Group = GroupSubsidy },
        new("AgeingReport", "Ageing Report", "bi-clipboard-data-fill", "/AgeingReport", nameof(PagePermission.AgeingReport)) { Group = GroupSubsidy },
        new("Acknowledgement", "Acknowledgement", "bi-clipboard-check", "/Acknowledgement", nameof(PagePermission.Acknowledgement)) { Group = GroupSubsidy },
        new("LiquidationCycle", "Liquidation Cycle", "bi-graph-up-arrow", "/LiquidationCycle", nameof(PagePermission.LiquidationCycle)) { Group = GroupSubsidy },
        // Rule = HiddenFromMenu: report menus hidden from everyone (2027-01-01). The entries stay because
        // route permission lookup reads them; remove the Rule to show a menu again.
        new("TopRankingDistrict", "Top Ranking District", "bi-trophy-fill", "/TopRankingDistrict", nameof(PagePermission.TopRankingDistrict)) { Group = GroupSubsidy, Rule = HiddenFromMenu },
        new("TopRankingWholesalers", "Top Ranking Wholesaler", "bi-award-fill", "/TopRankingWholesalers", nameof(PagePermission.TopRankingWholesalers)) { Group = GroupSubsidy, Rule = HiddenFromMenu },
        new("TopRankingRetailers", "Top Ranking Retailers", "bi-shop", "/TopRankingRetailers", nameof(PagePermission.TopRankingRetailers)) { Group = GroupSubsidy, Rule = HiddenFromMenu },
        new("ProductWiseStockAvailability", "Productwise Stock Availability", "bi-columns-gap", "/ProductWiseStockAvailability", nameof(PagePermission.ProductWiseStockAvailability)) { Group = GroupSubsidy, Rule = HiddenFromMenu },
        new("StateWiseGlobalStockReconciliation", "State-wise Stock Reconciliation", "bi-table", "/StateWiseGlobalStockReconciliation", nameof(PagePermission.ProductWiseStockAvailability)) { Group = GroupSubsidy, Rule = HiddenFromMenu },
        new("StockDetails", "Stock Details", "bi-inboxes-fill", "/StockDetails", nameof(PagePermission.StockDetails)) { Group = GroupSubsidy },
        // Admin-only tool: no PagePermission exists for it on purpose (it is not a Designation page).
        new("ExcelFormatFileUpload", "File Upload", "bi-file-earmark-arrow-up-fill", "/ExcelFormatFileUpload", "ExcelFormatFileUpload")
        {
            Group = GroupSubsidy, Rule = IsAdmin
        },

        // ---- MD Portal accordion ----
        new("BudgetOverview", "Budget Overview", "bi-wallet2", "/BudgetOverview", nameof(PagePermission.BudgetOverview)) { Group = GroupMdPortal },
        new("BudgetingManagements", "Budgeting Management", "bi-cash-stack", "/BudgetingManagements", nameof(PagePermission.BudgetingManagements)) { Group = GroupMdPortal },
        new("BudgetSubmissions", "Budget Submissions", "bi-journal-text", "/BudgetSubmissions", nameof(PagePermission.BudgetSubmissions)) { Group = GroupMdPortal },
        new("AnnualBudgeting", "Annual Budgeting", "bi-wallet-fill", "/AnnualBudgeting", nameof(PagePermission.AnnualBudgeting)) { Group = GroupMdPortal },
        new("ProgramMaster", "Program Master", "bi-diagram-3", "/ProgramMaster", nameof(PagePermission.ProgramMaster)) { Group = GroupMdPortal },
        new("CREATE-CSR-1Management", "CSR-1 Create", "bi-file-earmark-text", "/CREATE-CSR-1Management", nameof(PagePermission.CSR1Create)) { Group = GroupMdPortal, Rule = s => !s.IsAdmin },
        new("CSR-1List", "CSR-1 Management", "bi-kanban-fill", "/CSR-1List", nameof(PagePermission.CSR1Management)) { Group = GroupMdPortal },
        new("CSR2", "CSR-2", "bi-layout-text-window-reverse", "/CSR2", nameof(PagePermission.CSR2)) { Group = GroupMdPortal },
        new("FinalReportCSRView", "Final Report CSR", "bi-file-earmark-text", "/FinalReportCSRView", nameof(PagePermission.FinalReportCSRView)) { Group = GroupMdPortal },
        new("MOSubmissionValidation", "MO Submission Validation", "bi-ui-checks-grid", "/MOSubmissionValidation", nameof(PagePermission.MOSubmissionValidation)) { Group = GroupMdPortal },
        new("RMApprovalStatus", "RM Approval Status", "bi-diagram-3", "/RMApprovalStatus", nameof(PagePermission.RMApprovalStatus)) { Group = GroupMdPortal },
        new("BudgetReallocations", "Budget Re-Allocations", "bi-arrow-left-right", "/BudgetReallocations", nameof(PagePermission.BudgetReallocations)) { Group = GroupMdPortal, MoreOnly = true },
        new("RMDHQMapping", "RMD HQ Mapping", "bi-geo-alt-fill", "/RMDHQMapping", nameof(PagePermission.RMDHQMapping)) { Group = GroupMdPortal, MoreOnly = true },
        new("SanctionNumberSequence", "Sanction Number Sequence", "bi-123", "/SanctionNumberSequence", nameof(PagePermission.SanctionNumberSequence)) { Group = GroupMdPortal, MoreOnly = true },

        // ---- top level, continued (mirrors NavMenu.razor) ----
        new("Profile", "Profile", "bi-person-circle", "/Profile", nameof(PagePermission.Profile)),
        new("EmployeeManagement", "Employee", "bi-person-badge-fill", "/EmployeeManagement", nameof(PagePermission.EmployeeManagement)),
        new("DealerReviewList", "Dealer Application Review", "bi-person-vcard-fill", "/DealerReviewList", nameof(PagePermission.dealerreviewlist)),
        new("CreditLimitSales", "Financial Year Sales Data", "bi-currency-rupee", "/CreditLimitSales", nameof(PagePermission.CreditLimitSales)),

        // ---- Schemes parent menu (10 pages that previously had no menu entry). MoreOnly: these
        //      must never auto-fill the phone bottom tab bar or tablet rail, only the More sheet. ----
        new("SchemeOverview", "Scheme Overview", "bi-clipboard-data-fill", "/SchemeOverview", nameof(PagePermission.SchemeOverview)) { Group = GroupSchemes, MoreOnly = true },
        new("AddScheme", "Add Scheme", "bi-plus-square-fill", "/AddScheme", nameof(PagePermission.AddScheme)) { Group = GroupSchemes, MoreOnly = true },
        new("Schemes", "Scheme List", "bi-collection-fill", "/Schemes", nameof(PagePermission.Schemes)) { Group = GroupSchemes, MoreOnly = true },
        new("WinnerPopUp", "Winner PopUp", "bi-gift-fill", "/WinnerPopUp", nameof(PagePermission.WinnerPopUp)) { Group = GroupSchemes, MoreOnly = true },
        new("WinnerDetails", "Winner Details", "bi-trophy-fill", "/WinnerDetails", nameof(PagePermission.WinnerDetails)) { Group = GroupSchemes, MoreOnly = true },
        new("Luckydraw", "Lucky Draw", "bi-dice-6-fill", "/Luckydraw", nameof(PagePermission.Luckydraw)) { Group = GroupSchemes, MoreOnly = true },
        new("LuckyDrawList", "Lucky Draw List", "bi-file-earmark-text-fill", "/LuckyDrawList", nameof(PagePermission.LuckyDrawList)) { Group = GroupSchemes, MoreOnly = true },
        new("SelectPurchasedProducts", "Select Purchased Products", "bi-bag-check-fill", "/SelectPurchasedProducts", nameof(PagePermission.SelectPurchasedProducts)) { Group = GroupSchemes, MoreOnly = true },
        new("Scanproduct", "Scan Product", "bi-upc-scan", "/Scanproduct", nameof(PagePermission.Scanproduct)) { Group = GroupSchemes, MoreOnly = true },
        new("qr-scanner", "QR Scanner", "bi-qr-code-scan", "/qr-scanner", nameof(PagePermission.QRScanner)) { Group = GroupSchemes, MoreOnly = true },

        // ---- SDWA accordion (remaining items) ----
        new("ReportDashboard", "Admin Dashboard", "bi-grid-fill", "/ReportDashboard", nameof(PagePermission.ReportDashboard)) { Group = GroupSdwa },
        new("SubDealerEmployeeMaster", "Sub Dealer & Employee", "bi-people-fill", "/SubDealerEmployeeMaster", nameof(PagePermission.SubDealerEmployeeMaster)) { Group = GroupSdwa },
        // The three SDWA master pages are Designation-controlled, exactly like the desktop
        // sidebar entries for them (NavMenu / MobileSidebar use CanSeeMenu too), so no Rule.
        // Admin still reaches them through the role bypass; CorporateAdmin needs the grant.
        // Guest House Master shares the GuestHouse permission with its sidebar entry and
        // /GuestHouse, so its PermissionKey is the GuestHouse key rather than the URL segment.
        // Also shown to a GHAdmin / SDWAAdmin designation (PageGuard and the API allow the same).
        new("GuestHouseMaster", "Guest House Master", "bi-building-fill", "/GuestHouseMaster", nameof(PagePermission.GuestHouse))
        {
            Group = GroupSdwa,
            Rule = s => s.CanSeeMenu(PagePermission.GuestHouse) || s.HasGuestHouseAdminPermission
        },
        new("SdwaCompanyMaster", "Company Details", "bi-briefcase-fill", "/SdwaCompanyMaster", nameof(PagePermission.SdwaCompanyMaster))
        {
            Group = GroupSdwa
        },
        new("GuestHouseCancellations", "Cancellation Requests", "bi-x-octagon-fill", "/GuestHouseCancellations", nameof(PagePermission.GuestHouseCancellations))
        {
            Group = GroupSdwa,
            Rule = s => s.CanSeeMenu(PagePermission.GuestHouseCancellations) || s.HasGuestHouseAdminPermission
        },
        new("FrontOffice", "Front Office", "bi-door-open-fill", "/FrontOffice", nameof(PagePermission.FrontOffice)) { Group = GroupSdwa },
        new("GenerateBill", "Generate Bill", "bi-receipt", "/GenerateBill", nameof(PagePermission.GenerateBill)) { Group = GroupSdwa },

        // ---- Settings accordion (remaining items) ----
        new("LocationMaster", "Location Master", "bi-geo-alt-fill", "/LocationMaster", nameof(PagePermission.LocationMaster)) { Group = GroupSettings },
        new("Agriculture", "Agriculture & Products", "bi-flower1", "/Agriculture", nameof(PagePermission.Agriculture)) { Group = GroupSettings },
        new("Financial", "Financial Master", "bi-bank", "/Financial", nameof(PagePermission.Financial)) { Group = GroupSettings },
        new("Relationship", "Relationship Master", "bi-link-45deg", "/Relationship", nameof(PagePermission.Relationship)) { Group = GroupSettings },
        new("PlantDealerNatureMaster", "Plant & Dealer Nature", "bi-tree-fill", "/PlantDealerNatureMaster", nameof(PagePermission.PlantDealerNatureMaster)) { Group = GroupSettings, MoreOnly = true },
        new("GpsSettings", "GPS Settings", "bi-sliders", "/GpsSettings", nameof(PagePermission.GpsSettings)) { Group = GroupSettings, MoreOnly = true },
        new("ExpenseInformation", "ExpenseInfo Master", "bi-cash-coin", "/ExpenseInformation", nameof(PagePermission.ExpenseInformation)) { Group = GroupSettings, MoreOnly = true },
        new("CSRExceedingDaySetting", "CSR ExceedingDay Setting", "bi-calendar2-range", "/CSRExceedingDaySetting", nameof(PagePermission.CSRExceedingDaySetting)) { Group = GroupSettings, MoreOnly = true },
        new("UnavailabilityReasonMaster", "Unavailability Reason Master", "bi-calendar-x", "/UnavailabilityReasonMaster", nameof(PagePermission.UnavailabilityReasonMaster)) { Group = GroupSettings, MoreOnly = true },
        // ---- Contact ----
        new("ContactUs", "Contact Us", "bi-headset", "/ContactUs", nameof(PagePermission.ContactUs)),
        // Issue Tracker (docs/issue-tracker.md): More-sheet only, so it takes no bottom-tab or rail slot.
        new("IssueTracker", "Issue Tracker", "bi-bug", "/IssueTracker", nameof(PagePermission.IssueTracker)) { MoreOnly = true },

        // ---- Demo documentation subtree (mirrors the NavMenu / MobileSidebar accordion).
        //      Appended at the END on purpose: every existing candidate keeps its position, so
        //      More-sheet order and the role tab/rail fill are unchanged.
        //      PermissionKey stays the route-only name for the six children: PageGuard resolves a
        //      route's permission identity from ShellNavigation.PermissionKey, so changing it would
        //      change ROUTE authorization (forbidden). They are Designation-controlled through the
        //      menu Rule only, using the PagePermission members added for the menu standard.
        //      MoreOnly: grouped menu entries only, never a tab or rail slot. ----
        new("DemoDocumentation", "Demo Documentation", "bi-journal-richtext", "/DemoDocumentation", nameof(PagePermission.DemoDocumentation)) { Group = GroupDemoDocumentation, MoreOnly = true },
        new("StartDocumentation", "Start Documentation", "bi-pencil-square", "/StartDocumentation", "StartDocumentation") { Group = GroupDemoDocumentation, MoreOnly = true, Rule = s => s.CanSeeMenu(PagePermission.StartDocumentation) },
        new("DemoDetails", "Demo Details", "bi-clipboard2-data", "/DemoDetails", "DemoDetails") { Group = GroupDemoDocumentation, MoreOnly = true, Rule = s => s.CanSeeMenu(PagePermission.DemoDetails) },
        new("TreatmentDetails", "Treatment Details", "bi-list-check", "/TreatmentDetails", "TreatmentDetails") { Group = GroupDemoDocumentation, MoreOnly = true, Rule = s => s.CanSeeMenu(PagePermission.TreatmentDetails) },
        new("Treatment01", "Treatment 01", "bi-1-circle", "/Treatment01", "Treatment01") { Group = GroupDemoDocumentation, MoreOnly = true, Rule = s => s.CanSeeMenu(PagePermission.Treatment01) },
        new("TreatmentDemoDetails", "Treatment Demo Details", "bi-easel", "/TreatmentDemoDetails", "TreatmentDemoDetails") { Group = GroupDemoDocumentation, MoreOnly = true, Rule = s => s.CanSeeMenu(PagePermission.TreatmentDemoDetails) },
        new("Treatment02", "Treatment 02", "bi-2-circle", "/Treatment02", "Treatment02") { Group = GroupDemoDocumentation, MoreOnly = true, Rule = s => s.CanSeeMenu(PagePermission.Treatment02) },

        // ---- sidebar entries that had no shell destination (desktop/mobile menu parity).
        //      Same PermissionKey / condition as NavMenu.razor, MoreOnly so the phone tab bar and
        //      tablet rail keep exactly the items they show today. ----
        // Menu visibility goes through LoginState.CanSeeMenu: these three keys are in
        // PageAuthorization.OpenAccessRoutes (so CanAccess lets the route open for every signed-in
        // user) but are ALSO assignable PagePermission members, so the menu must still follow the
        // designation. Admin / SuperAdmin are unaffected inside CanSeeMenu.
        new("SalesAudit", "Sales Audit", "bi-clipboard-data", "/SalesAudit", nameof(PagePermission.SalesAudit))
        { MoreOnly = true, Rule = s => s.CanSeeMenu(PagePermission.SalesAudit) },
        new("ExtensionRequests", "Extension Requests", "bi-hourglass-split", "/ExtensionRequests", nameof(PagePermission.ExtensionRequests))
        { MoreOnly = true, Rule = s => s.CanSeeMenu(PagePermission.ExtensionRequests) },
        new("FarmDashboard", "Farm Operations", "bi-speedometer2", "/FarmDashboard", nameof(PagePermission.FarmDashboard))
        { MoreOnly = true, Rule = s => s.CanSeeMenu(PagePermission.FarmDashboard) },

        // ---- JMDO Portal (mirrors NavMenu.razor's JmdoMenuItems fragment: My Dashboard / My
        //      Reports / Tasks Allocation / Mark Attendance / Track Playback). Appended at the end,
        //      same reasoning as Demo Documentation above - keeps every existing candidate's
        //      position, and therefore every other role's tab/rail/More order, unchanged.
        //      Track Playback shares MarkAttendance's PermissionKey: it's MarkAttendance.razor's own
        //      second @page route (see the RouteAliases entry above), and NavMenu.razor gates both
        //      NavLinks behind the same CanSeeMenu(PagePermission.MarkAttendance) check. ----
        new("FieldDashboard", "My Dashboard", "bi-speedometer2", "/FieldDashboard", nameof(PagePermission.FieldDashboard)) { Group = GroupJmdoPortal },
        new("FieldReports", "My Reports", "bi-file-earmark-bar-graph", "/FieldReports", nameof(PagePermission.FieldReports)) { Group = GroupJmdoPortal },
        new("TasksAllocation", "Tasks Allocation", "bi-list-task", "/TasksAllocation", nameof(PagePermission.TasksAllocation)) { Group = GroupJmdoPortal },
        new("MarkAttendance", "Mark Attendance", "bi-calendar-check", "/MarkAttendance", nameof(PagePermission.MarkAttendance)) { Group = GroupJmdoPortal },
        new("TrackPlayback", "Track Playback", "bi-map", "/TrackPlayback", nameof(PagePermission.MarkAttendance)) { Group = GroupJmdoPortal },

        // ---- MDO Portal (same source fragment, the MDO-only remainder of it). Same reasoning: a
        //      real MDO's own Designation decides which of these actually show via each item's own
        //      CanSeeMenu check - this just gives them a destination (tab/More) now that the mobile
        //      "full menu" sidebar they used to rely on is gone. ----
        new("MdoDashboard", "Team Dashboard", "bi-diagram-3", "/MdoDashboard", nameof(PagePermission.MdoDashboard)) { Group = GroupMdoPortal },
        new("AllocationRequests", "Allocation Requests", "bi-person-check", "/AllocationRequests", nameof(PagePermission.AllocationRequests)) { Group = GroupMdoPortal },
        new("TaskMonitoring", "Task Monitoring", "bi-list-check", "/TaskMonitoring", nameof(PagePermission.TaskMonitoring)) { Group = GroupMdoPortal },
        new("PerformanceTracker", "Performance Tracker", "bi-trophy", "/PerformanceTracker", nameof(PagePermission.PerformanceTracker)) { Group = GroupMdoPortal },
        new("TargetAchievement", "Target / Achievement", "bi-bullseye", "/TargetAchievement", nameof(PagePermission.TargetAchievement)) { Group = GroupMdoPortal },
        new("FarmerData", "Farmer Data", "bi-people", "/FarmerData", nameof(PagePermission.FarmerData)) { Group = GroupMdoPortal },
        new("MdoReports", "Reports", "bi-bar-chart", "/MdoReports", nameof(PagePermission.MdoReports)) { Group = GroupMdoPortal },
        new("TeamTracking", "Team Tracking", "bi-geo-alt", "/TeamTracking", nameof(PagePermission.TeamTracking)) { Group = GroupMdoPortal },

        // ---- Help Desk (2026-11-16): every signed-in user; the guides are role-filtered inside.
        //      Not a PagePermission (RouteAccess opens /Help), so the Rule replaces CanSeeMenu.
        //      More-sheet only, so it never takes a bottom-tab or rail slot. Appended at the END. ----
        new("Help", "Help Desk", "bi-question-circle", "/Help", "Help") { MoreOnly = true, Rule = s => s.IsLoggedIn && RouteAccess.CanOpen(s, "/Help", null) },
        new("HelpReview", "Translation Review", "bi-translate", "/Help/Review", nameof(PagePermission.HelpTranslationReview)) { MoreOnly = true },

        // ---- Compliance (2026-12-11; mirrors the NavMenu / MobileSidebar "Compliance" group). Appended at
        //      the END and MoreOnly, so every existing tab bar / rail / More order is unchanged. Each entry
        //      follows its own PagePermission (CanSeeMenu); the keys are what RouteAccess maps
        //      /Compliance/{Page} to (ComplianceKeyFor). ----
        new(nameof(PagePermission.ComplianceDashboard), "Dashboard", "bi-speedometer2", "/Compliance/Dashboard", nameof(PagePermission.ComplianceDashboard))
        { ShortLabel = "Compliance", Group = GroupCompliance, MoreOnly = true, Rule = s => s.CanSeeMenu(PagePermission.ComplianceDashboard) },
        new(nameof(PagePermission.ComplianceCertificates), "Certificates", "bi-file-earmark-check", "/Compliance/Certificates", nameof(PagePermission.ComplianceCertificates))
        { ShortLabel = "Certificates", Group = GroupCompliance, MoreOnly = true, Rule = s => s.CanSeeMenu(PagePermission.ComplianceCertificates) },
        new(nameof(PagePermission.ComplianceApprovals), "Approvals", "bi-check2-square", "/Compliance/Approvals", nameof(PagePermission.ComplianceApprovals))
        { ShortLabel = "Approvals", Group = GroupCompliance, MoreOnly = true, Rule = s => s.CanSeeMenu(PagePermission.ComplianceApprovals) },
        new(nameof(PagePermission.ComplianceReports), "Reports", "bi-file-earmark-bar-graph", "/Compliance/Reports", nameof(PagePermission.ComplianceReports))
        { ShortLabel = "Reports", Group = GroupCompliance, MoreOnly = true, Rule = s => s.CanSeeMenu(PagePermission.ComplianceReports) },
        new(nameof(PagePermission.ComplianceDocumentTypes), "Document Types", "bi-files", "/Compliance/DocumentTypes", nameof(PagePermission.ComplianceDocumentTypes))
        { ShortLabel = "Doc Types", Group = GroupCompliance, MoreOnly = true, Rule = s => s.CanSeeMenu(PagePermission.ComplianceDocumentTypes) },
        new(nameof(PagePermission.ComplianceConfiguration), "Configuration", "bi-sliders2", "/Compliance/Configuration", nameof(PagePermission.ComplianceConfiguration))
        { ShortLabel = "Config", Group = GroupCompliance, MoreOnly = true, Rule = s => s.CanSeeMenu(PagePermission.ComplianceConfiguration) },
    };

    // ---------------------------------------------------------------------------------------------
    // PER-ROLE PRIORITY for the phone tab bar. Keys reference Candidates[].Key. Missing / inaccessible
    // entries fall through to the next accessible Candidate, so there are always up to 4 tabs.
    //
    // Approved by the product owner on 2026-09-20: the bar is Home | three role destinations | More.
    // "Ask SPIC AI" and "Alerts" live in the phone/tablet TOP bar (sparkle + bell) for every role, so
    // they do not take a bottom slot; they are also listed in the More sheet. Field staff get
    // Activities (SAS field work + approvals + guest house), Dealers and Farmers. Guest House stays
    // OUT of the staff bars (More sheet only): few employees book rooms (product owner, 2026-09-20).
    // Edit ONLY this table to change the bar.
    // ---------------------------------------------------------------------------------------------
    private static readonly string[] DealerPriority = { "SDWADashboard", "WelfareSchemes", "GuestHouse", "MyBookings" };
    private static readonly string[] FieldStaffPriority = { "Dashboard", "Activities", "SubDealerList", "Farmers" };            // MO only
    // JMDO's and MDO's own most-used destinations (requirement, 2026-10-24) - split out from
    // FieldStaffPriority so MO (who still uses the generic field-staff bar above) is unaffected.
    // Deliberately 3 items, not 4: the product owner wants the 4th slot to stay "More", not get
    // filled by an unrelated page - see the early-return in Pick() below for the JMDO/MDO case.
    private static readonly string[] JmdoPriority = { "FieldDashboard", "TasksAllocation", "FieldReports" };
    private static readonly string[] MdoPriority = { "MdoDashboard", "AllocationRequests", "TaskMonitoring" };
    private static readonly string[] RegionPriority = { "Dashboard", "SubDealerList", "RMDValidationQueue", "ReportsCenter" };  // RM / RMD
    private static readonly string[] StatePriority = { "Dashboard", "SubDealerList", "ReportsCenter", "DigitalLibrary" };         // SMD / SMM
    private static readonly string[] AdminPriority = { "Dashboard", "SubDealerList", "ReportsCenter", "DigitalLibrary" };        // Admin / CorporateAdmin / Director / AVP
    private static readonly string[] SpecialAdminPriority = { "Logistics", "LogisticsMaster", "LogisticsReport", "UserProfile" };
    // Farmer portal: Home | My Samples | My Reports | Profile (the SAS pair only when linked / granted).
    private static readonly string[] FarmerPriority = { FarmerHomeKey, "SasMySamples", "SasMyReports", FarmerProfileKey };
    private static readonly string[] DefaultPriority = FieldStaffPriority;

    public const string FarmerHomeKey = "farmer";
    public const string FarmerRequestsKey = RouteAccess.FarmerRequestsSegment;

    /// <summary>Menu entry for /farmer-requests: the staff roles farmers can ask, and Admin / SuperAdmin.</summary>
    public static bool ShowFarmerRequests(LoginState s) =>
        SPIC.Core.FarmerPortal.FarmerContactRequestRules.CanUseStaffPage(s.UserRole)
        && RouteAccess.CanOpen(s, "/" + FarmerRequestsKey, null);
    public const string FarmerProfileKey = "FarmerProfile";
    public const string FarmerDealersKey = "FarmerDealers";
    public const string FarmerTeamKey = "FarmerTeam";
    public const string FarmerMyRequestsKey = "FarmerMyRequests";
    public const string FarmerFertilizerKey = "FarmerFertilizer";
    public const string FarmerTrendsKey = "FarmerTrends";
    public const string FarmerCommunityKey = "FarmerCommunity";
    public const string FarmerAssistantKey = "FarmerAssistant";
    public const string FarmerLeafCheckKey = "FarmerLeafCheck";
    public const string FarmerYieldKey = "FarmerYield";

    public static IReadOnlyList<string> GetRolePriority(AppRole? role) => role switch
    {
        AppRole.Dealer => DealerPriority,
        AppRole.JMDO => JmdoPriority,
        AppRole.MDO => MdoPriority,
        AppRole.MO => FieldStaffPriority,
        AppRole.RM or AppRole.RMD => RegionPriority,
        AppRole.SMD or AppRole.SMM => StatePriority,
        AppRole.Admin or AppRole.CorporateAdmin or AppRole.Director or AppRole.AVP => AdminPriority,
        AppRole.SpecialAdmin => SpecialAdminPriority,
        AppRole.Farmer => FarmerPriority,
        _ => DefaultPriority
    };

    private static bool HiddenFromMenu(LoginState state) => false;

    // ---------------------------------------------------------------------------------------------
    // Accessibility of a single destination for the signed-in user.
    //
    // Menu visibility only: CanSeeMenu answers "should this entry render?", never "may the user
    // open the route?" - PageGuard keeps using CanAccess for that. Admin / SuperAdmin return true
    // inside CanSeeMenu (except the designation-only SAS Lab / payment keys, which keep their
    // explicit HasPageStrict Rule below), and every other role is decided by its Designation alone.
    // ---------------------------------------------------------------------------------------------
    public static bool IsAccessible(LoginState state, ShellTab tab)
    {
        if (state is null || !state.IsLoggedIn) return false;
        return tab.Rule is not null ? tab.Rule(state) : state.CanSeeMenu(tab.PermissionKey);
    }

    public static ShellTab? Find(string key) =>
        Candidates.FirstOrDefault(c => string.Equals(c.Key, key, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Up to <see cref="MaxPhoneTabs"/> accessible destinations for the phone bottom tab bar:
    /// the role's priority list first, then the remaining Candidates in order (except JMDO/MDO,
    /// whose curated 3-item priority list is used as-is - see Pick's allowFallback param).
    /// </summary>
    public static IReadOnlyList<ShellTab> GetPhoneTabs(LoginState state) =>
        Pick(state, MaxPhoneTabs, allowFallback: state?.UserRole is not (AppRole.JMDO or AppRole.MDO or AppRole.Farmer));

    /// <summary>Up to <see cref="MaxRailItems"/> accessible destinations for the tablet rail (same ordering).
    /// A farmer's rail is their own list only (no fill from staff pages).</summary>
    public static IReadOnlyList<ShellTab> GetRailItems(LoginState state) =>
        Pick(state, MaxRailItems, allowFallback: state?.UserRole != AppRole.Farmer);

    // The farmer's shell never offers staff destinations, even ones whose Rule would let a user with
    // no designation through (e.g. CSR-1 Create's `!IsAdmin`): only these keys, each still checked.
    private static readonly HashSet<string> FarmerShellKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        FarmerHomeKey, FarmerProfileKey, FarmerDealersKey, FarmerTeamKey, FarmerMyRequestsKey, FarmerFertilizerKey, FarmerAssistantKey, FarmerLeafCheckKey, FarmerYieldKey, FarmerTrendsKey, FarmerCommunityKey, "SasMySamples", "SasMyReports", "SasMyPayments", "Help"
    };

    /// <summary>Every accessible destination NOT already in the phone tab bar, in Candidate order.</summary>
    public static IReadOnlyList<ShellTab> MoreItems(LoginState state)
    {
        var tabs = GetPhoneTabs(state);
        var items = Candidates.Where(c =>
            !tabs.Contains(c)
            && IsAccessible(state, c));

        // JMDO's and MDO's More sheet stay scoped to the field portal (requirement, 2026-10-24):
        // other groups (SAS Portal, MD Portal, etc.) only show up today because a test account
        // happened to also hold those designations - a real field officer's or supervisor's
        // designation would never grant them, but this keeps the menu correct either way. JMDO/MDO
        // Portal are allowed for EITHER role (not just their own) because several pages (Tasks
        // Allocation, Mark Attendance / Track Playback) are genuinely shared between the two
        // depending on what a specific Designation grants - IsAccessible's own CanSeeMenu check on
        // each item is what actually decides visibility; this only keeps unrelated groups out.
        // Demo Documentation is JMDO-only (requirement, 2026-10-24) - it was part of their old
        // "full menu" sidebar too, but is not an MDO destination. Ungrouped items (Digital Library,
        // Community, Contact Us - open to every signed-in role) still show for both.
        if (state?.UserRole == AppRole.Farmer)
            items = items.Where(c => FarmerShellKeys.Contains(c.Key));
        else if (state?.UserRole == AppRole.JMDO)
            items = items.Where(c => c.Group is null or GroupJmdoPortal or GroupMdoPortal or GroupDemoDocumentation);
        else if (state?.UserRole == AppRole.MDO)
            items = items.Where(c => c.Group is null or GroupJmdoPortal or GroupMdoPortal);

        return items.ToList();
    }

    /// <summary>
    /// <see cref="MoreItems"/> grouped for display: ungrouped items first (null heading), then each
    /// group in first-seen Candidate order.
    /// </summary>
    public static IReadOnlyList<(string? Group, IReadOnlyList<ShellTab> Items)> MoreItemsGrouped(LoginState state)
    {
        var items = MoreItems(state);
        var result = new List<(string? Group, IReadOnlyList<ShellTab> Items)>();

        var ungrouped = items.Where(i => i.Group is null).ToList();
        if (ungrouped.Count > 0) result.Add((null, ungrouped));

        foreach (var g in items.Where(i => i.Group is not null).Select(i => i.Group!).Distinct())
            result.Add((g, items.Where(i => i.Group == g).ToList()));

        return result;
    }

    private static IReadOnlyList<ShellTab> Pick(LoginState state, int max, bool allowFallback = true)
    {
        var result = new List<ShellTab>(max);
        if (state is null || !state.IsLoggedIn) return result;

        foreach (var key in GetRolePriority(state.UserRole))
        {
            if (result.Count >= max) break;
            var tab = Find(key);
            if (tab is not null && !result.Contains(tab) && IsAccessible(state, tab))
                result.Add(tab);
        }

        // JMDO/MDO's phone priority lists are deliberately 3 items, not 4 (product requirement,
        // 2026-10-24): the remaining tab-bar slot stays "More" rather than getting filled by an
        // unrelated generic page via the fallback below. GetRailItems (tablet, more room) still
        // passes allowFallback: true, so the rail is unaffected.
        if (!allowFallback) return result;

        foreach (var tab in Candidates)
        {
            if (result.Count >= max) break;
            // More-only destinations (e.g. Schemes parent pages) never take a tab-bar / rail slot.
            if (tab.MoreOnly) continue;
            if (!result.Contains(tab) && IsAccessible(state, tab))
                result.Add(tab);
        }

        return result;
    }

    // ---------------------------------------------------------------------------------------------
    // ACTIVE TAB RESOLUTION
    // Child routes that belong to a tab's section, so the tab stays highlighted while the user is
    // inside a flow (e.g. booking a room keeps "Guest House" active).
    // ---------------------------------------------------------------------------------------------
    private static readonly Dictionary<string, string> RouteAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        // approvals
        ["ApprovalDetail"] = "SchemeApproval",
        ["MOApproval"] = "SchemeApproval",
        // welfare schemes
        ["ApplyWelfareScheme"] = "WelfareSchemes",
        ["WellfareApplication"] = "WelfareSchemes",
        ["SchemeOverview"] = "WelfareSchemes",
        ["Schemes"] = "WelfareSchemes",
        // guest house booking flow: resolves via the "GuestHouse" entry to PagePermission.GuestHouseBooking
        ["GuestHouseBooking"] = "GuestHouse",
        ["Rooms"] = "GuestHouse",
        ["RoomDetails"] = "GuestHouse",
        ["GuestDetails"] = "GuestHouse",
        ["GuestBooking"] = "GuestHouse",
        ["Payment"] = "GuestHouse",
        ["BookingPreview"] = "GuestHouse",
        // my bookings and the owner's own cancellation: PagePermission.MyBookings
        ["BookingDetails"] = "MyBookings",
        ["CancelBooking"] = "MyBookings",
        ["CancelledBookingDetails"] = "MyBookings",
        ["RefundStatus"] = "MyBookings",
        // dealer registration wizard lives under Dashboard
        ["Register"] = "Dashboard",
        ["Experience"] = "Dashboard",
        ["AnnualSales"] = "Dashboard",
        ["Warehouse"] = "Dashboard",
        ["MarketDetails"] = "Dashboard",
        ["Companies"] = "Dashboard",
        ["Proprietor"] = "Dashboard",
        ["SalesPlaning"] = "Dashboard",
        ["Investment"] = "Dashboard",
        ["CreditLimit"] = "Dashboard",
        ["CreditLimitForGreenStar"] = "Dashboard",
        ["Enclosures"] = "Dashboard",
        ["FinalSubmission"] = "Dashboard",
        ["SavedDealerReview"] = "Dashboard",
        ["ReviewDealer"] = "Dashboard",
        ["DealershipPDF"] = "Dashboard",
        // sub dealers
        ["SubDealerRegistration"] = "SubDealerList",
        // employees
        ["EmployeeRegistration"] = "EmployeeManagement",
        // MD portal
        ["csrplandetails2"] = "CSR2",
        ["EntryInfo"] = "CSR2",
        // JMDO Portal
        ["TaskDetail"] = "TasksAllocation",
        // NOTE: Track Playback is its OWN page/route (TrackPlayback.razor) with its own Candidate
        // entry above (PermissionKey = PagePermission.MarkAttendance, since no separate
        // PagePermission exists for it) - ResolvePermissionKey/PageGuard already resolve it
        // correctly via that direct Candidate match, with no alias needed here. An alias used to
        // sit here mapping "TrackPlayback" -> "MarkAttendance", but that only fed ActiveKey() and
        // made the tab bar/rail wrongly highlight "Mark Attendance" while viewing Track Playback.
        // farm operations & 15-day report review/finance summary
        ["FarmOperations"] = "FarmDashboard",
        ["FifteenDayReportReview"] = "FifteenDaysEntry",
        ["15DayReportReview"] = "FifteenDaysEntry",
        ["15daysEntry"] = "FifteenDaysEntry",
        ["FinanceSummary"] = "FifteenDaysEntry",
        ["FinanceSummaryOverall"] = "FifteenDaysEntry",
    };

    /// <summary>First path segment of an absolute or base-relative URI, without query/fragment.</summary>
    public static string FirstSegment(string uriOrPath, string? baseUri = null)
    {
        if (string.IsNullOrWhiteSpace(uriOrPath)) return string.Empty;

        var path = uriOrPath;
        if (Uri.TryCreate(uriOrPath, UriKind.Absolute, out var abs))
        {
            path = abs.AbsolutePath;
            if (!string.IsNullOrEmpty(baseUri) && Uri.TryCreate(baseUri, UriKind.Absolute, out var b)
                && path.StartsWith(b.AbsolutePath, StringComparison.OrdinalIgnoreCase))
            {
                path = path.Substring(b.AbsolutePath.Length);
            }
        }

        path = path.Split('?', '#')[0].Trim('/');
        return path.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
    }

    private static string SecondSegment(string uriOrPath, string? baseUri)
    {
        var path = uriOrPath;
        if (Uri.TryCreate(uriOrPath, UriKind.Absolute, out var abs))
        {
            path = abs.AbsolutePath;
            if (!string.IsNullOrEmpty(baseUri) && Uri.TryCreate(baseUri, UriKind.Absolute, out var b)
                && path.StartsWith(b.AbsolutePath, StringComparison.OrdinalIgnoreCase))
            {
                path = path.Substring(b.AbsolutePath.Length);
            }
        }
        return path.Split('?', '#')[0].Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries).Skip(1).FirstOrDefault() ?? string.Empty;
    }

    /// <summary>Resolves the Candidate key that should be highlighted for the given URI (null if none).</summary>
    public static string? ActiveKey(string uri, string? baseUri = null)
    {
        var seg = FirstSegment(uri, baseUri);
        if (seg.Length == 0) return null;
        // The farmer portal lives under one prefix: /farmer/profile highlights Profile, the rest Home.
        if (seg.Equals(FarmerHomeKey, StringComparison.OrdinalIgnoreCase))
            return SecondSegment(uri, baseUri).Equals("profile", StringComparison.OrdinalIgnoreCase) ? FarmerProfileKey : FarmerHomeKey;
        // Compliance pages live under one prefix: /Compliance/{Page} highlights that page's entry.
        if (seg.Equals(ComplianceSegment, StringComparison.OrdinalIgnoreCase))
            return SecondSegment(uri, baseUri).Equals("Notifications", StringComparison.OrdinalIgnoreCase)
                ? null
                : ComplianceKeyFor(SecondSegment(uri, baseUri));
        if (RouteAliases.TryGetValue(seg, out var alias)) seg = alias;
        return Find(seg)?.Key;
    }

    public static bool IsActive(ShellTab tab, string uri, string? baseUri = null) =>
        string.Equals(ActiveKey(uri, baseUri), tab.Key, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Resolves the PagePermission key for a route's first URL segment.
    /// Checks Candidates directly first; if absent, resolves any child route alias
    /// (e.g. CancelBooking -> MyBookings, RefundStatus -> MyBookings) and returns that
    /// parent destination's PermissionKey, falling back to the segment itself.
    /// </summary>
    /// <summary>
    /// The route-level decision PageGuard makes once the route's permission key is resolved:
    /// designation-only keys use the strict designation check, every other key uses CanAccess, with a
    /// legacy fallback that also tries the raw first segment as a key.
    /// <para>
    /// The Guest House booking flow (<see cref="PagePermission.GuestHouseBooking"/>) and My Bookings
    /// (<see cref="PagePermission.MyBookings"/>) answer ONLY to their own key: the fallback would
    /// otherwise test the segment "GuestHouse" - the Guest House MASTER key - and open the booking
    /// routes for a designation that holds only the Master permission.
    /// </para>
    /// </summary>
    public static bool IsRoutePermitted(LoginState state, string permissionKey, string firstSegment)
    {
        if (LoginState.DesignationOnlyPages.Contains(permissionKey))
            return state.HasPageStrict(permissionKey);

        if (state.CanAccess(permissionKey))
            return true;

        bool ownKeyOnly = permissionKey == nameof(PagePermission.GuestHouseBooking)
            || permissionKey == nameof(PagePermission.MyBookings);

        return !ownKeyOnly
            && permissionKey != firstSegment
            && state.CanAccess(firstSegment);
    }

    public static string ResolvePermissionKey(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment)) return string.Empty;

        var direct = Find(segment);
        if (direct != null) return direct.PermissionKey;

        if (RouteAliases.TryGetValue(segment, out var alias))
        {
            return Find(alias)?.PermissionKey ?? alias;
        }

        return segment;
    }
}

