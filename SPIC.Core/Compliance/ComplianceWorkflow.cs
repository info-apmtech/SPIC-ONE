using SPIC.Core.Entities;

namespace SPIC.Core.Compliance;

/// <summary>
/// Pure Compliance workflow rules: stage routing, derived validity and authorisation checks.
/// No database or clock access, so the API and the UI can share them and the harness can pin them.
/// </summary>
public static class ComplianceWorkflow
{
    private static readonly ComplianceStage[] Order =
        { ComplianceStage.State, ComplianceStage.Central, ComplianceStage.Government };

    private static bool Required(ComplianceStage stage, bool reqState, bool reqCentral, bool reqGovernment) => stage switch
    {
        ComplianceStage.State => reqState,
        ComplianceStage.Central => reqCentral,
        _ => reqGovernment
    };

    /// <summary>First ticked stage, or null when no stage is required (approved on submit).</summary>
    public static ComplianceStage? FirstStage(bool reqState, bool reqCentral, bool reqGovernment)
    {
        foreach (var s in Order)
            if (Required(s, reqState, reqCentral, reqGovernment)) return s;
        return null;
    }

    /// <summary>Next ticked stage after <paramref name="current"/>, or null when it was the last one.</summary>
    public static ComplianceStage? NextStage(ComplianceStage current, bool reqState, bool reqCentral, bool reqGovernment)
    {
        foreach (var s in Order)
            if (s > current && Required(s, reqState, reqCentral, reqGovernment)) return s;
        return null;
    }

    public static bool IsLastStage(ComplianceStage current, bool reqState, bool reqCentral, bool reqGovernment) =>
        NextStage(current, reqState, reqCentral, reqGovernment) is null;

    public static string ApproveLabel(ComplianceStage current, bool reqState, bool reqCentral, bool reqGovernment) =>
        IsLastStage(current, reqState, reqCentral, reqGovernment) ? "Approve & Complete" : "Approve";

    /// <summary>Status while waiting at <paramref name="pendingStage"/>; null means fully approved.</summary>
    public static ComplianceStatus StatusFor(ComplianceStage? pendingStage) => pendingStage switch
    {
        ComplianceStage.State => ComplianceStatus.PendingState,
        ComplianceStage.Central => ComplianceStatus.PendingCentral,
        ComplianceStage.Government => ComplianceStatus.PendingGovernment,
        _ => ComplianceStatus.Approved
    };

    /// <summary>The stage a pending status is waiting at; null for every other status.</summary>
    public static ComplianceStage? StageOf(ComplianceStatus status) => status switch
    {
        ComplianceStatus.PendingState => ComplianceStage.State,
        ComplianceStatus.PendingCentral => ComplianceStage.Central,
        ComplianceStatus.PendingGovernment => ComplianceStage.Government,
        _ => null
    };

    /// <summary>The India (UTC+5:30) calendar date for a UTC instant.</summary>
    public static DateOnly IndiaToday(DateTime utcNow) =>
        DateOnly.FromDateTime(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc).AddHours(5).AddMinutes(30));

    /// <summary>Whole days from <paramref name="today"/> to the expiry date (negative once expired).</summary>
    public static int? DaysLeft(DateTime? expiry, DateOnly today) =>
        expiry is null ? null : DateOnly.FromDateTime(expiry.Value).DayNumber - today.DayNumber;

    /// <summary>Derived validity; only a current, approved version with an expiry date has one.</summary>
    public static ComplianceValidity ValidityOf(ComplianceStatus status, bool isCurrent, DateTime? expiry, int? reminderDays, DateOnly today)
    {
        if (status != ComplianceStatus.Approved || !isCurrent) return ComplianceValidity.NotApplicable;
        var days = DaysLeft(expiry, today);
        if (days is null) return ComplianceValidity.NotApplicable;
        if (days < 0) return ComplianceValidity.Expired;
        return days <= (reminderDays ?? 0) ? ComplianceValidity.ExpiringSoon : ComplianceValidity.Valid;
    }

    public static bool CanRenew(ComplianceStatus status, bool isCurrent, bool hasOpenRenewal) =>
        status == ComplianceStatus.Approved && isCurrent && !hasOpenRenewal;

    public static bool CanEdit(ComplianceStatus status) =>
        status is ComplianceStatus.Draft or ComplianceStatus.Rejected;

    /// <summary>Admins always act; otherwise the caller's designation must equal the stage's configured one.</summary>
    public static bool CanActOnStage(ComplianceStage stage, int? callerDesignationId, bool isAdmin,
        int? stateDesig, int? centralDesig, int? governmentDesig)
    {
        if (isAdmin) return true;
        var required = stage switch
        {
            ComplianceStage.State => stateDesig,
            ComplianceStage.Central => centralDesig,
            _ => governmentDesig
        };
        return required is not null && callerDesignationId == required;
    }

    /// <summary>An empty limit means every state; a certificate without a state is visible to all.</summary>
    public static bool StateInScope(int? certificateStateId, IReadOnlyCollection<int> limitStates) =>
        limitStates.Count == 0 || certificateStateId is null || limitStates.Contains(certificateStateId.Value);

    /// <summary>Names of fields that are visible and required for the type but have no value.</summary>
    public static IReadOnlyList<string> MissingRequiredFields(
        IEnumerable<(ComplianceFieldKey Key, bool Visible, bool Required)> fields,
        Func<ComplianceFieldKey, bool> hasValue) =>
        fields.Where(f => f.Visible && f.Required && !hasValue(f.Key)).Select(f => f.Key.ToString()).ToList();

    /// <summary>
    /// Who is told about an event (no database access). Approval needed: approvers of the now-pending stage; every
    /// other event: the creator. Watchers are told of every event. De-duplicated, blank ids dropped, and the person
    /// who caused the event (<paramref name="actorUserId"/>) is never notified of their own action.
    /// </summary>
    public static IReadOnlyList<string> Recipients(ComplianceNotificationType type, string creatorUserId,
        IEnumerable<string> stageApprovers, IEnumerable<string> watchers, string? actorUserId)
    {
        var all = new List<string>();
        if (type == ComplianceNotificationType.ApprovalNeeded) all.AddRange(stageApprovers ?? Array.Empty<string>());
        else all.Add(creatorUserId);
        all.AddRange(watchers ?? Array.Empty<string>());
        return all.Where(id => !string.IsNullOrWhiteSpace(id) && id != actorUserId).Distinct().ToList();
    }
}
