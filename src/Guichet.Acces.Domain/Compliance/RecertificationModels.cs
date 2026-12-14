namespace Guichet.Acces.Domain.Compliance;

public enum RecertificationExpiryAction
{
    Aucun,
    NotificationSeulement,
    RevocationAutomatique
}

public enum RecertificationCampaignStatus
{
    Active,
    Completed
}

public enum RecertificationDecision
{
    Pending,
    Maintenir,
    Revoquer
}

public sealed record RecertificationCampaign(
    string Id,
    string Name,
    string ScopePattern,
    DateTimeOffset OpenedAt,
    DateTimeOffset DueAt,
    RecertificationExpiryAction ExpiryAction,
    RecertificationCampaignStatus Status,
    DateTimeOffset? CompletedAt = null);

public sealed record RecertificationItem(
    string Id,
    string CampaignId,
    string GroupName,
    string MemberIdentity,
    string MemberDisplayName,
    string ReviewerEmail,
    RecertificationDecision Decision,
    string? DecisionReason = null,
    string? DecidedBy = null,
    DateTimeOffset? DecidedAt = null,
    bool RevocationApplied = false,
    string? RevocationError = null);
