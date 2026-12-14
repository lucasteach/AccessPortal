namespace Guichet.Acces.Application.Auditing;

public sealed record AuditDraft(
    string Actor,
    string Action,
    string GroupName,
    string? GroupDistinguishedName,
    string Target,
    string? TargetDistinguishedName,
    string Before,
    string After,
    string Reason,
    string Result,
    string? Detail);

public sealed record AuditEntry(
    string Id,
    DateTimeOffset Timestamp,
    string Actor,
    string Action,
    string GroupName,
    string? GroupDistinguishedName,
    string Target,
    string? TargetDistinguishedName,
    string Before,
    string After,
    string Reason,
    string Result,
    string? Detail,
    string PreviousHash,
    string Hash);

public sealed record AuditFilter(
    string? Actor = null,
    string? GroupName = null,
    DateTimeOffset? From = null,
    DateTimeOffset? ToExclusive = null,
    string? Result = null,
    string? Action = null);

public sealed record AuditPage(
    IReadOnlyList<AuditEntry> Entries,
    int Total,
    int SuccessCount,
    int FailureCount,
    int Page,
    int PageSize)
{
    public int PageCount => Total == 0 ? 1 : (Total + PageSize - 1) / PageSize;
}

public interface IAuditLog
{
    Task<AuditEntry> AppendAsync(AuditDraft draft, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AuditEntry>> SnapshotAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AuditEntry>> QueryAsync(
        AuditFilter filter,
        int limit = 500,
        CancellationToken cancellationToken = default);

    Task<AuditPage> QueryPageAsync(
        AuditFilter filter,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default);

    bool VerifyChain();
}
