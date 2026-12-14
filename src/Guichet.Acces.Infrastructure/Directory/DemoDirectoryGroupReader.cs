using Guichet.Acces.Application.Directory;

namespace Guichet.Acces.Infrastructure.Directory;

public sealed class DemoDirectoryGroupReader(DemoDirectoryStore store) : IDirectoryGroupReader
{
    public Task<DirectorySnapshot> ReadGroupsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(store.Snapshot());

    public Task<DirectoryGroupDetails?> ReadGroupAsync(
        string name,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(store.GetGroup(name));

    public Task<IReadOnlySet<string>> GetManagedGroupsAsync(
        string accountName,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());
}
