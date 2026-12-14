using System.Globalization;
using Guichet.Acces.Application.Auditing;
using Guichet.Acces.Application.Configuration;
using Guichet.Acces.Application.Directory;
using Guichet.Acces.Application.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Application.Expirations;

public sealed class MembershipExpirationService(
    DirectoryGroupService groups,
    IDirectoryGroupReader reader,
    IDirectoryMembershipWriter writer,
    IMembershipExpirationStore store,
    IMembershipExpirationNotifier notifier,
    IAuditLog audit,
    IUserProfileStore profiles,
    ICurrentUserAccessor currentUserAccessor,
    IDirectoryCacheInvalidator cacheInvalidator,
    ExpirationRunGate runGate,
    IOptions<ExpirationOptions> expirationOptions,
    IOptions<DirectoryOptions> directoryOptions,
    TimeProvider clock,
    ILogger<MembershipExpirationService> logger,
    IDisplayTimeZoneProvider? displayTimeZone = null)
{
    private const string Actor = "Tâche d'expiration";
    private const string Action = "Expiration d'adhésion";
    private const string ScheduleAction = "Planification d'expiration";
    private const string ExtendAction = "Prolongation d'expiration";
    private const string CancelAction = "Annulation d'expiration";
    private static readonly CultureInfo FrenchCulture = CultureInfo.GetCultureInfo("fr-CA");

    private readonly ExpirationOptions _expirationOptions = expirationOptions.Value;
    private readonly DirectoryOptions _directoryOptions = directoryOptions.Value;

    public Task<IReadOnlyList<MembershipExpiration>> ListAsync(
        CancellationToken cancellationToken = default) =>
        store.ListAsync(cancellationToken);

    public async Task<ExpirationScheduleResult> ScheduleAsync(
        string groupName,
        string memberIdentity,
        DateTimeOffset endsAt,
        string reason,
        CancellationToken cancellationToken = default)
    {
        var user = await currentUserAccessor.GetAsync(cancellationToken);
        var group = groupName?.Trim() ?? "";
        var identity = memberIdentity?.Trim() ?? "";
        var motif = reason?.Trim() ?? "";

        if (user is null)
        {
            return await RefuseAsync(null, ScheduleAction, group, null, identity, motif,
                "Authentification requise.", cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(group) || string.IsNullOrWhiteSpace(identity))
        {
            return await RefuseAsync(user, ScheduleAction, group, null, identity, motif,
                "Le groupe et le membre sont requis.", cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(motif))
        {
            return await RefuseAsync(user, ScheduleAction, group, null, identity, motif,
                "Un motif est requis pour planifier une expiration.", cancellationToken);
        }

        var now = clock.GetUtcNow();
        if (endsAt <= now)
        {
            return await RefuseAsync(user, ScheduleAction, group, null, identity, motif,
                "La date de fin doit être dans le futur.", cancellationToken);
        }

        var details = await groups.GetGroupAsync(group, cancellationToken);
        if (details is null)
        {
            return await RefuseAsync(user, ScheduleAction, group, null, identity, motif,
                "Groupe introuvable ou hors de votre périmètre.", cancellationToken);
        }

        if (!user.CanManageMembers(details.Group))
        {
            return await RefuseAsync(user, ScheduleAction, details.Group.Name, details.Group.DistinguishedName, identity, motif,
                "Seul le propriétaire de ce groupe peut planifier une expiration.", cancellationToken);
        }

        var member = details.Members.FirstOrDefault(candidate =>
            MembershipIdentity.Matches(candidate, identity));

        if (member is null)
        {
            return await RefuseAsync(user, ScheduleAction, details.Group.Name, details.Group.DistinguishedName, identity, motif,
                "Ce compte n'est pas membre du groupe.", cancellationToken);
        }

        var existing = await store.FindActiveAsync(
            details.Group.Name,
            member.AccountName,
            cancellationToken);

        var expiration = existing is null
            ? new MembershipExpiration(
                $"EXP-{now:yyyy}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}",
                details.Group.Name,
                member.AccountName,
                member.DisplayName,
                endsAt,
                motif,
                MembershipExpirationStatus.Scheduled,
                now,
                null,
                null,
                null)
            : existing with
            {
                MemberDisplayName = member.DisplayName,
                EndsAt = endsAt,
                Reason = motif,
                NoticeSentAt = null,
                CompletedAt = null,
                LastError = null
            };

        await store.SaveAsync(expiration, cancellationToken);
        await audit.AppendAsync(
            new AuditDraft(
                user.Email,
                ScheduleAction,
                details.Group.Name,
                details.Group.DistinguishedName,
                member.AccountName,
                member.DistinguishedName,
                "membre",
                "membre",
                motif,
                "succès",
                $"Échéance planifiée le {endsAt:O}."),
            cancellationToken);

        var displayEndsAt = ToDisplayTime(endsAt);
        return new ExpirationScheduleResult(
            true,
            $"L'expiration de {member.DisplayName} est planifiée pour le "
            + $"{displayEndsAt.ToString("d MMMM yyyy 'à' HH 'h' mm", FrenchCulture)}.");
    }

    public async Task<ExpirationScheduleResult> CancelAsync(
        string id,
        string reason,
        CancellationToken cancellationToken = default)
    {
        var user = await currentUserAccessor.GetAsync(cancellationToken);
        var trimmedId = id?.Trim() ?? "";
        var motif = reason?.Trim() ?? "";

        if (user is null)
        {
            return await RefuseAsync(null, CancelAction, "", null, trimmedId, motif,
                "Authentification requise.", cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(motif))
        {
            return await RefuseAsync(user, CancelAction, "", null, trimmedId, motif,
                "Un motif est requis pour annuler une expiration.", cancellationToken);
        }

        var expiration = await store.FindAsync(trimmedId, cancellationToken);
        if (expiration is null)
        {
            return await RefuseAsync(user, CancelAction, "", null, trimmedId, motif,
                "Échéance introuvable.", cancellationToken);
        }

        if (!expiration.IsActive)
        {
            return await RefuseAsync(user, CancelAction, expiration.GroupName, null, expiration.MemberIdentity, motif,
                "Cette échéance est déjà clôturée.", cancellationToken);
        }

        var (details, denial) = await ResolveManageableGroupAsync(
            expiration,
            user,
            "annuler",
            cancellationToken);

        if (details is null)
        {
            return await RefuseAsync(user, CancelAction, expiration.GroupName, null, expiration.MemberIdentity, motif,
                denial!, cancellationToken);
        }

        var now = clock.GetUtcNow();
        var member = details.Members.FirstOrDefault(candidate =>
            MembershipIdentity.Matches(candidate, expiration.MemberIdentity));

        await store.SaveAsync(
            expiration with
            {
                Status = MembershipExpirationStatus.Cancelled,
                CancelledAt = now,
                CancellationReason = motif,
                LastError = null
            },
            cancellationToken);

        await audit.AppendAsync(
            new AuditDraft(
                user.Email,
                CancelAction,
                details.Group.Name,
                details.Group.DistinguishedName,
                expiration.MemberIdentity,
                member?.DistinguishedName,
                "membre",
                "membre",
                motif,
                "succès",
                $"Échéance du {expiration.EndsAt:O} annulée ; adhésion conservée."),
            cancellationToken);

        return new ExpirationScheduleResult(
            true,
            $"L'expiration de {expiration.MemberDisplayName} est annulée ; "
            + "l'adhésion est conservée et plus aucun retrait ne sera planifié.");
    }

    public async Task<ExpirationScheduleResult> ExtendAsync(
        string id,
        DateTimeOffset newEndsAt,
        string reason,
        CancellationToken cancellationToken = default)
    {
        var user = await currentUserAccessor.GetAsync(cancellationToken);
        var trimmedId = id?.Trim() ?? "";
        var motif = reason?.Trim() ?? "";

        if (user is null)
        {
            return await RefuseAsync(null, ExtendAction, "", null, trimmedId, motif,
                "Authentification requise.", cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(motif))
        {
            return await RefuseAsync(user, ExtendAction, "", null, trimmedId, motif,
                "Un motif est requis pour prolonger une expiration.", cancellationToken);
        }

        var expiration = await store.FindAsync(trimmedId, cancellationToken);
        if (expiration is null)
        {
            return await RefuseAsync(user, ExtendAction, "", null, trimmedId, motif,
                "Échéance introuvable.", cancellationToken);
        }

        if (!expiration.IsActive)
        {
            return await RefuseAsync(user, ExtendAction, expiration.GroupName, null, expiration.MemberIdentity, motif,
                "Cette échéance est déjà clôturée.", cancellationToken);
        }

        var now = clock.GetUtcNow();
        if (newEndsAt <= now)
        {
            return await RefuseAsync(user, ExtendAction, expiration.GroupName, null, expiration.MemberIdentity, motif,
                "La nouvelle échéance doit être dans le futur.", cancellationToken);
        }

        if (newEndsAt <= expiration.EndsAt)
        {
            return await RefuseAsync(user, ExtendAction, expiration.GroupName, null, expiration.MemberIdentity, motif,
                "La nouvelle échéance doit être postérieure à l'échéance actuelle.", cancellationToken);
        }

        var (details, denial) = await ResolveManageableGroupAsync(
            expiration,
            user,
            "prolonger",
            cancellationToken);

        if (details is null)
        {
            return await RefuseAsync(user, ExtendAction, expiration.GroupName, null, expiration.MemberIdentity, motif,
                denial!, cancellationToken);
        }

        var member = details.Members.FirstOrDefault(candidate =>
            MembershipIdentity.Matches(candidate, expiration.MemberIdentity));

        // Le préavis est réarmé : la notification décrira la nouvelle échéance.
        await store.SaveAsync(
            expiration with
            {
                MemberDisplayName = member?.DisplayName ?? expiration.MemberDisplayName,
                EndsAt = newEndsAt,
                Reason = motif,
                NoticeSentAt = null,
                LastError = null
            },
            cancellationToken);

        await audit.AppendAsync(
            new AuditDraft(
                user.Email,
                ExtendAction,
                details.Group.Name,
                details.Group.DistinguishedName,
                expiration.MemberIdentity,
                member?.DistinguishedName,
                "membre",
                "membre",
                motif,
                "succès",
                $"Échéance portée du {expiration.EndsAt:O} au {newEndsAt:O}."),
            cancellationToken);

        var displayEndsAt = ToDisplayTime(newEndsAt);
        return new ExpirationScheduleResult(
            true,
            $"L'expiration de {expiration.MemberDisplayName} est reportée au "
            + $"{displayEndsAt.ToString("d MMMM yyyy 'à' HH 'h' mm", FrenchCulture)}.");
    }

    private DateTimeOffset ToDisplayTime(DateTimeOffset value)
    {
        var timeZone = displayTimeZone?.TimeZone ?? clock.LocalTimeZone;
        return TimeZoneInfo.ConvertTime(value, timeZone);
    }

    private async Task<ExpirationScheduleResult> RefuseAsync(
        CurrentUserContext? user,
        string action,
        string groupName,
        string? groupDistinguishedName,
        string target,
        string reason,
        string message,
        CancellationToken cancellationToken)
    {
        await audit.AppendAsync(
            new AuditDraft(
                user?.Email ?? "anonyme",
                action,
                string.IsNullOrWhiteSpace(groupName) ? "inconnu" : groupName,
                groupDistinguishedName,
                string.IsNullOrWhiteSpace(target) ? "inconnu" : target,
                null,
                "membre",
                "membre",
                reason,
                "refus",
                message),
            cancellationToken);

        return ExpirationScheduleResult.Failure(message);
    }

    private async Task<(DirectoryGroupDetails? Details, string? Denial)> ResolveManageableGroupAsync(
        MembershipExpiration expiration,
        CurrentUserContext user,
        string action,
        CancellationToken cancellationToken)
    {
        var details = await groups.GetGroupAsync(expiration.GroupName, cancellationToken);
        if (details is null)
        {
            return (null, "Groupe introuvable ou hors de votre périmètre.");
        }

        if (!user.CanManageMembers(details.Group))
        {
            return (null, $"Seul le propriétaire de ce groupe peut {action} une expiration.");
        }

        return (details, null);
    }

    public async Task<ExpirationRunResult> RunAsync(CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow();

        if (!_directoryOptions.WritesEnabled)
        {
            return new ExpirationRunResult(
                0,
                0,
                0,
                now,
                "Les écritures déléguées sont désactivées.");
        }

        if (!await runGate.Semaphore.WaitAsync(0, cancellationToken))
        {
            return new ExpirationRunResult(
                0,
                0,
                0,
                now,
                "Un balayage des expirations est déjà en cours.");
        }

        try
        {
            var noticesSent = 0;
            var removed = 0;
            var failed = 0;
            var items = await store.ListAsync(cancellationToken);

            foreach (var item in items.Where(candidate => candidate.IsActive))
            {
                try
                {
                    if (item.EndsAt > now)
                    {
                        if (item.NoticeSentAt is null
                            && item.EndsAt <= now.AddDays(_expirationOptions.NoticeDays)
                            && await SendApproachingNoticeAsync(item, now, cancellationToken))
                        {
                            noticesSent++;
                        }

                        continue;
                    }

                    var outcome = await RemoveExpiredAsync(item, now, cancellationToken);
                    if (outcome == RemovalOutcome.Removed)
                    {
                        removed++;
                    }
                    else if (outcome == RemovalOutcome.Failed)
                    {
                        failed++;
                    }
                }
                catch (DirectoryUnavailableException exception)
                {
                    failed++;
                    logger.LogWarning(
                        exception,
                        "Annuaire indisponible pendant l'expiration de {Group}/{Member}.",
                        item.GroupName,
                        item.MemberIdentity);

                    await store.SaveAsync(item with { LastError = exception.Message }, cancellationToken);
                }
                catch (Exception exception)
                {
                    failed++;
                    logger.LogError(
                        exception,
                        "Échec inattendu de l'expiration de {Group}/{Member}.",
                        item.GroupName,
                        item.MemberIdentity);

                    await store.SaveAsync(item with { LastError = exception.Message }, cancellationToken);
                }
            }

            return new ExpirationRunResult(noticesSent, removed, failed, now);
        }
        finally
        {
            runGate.Semaphore.Release();
        }
    }

    private async Task<bool> SendApproachingNoticeAsync(
        MembershipExpiration expiration,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var group = await reader.ReadGroupAsync(expiration.GroupName, cancellationToken);
        if (group is null)
        {
            await store.SaveAsync(
                expiration with { LastError = "Groupe introuvable lors du préavis." },
                cancellationToken);

            return false;
        }

        var recipient = await ResolveOwnerEmailAsync(group.Group, cancellationToken);
        if (recipient is null)
        {
            await store.SaveAsync(
                expiration with { LastError = "Aucun courriel de propriétaire n'est configuré." },
                cancellationToken);

            logger.LogWarning(
                "Aucun destinataire pour le préavis d'expiration de {Group}/{Member}.",
                expiration.GroupName,
                expiration.MemberIdentity);

            return false;
        }

        var notified = await TryNotifyAsync(
            recipient,
            group.Group,
            expiration,
            ExpirationNoticeKind.Approaching,
            null,
            cancellationToken);

        if (!notified)
        {
            await store.SaveAsync(
                expiration with { LastError = "Échec de l'envoi du préavis d'expiration." },
                cancellationToken);

            return false;
        }

        await store.SaveAsync(
            expiration with
            {
                NoticeSentAt = now,
                LastError = null
            },
            cancellationToken);

        return true;
    }

    private async Task<RemovalOutcome> RemoveExpiredAsync(
        MembershipExpiration expiration,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var details = await reader.ReadGroupAsync(expiration.GroupName, cancellationToken);

        if (details is null)
        {
            await CompleteAsync(
                expiration,
                now,
                null,
                null,
                "Groupe introuvable : échéance clôturée sans retrait.",
                cancellationToken);

            return RemovalOutcome.Removed;
        }

        var member = details.Members.FirstOrDefault(candidate =>
            MembershipIdentity.Matches(candidate, expiration.MemberIdentity));

        if (member is null)
        {
            await CompleteAsync(
                expiration,
                now,
                details.Group.DistinguishedName,
                null,
                "Adhésion déjà absente lors du balayage.",
                cancellationToken);

            await TryNotifyOwnerAsync(
                details.Group,
                expiration,
                ExpirationNoticeKind.Removed,
                "L'adhésion était déjà absente.",
                cancellationToken);

            return RemovalOutcome.Removed;
        }

        var result = await writer.RemoveMemberAsync(
            expiration.GroupName,
            member.AccountName,
            cancellationToken);

        if (!result.Succeeded)
        {
            var firstFailure = string.IsNullOrWhiteSpace(expiration.LastError);

            await store.SaveAsync(
                expiration with { LastError = result.Message },
                cancellationToken);

            await audit.AppendAsync(
                new AuditDraft(
                    Actor,
                    Action,
                    expiration.GroupName,
                    details.Group.DistinguishedName,
                    member.AccountName,
                    member.DistinguishedName,
                    "membre",
                    "membre",
                    expiration.Reason,
                    "refus",
                    result.Message),
                cancellationToken);

            if (firstFailure)
            {
                await TryNotifyOwnerAsync(
                    details.Group,
                    expiration,
                    ExpirationNoticeKind.RemovalFailed,
                    result.Message,
                    cancellationToken);
            }

            return RemovalOutcome.Failed;
        }

        cacheInvalidator.Invalidate();

        var completed = expiration with
        {
            MemberDisplayName = result.MemberDisplayName ?? expiration.MemberDisplayName
        };

        await CompleteAsync(
            completed,
            now,
            details.Group.DistinguishedName,
            member.DistinguishedName,
            result.Message,
            cancellationToken);

        await TryNotifyOwnerAsync(
            details.Group,
            completed,
            ExpirationNoticeKind.Removed,
            result.Message,
            cancellationToken);

        return RemovalOutcome.Removed;
    }

    private async Task CompleteAsync(
        MembershipExpiration expiration,
        DateTimeOffset now,
        string? groupDistinguishedName,
        string? targetDistinguishedName,
        string detail,
        CancellationToken cancellationToken)
    {
        await store.SaveAsync(
            expiration with
            {
                Status = MembershipExpirationStatus.Completed,
                CompletedAt = now,
                LastError = null
            },
            cancellationToken);

        await audit.AppendAsync(
            new AuditDraft(
                Actor,
                Action,
                expiration.GroupName,
                groupDistinguishedName,
                expiration.MemberIdentity,
                targetDistinguishedName,
                "membre",
                "absent",
                expiration.Reason,
                "succès",
                detail),
            cancellationToken);
    }

    private async Task TryNotifyOwnerAsync(
        DirectoryGroupSummary group,
        MembershipExpiration expiration,
        ExpirationNoticeKind kind,
        string? detail,
        CancellationToken cancellationToken)
    {
        var recipient = await ResolveOwnerEmailAsync(group, cancellationToken);
        if (recipient is null)
        {
            logger.LogWarning(
                "Aucun destinataire pour la notification d'expiration de {Group}/{Member}.",
                expiration.GroupName,
                expiration.MemberIdentity);

            return;
        }

        await TryNotifyAsync(recipient, group, expiration, kind, detail, cancellationToken);
    }

    private async Task<bool> TryNotifyAsync(
        string recipient,
        DirectoryGroupSummary group,
        MembershipExpiration expiration,
        ExpirationNoticeKind kind,
        string? detail,
        CancellationToken cancellationToken)
    {
        try
        {
            await notifier.NotifyAsync(
                recipient,
                group,
                expiration.MemberDisplayName,
                expiration.MemberIdentity,
                expiration.EndsAt,
                kind,
                detail,
                cancellationToken);

            return true;
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Notification d'expiration non transmise pour {Group}/{Member}.",
                expiration.GroupName,
                expiration.MemberIdentity);

            return false;
        }
    }

    private async Task<string?> ResolveOwnerEmailAsync(
        DirectoryGroupSummary group,
        CancellationToken cancellationToken)
    {
        var account = group.OwnerAccountName;
        if (!string.IsNullOrWhiteSpace(account))
        {
            var owner = await profiles.FindAsync(account, cancellationToken);
            if (!string.IsNullOrWhiteSpace(owner?.Email))
            {
                return owner.Email;
            }

            if (account.Contains('@', StringComparison.Ordinal))
            {
                return account;
            }
        }

        var profilesInScope = await profiles.ListAsync(cancellationToken);
        return profilesInScope
            .FirstOrDefault(profile =>
                profile.Roles.Contains(AppRoles.Owner)
                && profile.ManagedGroups.Contains(group.Name))
            ?.Email;
    }

    private enum RemovalOutcome
    {
        Removed,
        Failed
    }
}
