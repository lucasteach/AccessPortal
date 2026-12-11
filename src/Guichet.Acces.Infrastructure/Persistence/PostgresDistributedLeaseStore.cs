using Guichet.Acces.Application.Maintenance;

namespace Guichet.Acces.Infrastructure.Persistence;

public sealed class PostgresDistributedLeaseStore(
    PostgresDatabase database,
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
            INSERT INTO distributed_leases (lease_name, owner_id, acquired_at, expires_at)
            VALUES (@name, @owner, @now, @expires)
            ON CONFLICT (lease_name) DO UPDATE SET
                owner_id = EXCLUDED.owner_id,
                acquired_at = EXCLUDED.acquired_at,
                expires_at = EXCLUDED.expires_at
            WHERE distributed_leases.expires_at <= EXCLUDED.acquired_at
               OR distributed_leases.owner_id = EXCLUDED.owner_id;
            """;
        command.Parameters.AddWithValue("@name", leaseName);
        command.Parameters.AddWithValue("@owner", ownerId);
        command.Parameters.AddWithValue("@now", now);
        command.Parameters.AddWithValue("@expires", expiresAt);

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
        command.Parameters.AddWithValue("@now", now);
        command.Parameters.AddWithValue("@expires", expiresAt);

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
