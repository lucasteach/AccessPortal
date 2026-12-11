using Guichet.Acces.Domain.AccessRequests;

namespace Guichet.Acces.Application.Notifications;

public enum NotificationKind
{
    RequestSubmitted,
    RequestApproved,
    RequestRefused,
    MembershipExpiring,
    MembershipExpired,
    MembershipExpirationFailed,
    RequestEscalated
}

public sealed record AccessNotification(
    string Id,
    string RecipientEmail,
    string Title,
    string Body,
    string? RequestId,
    NotificationKind Kind,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ReadAt,
    string EmailState,
    string? EmailError,
    string? DedupeKey = null,
    int EmailAttempts = 0,
    DateTimeOffset? EmailNextAttemptAt = null,
    DateTimeOffset? EmailSentAt = null);

public sealed record SubmitNotification(
    string RecipientEmail,
    string Title,
    string Body,
    string? RequestId,
    NotificationKind Kind);

public interface IAccessRequestNotifier
{
    Task NotifySubmittedAsync(AccessRequest request, CancellationToken cancellationToken = default);

    Task NotifyDecisionAsync(AccessRequest request, CancellationToken cancellationToken = default);

    Task<bool> NotifyReminderAsync(
        AccessRequest request,
        string recipientEmail,
        CancellationToken cancellationToken = default);
}

public interface INotificationStore
{
    Task<bool> AddAsync(AccessNotification notification, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AccessNotification>> ListForAsync(
        string recipientEmail,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AccessNotification>> ListDueEmailAsync(
        DateTimeOffset now,
        int limit,
        CancellationToken cancellationToken = default);

    Task<int> CountUnreadAsync(string recipientEmail, CancellationToken cancellationToken = default);

    Task MarkReadAsync(
        string id,
        string recipientEmail,
        DateTimeOffset now,
        CancellationToken cancellationToken = default);

    Task MarkAllReadAsync(
        string recipientEmail,
        DateTimeOffset now,
        CancellationToken cancellationToken = default);

    Task UpdateEmailAsync(
        string id,
        string state,
        string? error,
        CancellationToken cancellationToken = default);

    Task MarkEmailAttemptAsync(
        string id,
        string state,
        string? error,
        DateTimeOffset? nextAttemptAt,
        DateTimeOffset? sentAt,
        int attempts,
        CancellationToken cancellationToken = default);
}

public sealed class EmailOptions
{
    public bool Enabled { get; set; }
    public string Host { get; set; } = "";
    public int Port { get; set; } = 25;
    public bool UseSsl { get; set; }
    public string From { get; set; } = "";
    public string? UserName { get; set; }
    public string? Password { get; set; }
    public int MaxAttempts { get; set; } = 5;
    public int RetryMinutes { get; set; } = 5;

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();

        if (MaxAttempts is < 1 or > 20)
        {
            errors.Add("Guichet:Email:MaxAttempts doit être compris entre 1 et 20.");
        }

        if (RetryMinutes is < 1 or > 1440)
        {
            errors.Add("Guichet:Email:RetryMinutes doit être compris entre 1 et 1440.");
        }

        if (!Enabled)
        {
            return errors;
        }

        if (string.IsNullOrWhiteSpace(Host))
        {
            errors.Add("Guichet:Email:Host est requis lorsque Guichet:Email:Enabled vaut true.");
        }

        if (Port is < 1 or > 65535)
        {
            errors.Add("Guichet:Email:Port doit être compris entre 1 et 65535.");
        }

        if (string.IsNullOrWhiteSpace(From))
        {
            errors.Add("Guichet:Email:From est requis lorsque Guichet:Email:Enabled vaut true.");
        }

        return errors;
    }
}

public interface IEmailSender
{
    Task SendAsync(
        string recipientEmail,
        string subject,
        string body,
        CancellationToken cancellationToken = default);
}

public sealed class NotificationOptions
{
    public bool RemindersEnabled { get; set; } = true;

    public int ReminderAfterHours { get; set; } = 24;

    public int OutboxPollSeconds { get; set; } = 60;

    public int BatchSize { get; set; } = 50;

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();

        if (ReminderAfterHours is < 1 or > 720)
        {
            errors.Add("Guichet:Notifications:ReminderAfterHours doit être compris entre 1 et 720.");
        }

        if (OutboxPollSeconds is < 5 or > 3600)
        {
            errors.Add("Guichet:Notifications:OutboxPollSeconds doit être compris entre 5 et 3600.");
        }

        if (BatchSize is < 1 or > 1000)
        {
            errors.Add("Guichet:Notifications:BatchSize doit être compris entre 1 et 1000.");
        }

        return errors;
    }
}
