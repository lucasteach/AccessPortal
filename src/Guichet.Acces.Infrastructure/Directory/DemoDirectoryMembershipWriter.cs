using Guichet.Acces.Application.Directory;

namespace Guichet.Acces.Infrastructure.Directory;

public sealed class DemoDirectoryMembershipWriter(DemoDirectoryStore store)
    : IDirectoryMembershipWriter, IDirectoryMemberResolver
{
    public Task<DirectoryMember?> ResolveMemberAsync(
        string identity,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(store.FindMember(identity));

    public Task<MembershipWriteResult> AddMemberAsync(
        string groupName,
        string memberIdentity,
        CancellationToken cancellationToken = default)
    {
        var group = store.GetGroup(groupName);
        if (group is null)
        {
            return Task.FromResult(MembershipWriteResult.Failure("Groupe introuvable."));
        }

        var member = store.FindMember(memberIdentity);
        if (member is null)
        {
            return Task.FromResult(MembershipWriteResult.Failure(
                "Aucun compte ne correspond à cette identité dans le répertoire de démonstration."));
        }

        if (!store.TryAddMember(groupName, member))
        {
            return Task.FromResult(new MembershipWriteResult(
                false,
                "Ce compte est déjà membre du groupe.",
                group.Group.DistinguishedName,
                member.DistinguishedName,
                member.DisplayName));
        }

        return Task.FromResult(new MembershipWriteResult(
            true,
            $"{member.DisplayName} a été ajouté au groupe.",
            group.Group.DistinguishedName,
            member.DistinguishedName,
            member.DisplayName));
    }

    public Task<MembershipWriteResult> RemoveMemberAsync(
        string groupName,
        string memberIdentity,
        CancellationToken cancellationToken = default)
    {
        var group = store.GetGroup(groupName);
        if (group is null)
        {
            return Task.FromResult(MembershipWriteResult.Failure("Groupe introuvable."));
        }

        var member = store.FindMember(memberIdentity);
        if (member is null || !store.TryRemoveMember(groupName, member.DistinguishedName, out var removed))
        {
            return Task.FromResult(new MembershipWriteResult(
                false,
                "Ce compte n'est pas membre du groupe.",
                group.Group.DistinguishedName,
                member?.DistinguishedName,
                member?.DisplayName));
        }

        return Task.FromResult(new MembershipWriteResult(
            true,
            $"{removed!.DisplayName} a été retiré du groupe.",
            group.Group.DistinguishedName,
            removed.DistinguishedName,
            removed.DisplayName));
    }
}
