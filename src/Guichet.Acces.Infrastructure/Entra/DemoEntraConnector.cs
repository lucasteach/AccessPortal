using Guichet.Acces.Application.Entra;

namespace Guichet.Acces.Infrastructure.Entra;

public sealed class DemoEntraConnector : IEntraGraphConnector
{
    private readonly Lock _lock = new();
    private readonly TimeProvider _clock;
    private readonly List<EntraGroupSummary> _groups;
    private readonly List<PimEligibility> _eligibilities;
    private readonly List<PimActivationRecord> _activations = [];
    private readonly List<AccessPackageSummary> _packages;
    private readonly List<AccessReviewSummary> _reviews;
    private readonly List<AccessReviewDecisionItem> _decisions;

    public DemoEntraConnector(TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        var now = _clock.GetUtcNow();

        _groups =
        [
            new EntraGroupSummary(
                "grp-cloud-001",
                "ENTRA-PowerBI-Analysts",
                "Accès cloud Power BI (natif Entra ID)",
                OnPremisesSyncEnabled: false,
                SecurityEnabled: true,
                MailEnabled: false),
            new EntraGroupSummary(
                "grp-cloud-002",
                "ENTRA-M365-Copilot-Pilote",
                "Licence pilote cloud uniquement",
                OnPremisesSyncEnabled: false,
                SecurityEnabled: true,
                MailEnabled: false),
            new EntraGroupSummary(
                "grp-hybrid-001",
                "APP-Portail-Web-Éditeurs",
                "Groupe synchronisé depuis Active Directory on-prem (maître AD)",
                OnPremisesSyncEnabled: true,
                SecurityEnabled: true,
                MailEnabled: false),
            new EntraGroupSummary(
                "grp-hybrid-002",
                "APP-Finance-Validation",
                "Groupe synchronisé depuis Active Directory on-prem (maître AD)",
                OnPremisesSyncEnabled: true,
                SecurityEnabled: true,
                MailEnabled: false)
        ];

        _eligibilities =
        [
            new PimEligibility(
                "elig-001",
                "9b895d92-2cd3-44c7-9d02-a6ac2d5ea5c3",
                "Administrateur d'applications",
                "usr-sophie",
                "sophie.gagnon@exemple.org",
                "Sophie Gagnon",
                IsPrivileged: true,
                MaxActivationHours: 8,
                EligibilityExpiresAt: now.AddMonths(6)),
            new PimEligibility(
                "elig-002",
                "fe930be7-5e62-47db-91af-98c3a49a38b1",
                "Administrateur d'utilisateurs",
                "usr-marie",
                "marie-claude.boisvert@exemple.org",
                "Marie-Claude Boisvert",
                IsPrivileged: true,
                MaxActivationHours: 4,
                EligibilityExpiresAt: now.AddMonths(3)),
            new PimEligibility(
                "elig-003",
                "62e90394-69f5-4237-9190-012177145e10",
                "Administrateur général",
                "usr-bg",
                "secours.admin@exemple.org",
                "Compte de secours 01",
                IsPrivileged: true,
                MaxActivationHours: 2,
                EligibilityExpiresAt: null)
        ];

        _packages =
        [
            new AccessPackageSummary(
                "pkg-001",
                "Paquet Accès — Portail Web (Équipe Web)",
                "Services numériques",
                "Accès complet Entra + SharePoint + application métier pour l'équipe Web.",
                ExpirationDays: 180,
                RequiresApproval: true,
                ManagerDisplayName: "Sophie Gagnon"),
            new AccessPackageSummary(
                "pkg-002",
                "Paquet Accès — Analytique Power BI",
                "Finances et données",
                "Groupe ENTRA-PowerBI-Analysts avec expiration automatique à 90 jours.",
                ExpirationDays: 90,
                RequiresApproval: true,
                ManagerDisplayName: "Marie-Claude Boisvert")
        ];

        _reviews =
        [
            new AccessReviewSummary(
                "rev-2026-q4-01",
                "Revue trimestrielle — Rôles privilégiés et groupes Cloud",
                "ENTRA-PowerBI-Analysts · Rôles PIM",
                "sophie.gagnon@exemple.org",
                now.AddDays(12),
                "En cours",
                TotalDecisions: 3,
                PendingDecisions: 2,
                CertifiedCount: 1,
                RevokedCount: 0)
        ];

        _decisions =
        [
            new AccessReviewDecisionItem(
                "dec-001",
                "rev-2026-q4-01",
                "amina.benali@exemple.org",
                "Amina Benali",
                "ENTRA-PowerBI-Analysts",
                AccessReviewDecisionKind.Pending,
                null,
                null,
                null),
            new AccessReviewDecisionItem(
                "dec-002",
                "rev-2026-q4-01",
                "marc.tremblay@exemple.org",
                "Marc Tremblay",
                "Administrateur d'applications (PIM)",
                AccessReviewDecisionKind.Pending,
                null,
                null,
                null),
            new AccessReviewDecisionItem(
                "dec-003",
                "rev-2026-q4-01",
                "sophie.gagnon@exemple.org",
                "Sophie Gagnon",
                "ENTRA-PowerBI-Analysts",
                AccessReviewDecisionKind.Approved,
                "Responsable fonctionnelle confirmée.",
                "marie-claude.boisvert@exemple.org",
                now.AddDays(-1))
        ];
    }

    public Task<string> CheckConnectivityAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult("Connecteur Entra ID en mode démonstration.");

    public Task<IReadOnlyList<EntraGroupSummary>> ListGroupsAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return Task.FromResult<IReadOnlyList<EntraGroupSummary>>(_groups.ToArray());
        }
    }

    public Task<EntraGroupSummary?> GetGroupAsync(
        string groupIdOrName,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            var found = _groups.FirstOrDefault(g =>
                string.Equals(g.Id, groupIdOrName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(g.DisplayName, groupIdOrName, StringComparison.OrdinalIgnoreCase));
            return Task.FromResult(found);
        }
    }

    public Task<EntraGroupWriteResult> AddCloudGroupMemberAsync(
        string groupId,
        string memberUpn,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new EntraGroupWriteResult(
            true,
            $"Membre {memberUpn} ajouté au groupe Entra Cloud {groupId} (mode démonstration)."));

    public Task<IReadOnlyList<PimEligibility>> ListPimEligibilitiesAsync(
        string? principalUpn = null,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            IEnumerable<PimEligibility> query = _eligibilities;
            if (!string.IsNullOrWhiteSpace(principalUpn))
            {
                query = query.Where(e =>
                    string.Equals(e.PrincipalUpn, principalUpn, StringComparison.OrdinalIgnoreCase));
            }

            return Task.FromResult<IReadOnlyList<PimEligibility>>(query.ToArray());
        }
    }

    public Task<IReadOnlyList<PimActivationRecord>> ListPimActivationsAsync(
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return Task.FromResult<IReadOnlyList<PimActivationRecord>>(
                _activations.OrderByDescending(a => a.ActivatedAt).ToArray());
        }
    }

    public Task<PimActivationRecord> ActivatePimRoleAsync(
        PimActivationRequest request,
        bool isBreakGlass,
        CancellationToken cancellationToken = default)
    {
        var now = _clock.GetUtcNow();
        var record = new PimActivationRecord(
            Id: $"PIM-{Guid.NewGuid():N}"[..12].ToUpperInvariant(),
            RoleDefinitionId: request.RoleDefinitionId,
            RoleDisplayName: request.RoleDisplayName,
            PrincipalUpn: request.PrincipalUpn,
            Justification: request.Justification,
            TicketNumber: request.TicketNumber,
            MfaConfirmed: request.MfaConfirmed,
            ActivatedAt: now,
            ExpiresAt: isBreakGlass ? null : now.AddHours(request.DurationHours),
            Status: isBreakGlass ? "BreakGlassActive" : "Active",
            IsBreakGlass: isBreakGlass);

        lock (_lock)
        {
            _activations.Add(record);
        }

        return Task.FromResult(record);
    }

    public Task<IReadOnlyList<AccessPackageSummary>> ListAccessPackagesAsync(
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return Task.FromResult<IReadOnlyList<AccessPackageSummary>>(_packages.ToArray());
        }
    }

    public Task<AccessPackageRequestResult> RequestAccessPackageAsync(
        string packageId,
        string requestorUpn,
        string justification,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            var pkg = _packages.FirstOrDefault(p => string.Equals(p.Id, packageId, StringComparison.OrdinalIgnoreCase));
            var days = pkg?.ExpirationDays ?? 90;
            var id = $"EM-{Guid.NewGuid():N}"[..11].ToUpperInvariant();
            return Task.FromResult(new AccessPackageRequestResult(
                true,
                $"Demande {id} soumise à Entitlement Management (expiration dans {days} jours).",
                id,
                _clock.GetUtcNow().AddDays(days)));
        }
    }

    public Task<IReadOnlyList<AccessReviewSummary>> ListAccessReviewsAsync(
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            var summaries = _reviews.Select(review =>
            {
                var items = _decisions.Where(d => d.ReviewId == review.Id).ToArray();
                return review with
                {
                    TotalDecisions = items.Length,
                    PendingDecisions = items.Count(d => d.Decision == AccessReviewDecisionKind.Pending),
                    CertifiedCount = items.Count(d => d.Decision == AccessReviewDecisionKind.Approved),
                    RevokedCount = items.Count(d => d.Decision == AccessReviewDecisionKind.Denied)
                };
            }).ToArray();

            return Task.FromResult<IReadOnlyList<AccessReviewSummary>>(summaries);
        }
    }

    public Task<IReadOnlyList<AccessReviewDecisionItem>> ListAccessReviewDecisionsAsync(
        string reviewId,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            var items = _decisions
                .Where(d => string.Equals(d.ReviewId, reviewId, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            return Task.FromResult<IReadOnlyList<AccessReviewDecisionItem>>(items);
        }
    }

    public Task<AccessReviewDecisionItem?> SubmitAccessReviewDecisionAsync(
        string reviewId,
        string decisionId,
        AccessReviewDecisionKind decision,
        string justification,
        string reviewerUpn,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            var index = _decisions.FindIndex(d =>
                string.Equals(d.ReviewId, reviewId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(d.Id, decisionId, StringComparison.OrdinalIgnoreCase));

            if (index < 0)
            {
                return Task.FromResult<AccessReviewDecisionItem?>(null);
            }

            var updated = _decisions[index] with
            {
                Decision = decision,
                Justification = justification,
                DecidedBy = reviewerUpn,
                DecidedAt = _clock.GetUtcNow()
            };
            _decisions[index] = updated;
            return Task.FromResult<AccessReviewDecisionItem?>(updated);
        }
    }
}
