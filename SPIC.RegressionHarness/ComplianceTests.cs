using SPIC.Core.Compliance;
using SPIC.Core.Entities;

namespace SPIC.RegressionHarness;

/// <summary>
/// Regression checks for the Compliance module's pure workflow rules (stage routing, derived validity,
/// authorisation, field rules) and the appended PagePermission members.
/// </summary>
internal static class ComplianceTests
{
    private static readonly DateOnly Today = new(2026, 12, 11);

    public static void Run()
    {
        Console.WriteLine("Compliance");

        StageRouting();
        StatusMapping();
        IndiaDate();
        Validity();
        Renewal();
        StageAuthorisation();
        StateScope();
        RequiredFields();
        Recipients();
        PermissionMembers();
    }

    private static void StageRouting()
    {
        Check.Equal("FirstStage all ticked is State", (ComplianceStage?)ComplianceStage.State, ComplianceWorkflow.FirstStage(true, true, true));
        Check.Equal("FirstStage skips State", (ComplianceStage?)ComplianceStage.Central, ComplianceWorkflow.FirstStage(false, true, true));
        Check.Equal("FirstStage Government only", (ComplianceStage?)ComplianceStage.Government, ComplianceWorkflow.FirstStage(false, false, true));
        Check.Equal("FirstStage none ticked is null", (ComplianceStage?)null, ComplianceWorkflow.FirstStage(false, false, false));

        Check.Equal("NextStage State skips Central", (ComplianceStage?)ComplianceStage.Government, ComplianceWorkflow.NextStage(ComplianceStage.State, true, false, true));
        Check.Equal("NextStage after Government is null", (ComplianceStage?)null, ComplianceWorkflow.NextStage(ComplianceStage.Government, true, true, true));
        Check.Equal("NextStage Central without Government is null", (ComplianceStage?)null, ComplianceWorkflow.NextStage(ComplianceStage.Central, true, true, false));

        Check.That("IsLastStage Central when Government not ticked", ComplianceWorkflow.IsLastStage(ComplianceStage.Central, true, true, false));
        Check.That("IsLastStage State is not last", !ComplianceWorkflow.IsLastStage(ComplianceStage.State, true, true, false));
        Check.Equal("ApproveLabel last stage", "Approve & Complete", ComplianceWorkflow.ApproveLabel(ComplianceStage.Central, true, true, false));
        Check.Equal("ApproveLabel earlier stage", "Approve", ComplianceWorkflow.ApproveLabel(ComplianceStage.State, true, true, false));
    }

    private static void StatusMapping()
    {
        Check.Equal("StatusFor null is Approved", ComplianceStatus.Approved, ComplianceWorkflow.StatusFor(null));
        Check.Equal("StatusFor Central", ComplianceStatus.PendingCentral, ComplianceWorkflow.StatusFor(ComplianceStage.Central));
        Check.Equal("StageOf PendingGovernment", (ComplianceStage?)ComplianceStage.Government, ComplianceWorkflow.StageOf(ComplianceStatus.PendingGovernment));
        Check.Equal("StageOf Approved is null", (ComplianceStage?)null, ComplianceWorkflow.StageOf(ComplianceStatus.Approved));
        Check.Equal("StageOf Draft is null", (ComplianceStage?)null, ComplianceWorkflow.StageOf(ComplianceStatus.Draft));
        Check.Equal("StageOf Rejected is null", (ComplianceStage?)null, ComplianceWorkflow.StageOf(ComplianceStatus.Rejected));
    }

    private static void IndiaDate()
    {
        var utc = new DateTime(2026, 12, 10, 19, 0, 0, DateTimeKind.Utc);
        Check.Equal("IndiaToday rolls past midnight IST", new DateOnly(2026, 12, 11), ComplianceWorkflow.IndiaToday(utc));
    }

    private static ComplianceValidity V(ComplianceStatus s, bool current, DateTime? expiry, int? reminder) =>
        ComplianceWorkflow.ValidityOf(s, current, expiry, reminder, Today);

    private static void Validity()
    {
        var a = ComplianceStatus.Approved;
        Check.Equal("expiry yesterday is Expired", ComplianceValidity.Expired, V(a, true, new DateTime(2026, 12, 10), 30));
        Check.Equal("expiry today is ExpiringSoon", ComplianceValidity.ExpiringSoon, V(a, true, new DateTime(2026, 12, 11), 30));
        Check.Equal("expiry today without reminder is ExpiringSoon", ComplianceValidity.ExpiringSoon, V(a, true, new DateTime(2026, 12, 11), null));
        Check.Equal("expiry today+30 with reminder 30 is ExpiringSoon", ComplianceValidity.ExpiringSoon, V(a, true, new DateTime(2027, 1, 10), 30));
        Check.Equal("expiry today+31 with reminder 30 is Valid", ComplianceValidity.Valid, V(a, true, new DateTime(2027, 1, 11), 30));
        Check.Equal("no expiry is NotApplicable", ComplianceValidity.NotApplicable, V(a, true, null, 30));
        Check.Equal("future expiry without reminder is Valid", ComplianceValidity.Valid, V(a, true, new DateTime(2027, 6, 1), null));
        Check.Equal("expiry time-of-day is ignored", ComplianceValidity.ExpiringSoon, V(a, true, new DateTime(2026, 12, 11, 23, 59, 0), 0));
        Check.Equal("PendingState is NotApplicable", ComplianceValidity.NotApplicable, V(ComplianceStatus.PendingState, true, new DateTime(2026, 12, 10), 30));
        Check.Equal("non-current version is NotApplicable", ComplianceValidity.NotApplicable, V(a, false, new DateTime(2026, 12, 10), 30));

        Check.Equal("DaysLeft future", (int?)30, ComplianceWorkflow.DaysLeft(new DateTime(2027, 1, 10), Today));
        Check.Equal("DaysLeft past is negative", (int?)(-1), ComplianceWorkflow.DaysLeft(new DateTime(2026, 12, 10), Today));
        Check.Equal("DaysLeft null", (int?)null, ComplianceWorkflow.DaysLeft(null, Today));
    }

    private static void Renewal()
    {
        Check.That("CanRenew Approved current no open renewal", ComplianceWorkflow.CanRenew(ComplianceStatus.Approved, true, false));
        Check.That("CanRenew false when renewal open", !ComplianceWorkflow.CanRenew(ComplianceStatus.Approved, true, true));
        Check.That("CanRenew false when not current", !ComplianceWorkflow.CanRenew(ComplianceStatus.Approved, false, false));
        Check.That("CanRenew false when Rejected", !ComplianceWorkflow.CanRenew(ComplianceStatus.Rejected, true, false));

        Check.That("CanEdit Draft", ComplianceWorkflow.CanEdit(ComplianceStatus.Draft));
        Check.That("CanEdit Rejected", ComplianceWorkflow.CanEdit(ComplianceStatus.Rejected));
        Check.That("CanEdit not Approved", !ComplianceWorkflow.CanEdit(ComplianceStatus.Approved));
        Check.That("CanEdit not Pending", !ComplianceWorkflow.CanEdit(ComplianceStatus.PendingCentral));
    }

    private static void StageAuthorisation()
    {
        Check.That("designation matches Central", ComplianceWorkflow.CanActOnStage(ComplianceStage.Central, 7, false, 5, 7, 9));
        Check.That("designation does not match State", !ComplianceWorkflow.CanActOnStage(ComplianceStage.State, 7, false, 5, 7, 9));
        Check.That("admin acts on State", ComplianceWorkflow.CanActOnStage(ComplianceStage.State, null, true, 5, 7, 9));
        Check.That("admin acts when stage designation unset", ComplianceWorkflow.CanActOnStage(ComplianceStage.Government, null, true, null, null, null));
        Check.That("unset stage designation and not admin is refused", !ComplianceWorkflow.CanActOnStage(ComplianceStage.Government, 7, false, 5, 7, null));
        Check.That("null caller and null stage designation is refused", !ComplianceWorkflow.CanActOnStage(ComplianceStage.State, null, false, null, 7, 9));
    }

    private static void StateScope()
    {
        Check.That("empty limit is all states", ComplianceWorkflow.StateInScope(3, Array.Empty<int>()));
        Check.That("state inside limit", ComplianceWorkflow.StateInScope(3, new[] { 3, 4 }));
        Check.That("state outside limit", !ComplianceWorkflow.StateInScope(5, new[] { 3, 4 }));
        Check.That("certificate without state is visible", ComplianceWorkflow.StateInScope(null, new[] { 3, 4 }));
    }

    private static void RequiredFields()
    {
        var fields = new List<(ComplianceFieldKey Key, bool Visible, bool Required)>
        {
            (ComplianceFieldKey.State, true, true),
            (ComplianceFieldKey.DateOfExpiry, true, true),
            (ComplianceFieldKey.Remarks, true, false),
            (ComplianceFieldKey.Specialty, false, true),
        };
        var missing = ComplianceWorkflow.MissingRequiredFields(fields, k => k == ComplianceFieldKey.State);

        Check.Equal("only visible+required+empty is listed", 1, missing.Count);
        Check.That("DateOfExpiry is listed", missing.Contains("DateOfExpiry"));
        Check.That("hidden required field is not listed", !missing.Contains("Specialty"));
        Check.That("optional empty field is not listed", !missing.Contains("Remarks"));
        Check.Equal("nothing missing when all filled", 0, ComplianceWorkflow.MissingRequiredFields(fields, _ => true).Count);
    }

    private static void Recipients()
    {
        var approvers = new[] { "ap1", "ap2", "w1" };
        var watchers = new[] { "w1", "w2" };
        var N = ComplianceNotificationType.ApprovalNeeded;

        var needed = ComplianceWorkflow.Recipients(N, "creator", approvers, watchers, "creator");
        Check.That("ApprovalNeeded goes to stage approvers and watchers", needed.OrderBy(x => x).SequenceEqual(new[] { "ap1", "ap2", "w1", "w2" }));
        Check.That("ApprovalNeeded does not go to the creator", !needed.Contains("creator"));
        Check.Equal("duplicates collapse (w1 is approver and watcher)", 1, needed.Count(x => x == "w1"));

        var excluded = ComplianceWorkflow.Recipients(N, "creator", approvers, watchers, "ap1");
        Check.That("the actor is never notified", !excluded.Contains("ap1") && excluded.Count == 3);
        Check.That("a null actor excludes nobody", ComplianceWorkflow.Recipients(N, "c", new[] { "a" }, Array.Empty<string>(), null).Count == 1);

        var rejected = ComplianceWorkflow.Recipients(ComplianceNotificationType.Rejected, "creator", approvers, watchers, "ap1");
        Check.That("Rejected goes to creator and watchers only", rejected.OrderBy(x => x).SequenceEqual(new[] { "creator", "w1", "w2" }));

        foreach (var t in new[] { ComplianceNotificationType.StageApproved, ComplianceNotificationType.Completed,
                                  ComplianceNotificationType.ExpiringSoon, ComplianceNotificationType.Expired })
        {
            var r = ComplianceWorkflow.Recipients(t, "creator", approvers, watchers, null);
            Check.That($"{t} goes to creator and watchers only", r.OrderBy(x => x).SequenceEqual(new[] { "creator", "w1", "w2" }));
        }

        var self = ComplianceWorkflow.Recipients(ComplianceNotificationType.Completed, "creator", approvers, watchers, "creator");
        Check.That("creator acting is not notified of own completion", !self.Contains("creator") && self.Count == 2);
        Check.That("blank ids are dropped", ComplianceWorkflow.Recipients(ComplianceNotificationType.Rejected, "creator", approvers, new[] { "", "w2" }, null)
            .OrderBy(x => x).SequenceEqual(new[] { "creator", "w2" }));
    }

    private static void PermissionMembers()
    {
        var expected = new[]
        {
            PagePermission.ComplianceDashboard, PagePermission.ComplianceDocumentTypes, PagePermission.ComplianceConfiguration,
            PagePermission.ComplianceCertificates, PagePermission.ComplianceApprovals, PagePermission.ComplianceReports
        };
        // Existence and distinct values only: later modules may append their own members after these.
        var all = Enum.GetValues<PagePermission>();
        Check.That("all six Compliance members are defined", expected.All(m => Enum.IsDefined(m) && all.Contains(m)));
        Check.That("Compliance members have distinct values", expected.Select(m => (int)m).Distinct().Count() == expected.Length);
        Check.That("Compliance members are consecutive, in order",
            expected.Select((m, i) => (int)m == (int)PagePermission.ComplianceDashboard + i).All(x => x));
        Check.That("PlantDetection precedes Compliance members", (int)PagePermission.PlantDetection + 1 == (int)PagePermission.ComplianceDashboard);
    }
}
