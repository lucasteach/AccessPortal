using Guichet.Acces.Application.Auditing;
using Guichet.Acces.Application.Governance;
using Guichet.Acces.Application.Itsm;
using Guichet.Acces.Application.Localization;
using Guichet.Acces.Application.Notifications;
using Guichet.Acces.Application.Security;
using Guichet.Acces.Domain.AccessRequests;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Application.Approvals;

public sealed class ApprovalService(
    IAccessRequestRepository repository,
    IAccessProvisioningService provisioning,
    TimeProvider clock,
    ICurrentUserAccessor currentUserAccessor,
    IAccessRequestNotifier notifications,
    ISodEvaluator? sodEvaluator = null,
    IOptions<ApprovalWorkflowOptions>? workflowOptions = null,
    ItsmAuditBridge? itsmBridge = null,
    IAuditLog? audit = null,
    IPortalLanguageProvider? languageProvider = null)
{
    private readonly ApprovalWorkflowOptions _workflowOptions = workflowOptions?.Value ?? new ApprovalWorkflowOptions();

    private string CurrentLanguage => languageProvider?.CurrentLanguage ?? GuichetLocalizer.DefaultLanguage;

    public event Action? Changed;

    public async Task<IReadOnlyList<AccessRequest>> GetVisibleAsync(CancellationToken cancellationToken = default)
    {
        var user = await currentUserAccessor.GetAsync(cancellationToken);
        if (user is null)
        {
            return [];
        }

        var requests = await repository.ListAsync(cancellationToken);
        return requests.Where(user.CanView).ToArray();
    }

    public Task<DecideResult> ApproveAsync(
        string id,
        string? comment,
        CancellationToken cancellationToken = default) =>
        DecideAsync(id, comment, approve: true, cancellationToken);

    public Task<DecideResult> RefuseAsync(
        string id,
        string reason,
        CancellationToken cancellationToken = default) =>
        DecideAsync(id, reason, approve: false, cancellationToken);

    public async Task<QueueStats> GetStatsAsync(CancellationToken cancellationToken = default)
    {
        var user = await currentUserAccessor.GetAsync(cancellationToken);
        if (user is null)
        {
            return new QueueStats(0, 0, 0, 0, null);
        }

        var requests = (await repository.ListAsync(cancellationToken))
            .Where(user.CanView)
            .ToArray();
        var now = clock.GetUtcNow();
        var weekStart = now.AddDays(-7);
        var pending = requests.Where(request => request.IsPending).ToArray();
        var ages = pending
            .Select(request => now - request.SubmittedAt)
            .OrderBy(age => age)
            .ToArray();

        TimeSpan? medianAge = ages.Length == 0 ? null : ages[ages.Length / 2];
        var decidedThisWeek = requests.Count(request =>
            request.Status != RequestStatus.Pending
            && request.DecidedAt is { } decidedAt
            && decidedAt >= weekStart);

        return new QueueStats(
            pending.Length,
            pending.Count(request => request.IsOverdue(now)),
            decidedThisWeek,
            PermanentRoles: 0,
            medianAge);
    }

    private async Task<DecideResult> DecideAsync(
        string id,
        string? reason,
        bool approve,
        CancellationToken cancellationToken)
    {
        var user = await currentUserAccessor.GetAsync(cancellationToken);
        if (user is null)
        {
            return DecideResult.Failure("Authentification requise.");
        }

        var request = await repository.FindAsync(id, cancellationToken);
        if (request is null)
        {
            return DecideResult.Failure("Dossier introuvable.");
        }

        var denial = DecisionDenial(user, request);
        if (denial is not null)
        {
            return DecideResult.Failure(denial);
        }

        if (AccessRequest.AreSameIdentity(request.RequesterEmail, user.Email))
        {
            return DecideResult.Failure("Le demandeur ne peut pas approuver sa propre demande.");
        }

        if (approve
            && request.IsMultiLevel
            && !_workflowOptions.AllowSameApproverAcrossSteps
            && request.ApprovalSteps.Any(step =>
                step.Status == ApprovalStepStatus.Approved
                && AccessRequest.AreSameIdentity(step.DecidedBy, user.Email)))
        {
            return DecideResult.Failure(
                "Un même approbateur ne peut pas valider plusieurs paliers d'une même demande.");
        }

        var stepDenial = StepDecisionDenial(user, request);
        if (stepDenial is not null)
        {
            return DecideResult.Failure(stepDenial);
        }

        if (approve && sodEvaluator is not null)
        {
            var sodResult = await sodEvaluator.EvaluateAsync(
                user.Email,
                request.RequesterEmail,
                request.Scope,
                excludeRequestId: request.Id,
                cancellationToken: cancellationToken);
            if (sodResult.HasBlockingViolations)
            {
                var summary = string.Join("; ", sodResult.BlockingViolations.Select(v =>
                    $"{v.RuleName} (conflit avec {v.ConflictingScope})"));
                return DecideResult.Failure(
                    GuichetLocalizer.Get("sod.blocked", CurrentLanguage, summary));
            }
        }

        var now = clock.GetUtcNow();
        var result = approve
            ? request.Approve(user.Email, reason, now, _workflowOptions.AllowSameApproverAcrossSteps)
            : request.Refuse(user.Email, reason ?? string.Empty, now);

        if (!result.Succeeded || result.Request is null)
        {
            return result;
        }

        await repository.SaveAsync(result.Request, cancellationToken);

        if (audit is not null)
        {
            var (auditAction, afterState, auditResult) = approve
                ? result.Request.Status == RequestStatus.Approved
                    ? ("Approbation de demande", "approuvée", "succès")
                    : ("Approbation de palier", "en attente", "succès")
                : ("Refus de demande", "refusée", "refus");

            var auditReason = string.IsNullOrWhiteSpace(reason)
                ? $"Demande {result.Request.Id} décidée sans commentaire."
                : reason.Trim();

            var stepNumber = result.Request.Status == RequestStatus.Pending
                ? result.Request.CurrentStepIndex
                : result.Request.CurrentStepIndex + 1;
            var auditDetail = result.Request.IsMultiLevel
                ? $"Demande {result.Request.Id} · palier {stepNumber}/{result.Request.ApprovalSteps.Count}."
                : $"Demande {result.Request.Id}.";

            await audit.AppendAsync(
                new AuditDraft(
                    user.Email,
                    auditAction,
                    result.Request.Scope,
                    null,
                    result.Request.RequesterEmail,
                    null,
                    "en attente",
                    afterState,
                    auditReason,
                    auditResult,
                    auditDetail),
                cancellationToken);
        }

        if (result.Request.Status != RequestStatus.Pending)
        {
            await notifications.NotifyDecisionAsync(result.Request, cancellationToken);
        }

        if (itsmBridge is not null && !string.IsNullOrWhiteSpace(result.Request.TicketNumber))
        {
            var milestone = result.Request.Status switch
            {
                RequestStatus.Approved => "Approbation finale",
                RequestStatus.Refused => "Refus",
                _ => "Approbation de palier"
            };
            await itsmBridge.TryPublishAsync(
                result.Request.TicketNumber,
                milestone,
                $"Demande {result.Request.Id} pour « {result.Request.Scope} » décidée par {user.Email} ({result.Request.Status}).",
                cancellationToken);
        }

        if (approve
            && result.Request.Status == RequestStatus.Approved
            && result.Request.Kind == RequestKind.Group)
        {
            var provResult = await provisioning.ProvisionAsync(result.Request.Id, cancellationToken);
            if (itsmBridge is not null && !string.IsNullOrWhiteSpace(result.Request.TicketNumber))
            {
                await itsmBridge.TryPublishAsync(
                    result.Request.TicketNumber,
                    provResult.Succeeded ? "Provisionnement AD réussi" : "Échec de provisionnement AD",
                    $"Demande {result.Request.Id} pour « {result.Request.Scope} » : {provResult.Message}",
                    cancellationToken);
            }
        }

        Changed?.Invoke();
        return result;
    }

    private static string? DecisionDenial(CurrentUserContext user, AccessRequest request)
    {
        if (!user.HasRole(AppRoles.Approver) && !user.HasRole(AppRoles.Owner))
        {
            return "Votre rôle ne permet pas de décider.";
        }

        if (request.Kind == RequestKind.Group && !user.ManagedGroups.Contains(request.Scope))
        {
            return "Ce groupe est hors de votre périmètre.";
        }

        if (request.Kind != RequestKind.Group && !user.HasRole(AppRoles.Approver))
        {
            return "Seul un approbateur peut décider ce type de demande.";
        }

        return null;
    }

    private static string? StepDecisionDenial(CurrentUserContext user, AccessRequest request)
    {
        if (!request.IsMultiLevel || request.CurrentStep is not { } step)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(step.AssignedApproverEmail))
        {
            var matchesAssigned = AccessRequest.AreSameIdentity(step.AssignedApproverEmail, user.Email)
                || AccessRequest.AreSameIdentity(step.AssignedApproverEmail, user.AccountName);
            if (!matchesAssigned)
            {
                return $"Le palier {step.Order} ({step.Name}) est assigné à « {step.AssignedApproverEmail} ».";
            }
        }

        if (!string.IsNullOrWhiteSpace(step.RequiredRole) && !user.HasRole(step.RequiredRole))
        {
            return $"Le palier {step.Order} ({step.Name}) requiert le rôle « {AppRoles.Label(step.RequiredRole)} ».";
        }

        return null;
    }
}
