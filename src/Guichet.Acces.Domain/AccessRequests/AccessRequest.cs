namespace Guichet.Acces.Domain.AccessRequests;

public enum RequestKind
{
    Group,
    Role,
    Package
}

public enum RequestRisk
{
    Low,
    Medium,
    High
}

public enum RequestStatus
{
    Pending,
    Approved,
    Refused
}

public enum ProvisioningState
{
    NotApplicable,
    Pending,
    Applied,
    Failed,
    Drift
}

public sealed record TimelineEntry(DateTimeOffset At, string Label);

public sealed record AccessRequest
{
    public required string Id { get; init; }
    public required RequestKind Kind { get; init; }
    public required string Title { get; init; }
    public required string Scope { get; init; }
    public required string RequesterName { get; init; }
    public required string RequesterInitials { get; init; }
    public required string RequesterRole { get; init; }
    public required string RequesterEmail { get; init; }
    public required string TypeLabel { get; init; }
    public required string Duration { get; init; }
    public required DateTimeOffset DueAt { get; init; }
    public required RequestRisk Risk { get; init; }
    public required string Justification { get; init; }
    public required DateTimeOffset SubmittedAt { get; init; }
    public IReadOnlyList<string> Checks { get; init; } = [];
    public IReadOnlyList<TimelineEntry> Timeline { get; init; } = [];
    public RequestStatus Status { get; init; } = RequestStatus.Pending;
    public string? DecisionReason { get; init; }
    public string? DecidedBy { get; init; }
    public DateTimeOffset? DecidedAt { get; init; }
    public ProvisioningState ProvisioningState { get; init; } = ProvisioningState.NotApplicable;
    public int ProvisioningAttempts { get; init; }
    public DateTimeOffset? ProvisionedAt { get; init; }
    public string? ProvisioningError { get; init; }
    public DateTimeOffset? ProvisioningUpdatedAt { get; init; }
    public IReadOnlyList<ApprovalStep> ApprovalSteps { get; init; } = [];
    public int CurrentStepIndex { get; init; }
    public IReadOnlyList<SodViolation> SodWarnings { get; init; } = [];
    public string? TicketNumber { get; init; }

    public bool IsPending => Status == RequestStatus.Pending;

    public bool IsMultiLevel => ApprovalSteps.Count > 1;

    public ApprovalStep? CurrentStep =>
        ApprovalSteps.Count > 0 && CurrentStepIndex >= 0 && CurrentStepIndex < ApprovalSteps.Count
            ? ApprovalSteps[CurrentStepIndex]
            : null;

    public bool RequiresProvisioning => Kind == RequestKind.Group
        && Status == RequestStatus.Approved
        && ProvisioningState is ProvisioningState.NotApplicable
            or ProvisioningState.Pending
            or ProvisioningState.Failed;

    public bool IsOverdue(DateTimeOffset now) => IsPending && DueAt < now;

    public DecideResult Approve(
        string approverEmail,
        string? comment,
        DateTimeOffset now,
        bool allowSameApproverAcrossSteps = false) =>
        Decide(RequestStatus.Approved, approverEmail, comment, now, allowSameApproverAcrossSteps);

    public DecideResult Refuse(string approverEmail, string reason, DateTimeOffset now) =>
        Decide(RequestStatus.Refused, approverEmail, reason, now, allowSameApproverAcrossSteps: true);

    public EscalationResult EscalateCurrentStep(DateTimeOffset now, string? fallbackEscalationEmail = null)
    {
        if (!IsPending || CurrentStep is not { } step)
        {
            return new EscalationResult(false, this, null, null);
        }

        if (step.Status != ApprovalStepStatus.Pending || step.EscalatedAt is not null || step.DueAt > now)
        {
            return new EscalationResult(false, this, null, step.Name);
        }

        var target = !string.IsNullOrWhiteSpace(step.EscalationEmail)
            ? step.EscalationEmail.Trim()
            : fallbackEscalationEmail?.Trim();

        if (string.IsNullOrWhiteSpace(target))
        {
            return new EscalationResult(false, this, null, step.Name);
        }

        var updatedSteps = ApprovalSteps.ToList();
        updatedSteps[CurrentStepIndex] = step with
        {
            AssignedApproverEmail = target,
            EscalatedAt = now
        };

        var updated = this with
        {
            ApprovalSteps = updatedSteps,
            Timeline =
            [
                .. Timeline,
                new TimelineEntry(now, $"Palier {step.Order} ({step.Name}) escaladé vers {target}")
            ]
        };

        return new EscalationResult(true, updated, target, step.Name);
    }

    private DecideResult Decide(
        RequestStatus status,
        string approverEmail,
        string? reason,
        DateTimeOffset now,
        bool allowSameApproverAcrossSteps)
    {
        if (!IsPending)
        {
            return DecideResult.Failure("Ce dossier a déjà été traité.");
        }

        if (string.IsNullOrWhiteSpace(approverEmail))
        {
            return DecideResult.Failure("L'approbateur est requis.");
        }

        var approver = approverEmail.Trim();

        if (AreSameIdentity(RequesterEmail, approver))
        {
            return DecideResult.Failure("Le demandeur ne peut pas approuver sa propre demande.");
        }

        if (status == RequestStatus.Refused && string.IsNullOrWhiteSpace(reason))
        {
            return DecideResult.Failure("Un motif est requis pour refuser une demande.");
        }

        var normalizedReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();

        if (IsMultiLevel && CurrentStep is { } activeStep)
        {
            if (status == RequestStatus.Approved
                && !allowSameApproverAcrossSteps
                && ApprovalSteps.Any(step =>
                    step.Status == ApprovalStepStatus.Approved
                    && AreSameIdentity(step.DecidedBy, approver)))
            {
                return DecideResult.Failure(
                    "Un même approbateur ne peut pas valider plusieurs paliers d'une même demande.");
            }

            var updatedSteps = ApprovalSteps.ToList();
            updatedSteps[CurrentStepIndex] = activeStep with
            {
                Status = status == RequestStatus.Approved
                    ? ApprovalStepStatus.Approved
                    : ApprovalStepStatus.Refused,
                DecidedBy = approver,
                DecidedAt = now,
                Comment = normalizedReason
            };

            if (status == RequestStatus.Approved && CurrentStepIndex < ApprovalSteps.Count - 1)
            {
                var nextIndex = CurrentStepIndex + 1;
                var nextStep = updatedSteps[nextIndex];
                var stepLabel = $"Palier {activeStep.Order}/{ApprovalSteps.Count} ({activeStep.Name}) approuvé par {approver}";
                var advanced = this with
                {
                    ApprovalSteps = updatedSteps,
                    CurrentStepIndex = nextIndex,
                    DueAt = nextStep.DueAt,
                    Timeline =
                    [
                        .. Timeline,
                        new TimelineEntry(now, stepLabel),
                        new TimelineEntry(now, $"En attente du palier {nextStep.Order}/{ApprovalSteps.Count} ({nextStep.Name})")
                    ]
                };

                return DecideResult.Success(advanced);
            }

            var finalLabel = status == RequestStatus.Approved
                ? $"Palier {activeStep.Order}/{ApprovalSteps.Count} ({activeStep.Name}) approuvé par {approver}"
                : $"Palier {activeStep.Order}/{ApprovalSteps.Count} ({activeStep.Name}) refusé par {approver}";

            var completedMulti = this with
            {
                ApprovalSteps = updatedSteps,
                Status = status,
                DecisionReason = normalizedReason,
                DecidedBy = approver,
                DecidedAt = now,
                ProvisioningState = status == RequestStatus.Approved && Kind == RequestKind.Group
                    ? ProvisioningState.Pending
                    : ProvisioningState.NotApplicable,
                ProvisioningAttempts = 0,
                ProvisionedAt = null,
                ProvisioningError = null,
                ProvisioningUpdatedAt = now,
                Timeline = [.. Timeline, new TimelineEntry(now, finalLabel)]
            };

            return DecideResult.Success(completedMulti);
        }

        var label = status == RequestStatus.Approved ? "Approuvé" : "Refusé";

        var updated = this with
        {
            Status = status,
            DecisionReason = normalizedReason,
            DecidedBy = approver,
            DecidedAt = now,
            ProvisioningState = status == RequestStatus.Approved && Kind == RequestKind.Group
                ? ProvisioningState.Pending
                : ProvisioningState.NotApplicable,
            ProvisioningAttempts = 0,
            ProvisionedAt = null,
            ProvisioningError = null,
            ProvisioningUpdatedAt = now,
            Timeline = [.. Timeline, new TimelineEntry(now, $"{label} par {approver}")]
        };

        return DecideResult.Success(updated);
    }

    public static bool AreSameIdentity(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        var normLeft = NormalizeIdentity(left);
        var normRight = NormalizeIdentity(right);
        if (normLeft.Equals(normRight, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var leftHasAt = normLeft.Contains('@', StringComparison.Ordinal);
        var rightHasAt = normRight.Contains('@', StringComparison.Ordinal);
        if (leftHasAt && rightHasAt)
        {
            return false;
        }

        return LocalPart(normLeft).Equals(LocalPart(normRight), StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeIdentity(string identity)
    {
        var value = identity.Trim();
        var separator = value.LastIndexOf('\\');
        if (separator >= 0)
        {
            value = value[(separator + 1)..];
        }

        if (value.Contains('=', StringComparison.Ordinal) && value.Contains(',', StringComparison.Ordinal))
        {
            var first = value.Split(',')[0].Trim();
            value = first.StartsWith("CN=", StringComparison.OrdinalIgnoreCase) ? first[3..].Trim() : first;
        }

        return value;
    }

    private static string LocalPart(string identity)
    {
        var at = identity.IndexOf('@');
        return at > 0 ? identity[..at] : identity;
    }
}

public sealed record DecideResult(bool Succeeded, AccessRequest? Request, string? Error)
{
    public static DecideResult Success(AccessRequest request) => new(true, request, null);

    public static DecideResult Failure(string error) => new(false, null, error);
}
