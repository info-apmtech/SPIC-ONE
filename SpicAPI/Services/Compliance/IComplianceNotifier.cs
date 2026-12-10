using SPIC.Core.Entities;

namespace SpicAPI.Services.Compliance;

/// <summary>
/// Told about every Compliance state change after it is saved. Callers swallow and log any exception, so a
/// notifier can never fail the user's action. Task 5 replaces the no-op registration with in-app + email.
/// </summary>
public interface IComplianceNotifier
{
    Task OnEventAsync(ComplianceCertificate cert, ComplianceNotificationType type, ComplianceStage? stage, string actorName, string? actorUserId = null);
}

public sealed class NoopComplianceNotifier : IComplianceNotifier
{
    public Task OnEventAsync(ComplianceCertificate cert, ComplianceNotificationType type, ComplianceStage? stage, string actorName, string? actorUserId = null) =>
        Task.CompletedTask;
}
