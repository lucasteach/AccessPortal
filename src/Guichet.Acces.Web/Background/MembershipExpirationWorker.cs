using Guichet.Acces.Application.Expirations;
using Guichet.Acces.Application.Maintenance;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Web.Background;

public sealed class MembershipExpirationWorker(
    IServiceScopeFactory scopeFactory,
    IDistributedLeaseStore leaseStore,
    IOptions<DistributedLeaseOptions> leaseOptions,
    IOptions<ExpirationOptions> options,
    ILogger<MembershipExpirationWorker> logger) : BackgroundService
{
    public const string LeaseName = "worker:expiration";

    private readonly ExpirationOptions _options = options.Value;
    private readonly DistributedLeaseOptions _leaseOptions = leaseOptions.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            logger.LogInformation("Le balayage automatique des expirations est désactivé.");
            return;
        }

        if (_options.RunOnStartup)
        {
            await RunCycleAsync(stoppingToken);
        }

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(_options.SweepMinutes));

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
                    "Balayage des expirations ignoré : bail distribué « {LeaseName} » détenu par un autre nœud.",
                    LeaseName);
                return false;
            }

            using var scope = scopeFactory.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<MembershipExpirationService>();
            var result = await service.RunAsync(cancellationToken);

            if (result.Ran)
            {
                logger.LogInformation(
                    "Balayage des expirations : {Notices} préavis, {Removed} retraits, {Failed} échecs.",
                    result.NoticesSent,
                    result.Removed,
                    result.Failed);
            }
            else
            {
                logger.LogInformation("Balayage des expirations ignoré : {Reason}", result.SkippedReason);
            }

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Le balayage automatique des expirations a échoué.");
            return false;
        }
    }
}
