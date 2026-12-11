using Guichet.Acces.Application.Directory;
using Guichet.Acces.Application.Governance;
using Guichet.Acces.Application.Itsm;
using Guichet.Acces.Application.Localization;
using Guichet.Acces.Application.Notifications;
using Guichet.Acces.Application.Security;
using Guichet.Acces.Domain.AccessRequests;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Application.Approvals;

public sealed class AccessRequestService(
    IAccessRequestRepository repository,
    IDirectoryGroupReader directory,
    ICurrentUserAccessor currentUserAccessor,
    IAccessRequestNotifier notifications,
    IOptions<ApprovalOptions> options,
    TimeProvider clock,
    ISodEvaluator? sodEvaluator = null,
    IOptions<SodOptions>? sodOptions = null,
    IOptions<ApprovalWorkflowOptions>? workflowOptions = null,
    IItsmConnector? itsmConnector = null,
    IOptions<ItsmOptions>? itsmOptions = null,
    ItsmAuditBridge? itsmBridge = null,
    IPortalLanguageProvider? languageProvider = null)
{
    private static readonly string[] Durations = ["30 jours", "90 jours", "Permanent"];

    private readonly ApprovalOptions _options = options.Value;
    private readonly SodOptions _sodOptions = sodOptions?.Value ?? new SodOptions();
    private readonly ApprovalWorkflowOptions _workflowOptions = workflowOptions?.Value ?? new ApprovalWorkflowOptions();
    private readonly ItsmOptions _itsmOptions = itsmOptions?.Value ?? new ItsmOptions();

    private string CurrentLanguage => languageProvider?.CurrentLanguage ?? GuichetLocalizer.DefaultLanguage;

    public async Task<SubmitResult> SubmitGroupAccessAsync(
        string groupName,
        string justification,
        string duration,
        RequestRisk risk,
        CancellationToken cancellationToken = default,
        string? ticketNumber = null)
    {
        var user = await currentUserAccessor.GetAsync(cancellationToken);
        if (user is null)
        {
            return SubmitResult.Failure("Authentification requise.");
        }

        if (!user.HasRole(AppRoles.Requester))
        {
            return SubmitResult.Failure("Votre rôle ne permet pas de soumettre une demande.");
        }

        var scope = groupName?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(scope))
        {
            return SubmitResult.Failure("Le groupe est requis.");
        }

        if (string.IsNullOrWhiteSpace(justification) || justification.Trim().Length < 15)
        {
            return SubmitResult.Failure("La justification doit contenir au moins 15 caractères.");
        }

        if (!Durations.Contains(duration, StringComparer.OrdinalIgnoreCase))
        {
            return SubmitResult.Failure("La durée demandée n'est pas valide.");
        }

        var group = await directory.ReadGroupAsync(scope, cancellationToken);
        if (group is null)
        {
            return SubmitResult.Failure("Ce groupe n'existe pas dans le répertoire géré.");
        }

        var existing = await repository.ListAsync(cancellationToken);
        if (existing.Any(request =>
                request.IsPending
                && request.RequesterEmail.Equals(user.Email, StringComparison.OrdinalIgnoreCase)
                && request.Scope.Equals(group.Group.Name, StringComparison.OrdinalIgnoreCase)))
        {
            return SubmitResult.Failure("Une demande est déjà en attente pour ce groupe.");
        }

        var now = clock.GetUtcNow();
        var id = NextId(existing, now);
        var owner = group.Group.OwnerName ?? "propriétaire à confirmer";

        var normalizedTicket = string.IsNullOrWhiteSpace(ticketNumber) ? null : ticketNumber.Trim();
        var requiresTicket = _itsmOptions.RequiresTicket(group.Group.Name, risk);
        if (requiresTicket && normalizedTicket is null)
        {
            return SubmitResult.Failure(
                GuichetLocalizer.Get("itsm.ticket.required", CurrentLanguage));
        }

        if (itsmConnector is { IsEnabled: true } && normalizedTicket is not null)
        {
            var validation = await itsmConnector.ValidateTicketAsync(
                normalizedTicket,
                user.Email,
                cancellationToken);
            if (!validation.IsValid)
            {
                return SubmitResult.Failure(
                    validation.Error ?? $"Le billet ITSM « {normalizedTicket} » n'est pas valide.");
            }
        }

        var sodResult = sodEvaluator is not null
            ? await sodEvaluator.EvaluateAsync(user.Email, user.Email, group.Group.Name, cancellationToken: cancellationToken)
            : SodEvaluationResult.Clean;

        if (sodResult.HasBlockingViolations)
        {
            var summary = string.Join("; ", sodResult.BlockingViolations.Select(v =>
                $"{v.RuleName} (conflit avec {v.ConflictingScope})"));

            if (itsmBridge is not null && normalizedTicket is not null)
            {
                await itsmBridge.TryPublishAsync(
                    normalizedTicket,
                    "Refus SoD",
                    $"Demande pour « {group.Group.Name} » ({user.Email}) bloquée par séparation des tâches : {summary}.",
                    cancellationToken);
            }

            return SubmitResult.Failure(
                GuichetLocalizer.Get("sod.blocked", CurrentLanguage, summary));
        }

        if (sodResult.HasViolations
            && justification.Trim().Length < _sodOptions.WarningMinimumJustificationLength)
        {
            return SubmitResult.Failure(
                GuichetLocalizer.Get("sod.warning.short", CurrentLanguage, _sodOptions.WarningMinimumJustificationLength));
        }

        var workflowSteps = _workflowOptions.BuildSteps(group.Group.Name, risk, now);
        var checks = new List<string>
        {
            $"Propriétaire du groupe : {owner}",
            "Compte actif et non expiré",
            sodResult.HasViolations
                ? $"Avertissement SoD : {string.Join(", ", sodResult.Warnings.Select(w => w.RuleName))}"
                : "Séparation des fonctions respectée"
        };

        if (normalizedTicket is not null)
        {
            checks.Add($"Billet ITSM validé : {normalizedTicket}");
        }

        var timeline = new List<TimelineEntry>
        {
            new(now, $"Soumis par {user.DisplayName}")
        };

        if (workflowSteps.Count > 1)
        {
            timeline.Add(new(now, $"En attente du palier 1/{workflowSteps.Count} ({workflowSteps[0].Name})"));
        }
        else
        {
            timeline.Add(new(now, "En attente de décision"));
        }

        var request = new AccessRequest
        {
            Id = id,
            Kind = RequestKind.Group,
            Title = "Accès au groupe",
            Scope = group.Group.Name,
            RequesterName = user.DisplayName,
            RequesterInitials = user.Initials,
            RequesterRole = user.Roles.Count == 0
                ? "Employé"
                : string.Join(", ", user.Roles.Select(AppRoles.Label)),
            RequesterEmail = user.Email,
            TypeLabel = $"Groupe AD · {UnitLabel(group.Group.OrganizationalUnit)}",
            Duration = duration,
            DueAt = workflowSteps.Count > 0 ? workflowSteps[0].DueAt : now.AddHours(_options.TargetHours),
            Risk = risk,
            Justification = justification.Trim(),
            SubmittedAt = now,
            Checks = checks,
            Timeline = timeline,
            ApprovalSteps = workflowSteps,
            CurrentStepIndex = 0,
            SodWarnings = sodResult.Warnings,
            TicketNumber = normalizedTicket
        };

        await repository.SaveAsync(request, cancellationToken);
        await notifications.NotifySubmittedAsync(request, cancellationToken);
        return SubmitResult.Success(request);
    }

    public async Task<IReadOnlyList<AccessRequest>> GetMineAsync(
        CancellationToken cancellationToken = default)
    {
        var user = await currentUserAccessor.GetAsync(cancellationToken);
        if (user is null)
        {
            return [];
        }

        var requests = await repository.ListAsync(cancellationToken);
        return requests
            .Where(request => request.RequesterEmail.Equals(user.Email, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(request => request.SubmittedAt)
            .ToArray();
    }

    private static string NextId(IReadOnlyList<AccessRequest> requests, DateTimeOffset now)
    {
        var prefix = $"D-{now.Year}-";
        var next = requests
            .Where(request => request.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(request => int.TryParse(request.Id[prefix.Length..], out var value) ? value : 0)
            .DefaultIfEmpty(0)
            .Max() + 1;

        return $"{prefix}{next:D4}";
    }

    private static string UnitLabel(string organizationalUnit)
    {
        var first = organizationalUnit.Split(',')[0];
        return first.StartsWith("OU=", StringComparison.OrdinalIgnoreCase) ? first[3..] : first;
    }
}

public sealed record SubmitResult(bool Succeeded, AccessRequest? Request, string? Error)
{
    public static SubmitResult Success(AccessRequest request) => new(true, request, null);

    public static SubmitResult Failure(string error) => new(false, null, error);
}
