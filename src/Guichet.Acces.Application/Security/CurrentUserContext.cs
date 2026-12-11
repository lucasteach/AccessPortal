using Guichet.Acces.Application.Directory;
using Guichet.Acces.Domain.AccessRequests;

namespace Guichet.Acces.Application.Security;

public sealed record CurrentUserContext(
    string Email,
    string DisplayName,
    string Initials,
    IReadOnlySet<string> Roles,
    IReadOnlySet<string> ManagedGroups)
{
    public string AccountName
    {
        get
        {
            var identity = Email;
            var separator = identity.LastIndexOf('\\');
            if (separator >= 0)
            {
                identity = identity[(separator + 1)..];
            }

            var at = identity.IndexOf('@');
            return at >= 0 ? identity[..at] : identity;
        }
    }

    public bool HasRole(string role) => Roles.Contains(role);

    public bool CanManageMembers(DirectoryGroupSummary group) =>
        HasRole(AppRoles.Owner)
        && ManagedGroups.Contains(group.Name)
        && (string.IsNullOrWhiteSpace(group.OwnerAccountName)
            || group.OwnerAccountName.Equals(AccountName, StringComparison.OrdinalIgnoreCase));

    public bool CanView(AccessRequest request)
    {
        if (HasRole(AppRoles.Auditor))
        {
            return true;
        }

        if (request.Kind == RequestKind.Group)
        {
            return (HasRole(AppRoles.Approver) || HasRole(AppRoles.Owner))
                   && ManagedGroups.Contains(request.Scope);
        }

        return HasRole(AppRoles.Approver);
    }

    public bool CanDecide(AccessRequest request)
    {
        if (!request.IsPending)
        {
            return false;
        }

        if (!HasRole(AppRoles.Approver) && !HasRole(AppRoles.Owner))
        {
            return false;
        }

        return request.Kind == RequestKind.Group
            ? ManagedGroups.Contains(request.Scope)
            : HasRole(AppRoles.Approver);
    }
}
