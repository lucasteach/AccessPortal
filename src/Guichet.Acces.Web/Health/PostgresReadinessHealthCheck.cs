using Guichet.Acces.Infrastructure.Persistence;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Guichet.Acces.Web.Health;

public sealed class PostgresReadinessHealthCheck(
    PostgresDatabase database,
    ILogger<PostgresReadinessHealthCheck> logger) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var connection = database.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1";
            command.ExecuteScalar();

            return Task.FromResult(HealthCheckResult.Healthy("PostgreSQL est accessible."));
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "La vérification PostgreSQL a échoué.");
            return Task.FromResult(HealthCheckResult.Unhealthy(
                "PostgreSQL est inaccessible.",
                exception));
        }
    }
}
