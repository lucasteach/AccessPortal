using Guichet.Acces.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Guichet.Acces.Web.Health;

public sealed class SqlServerReadinessHealthCheck(
    SqlServerDatabase database,
    ILogger<SqlServerReadinessHealthCheck> logger) : IHealthCheck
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
            command.ExecuteNonQuery();

            return Task.FromResult(HealthCheckResult.Healthy("SQL Server est accessible."));
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "La vérification SQL Server a échoué.");
            return Task.FromResult(HealthCheckResult.Unhealthy(
                "SQL Server est inaccessible.",
                exception));
        }
    }
}
