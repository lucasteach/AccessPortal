using Guichet.Acces.Application.Compliance;
using Guichet.Acces.Application.Maintenance;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Web.Background;

public sealed class RecertificationWorker(
    IServiceScopeFactory scopeFactory,
    IDistributedLeaseStore leaseStore,
    IOptions<DistributedLeaseOptions> leaseOptions,
    IOptions<RecertificationOptions> options,
    ILogger<RecertificationWorker> logger) : BackgroundService
{
    public const string LeaseName = "worker:recertification";

    private readonly RecertificationOptions _options = options.Value;
    private readonly DistributedLeaseOptions _leaseOptions = leaseOptions.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            logger.LogInformation("Les campagnes automatiques de recertification sont désactivées.");
            return;
        }

        if (_options.RunOnStartup)
        {
            await RunCycleAsync(stoppingToken);
        }

        var interval = TimeSpan.FromMinutes(Math.Clamp(_options.CheckMinutes, 1, 1440));
        using var timer = new PeriodicTimer(interval);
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
                    "Cycle de recertification ignoré : bail distribué « {LeaseName} » détenu par un autre nœud.",
                    LeaseName);
                return false;
            }

            using var scope = scopeFactory.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<RecertificationService>();
            var result = await service.ProcessScheduledAndOverdueAsync(cancellationToken);

            if (result.CampaignsOpened > 0 || result.CampaignsCompleted > 0 || result.AutoRevocations > 0)
            {
                logger.LogInformation(
                    "Recertification : {Opened} ouverte(s), {Completed} clôturée(s), {Revocations} révocation(s) automatique(s).",
                    result.CampaignsOpened,
                    result.CampaignsCompleted,
                    result.AutoRevocations);
            }

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Le cycle automatique de recertification a échoué.");
            return false;
        }
    }
}
