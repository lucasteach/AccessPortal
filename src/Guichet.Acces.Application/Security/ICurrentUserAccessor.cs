namespace Guichet.Acces.Application.Security;

public interface ICurrentUserAccessor
{
    Task<CurrentUserContext?> GetAsync(CancellationToken cancellationToken = default);
}

public interface IUserProfileStore
{
    Task<UserProfile?> FindAsync(string identity, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<UserProfile>> ListAsync(CancellationToken cancellationToken = default);
}

public sealed record UserProfile(
    string Email,
    string DisplayName,
    string Initials,
    IReadOnlySet<string> Roles,
    IReadOnlySet<string> ManagedGroups);
