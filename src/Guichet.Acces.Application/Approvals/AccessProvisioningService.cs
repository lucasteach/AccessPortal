using Guichet.Acces.Application.Auditing;
using Guichet.Acces.Application.Directory;
using Guichet.Acces.Application.Entra;
using Guichet.Acces.Domain.AccessRequests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Application.Approvals;

public sealed record ProvisioningResult(
    bool Succeeded,
    bool Applied,
    string Message,
    AccessRequest? Request = null)
{
    public static ProvisioningResult Failure(string message, AccessRequest? request = null) =>
        new(false, false, message, request);

    public static ProvisioningResult Success(string message, AccessRequest request) =>
        new(true, true, message, request);
}

public sealed record ReconciliationResult(
    int Applied,
    int Verified,
    int Drift,
    int Failed,
    DateTimeOffset RanAt)
{
    public int Examined => Applied + Verified + Drift + Failed;
}

public interface IAccessProvisioningService
{
    Task<ProvisioningResult> ProvisionAsync(
        string requestId,
        CancellationToken cancellationToken = default);

    Task<ReconciliationResult> ReconcileAsync(
        CancellationToken cancellationToken = default);
}

public sealed class AccessProvisioningService(
    IAccessRequestRepository repository,
    IDirectoryGroupReader directory,
    IDirectoryMemberResolver memberResolver,
    IDirectoryMembershipWriter writer,
    IAuditLog audit,
    IDirectoryCacheInvalidator cacheInvalidator,
    IOptions<DirectoryOptions> directoryOptions,
    TimeProvider clock,
    ILogger<AccessProvisioningService> logger,
    EntraGovernanceService? entra = null) : IAccessProvisioningService
{
    private const string Actor = "Provisionnement automatique";
    private const string Action = "Provisionnement d'adhésion";

    private readonly DirectoryOptions _directoryOptions = directoryOptions.Value;

    public async Task<ProvisioningResult> ProvisionAsync(
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var request = await repository.FindAsync(requestId, cancellationToken);
        if (request is null)
        {
            return ProvisioningResult.Failure("Dossier introuvable.");
        }

        if (request.Kind == RequestKind.Package && entra is { IsEnabled: true })
        {
            if (request.Status != RequestStatus.Approved)
            {
                return ProvisioningResult.Failure("Le dossier n'est pas approuvé.", request);
            }

            if (request.ProvisioningState == ProvisioningState.Applied)
            {
                return ProvisioningResult.Success("Le paquet d'accès est déjà soumis.", request);
            }

            var pkgResult = await entra.RequestAccessPackageAsync(
                request.Scope,
                request.RequesterEmail,
                request.Justification,
                cancellationToken);

            var updatedPkg = await SaveAsync(
                request with
                {
                    ProvisioningState = pkgResult.Succeeded ? ProvisioningState.Applied : ProvisioningState.Failed,
                    ProvisioningError = pkgResult.Succeeded ? null : pkgResult.Message,
                    ProvisioningUpdatedAt = clock.GetUtcNow(),
                    ProvisioningAttempts = request.ProvisioningAttempts + 1
                },
                cancellationToken);

            return pkgResult.Succeeded
                ? ProvisioningResult.Success(pkgResult.Message, updatedPkg)
                : ProvisioningResult.Failure(pkgResult.Message, updatedPkg);
        }

        if (request.Kind != RequestKind.Group)
        {
            return ProvisioningResult.Failure("Ce type de demande ne requiert pas d'adhésion.", request);
        }

        if (request.Status != RequestStatus.Approved)
        {
            return ProvisioningResult.Failure("Le dossier n'est pas approuvé.", request);
        }

        if (request.ProvisioningState == ProvisioningState.Applied)
        {
            return ProvisioningResult.Success("L'adhésion est déjà appliquée.", request);
        }

        if (!_directoryOptions.WritesEnabled)
        {
            var blocked = await SaveAsync(
                request with
                {
                    ProvisioningState = ProvisioningState.Pending,
                    ProvisioningError = "Les écritures déléguées sont désactivées.",
                    ProvisioningUpdatedAt = clock.GetUtcNow()
                },
                cancellationToken);

            return ProvisioningResult.Failure(
                "Les écritures déléguées sont désactivées ; l'adhésion reste en attente.",
                blocked);
        }

        var now = clock.GetUtcNow();
        var attempt = request with
        {
            ProvisioningAttempts = request.ProvisioningAttempts + 1,
            ProvisioningUpdatedAt = now
        };

        try
        {
            var details = await directory.ReadGroupAsync(request.Scope, cancellationToken);
            if (details is null)
            {
                return await FailAsync(
                    attempt,
                    "Groupe introuvable ou hors du périmètre.",
                    cancellationToken);
            }

            var member = details.Members.FirstOrDefault(candidate =>
                MembershipIdentity.Matches(candidate, request.RequesterEmail));

            if (member is null)
            {
                var resolved = await memberResolver.ResolveMemberAsync(
                    request.RequesterEmail,
                    cancellationToken);

                if (resolved is null)
                {
                    return await FailAsync(
                        attempt,
                        "Aucun compte actif ne correspond à l'adresse du demandeur.",
                        cancellationToken);
                }

                var write = await writer.AddMemberAsync(
                    details.Group.Name,
                    resolved.AccountName,
                    cancellationToken);

                if (!write.Succeeded)
                {
                    return await FailAsync(attempt, write.Message, cancellationToken);
                }

                cacheInvalidator.Invalidate();
                member = resolved;
            }

            var applied = await SaveAsync(
                attempt with
                {
                    ProvisioningState = ProvisioningState.Applied,
                    ProvisionedAt = now,
                    ProvisioningError = null,
                    Timeline =
                    [
                        .. attempt.Timeline,
                        new TimelineEntry(now, "Adhésion appliquée automatiquement dans l'annuaire")
                    ]
                },
                cancellationToken);

            await AppendAuditAsync(
                applied,
                member,
                "succès",
                "Adhésion confirmée après approbation, sans doublon.",
                cancellationToken);

            logger.LogInformation(
                "Adhésion appliquée automatiquement pour {RequestId} ({Group}/{Member}).",
                applied.Id,
                applied.Scope,
                applied.RequesterEmail);

            return ProvisioningResult.Success("L'adhésion a été appliquée dans l'annuaire.", applied);
        }
        catch (DirectoryUnavailableException exception)
        {
            logger.LogWarning(
                exception,
                "Annuaire indisponible pendant le provisionnement de {RequestId}.",
                request.Id);

            return await FailAsync(
                attempt,
                exception.Message,
                cancellationToken,
                auditFailure: false);
        }
        catch (Exception exception)
        {
            logger.LogError(
                exception,
                "Échec inattendu du provisionnement de {RequestId}.",
                request.Id);

            return await FailAsync(
                attempt,
                "Erreur inattendue pendant le provisionnement.",
                cancellationToken,
                auditFailure: false);
        }
    }

    public async Task<ReconciliationResult> ReconcileAsync(
        CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow();
        var requests = (await repository.ListAsync(cancellationToken))
            .Where(request => request.Kind == RequestKind.Group
                              && request.Status == RequestStatus.Approved)
            .ToArray();

        var applied = 0;
        var verified = 0;
        var drift = 0;
        var failed = 0;

        foreach (var request in requests)
        {
            if (request.ProvisioningState is ProvisioningState.Applied or ProvisioningState.Drift)
            {
                try
                {
                    var check = await VerifyAppliedAsync(request, cancellationToken);
                    if (check == Verification.Applied)
                    {
                        verified++;
                    }
                    else
                    {
                        drift++;
                    }
                }
                catch (DirectoryUnavailableException exception)
                {
                    failed++;
                    logger.LogWarning(
                        exception,
                        "Annuaire indisponible pendant la réconciliation de {RequestId}.",
                        request.Id);
                }

                continue;
            }

            if (!request.RequiresProvisioning)
            {
                continue;
            }

            var result = await ProvisionAsync(request.Id, cancellationToken);
            if (result.Succeeded)
            {
                applied++;
            }
            else
            {
                failed++;
            }
        }

        return new ReconciliationResult(applied, verified, drift, failed, now);
    }

    private async Task<Verification> VerifyAppliedAsync(
        AccessRequest request,
        CancellationToken cancellationToken)
    {
        var details = await directory.ReadGroupAsync(request.Scope, cancellationToken);
        if (details is null)
        {
            await MarkDriftAsync(
                request,
                "Groupe introuvable lors de la réconciliation.",
                cancellationToken);
            return Verification.Drift;
        }

        var present = details.Members.Any(candidate =>
            MembershipIdentity.Matches(candidate, request.RequesterEmail));

        if (present)
        {
            if (request.ProvisioningState != ProvisioningState.Applied)
            {
                var now = clock.GetUtcNow();
                await SaveAsync(
                    request with
                    {
                        ProvisioningState = ProvisioningState.Applied,
                        ProvisionedAt = now,
                        ProvisioningError = null,
                        ProvisioningUpdatedAt = now,
                        Timeline =
                        [
                            .. request.Timeline,
                            new TimelineEntry(now, "Dérive résolue : adhésion de nouveau présente")
                        ]
                    },
                    cancellationToken);
            }

            return Verification.Applied;
        }

        await MarkDriftAsync(
            request,
            "L'adhésion appliquée est absente de l'annuaire.",
            cancellationToken);
        return Verification.Drift;
    }

    private async Task MarkDriftAsync(
        AccessRequest request,
        string message,
        CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var changed = request.ProvisioningState != ProvisioningState.Drift;

        var updated = await SaveAsync(
            request with
            {
                ProvisioningState = ProvisioningState.Drift,
                ProvisioningError = message,
                ProvisioningUpdatedAt = now,
                Timeline = changed
                    ? [.. request.Timeline, new TimelineEntry(now, "Dérive détectée : adhésion absente")]
                    : request.Timeline
            },
            cancellationToken);

        if (changed)
        {
            await AppendAuditAsync(
                updated,
                null,
                "refus",
                message,
                cancellationToken);
        }
    }

    private async Task<ProvisioningResult> FailAsync(
        AccessRequest attempt,
        string message,
        CancellationToken cancellationToken,
        bool auditFailure = true)
    {
        var firstFailure = attempt.ProvisioningState != ProvisioningState.Failed;
        var updated = await SaveAsync(
            attempt with
            {
                ProvisioningState = ProvisioningState.Failed,
                ProvisioningError = message,
                ProvisioningUpdatedAt = clock.GetUtcNow()
            },
            cancellationToken);

        if (auditFailure && firstFailure)
        {
            await AppendAuditAsync(updated, null, "refus", message, cancellationToken);
        }

        return ProvisioningResult.Failure(message, updated);
    }

    private async Task<AccessRequest> SaveAsync(
        AccessRequest request,
        CancellationToken cancellationToken)
    {
        await repository.SaveAsync(request, cancellationToken);
        return request;
    }

    private async Task AppendAuditAsync(
        AccessRequest request,
        DirectoryMember? member,
        string result,
        string detail,
        CancellationToken cancellationToken)
    {
        await audit.AppendAsync(
            new AuditDraft(
                Actor,
                Action,
                request.Scope,
                null,
                request.RequesterEmail,
                member?.DistinguishedName,
                "absent",
                result == "succès" ? "membre" : "absent",
                $"Demande {request.Id} approuvée par {request.DecidedBy ?? "un approbateur"}.",
                result,
                detail),
            cancellationToken);
    }

    private enum Verification
    {
        Applied,
        Drift
    }
}
