using Guichet.Acces.Application.Approvals;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Application.Notifications;

public sealed record ReminderRunResult(int Sent, int Skipped, DateTimeOffset RanAt);

public sealed class NotificationReminderService(
    IAccessRequestRepository repository,
    NotificationService notifier,
    IOptions<NotificationOptions> options,
    TimeProvider clock,
    ILogger<NotificationReminderService> logger)
{
    private readonly NotificationOptions _options = options.Value;

    public async Task<ReminderRunResult> RunAsync(CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow();
        if (!_options.RemindersEnabled)
        {
            return new ReminderRunResult(0, 0, now);
        }

        var threshold = now.AddHours(-_options.ReminderAfterHours);
        var pending = (await repository.ListAsync(cancellationToken))
            .Where(request => request.IsPending && request.SubmittedAt <= threshold)
            .ToArray();

        var sent = 0;
        var skipped = 0;
        foreach (var request in pending)
        {
            var recipients = await notifier.GetApproversAsync(request, cancellationToken);
            if (recipients.Count == 0)
            {
                logger.LogWarning(
                    "Aucun approbateur pour le rappel de la demande {RequestId}.",
                    request.Id);
                skipped++;
                continue;
            }

            foreach (var recipient in recipients)
            {
                if (await notifier.NotifyReminderAsync(request, recipient, cancellationToken))
                {
                    sent++;
                }
            }
        }

        return new ReminderRunResult(sent, skipped, now);
    }
}
