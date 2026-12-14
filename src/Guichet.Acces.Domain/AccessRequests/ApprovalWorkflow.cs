namespace Guichet.Acces.Domain.AccessRequests;

public enum ApprovalStepStatus
{
    Pending,
    Approved,
    Refused,
    Escalated
}

public sealed record ApprovalStep(
    int Order,
    string Name,
    string RequiredRole,
    string? AssignedApproverEmail,
    string? EscalationEmail,
    DateTimeOffset DueAt,
    ApprovalStepStatus Status = ApprovalStepStatus.Pending,
    string? DecidedBy = null,
    DateTimeOffset? DecidedAt = null,
    string? Comment = null,
    DateTimeOffset? EscalatedAt = null);

public sealed record EscalationResult(
    bool Escalated,
    AccessRequest Request,
    string? EscalatedTo,
    string? StepName);
