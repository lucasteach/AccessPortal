using Guichet.Acces.Application.Auditing;
using Guichet.Acces.Application.Directory;
using Guichet.Acces.Application.Localization;
using Guichet.Acces.Application.Notifications;
using Guichet.Acces.Domain.Compliance;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Application.Compliance;

public sealed record RecertificationCycleResult(
    int CampaignsOpened,
    int CampaignsCompleted,
    int AutoRevocations,
    DateTimeOffset RanAt);

public sealed class RecertificationService(
    IRecertificationStore store,
    IDirectoryGroupReader directory,
    IDirectoryMembershipWriter writer,
    INotificationStore notifications,
    IAuditLog audit,
    IOptions<RecertificationOptions> options,
    TimeProvider clock,
    ILogger<RecertificationService> logger,
    IPortalLanguageProvider? languageProvider = null)
{
    private readonly RecertificationOptions _options = options.Value;

    private string CurrentLanguage => languageProvider?.CurrentLanguage ?? GuichetLocalizer.DefaultLanguage;

    public async Task<RecertificationCampaign> OpenCampaignAsync(
        string name,
        string scopePattern,
        int windowDays,
        RecertificationExpiryAction expiryAction,
        string defaultReviewerEmail,
        CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow();
        var campaign = new RecertificationCampaign(
            Id: $"REC-{now:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}",
            Name: string.IsNullOrWhiteSpace(name) ? "Campagne de recertification" : name.Trim(),
            ScopePattern: string.IsNullOrWhiteSpace(scopePattern) ? "*" : scopePattern.Trim(),
            OpenedAt: now,
            DueAt: now.AddDays(Math.Clamp(windowDays, 1, 180)),
            ExpiryAction: expiryAction,
            Status: RecertificationCampaignStatus.Active);

        await store.SaveCampaignAsync(campaign, cancellationToken);

        var snapshot = await directory.ReadGroupsAsync(cancellationToken);
        var matchingGroups = snapshot.Groups
            .Where(g => MatchesPattern(g.Name, campaign.ScopePattern))
            .ToArray();

        var notifiedReviewers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var itemCount = 0;

        foreach (var summary in matchingGroups)
        {
            var details = await directory.ReadGroupAsync(summary.Name, cancellationToken);
            if (details is null)
            {
                continue;
            }

            var reviewer = !string.IsNullOrWhiteSpace(summary.OwnerAccountName)
                ? (summary.OwnerAccountName.Contains('@') ? summary.OwnerAccountName : defaultReviewerEmail)
                : defaultReviewerEmail;

            foreach (var member in details.Members)
            {
                var item = new RecertificationItem(
                    Id: Guid.NewGuid().ToString("N"),
                    CampaignId: campaign.Id,
                    GroupName: details.Group.Name,
                    MemberIdentity: member.Email ?? member.AccountName,
                    MemberDisplayName: member.DisplayName,
                    ReviewerEmail: reviewer,
                    Decision: RecertificationDecision.Pending);

                await store.SaveItemAsync(item, cancellationToken);
                itemCount++;
            }

            if (notifiedReviewers.Add(reviewer))
            {
                await notifications.AddAsync(
                    new AccessNotification(
                        Id: Guid.NewGuid().ToString("N"),
                        RecipientEmail: reviewer,
                        Title: GuichetLocalizer.Get("notif.recert.open.title", CurrentLanguage, campaign.Name),
                        Body: $"La campagne {campaign.Id} couvrant « {campaign.ScopePattern} » est ouverte jusqu'au {campaign.DueAt:yyyy-MM-dd}.",
                        RequestId: null,
                        Kind: NotificationKind.RequestSubmitted,
                        CreatedAt: now,
                        ReadAt: null,
                        EmailState: "pending",
                        EmailError: null,
                        DedupeKey: $"recert:open:{campaign.Id}:{reviewer.ToLowerInvariant()}",
                        EmailAttempts: 0,
                        EmailNextAttemptAt: now,
                        EmailSentAt: null),
                    cancellationToken);
            }
        }

        await audit.AppendAsync(
            new AuditDraft(
                Actor: "système:recertification",
                Action: "Ouverture de recertification",
                GroupName: campaign.ScopePattern,
                GroupDistinguishedName: null,
                Target: campaign.Id,
                TargetDistinguishedName: null,
                Before: "Aucune campagne active",
                After: $"Campagne active ({itemCount} adhésion(s) à revoir)",
                Reason: campaign.Name,
                Result: "Succès",
                Detail: $"Échéance : {campaign.DueAt:O}, action d'expiration : {campaign.ExpiryAction}."),
            cancellationToken);

        return campaign;
    }

    public async Task<RecertificationItem?> DecideItemAsync(
        string itemId,
        RecertificationDecision decision,
        string reviewerEmail,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        if (decision == RecertificationDecision.Pending)
        {
            throw new InvalidOperationException("La décision doit être Maintenir ou Revoquer.");
        }

        var item = await store.FindItemAsync(itemId, cancellationToken);
        if (item is null)
        {
            return null;
        }

        var now = clock.GetUtcNow();
        var revocationApplied = false;
        string? revocationError = null;

        if (decision == RecertificationDecision.Revoquer)
        {
            var removal = await TryRevokeMembershipAsync(item.GroupName, item.MemberIdentity, cancellationToken);
            revocationApplied = removal.Succeeded;
            revocationError = removal.Error;
        }

        var updated = item with
        {
            Decision = decision,
            DecisionReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(),
            DecidedBy = reviewerEmail.Trim(),
            DecidedAt = now,
            RevocationApplied = revocationApplied,
            RevocationError = revocationError
        };

        await store.SaveItemAsync(updated, cancellationToken);

        await audit.AppendAsync(
            new AuditDraft(
                Actor: reviewerEmail.Trim(),
                Action: "Décision de recertification",
                GroupName: item.GroupName,
                GroupDistinguishedName: null,
                Target: item.MemberIdentity,
                TargetDistinguishedName: null,
                Before: "À recertifier",
                After: decision == RecertificationDecision.Maintenir
                    ? "Accès maintenu"
                    : revocationApplied ? "Accès révoqué" : "Révocation en échec",
                Reason: updated.DecisionReason ?? "Revue périodique d'accès",
                Result: decision == RecertificationDecision.Maintenir || revocationApplied ? "Succès" : "Échec",
                Detail: $"Campagne {item.CampaignId}" + (revocationError is null ? "" : $" · {revocationError}")),
            cancellationToken);

        return updated;
    }

    public async Task<RecertificationCycleResult> ProcessScheduledAndOverdueAsync(
        CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow();
        var campaigns = await store.ListCampaignsAsync(cancellationToken);
        var opened = 0;
        var completed = 0;
        var autoRevocations = 0;

        // 1. Ouverture des campagnes planifiées dont la périodicité est échue.
        foreach (var schedule in _options.Schedules)
        {
            if (string.IsNullOrWhiteSpace(schedule.Name))
            {
                continue;
            }

            var hasActive = campaigns.Any(c =>
                c.Name.Equals(schedule.Name.Trim(), StringComparison.OrdinalIgnoreCase)
                && c.Status == RecertificationCampaignStatus.Active);
            if (hasActive)
            {
                continue;
            }

            var lastOpened = campaigns
                .Where(c => c.Name.Equals(schedule.Name.Trim(), StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(c => c.OpenedAt)
                .FirstOrDefault();

            if (lastOpened is null || lastOpened.OpenedAt.AddDays(Math.Max(1, schedule.FrequencyDays)) <= now)
            {
                await OpenCampaignAsync(
                    schedule.Name,
                    schedule.ScopePattern,
                    schedule.WindowDays,
                    schedule.ExpiryAction,
                    schedule.DefaultReviewerEmail,
                    cancellationToken);
                opened++;
            }
        }

        // 2. Clôture des campagnes échues et application de ExpiryAction sur les éléments sans réponse.
        campaigns = await store.ListCampaignsAsync(cancellationToken);
        foreach (var campaign in campaigns.Where(c => c.Status == RecertificationCampaignStatus.Active && c.DueAt <= now))
        {
            var items = await store.ListItemsAsync(campaign.Id, cancellationToken);
            foreach (var pendingItem in items.Where(i => i.Decision == RecertificationDecision.Pending))
            {
                if (campaign.ExpiryAction == RecertificationExpiryAction.RevocationAutomatique)
                {
                    var decided = await DecideItemAsync(
                        pendingItem.Id,
                        RecertificationDecision.Revoquer,
                        "système:recertification",
                        "Révocation automatique à l'échéance de la campagne sans réponse.",
                        cancellationToken);
                    if (decided?.RevocationApplied == true)
                    {
                        autoRevocations++;
                    }
                }
                else if (campaign.ExpiryAction == RecertificationExpiryAction.NotificationSeulement)
                {
                    await notifications.AddAsync(
                        new AccessNotification(
                            Id: Guid.NewGuid().ToString("N"),
                            RecipientEmail: pendingItem.ReviewerEmail,
                            Title: $"Campagne échue sans décision · {campaign.Id}",
                            Body: $"L'adhésion de {pendingItem.MemberDisplayName} dans « {pendingItem.GroupName} » n'a pas reçu de décision avant le {campaign.DueAt:yyyy-MM-dd}.",
                            RequestId: null,
                            Kind: NotificationKind.RequestEscalated,
                            CreatedAt: now,
                            ReadAt: null,
                            EmailState: "pending",
                            EmailError: null,
                            DedupeKey: $"recert:expired:{campaign.Id}:{pendingItem.Id}",
                            EmailAttempts: 0,
                            EmailNextAttemptAt: now,
                            EmailSentAt: null),
                        cancellationToken);
                }
            }

            await store.SaveCampaignAsync(
                campaign with { Status = RecertificationCampaignStatus.Completed, CompletedAt = now },
                cancellationToken);
            completed++;

            logger.LogInformation(
                "Campagne de recertification {CampaignId} clôturée (action={Action}, révocations={Revocations}).",
                campaign.Id,
                campaign.ExpiryAction,
                autoRevocations);
        }

        return new RecertificationCycleResult(opened, completed, autoRevocations, now);
    }

    private async Task<(bool Succeeded, string? Error)> TryRevokeMembershipAsync(
        string groupName,
        string memberIdentity,
        CancellationToken cancellationToken)
    {
        try
        {
            var details = await directory.ReadGroupAsync(groupName, cancellationToken);
            if (details is null)
            {
                return (false, $"Groupe « {groupName} » introuvable dans l'annuaire.");
            }

            var member = details.Members.FirstOrDefault(m =>
                m.AccountName.Equals(memberIdentity, StringComparison.OrdinalIgnoreCase)
                || (m.Email?.Equals(memberIdentity, StringComparison.OrdinalIgnoreCase) ?? false)
                || m.DistinguishedName.Equals(memberIdentity, StringComparison.OrdinalIgnoreCase));

            if (member is null)
            {
                return (true, null);
            }

            var writeResult = await writer.RemoveMemberAsync(details.Group.Name, member.AccountName, cancellationToken);
            return (writeResult.Succeeded, writeResult.Succeeded ? null : writeResult.Message);
        }
        catch (Exception exception)
        {
            return (false, exception.Message);
        }
    }

    private static bool MatchesPattern(string groupName, string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern) || pattern == "*")
        {
            return true;
        }

        if (pattern.EndsWith('*'))
        {
            return groupName.StartsWith(pattern[..^1], StringComparison.OrdinalIgnoreCase);
        }

        return groupName.Equals(pattern, StringComparison.OrdinalIgnoreCase);
    }
}
