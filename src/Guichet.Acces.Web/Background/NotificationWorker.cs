using Guichet.Acces.Application.Approvals;
using Guichet.Acces.Application.Maintenance;
using Guichet.Acces.Application.Notifications;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Web.Background;

public sealed class NotificationWorker(
    IServiceScopeFactory scopeFactory,
    IDistributedLeaseStore leaseStore,
    IOptions<DistributedLeaseOptions> leaseOptions,
    IOptions<NotificationOptions> options,
    ILogger<NotificationWorker> logger) : BackgroundService
{
    public const string LeaseName = "worker:notification";

    private readonly NotificationOptions _options = options.Value;
    private readonly DistributedLeaseOptions _leaseOptions = leaseOptions.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(_options.OutboxPollSeconds));

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await RunCycleAsync(stoppingToken);
        }
    }

    public async Task<bool> RunCycleAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var lease = await leaseStore.TryAcquireAsync(
                LeaseName,
                _leaseOptions.ResolveOwnerId(),
                _leaseOptions.ResolveDuration(),
                cancellationToken);
            if (lease is null)
            {
                logger.LogDebug(
                    "Traitement des notifications ignoré : bail distribué « {LeaseName} » détenu par un autre nœud.",
                    LeaseName);
                return false;
            }

            using var scope = scopeFactory.CreateScope();
            var outbox = scope.ServiceProvider.GetRequiredService<NotificationOutboxService>();
            var reminders = scope.ServiceProvider.GetRequiredService<NotificationReminderService>();

            var outboxResult = await outbox.RunAsync(cancellationToken);
            if (outboxResult.Sent > 0 || outboxResult.Failed > 0)
            {
                logger.LogInformation(
                    "Outbox courriel : {Sent} envoyé(s), {Failed} échec(s), {Deferred} différé(s).",
                    outboxResult.Sent,
                    outboxResult.Failed,
                    outboxResult.Deferred);
            }

            var reminderResult = await reminders.RunAsync(cancellationToken);
            if (reminderResult.Sent > 0)
            {
                logger.LogInformation(
                    "Rappels de demandes en attente : {Sent} destinataire(s).",
                    reminderResult.Sent);
            }

            var escalations = scope.ServiceProvider.GetService<ApprovalEscalationService>();
            if (escalations is not null)
            {
                var escalationResult = await escalations.RunAsync(cancellationToken);
                if (escalationResult.Escalated > 0)
                {
                    logger.LogInformation(
                        "Escalades d'approbation multiniveau : {Escalated} demande(s) escaladée(s).",
                        escalationResult.Escalated);
                }
            }

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Le traitement des notifications a échoué.");
            return false;
        }
    }
}
