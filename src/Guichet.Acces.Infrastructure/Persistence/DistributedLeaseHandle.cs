using Guichet.Acces.Application.Maintenance;

namespace Guichet.Acces.Infrastructure.Persistence;

internal sealed class DistributedLeaseHandle(
    IDistributedLeaseStore store,
    TimeProvider clock,
    string leaseName,
    string ownerId,
    DateTimeOffset acquiredAt,
    DateTimeOffset expiresAt) : IDistributedLease
{
    private int _released;

    public string LeaseName { get; } = leaseName;

    public string OwnerId { get; } = ownerId;

    public DateTimeOffset AcquiredAt { get; } = acquiredAt;

    public DateTimeOffset ExpiresAt { get; private set; } = expiresAt;

    public async Task<bool> RenewAsync(TimeSpan duration, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _released) != 0)
        {
            return false;
        }

        var renewed = await store.RenewAsync(LeaseName, OwnerId, duration, cancellationToken);
        if (renewed)
        {
            ExpiresAt = clock.GetUtcNow().Add(duration);
        }

        return renewed;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0)
        {
            return;
        }

        await store.ReleaseAsync(LeaseName, OwnerId);
    }
}
