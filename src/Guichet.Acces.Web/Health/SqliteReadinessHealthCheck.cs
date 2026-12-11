using Guichet.Acces.Infrastructure.Persistence;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Guichet.Acces.Web.Health;

public sealed class SqliteReadinessHealthCheck(
    SqliteDatabase database,
    ILogger<SqliteReadinessHealthCheck> logger) : IHealthCheck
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
            var result = command.ExecuteScalar();

            return Task.FromResult(result is not null
                ? HealthCheckResult.Healthy("SQLite répond.")
                : HealthCheckResult.Unhealthy("SQLite n'a retourné aucun résultat."));
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "La vérification SQLite a échoué.");
            return Task.FromResult(HealthCheckResult.Unhealthy(
                "SQLite est inaccessible.",
                exception));
        }
    }
}
