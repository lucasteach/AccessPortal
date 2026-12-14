namespace Guichet.Acces.Application.Entra;

public sealed record EntraGroupSummary(
    string Id,
    string DisplayName,
    string Description,
    bool OnPremisesSyncEnabled,
    bool SecurityEnabled,
    bool MailEnabled)
{
    public string SourceLabel => OnPremisesSyncEnabled ? "Synchronisé AD" : "Entra Cloud";
}

public sealed record EntraGroupWriteResult(
    bool Succeeded,
    string Message,
    bool BlockedHybridSync = false,
    string? RedirectUrl = null);

public sealed record PimEligibility(
    string Id,
    string RoleDefinitionId,
    string RoleDisplayName,
    string PrincipalId,
    string PrincipalUpn,
    string PrincipalDisplayName,
    bool IsPrivileged,
    int MaxActivationHours,
    DateTimeOffset? EligibilityExpiresAt);

public sealed record PimActivationRequest(
    string RoleDefinitionId,
    string RoleDisplayName,
    string PrincipalUpn,
    string Justification,
    string TicketNumber,
    bool MfaConfirmed,
    int DurationHours,
    bool IsPermanentAttempt = false);

public sealed record PimActivationRecord(
    string Id,
    string RoleDefinitionId,
    string RoleDisplayName,
    string PrincipalUpn,
    string Justification,
    string TicketNumber,
    bool MfaConfirmed,
    DateTimeOffset ActivatedAt,
    DateTimeOffset? ExpiresAt,
    string Status,
    bool IsBreakGlass);

public sealed record PimActivationResult(
    bool Succeeded,
    string Message,
    bool BlockedByPermanentPolicy = false,
    PimActivationRecord? Record = null);

public sealed record AccessPackageSummary(
    string Id,
    string DisplayName,
    string CatalogName,
    string Description,
    int ExpirationDays,
    bool RequiresApproval,
    string ManagerDisplayName);

public sealed record AccessPackageRequestResult(
    bool Succeeded,
    string Message,
    string? AssignmentRequestId = null,
    DateTimeOffset? ExpiresAt = null);

public enum AccessReviewDecisionKind
{
    Pending = 0,
    Approved = 1,
    Denied = 2
}

public sealed record AccessReviewSummary(
    string Id,
    string DisplayName,
    string ScopeName,
    string OwnerUpn,
    DateTimeOffset DueAt,
    string Status,
    int TotalDecisions,
    int PendingDecisions,
    int CertifiedCount,
    int RevokedCount);

public sealed record AccessReviewDecisionItem(
    string Id,
    string ReviewId,
    string PrincipalUpn,
    string PrincipalDisplayName,
    string AccessName,
    AccessReviewDecisionKind Decision,
    string? Justification,
    string? DecidedBy,
    DateTimeOffset? DecidedAt);

public sealed record AccessReviewDecisionResult(
    bool Succeeded,
    string Message,
    AccessReviewDecisionItem? Item = null);

public sealed record SiemEvent(
    string EventId,
    DateTimeOffset TimestampUtc,
    string Severity,
    string Category,
    string Action,
    string Actor,
    string Target,
    string Resource,
    string? TicketNumber,
    string Outcome,
    string Detail);

public interface ISiemEmitter
{
    Task EmitAsync(SiemEvent @event, CancellationToken cancellationToken = default);
}

public interface IEntraGraphConnector
{
    Task<string> CheckConnectivityAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<EntraGroupSummary>> ListGroupsAsync(CancellationToken cancellationToken = default);

    Task<EntraGroupSummary?> GetGroupAsync(string groupIdOrName, CancellationToken cancellationToken = default);

    Task<EntraGroupWriteResult> AddCloudGroupMemberAsync(
        string groupId,
        string memberUpn,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PimEligibility>> ListPimEligibilitiesAsync(
        string? principalUpn = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PimActivationRecord>> ListPimActivationsAsync(
        CancellationToken cancellationToken = default);

    Task<PimActivationRecord> ActivatePimRoleAsync(
        PimActivationRequest request,
        bool isBreakGlass,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AccessPackageSummary>> ListAccessPackagesAsync(
        CancellationToken cancellationToken = default);

    Task<AccessPackageRequestResult> RequestAccessPackageAsync(
        string packageId,
        string requestorUpn,
        string justification,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AccessReviewSummary>> ListAccessReviewsAsync(
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AccessReviewDecisionItem>> ListAccessReviewDecisionsAsync(
        string reviewId,
        CancellationToken cancellationToken = default);

    Task<AccessReviewDecisionItem?> SubmitAccessReviewDecisionAsync(
        string reviewId,
        string decisionId,
        AccessReviewDecisionKind decision,
        string justification,
        string reviewerUpn,
        CancellationToken cancellationToken = default);
}
