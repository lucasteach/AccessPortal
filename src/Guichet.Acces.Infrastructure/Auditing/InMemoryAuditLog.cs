using Guichet.Acces.Application.Auditing;

namespace Guichet.Acces.Infrastructure.Auditing;

public sealed class InMemoryAuditLog(TimeProvider clock) : IAuditLog
{
    private const string Genesis = "GENESE";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<AuditEntry> _entries = [];

    public async Task<AuditEntry> AppendAsync(
        AuditDraft draft,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var id = Guid.NewGuid().ToString("N");
            var timestamp = clock.GetUtcNow();
            var previousHash = _entries.Count == 0 ? Genesis : _entries[^1].Hash;
            var hash = AuditHash.Compute(
                id,
                timestamp,
                draft.Actor,
                draft.Action,
                draft.GroupName,
                draft.GroupDistinguishedName,
                draft.Target,
                draft.TargetDistinguishedName,
                draft.Before,
                draft.After,
                draft.Reason,
                draft.Result,
                draft.Detail,
                previousHash);

            var entry = new AuditEntry(
                id,
                timestamp,
                draft.Actor,
                draft.Action,
                draft.GroupName,
                draft.GroupDistinguishedName,
                draft.Target,
                draft.TargetDistinguishedName,
                draft.Before,
                draft.After,
                draft.Reason,
                draft.Result,
                draft.Detail,
                previousHash,
                hash);

            _entries.Add(entry);
            return entry;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<AuditEntry>> SnapshotAsync(
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return _entries.ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<AuditEntry>> QueryAsync(
        AuditFilter filter,
        int limit = 500,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            IEnumerable<AuditEntry> query = _entries;

            if (!string.IsNullOrWhiteSpace(filter.Actor))
            {
                query = query.Where(entry =>
                    entry.Actor.Contains(filter.Actor.Trim(), StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrWhiteSpace(filter.GroupName))
            {
                query = query.Where(entry =>
                    entry.GroupName.Contains(filter.GroupName.Trim(), StringComparison.OrdinalIgnoreCase));
            }

            if (filter.From is { } from)
            {
                query = query.Where(entry => entry.Timestamp >= from);
            }

            if (filter.ToExclusive is { } to)
            {
                query = query.Where(entry => entry.Timestamp < to);
            }

            if (!string.IsNullOrWhiteSpace(filter.Result))
            {
                query = query.Where(entry =>
                    entry.Result.Equals(filter.Result.Trim(), StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrWhiteSpace(filter.Action))
            {
                query = query.Where(entry =>
                    entry.Action.Contains(filter.Action.Trim(), StringComparison.OrdinalIgnoreCase));
            }

            var ordered = query
                .OrderByDescending(entry => entry.Timestamp)
                .ThenByDescending(entry => entry.Id, StringComparer.Ordinal);

            return (limit > 0 ? ordered.Take(limit) : ordered).ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<AuditPage> QueryPageAsync(
        AuditFilter filter,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var filtered = ApplyFilter(filter).ToArray();
            var size = Math.Clamp(pageSize, 1, 500);
            var pageCount = filtered.Length == 0 ? 1 : (filtered.Length + size - 1) / size;
            var currentPage = Math.Min(Math.Max(1, page), pageCount);
            var failures = filtered.Count(entry => IsFailure(entry.Result));

            return new AuditPage(
                filtered.Skip((currentPage - 1) * size).Take(size).ToArray(),
                filtered.Length,
                filtered.Length - failures,
                failures,
                currentPage,
                size);
        }
        finally
        {
            _gate.Release();
        }
    }

    private IEnumerable<AuditEntry> ApplyFilter(AuditFilter filter)
    {
        IEnumerable<AuditEntry> query = _entries;

        if (!string.IsNullOrWhiteSpace(filter.Actor))
        {
            query = query.Where(entry =>
                entry.Actor.Contains(filter.Actor.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(filter.GroupName))
        {
            query = query.Where(entry =>
                entry.GroupName.Contains(filter.GroupName.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        if (filter.From is { } from)
        {
            query = query.Where(entry => entry.Timestamp >= from);
        }

        if (filter.ToExclusive is { } to)
        {
            query = query.Where(entry => entry.Timestamp < to);
        }

        if (!string.IsNullOrWhiteSpace(filter.Result))
        {
            query = query.Where(entry =>
                entry.Result.Equals(filter.Result.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(filter.Action))
        {
            query = query.Where(entry =>
                entry.Action.Contains(filter.Action.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        return query
            .OrderByDescending(entry => entry.Timestamp)
            .ThenByDescending(entry => entry.Id, StringComparer.Ordinal);
    }

    private static bool IsFailure(string result) =>
        result.Contains("échec", StringComparison.OrdinalIgnoreCase)
        || result.Contains("refus", StringComparison.OrdinalIgnoreCase)
        || result.Contains("erreur", StringComparison.OrdinalIgnoreCase)
        || result.Contains("rejet", StringComparison.OrdinalIgnoreCase);

    public bool VerifyChain()
    {
        _gate.Wait();
        try
        {
            var previousHash = Genesis;
            foreach (var entry in _entries)
            {
                var expected = AuditHash.Compute(entry, previousHash);

                if (!entry.PreviousHash.Equals(previousHash, StringComparison.Ordinal)
                    || !entry.Hash.Equals(expected, StringComparison.Ordinal))
                {
                    return false;
                }

                previousHash = entry.Hash;
            }

            return true;
        }
        finally
        {
            _gate.Release();
        }
    }
}
