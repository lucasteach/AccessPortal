namespace Guichet.Acces.Application.Maintenance;

public sealed class DistributedLeaseOptions
{
    public string? InstanceId { get; set; }

    public int DefaultDurationSeconds { get; set; } = 300;

    public string ResolveOwnerId() =>
        !string.IsNullOrWhiteSpace(InstanceId)
            ? InstanceId.Trim()
            : $"{Environment.MachineName}:{Environment.ProcessId}";

    public TimeSpan ResolveDuration() =>
        TimeSpan.FromSeconds(Math.Clamp(DefaultDurationSeconds, 15, 3600));
}

public interface IDistributedLease : IAsyncDisposable
{
    string LeaseName { get; }

    string OwnerId { get; }

    DateTimeOffset AcquiredAt { get; }

    DateTimeOffset ExpiresAt { get; }

    Task<bool> RenewAsync(TimeSpan duration, CancellationToken cancellationToken = default);
}

public interface IDistributedLeaseStore
{
    Task<IDistributedLease?> TryAcquireAsync(
        string leaseName,
        string ownerId,
        TimeSpan duration,
        CancellationToken cancellationToken = default);

    Task<bool> RenewAsync(
        string leaseName,
        string ownerId,
        TimeSpan duration,
        CancellationToken cancellationToken = default);

    Task ReleaseAsync(
        string leaseName,
        string ownerId,
        CancellationToken cancellationToken = default);
}
