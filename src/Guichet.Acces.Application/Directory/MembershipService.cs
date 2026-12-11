using Guichet.Acces.Application.Auditing;
using Guichet.Acces.Application.Security;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Application.Directory;

public sealed class MembershipService(
    DirectoryGroupService groups,
    IDirectoryMembershipWriter writer,
    IAuditLog audit,
    ICurrentUserAccessor currentUserAccessor,
    IDirectoryCacheInvalidator cacheInvalidator,
    IOptions<DirectoryOptions> options)
{
    private readonly DirectoryOptions _options = options.Value;

    public Task<MembershipWriteResult> AddAsync(
        string groupName,
        string memberIdentity,
        string reason,
        CancellationToken cancellationToken = default) =>
        MutateAsync(groupName, memberIdentity, reason, add: true, cancellationToken);

    public Task<MembershipWriteResult> RemoveAsync(
        string groupName,
        string memberIdentity,
        string reason,
        CancellationToken cancellationToken = default) =>
        MutateAsync(groupName, memberIdentity, reason, add: false, cancellationToken);

    private async Task<MembershipWriteResult> MutateAsync(
        string groupName,
        string memberIdentity,
        string reason,
        bool add,
        CancellationToken cancellationToken)
    {
        var user = await currentUserAccessor.GetAsync(cancellationToken);
        var action = add ? "Ajout d'adhésion" : "Retrait d'adhésion";
        var actor = user?.Email ?? "anonyme";
        var group = groupName?.Trim() ?? "";
        var member = memberIdentity?.Trim() ?? "";
        var motif = reason?.Trim() ?? "";

        var result = await AuthorizeAndWriteAsync(user, group, member, motif, add, cancellationToken);

        await audit.AppendAsync(
            new AuditDraft(
                actor,
                action,
                group,
                result.GroupDistinguishedName,
                member,
                result.MemberDistinguishedName,
                add ? "absent" : "membre",
                result.Succeeded ? (add ? "membre" : "absent") : (add ? "absent" : "membre"),
                motif,
                result.Succeeded ? "succès" : "refus",
                result.Succeeded ? null : result.Message),
            cancellationToken);

        if (result.Succeeded)
        {
            cacheInvalidator.Invalidate();
        }

        return result;
    }

    private async Task<MembershipWriteResult> AuthorizeAndWriteAsync(
        CurrentUserContext? user,
        string groupName,
        string memberIdentity,
        string reason,
        bool add,
        CancellationToken cancellationToken)
    {
        if (user is null)
        {
            return MembershipWriteResult.Failure("Authentification requise.");
        }

        if (!_options.WritesEnabled)
        {
            return MembershipWriteResult.Failure(
                "Les écritures déléguées sont désactivées. Activez-les après la recette des droits AD.");
        }

        if (string.IsNullOrWhiteSpace(groupName) || string.IsNullOrWhiteSpace(memberIdentity))
        {
            return MembershipWriteResult.Failure("Le groupe et le membre sont requis.");
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            return MembershipWriteResult.Failure("Un motif est requis pour modifier les adhésions.");
        }

        var details = await groups.GetGroupAsync(groupName, cancellationToken);
        if (details is null)
        {
            return MembershipWriteResult.Failure("Groupe introuvable ou hors de votre périmètre.");
        }

        if (!user.CanManageMembers(details.Group))
        {
            var message = user.HasRole(AppRoles.Owner)
                ? "Ce groupe est hors de votre périmètre ou vous n'en êtes pas le propriétaire."
                : "Seul un propriétaire de groupe peut gérer les adhésions.";

            return new MembershipWriteResult(
                false,
                message,
                details.Group.DistinguishedName);
        }

        if (add && MembershipIdentity.IsSelf(user, memberIdentity))
        {
            return new MembershipWriteResult(
                false,
                "Un propriétaire ne peut pas s'ajouter lui-même à son groupe.",
                details.Group.DistinguishedName);
        }

        return add
            ? await writer.AddMemberAsync(groupName, memberIdentity, cancellationToken)
            : await writer.RemoveMemberAsync(groupName, memberIdentity, cancellationToken);
    }

}
