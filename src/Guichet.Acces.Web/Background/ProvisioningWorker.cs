using Guichet.Acces.Application.Approvals;
using Guichet.Acces.Application.Maintenance;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Web.Background;

public sealed class ProvisioningWorker(
    IServiceScopeFactory scopeFactory,
    IDistributedLeaseStore leaseStore,
    IOptions<DistributedLeaseOptions> leaseOptions,
    IOptions<ProvisioningOptions> options,
    ILogger<ProvisioningWorker> logger) : BackgroundService
{
    public const string LeaseName = "worker:provisioning";

    private readonly ProvisioningOptions _options = options.Value;
    private readonly DistributedLeaseOptions _leaseOptions = leaseOptions.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            logger.LogInformation("La réconciliation des adhésions est désactivée.");
            return;
        }

        if (_options.RunOnStartup)
        {
            await RunCycleAsync(stoppingToken);
        }

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(_options.ReconcileMinutes));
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
                    "Réconciliation des adhésions ignorée : bail distribué « {LeaseName} » détenu par un autre nœud.",
                    LeaseName);
                return false;
            }

            using var scope = scopeFactory.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<IAccessProvisioningService>();
            var result = await service.ReconcileAsync(cancellationToken);

            logger.LogInformation(
                "Réconciliation des adhésions : {Applied} appliquée(s), {Verified} vérifiée(s), "
                + "{Drift} dérive(s), {Failed} échec(s).",
                result.Applied,
                result.Verified,
                result.Drift,
                result.Failed);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "La réconciliation des adhésions a échoué.");
            return false;
        }
    }
}
