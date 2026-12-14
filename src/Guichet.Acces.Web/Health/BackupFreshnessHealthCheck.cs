using Guichet.Acces.Application.Maintenance;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Web.Health;

public sealed class BackupFreshnessHealthCheck(
    IBackupService backups,
    IOptions<BackupOptions> options,
    TimeProvider clock) : IHealthCheck
{
    private readonly BackupOptions _options = options.Value;

    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        if (!_options.Enabled)
        {
            return Task.FromResult(HealthCheckResult.Healthy("Sauvegardes automatiques désactivées."));
        }

        var latest = backups.GetLatest();
        if (latest is null)
        {
            return Task.FromResult(HealthCheckResult.Degraded("Aucune sauvegarde vérifiée disponible."));
        }

        var age = clock.GetUtcNow() - latest.LastWriteAtUtc;
        var limit = TimeSpan.FromHours(_options.MaxAgeHours);

        return Task.FromResult(age <= limit
            ? HealthCheckResult.Healthy(
                $"Dernière sauvegarde il y a {Math.Round(age.TotalHours, 1)} heure(s).")
            : HealthCheckResult.Degraded(
                $"La dernière sauvegarde date de {Math.Round(age.TotalHours, 1)} heure(s)."));
    }
}
