using Guichet.Acces.Application.Approvals;

namespace Guichet.Acces.Infrastructure.Persistence;

public sealed class SqliteProvisioningAlertReader(SqliteDatabase database)
    : IProvisioningAlertReader
{
    public Task<ProvisioningAlert> ReadAsync(CancellationToken cancellationToken = default)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT
                COALESCE(SUM(CASE
                    WHEN json_extract(payload, '$.provisioningState') = 'Failed'
                    THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE
                    WHEN json_extract(payload, '$.provisioningState') = 'Drift'
                    THEN 1 ELSE 0 END), 0),
                MIN(CASE
                    WHEN json_extract(payload, '$.provisioningState') = 'Failed'
                    THEN id END),
                MIN(CASE
                    WHEN json_extract(payload, '$.provisioningState') = 'Drift'
                    THEN id END)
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
