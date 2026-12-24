using SPIC.Core.Entities;

namespace SPIC.MauiBlazorApp.Shared.Services;

/// <summary>
/// Which Pannai Seithi page each role may open - used by RouteAccess (direct URL) and the nav menu, so
/// they never disagree. It mirrors PannaiSeithiController's rules; the API re-checks every call, so this
/// only decides what is reachable / shown.
///   ADMIN SAS = PannaiSeithiAdmin grant · HOD = AppRole.MDHOD or PannaiSeithiHod grant ·
///   Office ID = PannaiSeithiOffice grant · State MDO = SMD · SMM · RM · field = MO / RMD / MDO / JMDO.
/// Admin / SuperAdmin pass everywhere (LoginState.CanAccess already bypasses them for the grants).
/// </summary>
public static class PannaiSeithiAccess
{
    public static bool IsSuper(LoginState l) => l.UserRole is AppRole.Admin or AppRole.SuperAdmin;
    public static bool IsAdminSas(LoginState l) => IsSuper(l) || l.CanAccess(PagePermission.PannaiSeithiAdmin);
    public static bool IsHod(LoginState l) => l.UserRole == AppRole.MDHOD || l.CanAccess(PagePermission.PannaiSeithiHod);
    public static bool IsOffice(LoginState l) => IsSuper(l) || l.CanAccess(PagePermission.PannaiSeithiOffice);
    public static bool IsStateMdo(LoginState l) => l.UserRole == AppRole.SMD;
    public static bool IsSmm(LoginState l) => l.UserRole == AppRole.SMM;
    public static bool IsRm(LoginState l) => l.UserRole == AppRole.RM;
    public static bool IsField(LoginState l) => l.UserRole is AppRole.MO or AppRole.RMD or AppRole.MDO or AppRole.JMDO;

    public static bool AnyRole(LoginState l) =>
        IsAdminSas(l) || IsHod(l) || IsOffice(l) || IsStateMdo(l) || IsSmm(l) || IsRm(l) || IsField(l);

    private static bool Allocator(LoginState l) => IsAdminSas(l) || IsHod(l) || IsStateMdo(l) || IsSmm(l) || IsRm(l);
    private static bool ReportReader(LoginState l) => IsOffice(l) || IsAdminSas(l) || IsHod(l) || IsStateMdo(l) || IsSmm(l) || IsRm(l);

    /// <summary>null = not a Pannai Seithi route; otherwise whether the signed-in user may open it.</summary>
    public static bool? Decide(string firstSegment, LoginState l)
    {
        if (!firstSegment.StartsWith("PannaiSeithi", StringComparison.OrdinalIgnoreCase)) return null;
        return firstSegment.ToLowerInvariant() switch
        {
            "pannaiseithidashboard" => AnyRole(l),
            // Field staff pages (the four approved RMDO / MO / JMDO screens).
            "pannaiseithireceipts" or "pannaiseithisubmit" or "pannaiseithimyreport" => IsField(l) || IsSuper(l),
            "pannaiseithisubmissions" or "pannaiseithisubmissiondetails" => AnyRole(l),
            "pannaiseithisetup" => IsAdminSas(l),
            "pannaiseithiallocations" => Allocator(l),
            "pannaiseithiproposal" => IsStateMdo(l) || IsSmm(l) || IsSuper(l),
            "pannaiseithiverification" or "pannaiseithientry" or "pannaiseithidispatch" or "pannaiseithilabels" => IsOffice(l),
            "pannaiseithisubscribers" or "pannaiseithidataentryreport" or "pannaiseithipaymentreport"
                or "pannaiseithiperformance" or "pannaiseithitracking" => ReportReader(l),
            _ => false
        };
    }

    public sealed record MenuItem(string Href, string Label, string Icon);

    /// <summary>The Pannai Seithi menu for the signed-in user, in workflow order.</summary>
    public static List<MenuItem> Menu(LoginState l)
    {
        var items = new List<MenuItem>();
        void Add(string route, string label, string icon, string? href = null)
        {
            if (Decide(route, l) == true) items.Add(new MenuItem(href ?? "/" + route, label, icon));
        }
        Add("PannaiSeithiDashboard", "Dashboard", "bi-speedometer2");
        Add("PannaiSeithiSetup", "Plans, Issues & Stock", "bi-sliders");
        Add("PannaiSeithiAllocations", "Receipt Allocation", "bi-diagram-3");
        Add("PannaiSeithiProposal", "Region-wise Allocation", "bi-pie-chart");
        if (IsField(l) || IsSuper(l))
        {
            Add("PannaiSeithiReceipts", "My Receipts", "bi-journal-bookmark");
            Add("PannaiSeithiSubmissions", "Collection Submissions", "bi-send-check");
            Add("PannaiSeithiMyReport", "My Report", "bi-bar-chart-line");
        }
        Add("PannaiSeithiVerification", "Verify Collections", "bi-patch-check");
        if (IsOffice(l))
            Add("PannaiSeithiEntry", "Subscriber Data Entry", "bi-person-lines-fill");
        else
            Add("PannaiSeithiDataEntryReport", "Subscriber Data Entry", "bi-person-lines-fill");
        Add("PannaiSeithiSubscribers", "Existing Subscribers", "bi-people");
        Add("PannaiSeithiDispatch", "Process for Dispatch", "bi-truck");
        Add("PannaiSeithiPaymentReport", "Payment & Registration Report", "bi-receipt");
        Add("PannaiSeithiPerformance", "Collection Performance", "bi-bar-chart");
        Add("PannaiSeithiTracking", "Receipt Tracking", "bi-geo-alt");
        return items;
    }
}
