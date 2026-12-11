using Guichet.Acces.Application.Maintenance;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Web.Background;

public sealed class BackupWorker(
    IBackupService backups,
    IDistributedLeaseStore leaseStore,
    IOptions<DistributedLeaseOptions> leaseOptions,
    IOptions<BackupOptions> options,
    ILogger<BackupWorker> logger) : BackgroundService
{
    public const string LeaseName = "worker:backup";

    private readonly BackupOptions _options = options.Value;
    private readonly DistributedLeaseOptions _leaseOptions = leaseOptions.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            logger.LogInformation("Les sauvegardes automatiques sont désactivées.");
            return;
        }

        if (_options.RunOnStartup)
        {
            await RunCycleAsync(stoppingToken);
        }

        using var timer = new PeriodicTimer(TimeSpan.FromHours(_options.IntervalHours));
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
                    "Sauvegarde ignorée : bail distribué « {LeaseName} » détenu par un autre nœud.",
                    LeaseName);
                return false;
            }

            var result = await backups.CreateAsync(cancellationToken);
            if (!result.Succeeded)
            {
                logger.LogWarning("Sauvegarde non réalisée : {Message}", result.Message);
            }

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "La tâche de sauvegarde a échoué.");
            return false;
        }
    }
}
