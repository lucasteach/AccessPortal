using Guichet.Acces.Domain.AccessRequests;

namespace Guichet.Acces.Application.Approvals;

public interface IAccessRequestRepository
{
    Task<IReadOnlyList<AccessRequest>> ListAsync(CancellationToken cancellationToken = default);

    Task<AccessRequest?> FindAsync(string id, CancellationToken cancellationToken = default);

    Task SaveAsync(AccessRequest request, CancellationToken cancellationToken = default);
}

public sealed record QueueStats(
    int Pending,
    int Overdue,
    int DecidedThisWeek,
    int PermanentRoles,
    TimeSpan? MedianPendingAge);
