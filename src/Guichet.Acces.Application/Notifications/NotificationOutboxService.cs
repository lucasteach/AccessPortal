using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Application.Notifications;

public sealed record OutboxRunResult(int Sent, int Failed, int Deferred, DateTimeOffset RanAt);

public sealed class NotificationOutboxService(
    INotificationStore store,
    IEmailSender emailSender,
    IOptions<EmailOptions> emailOptions,
    IOptions<NotificationOptions> notificationOptions,
    TimeProvider clock,
    ILogger<NotificationOutboxService> logger)
{
    private readonly EmailOptions _email = emailOptions.Value;
    private readonly NotificationOptions _notifications = notificationOptions.Value;

    public async Task<OutboxRunResult> RunAsync(CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow();
        if (!_email.Enabled)
        {
            return new OutboxRunResult(0, 0, 0, now);
        }

        var due = await store.ListDueEmailAsync(now, _notifications.BatchSize, cancellationToken);
        var sent = 0;
        var failed = 0;

        foreach (var notification in due)
        {
            var attempts = notification.EmailAttempts + 1;
            try
            {
                await emailSender.SendAsync(
                    notification.RecipientEmail,
                    notification.Title,
                    notification.Body,
                    cancellationToken);

                await store.MarkEmailAttemptAsync(
                    notification.Id,
                    "sent",
                    null,
                    null,
                    clock.GetUtcNow(),
                    attempts,
                    cancellationToken);

                sent++;
            }
            catch (Exception exception)
            {
                var exhausted = attempts >= _email.MaxAttempts;
                DateTimeOffset? nextAttempt = exhausted
                    ? null
                    : clock.GetUtcNow().AddMinutes(_email.RetryMinutes);

                await store.MarkEmailAttemptAsync(
                    notification.Id,
                    "failed",
                    exception.Message,
                    nextAttempt,
                    null,
                    attempts,
                    cancellationToken);

                failed++;
                logger.LogWarning(
                    exception,
                    "Échec de la relance du courriel {NotificationId}, tentative {Attempts}/{MaxAttempts}.",
                    notification.Id,
                    attempts,
                    _email.MaxAttempts);
            }
        }

        return new OutboxRunResult(sent, failed, due.Count - sent - failed, now);
    }
}
