using Guichet.Acces.Application.Entra;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Guichet.Acces.Web.Health;

public sealed class GraphReadinessHealthCheck(
    IEntraGraphConnector connector,
    ILogger<GraphReadinessHealthCheck> logger) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var message = await connector.CheckConnectivityAsync(cancellationToken);
            return HealthCheckResult.Healthy(message);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "La vérification Microsoft Graph a échoué.");
            return HealthCheckResult.Unhealthy(
                "Microsoft Graph est inaccessible.",
                exception);
        }
    }
}
