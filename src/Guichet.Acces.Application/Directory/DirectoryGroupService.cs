using Guichet.Acces.Application.Security;

namespace Guichet.Acces.Application.Directory;

public sealed class DirectoryGroupService(
    IDirectoryGroupReader reader,
    ICurrentUserAccessor currentUserAccessor,
    TimeProvider clock)
{
    public async Task<DirectorySnapshot> GetVisibleAsync(CancellationToken cancellationToken = default)
    {
        var user = await currentUserAccessor.GetAsync(cancellationToken);
        if (user is null)
        {
            return new DirectorySnapshot([], clock.GetUtcNow());
        }

        var snapshot = await reader.ReadGroupsAsync(cancellationToken);
        var visible = snapshot.Groups
            .Where(group => CanView(user, group))
            .OrderBy(group => group.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return snapshot with { Groups = visible };
    }

    public async Task<DirectoryGroupDetails?> GetGroupAsync(
        string name,
        CancellationToken cancellationToken = default)
    {
        var user = await currentUserAccessor.GetAsync(cancellationToken);
        if (user is null)
        {
            return null;
        }

        var details = await reader.ReadGroupAsync(name, cancellationToken);
        return details is not null && CanView(user, details.Group) ? details : null;
    }

    private static bool CanView(CurrentUserContext user, DirectoryGroupSummary group) =>
        user.HasRole(AppRoles.Auditor) || user.ManagedGroups.Contains(group.Name);
}
