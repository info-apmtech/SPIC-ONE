using SPIC.Core.Entities;

namespace SpicAPI.Services.Compliance;

/// <summary>
/// Told about every Compliance state change after it is saved. Callers swallow and log any exception, so a
/// notifier can never fail the user's action. The registered implementation is ComplianceNotifier (in-app + email).
/// </summary>
public interface IComplianceNotifier
{
    Task OnEventAsync(ComplianceCertificate cert, ComplianceNotificationType type, ComplianceStage? stage, string actorName, string? actorUserId = null);
}
