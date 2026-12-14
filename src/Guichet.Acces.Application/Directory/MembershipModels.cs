namespace Guichet.Acces.Application.Directory;

public sealed record MembershipWriteResult(
    bool Succeeded,
    string Message,
    string? GroupDistinguishedName = null,
    string? MemberDistinguishedName = null,
    string? MemberDisplayName = null)
{
    public static MembershipWriteResult Failure(string message) => new(false, message);
}

public interface IDirectoryMemberResolver
{
    Task<DirectoryMember?> ResolveMemberAsync(
        string identity,
        CancellationToken cancellationToken = default);
}

public interface IDirectoryMembershipWriter
{
    Task<MembershipWriteResult> AddMemberAsync(
        string groupName,
        string memberIdentity,
        CancellationToken cancellationToken = default);

    Task<MembershipWriteResult> RemoveMemberAsync(
        string groupName,
        string memberIdentity,
        CancellationToken cancellationToken = default);
}

public interface IDirectoryCacheInvalidator
{
    void Invalidate();
}
