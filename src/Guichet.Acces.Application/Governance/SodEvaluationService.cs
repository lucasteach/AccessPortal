using Guichet.Acces.Application.Approvals;
using Guichet.Acces.Application.Auditing;
using Guichet.Acces.Application.Directory;
using Guichet.Acces.Application.Entra;
using Guichet.Acces.Domain.AccessRequests;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Application.Governance;

public sealed class SodEvaluationService(
    ISodRuleStore ruleStore,
    IDirectoryGroupReader directory,
    IAccessRequestRepository requests,
    IAuditLog audit,
    ISiemEmitter siem,
    IOptions<SodOptions> options,
    TimeProvider clock) : ISodEvaluator
{
    private readonly SodOptions _options = options.Value;

    public async Task<SodEvaluationResult> EvaluateAsync(
        string actorEmail,
        string targetEmail,
        string requestedScope,
        string? excludeRequestId = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(targetEmail) || string.IsNullOrWhiteSpace(requestedScope))
        {
            return SodEvaluationResult.Clean;
        }

        var rules = await LoadActiveRulesAsync(cancellationToken);
        if (rules.Count == 0)
        {
            return SodEvaluationResult.Clean;
        }

        var candidateRules = rules
            .Where(rule =>
                rule.LeftScope.Equals(requestedScope.Trim(), StringComparison.OrdinalIgnoreCase)
                || rule.RightScope.Equals(requestedScope.Trim(), StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (candidateRules.Length == 0)
        {
            return SodEvaluationResult.Clean;
        }

        var heldScopes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // 1. Vérification des demandes en attente ou approuvées (évite les conditions de course).
        var allRequests = await requests.ListAsync(cancellationToken);
        foreach (var req in allRequests)
        {
            if (excludeRequestId is not null
                && req.Id.Equals(excludeRequestId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (req.Status is not (RequestStatus.Pending or RequestStatus.Approved))
            {
                continue;
            }

            if (!req.RequesterEmail.Equals(targetEmail, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var sourceLabel = req.Status == RequestStatus.Pending
                ? $"Demande en attente ({req.Id})"
                : $"Demande approuvée ({req.Id})";
            heldScopes.TryAdd(req.Scope, sourceLabel);
        }

        // 2. Vérification des adhésions déjà présentes dans le répertoire pour les groupes potentiellement en conflit.
        var conflictingGroupNames = candidateRules
            .Select(rule => rule.LeftScope.Equals(requestedScope.Trim(), StringComparison.OrdinalIgnoreCase)
                ? rule.RightScope
                : rule.LeftScope)
            .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var conflictingGroup in conflictingGroupNames)
        {
            if (heldScopes.ContainsKey(conflictingGroup))
            {
                continue;
            }

            var details = await directory.ReadGroupAsync(conflictingGroup, cancellationToken);
            if (details is null)
            {
                continue;
            }

            var isMember = details.Members.Any(member =>
                (!string.IsNullOrWhiteSpace(member.Email)
                 && member.Email.Equals(targetEmail, StringComparison.OrdinalIgnoreCase))
                || member.AccountName.Equals(LocalPart(targetEmail), StringComparison.OrdinalIgnoreCase));

            if (isMember)
            {
                heldScopes[details.Group.Name] = "Adhésion active dans l'annuaire";
            }
        }

        var violations = new List<SodViolation>();
        foreach (var rule in candidateRules)
        {
            foreach (var (heldScope, source) in heldScopes)
            {
                if (rule.MatchesPair(requestedScope, heldScope))
                {
                    violations.Add(new SodViolation(
                        rule.Id,
                        rule.Name,
                        requestedScope.Trim(),
                        heldScope,
                        source,
                        rule.Mode,
                        rule.Description));
                }
            }
        }

        if (violations.Count == 0)
        {
            return SodEvaluationResult.Clean;
        }

        await RecordViolationsAsync(actorEmail, targetEmail, requestedScope.Trim(), violations, cancellationToken);
        return new SodEvaluationResult(violations);
    }

    private async Task<IReadOnlyList<SodRule>> LoadActiveRulesAsync(CancellationToken cancellationToken)
    {
        var merged = new Dictionary<string, SodRule>(StringComparer.OrdinalIgnoreCase);

        foreach (var cfg in _options.Rules)
        {
            if (string.IsNullOrWhiteSpace(cfg.LeftScope) || string.IsNullOrWhiteSpace(cfg.RightScope))
            {
                continue;
            }

            var rule = cfg.ToDomain();
            if (rule.Enabled)
            {
                merged[rule.Id] = rule;
            }
        }

        foreach (var persisted in await ruleStore.ListAsync(cancellationToken))
        {
            if (persisted.Enabled)
            {
                merged[persisted.Id] = persisted;
            }
            else
            {
                merged.Remove(persisted.Id);
            }
        }

        return merged.Values.ToArray();
    }

    private async Task RecordViolationsAsync(
        string actorEmail,
        string targetEmail,
        string requestedScope,
        IReadOnlyList<SodViolation> violations,
        CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        foreach (var violation in violations)
        {
            var isBlock = violation.Mode == SodEnforcementMode.Block;
            var outcome = isBlock ? "Bloqué (SoD)" : "Avertissement (SoD)";
            var detail = $"Règle {violation.RuleId} ({violation.RuleName}) : conflit entre "
                         + $"{violation.RequestedScope} et {violation.ConflictingScope} ({violation.ConflictSource}).";

            await audit.AppendAsync(
                new AuditDraft(
                    Actor: string.IsNullOrWhiteSpace(actorEmail) ? targetEmail : actorEmail,
                    Action: "Contrôle SoD",
                    GroupName: requestedScope,
                    GroupDistinguishedName: null,
                    Target: targetEmail,
                    TargetDistinguishedName: null,
                    Before: violation.ConflictingScope,
                    After: isBlock ? "Refusé par SoD" : "Poursuivi avec avertissement SoD",
                    Reason: violation.Description,
                    Result: outcome,
                    Detail: detail),
                cancellationToken);

            await siem.EmitAsync(
                new SiemEvent(
                    EventId: $"sod-{Guid.NewGuid():N}",
                    TimestampUtc: now,
                    Severity: isBlock ? "High" : "Medium",
                    Category: "SoD",
                    Action: "SodConflictDetected",
                    Actor: string.IsNullOrWhiteSpace(actorEmail) ? targetEmail : actorEmail,
                    Target: targetEmail,
                    Resource: requestedScope,
                    TicketNumber: null,
                    Outcome: outcome,
                    Detail: detail),
                cancellationToken);
        }
    }

    private static string LocalPart(string email)
    {
        var at = email.IndexOf('@');
        return at > 0 ? email[..at] : email;
    }
}
