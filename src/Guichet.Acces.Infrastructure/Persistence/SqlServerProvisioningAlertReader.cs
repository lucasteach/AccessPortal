using Microsoft.Data.SqlClient;
using Guichet.Acces.Application.Approvals;

namespace Guichet.Acces.Infrastructure.Persistence;

public sealed class SqlServerProvisioningAlertReader(SqlServerDatabase database)
    : IProvisioningAlertReader
{
    public Task<ProvisioningAlert> ReadAsync(CancellationToken cancellationToken = default)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT
                SUM(CASE WHEN payload LIKE '%"provisioningState":"Failed"%' THEN 1 ELSE 0 END),
                SUM(CASE WHEN payload LIKE '%"provisioningState":"Drift"%' THEN 1 ELSE 0 END),
                (SELECT TOP 1 id FROM access_requests WHERE payload LIKE '%"provisioningState":"Failed"%' ORDER BY submitted_at),
                (SELECT TOP 1 id FROM access_requests WHERE payload LIKE '%"provisioningState":"Drift"%' ORDER BY submitted_at)
            FROM access_requests
            """;

        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return Task.FromResult(new ProvisioningAlert(0, 0, null, null));
        }

        return Task.FromResult(new ProvisioningAlert(
            checked((int)reader.GetInt64(0)),
            checked((int)reader.GetInt64(1)),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3)));
    }
}
