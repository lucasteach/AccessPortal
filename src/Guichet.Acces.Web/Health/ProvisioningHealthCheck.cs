using Guichet.Acces.Application.Approvals;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Guichet.Acces.Web.Health;

public sealed class ProvisioningHealthCheck(
    IProvisioningAlertReader alerts,
    ILogger<ProvisioningHealthCheck> logger) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var alert = await alerts.ReadAsync(cancellationToken);
            if (!alert.Any)
            {
                return HealthCheckResult.Healthy(
                    "Aucun échec de provisionnement ni dérive d'adhésion.");
            }

            var details = new List<string>();
            if (alert.Failed > 0)
            {
                details.Add(
                    $"{alert.Failed} échec(s) de provisionnement"
                    + (alert.FailedExampleId is null ? "" : $" (ex. {alert.FailedExampleId})"));
            }

            if (alert.Drift > 0)
            {
                details.Add(
                    $"{alert.Drift} dérive(s) d'adhésion"
                    + (alert.DriftExampleId is null ? "" : $" (ex. {alert.DriftExampleId})"));
            }

            return HealthCheckResult.Degraded(string.Join(" ; ", details) + ".");
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "La vérification du provisionnement a échoué.");
            return HealthCheckResult.Unhealthy(
                "L'état du provisionnement est illisible.",
                exception);
        }
    }
}
