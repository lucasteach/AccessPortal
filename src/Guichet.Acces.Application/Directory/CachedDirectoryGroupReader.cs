namespace Guichet.Acces.Application.Directory;

public sealed class CachedDirectoryGroupReader(
    IDirectoryGroupReader inner,
    TimeProvider clock,
    TimeSpan duration) : IDirectoryGroupReader, IDirectoryCacheInvalidator
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, CacheEntry<DirectoryGroupDetails>> _details =
        new(StringComparer.OrdinalIgnoreCase);

    private CacheEntry<DirectorySnapshot>? _snapshot;

    public async Task<DirectorySnapshot> ReadGroupsAsync(CancellationToken cancellationToken = default)
    {
        if (duration <= TimeSpan.Zero)
        {
            return await inner.ReadGroupsAsync(cancellationToken);
        }

        if (TryRead(_snapshot, out var cached))
        {
            return cached;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (TryRead(_snapshot, out cached))
            {
                return cached;
            }

            var snapshot = await inner.ReadGroupsAsync(cancellationToken);
            _snapshot = new CacheEntry<DirectorySnapshot>(snapshot, clock.GetUtcNow());
            _details.Clear();
            return snapshot;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<DirectoryGroupDetails?> ReadGroupAsync(
        string name,
        CancellationToken cancellationToken = default)
    {
        if (duration <= TimeSpan.Zero)
        {
            return await inner.ReadGroupAsync(name, cancellationToken);
        }

        if (_details.TryGetValue(name, out var entry) && !IsExpired(entry.StoredAt))
        {
            return entry.Value;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_details.TryGetValue(name, out entry) && !IsExpired(entry.StoredAt))
            {
                return entry.Value;
            }

            var details = await inner.ReadGroupAsync(name, cancellationToken);
            if (details is not null)
            {
                _details[name] = new CacheEntry<DirectoryGroupDetails>(details, clock.GetUtcNow());
            }

            return details;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlySet<string>> GetManagedGroupsAsync(
        string accountName,
        CancellationToken cancellationToken = default) =>
        await inner.GetManagedGroupsAsync(accountName, cancellationToken);

    public void Invalidate()
    {
        _gate.Wait();
        try
        {
            _snapshot = null;
            _details.Clear();
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool TryRead<T>(CacheEntry<T>? entry, out T value)
    {
        if (entry is not null && !IsExpired(entry.StoredAt))
        {
            value = entry.Value;
            return true;
        }

        value = default!;
        return false;
    }

    private bool IsExpired(DateTimeOffset storedAt) => clock.GetUtcNow() - storedAt >= duration;

    private sealed record CacheEntry<T>(T Value, DateTimeOffset StoredAt);
}
