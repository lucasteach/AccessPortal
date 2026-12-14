using Guichet.Acces.Application.Directory;

namespace Guichet.Acces.Application.Expirations;

public enum MembershipExpirationStatus
{
    Scheduled,
    Completed,
    Cancelled
}

public sealed record MembershipExpiration(
    string Id,
    string GroupName,
    string MemberIdentity,
    string MemberDisplayName,
    DateTimeOffset EndsAt,
    string Reason,
    MembershipExpirationStatus Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? NoticeSentAt,
    DateTimeOffset? CompletedAt,
    string? LastError,
    DateTimeOffset? CancelledAt = null,
    string? CancellationReason = null)
{
    public bool IsActive => Status == MembershipExpirationStatus.Scheduled;

    public bool IsClosed => Status != MembershipExpirationStatus.Scheduled;
}

public sealed record ExpirationScheduleResult(bool Succeeded, string Message)
{
    public static ExpirationScheduleResult Failure(string message) => new(false, message);
}

public sealed record ExpirationRunResult(
    int NoticesSent,
    int Removed,
    int Failed,
    DateTimeOffset RanAt,
    string? SkippedReason = null)
{
    public bool Ran => SkippedReason is null;
}

public enum ExpirationNoticeKind
{
    Approaching,
    Removed,
    RemovalFailed
}

public interface IMembershipExpirationStore
{
    Task<IReadOnlyList<MembershipExpiration>> ListAsync(
        CancellationToken cancellationToken = default);

    Task<MembershipExpiration?> FindAsync(
        string id,
        CancellationToken cancellationToken = default);

    Task<MembershipExpiration?> FindActiveAsync(
        string groupName,
        string memberIdentity,
        CancellationToken cancellationToken = default);

    Task SaveAsync(
        MembershipExpiration expiration,
        CancellationToken cancellationToken = default);
}

public interface IMembershipExpirationNotifier
{
    Task NotifyAsync(
        string recipientEmail,
        DirectoryGroupSummary group,
        string memberDisplayName,
        string memberIdentity,
        DateTimeOffset endsAt,
        ExpirationNoticeKind kind,
        string? detail = null,
        CancellationToken cancellationToken = default);
}

public sealed class ExpirationOptions
{
    public bool Enabled { get; set; }

    public bool RunOnStartup { get; set; }

    public int NoticeDays { get; set; } = 7;

    public int SweepMinutes { get; set; } = 60;

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();

        if (NoticeDays is < 1 or > 90)
        {
            errors.Add("Guichet:Expirations:NoticeDays doit être compris entre 1 et 90.");
        }

        if (SweepMinutes is < 1 or > 1440)
        {
            errors.Add("Guichet:Expirations:SweepMinutes doit être compris entre 1 et 1440.");
        }

        return errors;
    }
}
