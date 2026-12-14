using Guichet.Acces.Application.Auditing;
using Guichet.Acces.Application.Itsm;
using Guichet.Acces.Application.Security;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Application.Entra;

public sealed class EntraGovernanceService(
    IEntraGraphConnector connector,
    ISiemEmitter siem,
    IAuditLog audit,
    ICurrentUserAccessor currentUser,
    IOptions<EntraOptions> options,
    TimeProvider clock,
    IItsmConnector? itsmConnector = null,
    ItsmAuditBridge? itsmBridge = null)
{
    private readonly EntraOptions _options = options.Value;

    public bool IsEnabled => _options.IsEnabled;

    public EntraMode Mode => _options.Mode;

    public bool WritesEnabled => _options.WritesEnabled;

    public int MaxActivationHours => _options.MaxActivationHours;

    public Task<IReadOnlyList<EntraGroupSummary>> ListGroupsAsync(CancellationToken cancellationToken = default) =>
        _options.IsEnabled
            ? connector.ListGroupsAsync(cancellationToken)
            : Task.FromResult<IReadOnlyList<EntraGroupSummary>>([]);

    /// <summary>
    /// REQ-GOUVERNANCE-ACCES10 : bloque toute modification d'adhésion côté cloud
    /// sur un groupe synchronisé depuis AD et redirige vers le module AD (/groupes).
    /// </summary>
    public async Task<EntraGroupWriteResult> AddCloudGroupMemberAsync(
        string groupIdOrName,
        string memberUpn,
        string reason,
        CancellationToken cancellationToken = default)
    {
        if (!_options.IsEnabled)
        {
            return new EntraGroupWriteResult(false, "Le module Entra ID est désactivé.");
        }

        var user = await currentUser.GetAsync(cancellationToken);
        var actor = await ResolveActorAsync(cancellationToken);
        if (user is null || !user.HasRole(AppRoles.Owner))
        {
            const string denied = "Seul le rôle Propriétaire peut ajouter un membre à un groupe Entra Cloud.";
            await audit.AppendAsync(new AuditDraft(
                Actor: actor,
                Action: "Ajout membre groupe Entra Cloud",
                GroupName: string.IsNullOrWhiteSpace(groupIdOrName) ? "(non précisé)" : groupIdOrName.Trim(),
                GroupDistinguishedName: null,
                Target: string.IsNullOrWhiteSpace(memberUpn) ? "(non précisé)" : memberUpn.Trim(),
                TargetDistinguishedName: null,
                Before: "Inchangé",
                After: "Refusé",
                Reason: string.IsNullOrWhiteSpace(reason) ? "(non précisé)" : reason.Trim(),
                Result: "refus",
                Detail: denied), cancellationToken);
            return new EntraGroupWriteResult(false, denied);
        }

        if (string.IsNullOrWhiteSpace(groupIdOrName) || string.IsNullOrWhiteSpace(memberUpn))
        {
            return new EntraGroupWriteResult(false, "Le groupe et l'identité du membre sont requis.");
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            return new EntraGroupWriteResult(false, "Un motif est requis.");
        }

        var group = await connector.GetGroupAsync(groupIdOrName.Trim(), cancellationToken);
        if (group is null)
        {
            return new EntraGroupWriteResult(false, $"Le groupe Entra « {groupIdOrName} » est introuvable.");
        }

        if (group.OnPremisesSyncEnabled)
        {
            const string message =
                "Ce groupe est synchronisé depuis Active Directory on-prem : toute modification côté cloud est bloquée. Utilisez le module AD (/groupes).";

            await audit.AppendAsync(new AuditDraft(
                Actor: actor,
                Action: "Protection groupe hybride Entra",
                GroupName: group.DisplayName,
                GroupDistinguishedName: group.Id,
                Target: memberUpn.Trim(),
                TargetDistinguishedName: null,
                Before: "Synchronisé AD",
                After: "Inchangé (bloqué)",
                Reason: reason.Trim(),
                Result: "refus",
                Detail: message), cancellationToken);

            return new EntraGroupWriteResult(
                Succeeded: false,
                Message: message,
                BlockedHybridSync: true,
                RedirectUrl: "/groupes");
        }

        if (!_options.WritesEnabled)
        {
            return new EntraGroupWriteResult(
                false,
                "Les écritures Entra ID sont désactivées (Guichet:Entra:WritesEnabled=false).");
        }

        var result = await connector.AddCloudGroupMemberAsync(group.Id, memberUpn.Trim(), cancellationToken);

        await audit.AppendAsync(new AuditDraft(
            Actor: actor,
            Action: "Ajout membre groupe Entra Cloud",
            GroupName: group.DisplayName,
            GroupDistinguishedName: group.Id,
            Target: memberUpn.Trim(),
            TargetDistinguishedName: null,
            Before: "Absent",
            After: result.Succeeded ? "Membre Cloud" : "Absent",
            Reason: reason.Trim(),
            Result: result.Succeeded ? "succès" : "refus",
            Detail: result.Message), cancellationToken);

        return result;
    }

    public Task<IReadOnlyList<PimEligibility>> ListPimEligibilitiesAsync(
        string? principalUpn = null,
        CancellationToken cancellationToken = default) =>
        _options.IsEnabled
            ? connector.ListPimEligibilitiesAsync(principalUpn, cancellationToken)
            : Task.FromResult<IReadOnlyList<PimEligibility>>([]);

    public Task<IReadOnlyList<PimActivationRecord>> ListPimActivationsAsync(
        CancellationToken cancellationToken = default) =>
        _options.IsEnabled
            ? connector.ListPimActivationsAsync(cancellationToken)
            : Task.FromResult<IReadOnlyList<PimActivationRecord>>([]);

    /// <summary>
    /// Activation PIM (durée bornée, justification, ticket, MFA, SIEM)
    /// et blocage de l'attribution permanente hors comptes de secours documentés (+ alerte SIEM).
    /// </summary>
    public async Task<PimActivationResult> RequestPimActivationAsync(
        PimActivationRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!_options.IsEnabled)
        {
            return new PimActivationResult(false, "Le module Entra ID / PIM est désactivé.");
        }

        var actor = await ResolveActorAsync(cancellationToken);
        var principalUpn = string.IsNullOrWhiteSpace(request.PrincipalUpn) ? actor : request.PrincipalUpn.Trim();
        var justification = request.Justification?.Trim() ?? "";
        var ticket = request.TicketNumber?.Trim() ?? "";

        if (string.IsNullOrWhiteSpace(request.RoleDefinitionId) || string.IsNullOrWhiteSpace(request.RoleDisplayName))
        {
            return new PimActivationResult(false, "Le rôle d'annuaire Entra est requis.");
        }

        // Blocage strict de l'attribution permanente hors comptes de secours documentés.
        if (request.IsPermanentAttempt)
        {
            var isBreakGlass = _options.IsBreakGlassAccount(principalUpn);
            if (!isBreakGlass)
            {
                var blockedMessage =
                    $"Attribution permanente bloquée pour « {request.RoleDisplayName} » ({principalUpn}) : seul un compte de secours documenté peut recevoir un accès permanent.";

                await audit.AppendAsync(new AuditDraft(
                    Actor: actor,
                    Action: "Blocage attribution permanente Entra",
                    GroupName: request.RoleDisplayName,
                    GroupDistinguishedName: request.RoleDefinitionId,
                    Target: principalUpn,
                    TargetDistinguishedName: null,
                    Before: "Éligible PIM",
                    After: "Refusé (permanent interdit)",
                    Reason: string.IsNullOrWhiteSpace(justification) ? "Tentative permanente sans motif" : justification,
                    Result: "refus",
                    Detail: blockedMessage), cancellationToken);

                await siem.EmitAsync(new SiemEvent(
                    EventId: $"SIEM-{Guid.NewGuid():N}"[..17].ToUpperInvariant(),
                    TimestampUtc: clock.GetUtcNow(),
                    Severity: "Critical",
                    Category: "PrivilegedAccess",
                    Action: "Attribution permanente bloquée",
                    Actor: actor,
                    Target: principalUpn,
                    Resource: request.RoleDisplayName,
                    TicketNumber: string.IsNullOrWhiteSpace(ticket) ? null : ticket,
                    Outcome: "Blocked",
                    Detail: blockedMessage), cancellationToken);

                return new PimActivationResult(false, blockedMessage, BlockedByPermanentPolicy: true);
            }

            if (string.IsNullOrWhiteSpace(justification) || string.IsNullOrWhiteSpace(ticket))
            {
                return new PimActivationResult(
                    false,
                    "Une justification et un numéro de ticket sont obligatoires pour un compte de secours.");
            }

            if (!_options.WritesEnabled)
            {
                return new PimActivationResult(
                    false,
                    "Les écritures Entra ID sont désactivées (Guichet:Entra:WritesEnabled=false).");
            }

            var bgRecord = await connector.ActivatePimRoleAsync(
                request with { PrincipalUpn = principalUpn, Justification = justification, TicketNumber = ticket },
                isBreakGlass: true,
                cancellationToken);

            await audit.AppendAsync(new AuditDraft(
                Actor: actor,
                Action: "Exception compte de secours Entra",
                GroupName: request.RoleDisplayName,
                GroupDistinguishedName: request.RoleDefinitionId,
                Target: principalUpn,
                TargetDistinguishedName: null,
                Before: "Compte de secours",
                After: "Attribution permanente documentée",
                Reason: justification,
                Result: "succès",
                Detail: $"Ticket {ticket} · statut {bgRecord.Status}"), cancellationToken);

            await siem.EmitAsync(new SiemEvent(
                EventId: $"SIEM-{Guid.NewGuid():N}"[..17].ToUpperInvariant(),
                TimestampUtc: clock.GetUtcNow(),
                Severity: "High",
                Category: "PrivilegedAccess",
                Action: "Attribution permanente compte de secours",
                Actor: actor,
                Target: principalUpn,
                Resource: request.RoleDisplayName,
                TicketNumber: ticket,
                Outcome: "AllowedBreakGlass",
                Detail: justification), cancellationToken);

            if (itsmBridge is not null)
            {
                await itsmBridge.TryPublishAsync(
                    ticket,
                    "Exception compte de secours Entra",
                    $"Attribution permanente documentée pour {principalUpn} sur « {request.RoleDisplayName} » ({justification}).",
                    cancellationToken);
            }

            return new PimActivationResult(
                true,
                $"Exception compte de secours enregistrée pour {principalUpn} ({request.RoleDisplayName}) et transmise au SIEM.",
                Record: bgRecord);
        }

        // Activation PIM bornée, justification + ticket + MFA obligatoires.
        if (string.IsNullOrWhiteSpace(justification))
        {
            return new PimActivationResult(false, "Une justification est requise pour activer un rôle PIM.");
        }

        if (string.IsNullOrWhiteSpace(ticket))
        {
            return new PimActivationResult(false, "Un numéro de ticket est requis pour activer un rôle PIM.");
        }

        if (!request.MfaConfirmed)
        {
            return new PimActivationResult(false, "La confirmation MFA est obligatoire avant l'activation PIM.");
        }

        if (itsmConnector is { IsEnabled: true })
        {
            var validation = await itsmConnector.ValidateTicketAsync(ticket, principalUpn, cancellationToken);
            if (!validation.IsValid)
            {
                return new PimActivationResult(
                    false,
                    validation.Error ?? $"Le billet ITSM « {ticket} » n'est pas valide.");
            }
        }

        var eligibilities = await connector.ListPimEligibilitiesAsync(principalUpn, cancellationToken);
        var eligibility = eligibilities.FirstOrDefault(e =>
            string.Equals(e.RoleDefinitionId, request.RoleDefinitionId.Trim(), StringComparison.OrdinalIgnoreCase));

        if (eligibility is null)
        {
            var ineligibleMessage =
                $"Activation PIM refusée : {principalUpn} n'est pas éligible au rôle « {request.RoleDisplayName} ».";

            await audit.AppendAsync(new AuditDraft(
                Actor: actor,
                Action: "Refus activation rôle PIM",
                GroupName: request.RoleDisplayName,
                GroupDistinguishedName: request.RoleDefinitionId,
                Target: principalUpn,
                TargetDistinguishedName: null,
                Before: "Non éligible",
                After: "Refusé (rôle non éligible)",
                Reason: justification,
                Result: "refus",
                Detail: ineligibleMessage), cancellationToken);

            return new PimActivationResult(false, ineligibleMessage);
        }

        var maxAllowedHours = Math.Min(_options.MaxActivationHours, eligibility.MaxActivationHours);
        if (request.DurationHours < 1 || request.DurationHours > maxAllowedHours)
        {
            return new PimActivationResult(
                false,
                $"La durée d'activation PIM pour « {eligibility.RoleDisplayName} » doit être comprise entre 1 et {maxAllowedHours} heure(s).");
        }

        if (!_options.WritesEnabled)
        {
            return new PimActivationResult(
                false,
                "Les écritures Entra ID sont désactivées (Guichet:Entra:WritesEnabled=false).");
        }

        var normalized = request with
        {
            PrincipalUpn = principalUpn,
            Justification = justification,
            TicketNumber = ticket
        };

        var record = await connector.ActivatePimRoleAsync(normalized, isBreakGlass: false, cancellationToken);

        await audit.AppendAsync(new AuditDraft(
            Actor: actor,
            Action: "Activation rôle PIM",
            GroupName: record.RoleDisplayName,
            GroupDistinguishedName: record.RoleDefinitionId,
            Target: record.PrincipalUpn,
            TargetDistinguishedName: null,
            Before: "Éligible",
            After: $"Activé ({request.DurationHours} h, ticket {ticket})",
            Reason: justification,
            Result: "succès",
            Detail: $"MFA confirmé · expiration {record.ExpiresAt:O} · statut {record.Status}"), cancellationToken);

        await siem.EmitAsync(new SiemEvent(
            EventId: $"SIEM-{Guid.NewGuid():N}"[..17].ToUpperInvariant(),
            TimestampUtc: clock.GetUtcNow(),
            Severity: "Informational",
            Category: "PIM",
            Action: "Activation rôle PIM",
            Actor: actor,
            Target: record.PrincipalUpn,
            Resource: record.RoleDisplayName,
            TicketNumber: ticket,
            Outcome: "Activated",
            Detail: $"Durée {request.DurationHours} h · MFA confirmé · {justification}"), cancellationToken);

        if (itsmBridge is not null)
        {
            await itsmBridge.TryPublishAsync(
                ticket,
                "Activation rôle PIM",
                $"Rôle Entra « {record.RoleDisplayName} » activé pour {record.PrincipalUpn} ({request.DurationHours} h, expiration {record.ExpiresAt:O}).",
                cancellationToken);
        }

        return new PimActivationResult(
            true,
            $"Activation PIM soumise pour « {record.RoleDisplayName} » ({request.DurationHours} h, ticket {ticket}) et transmise au SIEM.",
            Record: record);
    }

    public Task<IReadOnlyList<AccessPackageSummary>> ListAccessPackagesAsync(
        CancellationToken cancellationToken = default) =>
        _options.IsEnabled
            ? connector.ListAccessPackagesAsync(cancellationToken)
            : Task.FromResult<IReadOnlyList<AccessPackageSummary>>([]);

    /// <summary>
    /// REQ-GOUVERNANCE-ACCES09 : demande de paquet d'accès via Entitlement Management.
    /// </summary>
    public async Task<AccessPackageRequestResult> RequestAccessPackageAsync(
        string packageIdOrName,
        string? requestorUpn,
        string justification,
        CancellationToken cancellationToken = default)
    {
        if (!_options.IsEnabled)
        {
            return new AccessPackageRequestResult(false, "Le module Entra ID / Entitlement Management est désactivé.");
        }

        var actor = await ResolveActorAsync(cancellationToken);
        var targetUpn = string.IsNullOrWhiteSpace(requestorUpn) ? actor : requestorUpn.Trim();

        if (string.IsNullOrWhiteSpace(packageIdOrName))
        {
            return new AccessPackageRequestResult(false, "Le paquet d'accès est requis.");
        }

        if (string.IsNullOrWhiteSpace(justification))
        {
            return new AccessPackageRequestResult(false, "Une justification est requise pour demander un paquet d'accès.");
        }

        var packages = await connector.ListAccessPackagesAsync(cancellationToken);
        var package = packages.FirstOrDefault(p =>
            string.Equals(p.Id, packageIdOrName.Trim(), StringComparison.OrdinalIgnoreCase)
            || string.Equals(p.DisplayName, packageIdOrName.Trim(), StringComparison.OrdinalIgnoreCase));

        if (package is null)
        {
            return new AccessPackageRequestResult(false, $"Le paquet d'accès « {packageIdOrName} » est introuvable.");
        }

        if (!_options.WritesEnabled)
        {
            return new AccessPackageRequestResult(
                false,
                "Les écritures Entra ID sont désactivées (Guichet:Entra:WritesEnabled=false).");
        }

        var result = await connector.RequestAccessPackageAsync(
            package.Id,
            targetUpn,
            justification.Trim(),
            cancellationToken);

        await audit.AppendAsync(new AuditDraft(
            Actor: actor,
            Action: "Demande paquet d'accès Entra",
            GroupName: package.DisplayName,
            GroupDistinguishedName: package.Id,
            Target: targetUpn,
            TargetDistinguishedName: null,
            Before: "Non attribué",
            After: result.Succeeded ? $"Soumis Entitlement Management ({package.ExpirationDays} j)" : "Échec",
            Reason: justification.Trim(),
            Result: result.Succeeded ? "succès" : "refus",
            Detail: result.Message), cancellationToken);

        return result;
    }

    public Task<IReadOnlyList<AccessReviewSummary>> ListAccessReviewsAsync(
        CancellationToken cancellationToken = default) =>
        _options.IsEnabled
            ? connector.ListAccessReviewsAsync(cancellationToken)
            : Task.FromResult<IReadOnlyList<AccessReviewSummary>>([]);

    public Task<IReadOnlyList<AccessReviewDecisionItem>> ListAccessReviewDecisionsAsync(
        string reviewId,
        CancellationToken cancellationToken = default) =>
        _options.IsEnabled
            ? connector.ListAccessReviewDecisionsAsync(reviewId, cancellationToken)
            : Task.FromResult<IReadOnlyList<AccessReviewDecisionItem>>([]);

    /// <summary>
    /// REQ-GOUVERNANCE-ACCES11 : certification ou révocation par un propriétaire avec preuve d'audit.
    /// </summary>
    public async Task<AccessReviewDecisionResult> RecordReviewDecisionAsync(
        string reviewId,
        string decisionId,
        AccessReviewDecisionKind decision,
        string justification,
        CancellationToken cancellationToken = default)
    {
        if (!_options.IsEnabled)
        {
            return new AccessReviewDecisionResult(false, "Le module de revues d'accès Entra ID est désactivé.");
        }

        var user = await currentUser.GetAsync(cancellationToken);
        if (user is null || !user.HasRole(AppRoles.Owner))
        {
            return new AccessReviewDecisionResult(
                false,
                "Seul un propriétaire peut certifier ou révoquer un accès lors d'une revue.");
        }

        if (decision == AccessReviewDecisionKind.Pending)
        {
            return new AccessReviewDecisionResult(false, "Choisissez Certifier ou Révoquer.");
        }

        if (string.IsNullOrWhiteSpace(justification))
        {
            return new AccessReviewDecisionResult(false, "Une justification est requise pour enregistrer la décision.");
        }

        if (!_options.WritesEnabled)
        {
            return new AccessReviewDecisionResult(
                false,
                "Les écritures Entra ID sont désactivées (Guichet:Entra:WritesEnabled=false).");
        }

        var updated = await connector.SubmitAccessReviewDecisionAsync(
            reviewId,
            decisionId,
            decision,
            justification.Trim(),
            user.Email,
            cancellationToken);

        if (updated is null)
        {
            return new AccessReviewDecisionResult(false, "Élément de revue introuvable.");
        }

        var action = decision == AccessReviewDecisionKind.Approved
            ? "Certification revue d'accès"
            : "Révocation revue d'accès";

        await audit.AppendAsync(new AuditDraft(
            Actor: user.Email,
            Action: action,
            GroupName: updated.AccessName,
            GroupDistinguishedName: reviewId,
            Target: updated.PrincipalUpn,
            TargetDistinguishedName: null,
            Before: "En attente",
            After: AccessReviewCsv.DecisionLabel(decision),
            Reason: justification.Trim(),
            Result: "succès",
            Detail: $"Revue {reviewId} · décision {updated.Id}"), cancellationToken);

        return new AccessReviewDecisionResult(
            true,
            $"Décision « {AccessReviewCsv.DecisionLabel(decision)} » enregistrée pour {updated.PrincipalDisplayName}.",
            updated);
    }

    public async Task<(AccessReviewSummary? Review, string Csv)> ExportReviewEvidenceCsvAsync(
        string reviewId,
        CancellationToken cancellationToken = default)
    {
        var reviews = await ListAccessReviewsAsync(cancellationToken);
        var review = reviews.FirstOrDefault(r => string.Equals(r.Id, reviewId, StringComparison.OrdinalIgnoreCase));
        if (review is null)
        {
            return (null, "");
        }

        var decisions = await ListAccessReviewDecisionsAsync(review.Id, cancellationToken);
        return (review, AccessReviewCsv.Build(review, decisions));
    }

    private async Task<string> ResolveActorAsync(CancellationToken cancellationToken)
    {
        var user = await currentUser.GetAsync(cancellationToken);
        return user?.Email ?? "system@guichet";
    }
}
