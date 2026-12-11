using Guichet.Acces.Application.Maintenance;

namespace Guichet.Acces.Infrastructure.Persistence;

public sealed class SqlServerDistributedLeaseStore(
    SqlServerDatabase database,
    TimeProvider clock) : IDistributedLeaseStore
{
    public Task<IDistributedLease?> TryAcquireAsync(
        string leaseName,
        string ownerId,
        TimeSpan duration,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseName);
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerId);

        var now = clock.GetUtcNow();
        var expiresAt = now.Add(duration);

        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            MERGE distributed_leases WITH (HOLDLOCK) AS target
            USING (SELECT @name AS lease_name, @owner AS owner_id, @now AS acquired_at, @expires AS expires_at) AS source
            ON target.lease_name = source.lease_name
            WHEN MATCHED AND (target.expires_at <= source.acquired_at OR target.owner_id = source.owner_id) THEN
                UPDATE SET
                    owner_id = source.owner_id,
                    acquired_at = source.acquired_at,
                    expires_at = source.expires_at
            WHEN NOT MATCHED THEN
                INSERT (lease_name, owner_id, acquired_at, expires_at)
                VALUES (source.lease_name, source.owner_id, source.acquired_at, source.expires_at);
            """;
        command.Parameters.AddWithValue("@name", leaseName);
        command.Parameters.AddWithValue("@owner", ownerId);
        command.Parameters.AddWithValue("@now", now.UtcDateTime);
        command.Parameters.AddWithValue("@expires", expiresAt.UtcDateTime);

        var affected = command.ExecuteNonQuery();
        if (affected <= 0)
        {
            return Task.FromResult<IDistributedLease?>(null);
        }

        return Task.FromResult<IDistributedLease?>(
            new DistributedLeaseHandle(this, clock, leaseName, ownerId, now, expiresAt));
    }

    public Task<bool> RenewAsync(
        string leaseName,
        string ownerId,
        TimeSpan duration,
        CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow();
        var expiresAt = now.Add(duration);

        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE distributed_leases
            SET expires_at = @expires
            WHERE lease_name = @name
              AND owner_id = @owner
              AND expires_at > @now;
            """;
        command.Parameters.AddWithValue("@name", leaseName);
        command.Parameters.AddWithValue("@owner", ownerId);
        command.Parameters.AddWithValue("@now", now.UtcDateTime);
        command.Parameters.AddWithValue("@expires", expiresAt.UtcDateTime);

        return Task.FromResult(command.ExecuteNonQuery() > 0);
    }

    public Task ReleaseAsync(
        string leaseName,
        string ownerId,
        CancellationToken cancellationToken = default)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            DELETE FROM distributed_leases
            WHERE lease_name = @name AND owner_id = @owner;
            """;
        command.Parameters.AddWithValue("@name", leaseName);
        command.Parameters.AddWithValue("@owner", ownerId);
        command.ExecuteNonQuery();
        return Task.CompletedTask;
    }
}
