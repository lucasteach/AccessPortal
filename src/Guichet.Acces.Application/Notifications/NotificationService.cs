using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Guichet.Acces.Application.Directory;
using Guichet.Acces.Application.Expirations;
using Guichet.Acces.Application.Localization;
using Guichet.Acces.Application.Security;
using Guichet.Acces.Domain.AccessRequests;

namespace Guichet.Acces.Application.Notifications;

public sealed class NotificationService(
    INotificationStore store,
    IEmailSender emailSender,
    IOptions<EmailOptions> emailOptions,
    IUserProfileStore profiles,
    IDirectoryGroupReader directory,
    ICurrentUserAccessor currentUserAccessor,
    TimeProvider clock,
    ILogger<NotificationService> logger,
    IPortalLanguageProvider? languageProvider = null) : IAccessRequestNotifier, IMembershipExpirationNotifier
{
    private readonly EmailOptions _email = emailOptions.Value;

    private string CurrentLanguage => languageProvider?.CurrentLanguage ?? GuichetLocalizer.DefaultLanguage;

    public event Action? Changed;

    public async Task NotifySubmittedAsync(
        AccessRequest request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var recipients = await GetApproversAsync(request, cancellationToken);
            foreach (var recipient in recipients)
            {
                await PublishAsync(
                    new SubmitNotification(
                        recipient,
                        GuichetLocalizer.Get("notif.submitted.title", CurrentLanguage, request.Id),
                        $"{request.RequesterName} demande l'accès à {request.Scope}. "
                        + $"Motif : {request.Justification} "
                        + $"Échéance cible : {request.DueAt.ToLocalTime():d MMM yyyy, HH 'h' mm}.",
                        request.Id,
                        NotificationKind.RequestSubmitted),
                    cancellationToken,
                    $"submitted:{request.Id}:{recipient}");
            }
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Échec de la notification de la demande {RequestId}.", request.Id);
        }
    }

    public async Task NotifyDecisionAsync(
        AccessRequest request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var approved = request.Status == RequestStatus.Approved;
            var reason = string.IsNullOrWhiteSpace(request.DecisionReason)
                ? "Aucun motif consigné."
                : request.DecisionReason;

            await PublishAsync(
                new SubmitNotification(
                    request.RequesterEmail,
                    approved
                        ? GuichetLocalizer.Get("notif.approved.title", CurrentLanguage, request.Id)
                        : GuichetLocalizer.Get("notif.refused.title", CurrentLanguage, request.Id),
                    $"Votre demande pour {request.Scope} a été {(approved ? "approuvée" : "refusée")} "
                    + $"par {request.DecidedBy}. Motif : {reason}",
                    request.Id,
                    approved ? NotificationKind.RequestApproved : NotificationKind.RequestRefused),
                cancellationToken,
                $"decision:{request.Id}:{request.RequesterEmail}:{request.Status}");
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Échec de la notification de décision {RequestId}.", request.Id);
        }
    }

    public async Task<bool> NotifyReminderAsync(
        AccessRequest request,
        string recipientEmail,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var day = clock.GetUtcNow().ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            var overdue = request.DueAt < clock.GetUtcNow();
            var due = request.DueAt.ToLocalTime().ToString(
                "d MMM yyyy, HH 'h' mm",
                CultureInfo.GetCultureInfo("fr-CA"));

            return await PublishAsync(
                new SubmitNotification(
                    recipientEmail,
                    $"Rappel · demande {request.Id} en attente",
                    $"{request.RequesterName} attend une décision pour {request.Scope}. "
                    + $"{(overdue ? "L'échéance cible est dépassée depuis" : "Échéance cible :")} {due}.",
                    request.Id,
                    NotificationKind.RequestSubmitted),
                cancellationToken,
                $"reminder:{request.Id}:{recipientEmail}:{day}");
        }
        catch (Exception exception)
        {
            logger.LogError(
                exception,
                "Échec du rappel de la demande {RequestId}.",
                request.Id);
            return false;
        }
    }

    public async Task NotifyAsync(
        string recipientEmail,
        DirectoryGroupSummary group,
        string memberDisplayName,
        string memberIdentity,
        DateTimeOffset endsAt,
        ExpirationNoticeKind kind,
        string? detail = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var display = string.IsNullOrWhiteSpace(memberDisplayName)
                ? memberIdentity
                : memberDisplayName;
            var identity = display.Equals(memberIdentity, StringComparison.OrdinalIgnoreCase)
                ? ""
                : $" ({memberIdentity})";
            var date = endsAt.ToLocalTime().ToString(
                "d MMMM yyyy 'à' HH 'h' mm",
                CultureInfo.GetCultureInfo("fr-CA"));

            var (title, body, notificationKind) = kind switch
            {
                ExpirationNoticeKind.Approaching => (
                    $"Adhésion à échéance · {group.Name}",
                    $"L'adhésion de {display}{identity} au groupe {group.Name} prend fin le {date}. "
                    + "Elle sera retirée automatiquement à cette date.",
                    NotificationKind.MembershipExpiring),
                ExpirationNoticeKind.Removed => (
                    $"Adhésion expirée · {group.Name}",
                    $"L'adhésion de {display}{identity} au groupe {group.Name} a été retirée "
                    + $"automatiquement le {date}.",
                    NotificationKind.MembershipExpired),
                _ => (
                    $"Échec de l'expiration · {group.Name}",
                    $"L'adhésion de {display}{identity} au groupe {group.Name} n'a pas pu être retirée "
                    + $"le {date}. {detail ?? "Consultez le registre d'audit."}",
                    NotificationKind.MembershipExpirationFailed)
            };

            await PublishAsync(
                new SubmitNotification(recipientEmail, title, body, null, notificationKind),
                cancellationToken);
        }
        catch (Exception exception)
        {
            logger.LogError(
                exception,
                "Échec de la notification d'expiration pour {Group}/{Member}.",
                group.Name,
                memberIdentity);
        }
    }

    public async Task<IReadOnlyList<AccessNotification>> GetMineAsync(
        CancellationToken cancellationToken = default)
    {
        var user = await currentUserAccessor.GetAsync(cancellationToken);
        return user is null
            ? []
            : await store.ListForAsync(user.Email, cancellationToken);
    }

    public async Task<int> GetUnreadCountAsync(CancellationToken cancellationToken = default)
    {
        var user = await currentUserAccessor.GetAsync(cancellationToken);
        return user is null ? 0 : await store.CountUnreadAsync(user.Email, cancellationToken);
    }

    public async Task MarkReadAsync(string id, CancellationToken cancellationToken = default)
    {
        var user = await currentUserAccessor.GetAsync(cancellationToken);
        if (user is null)
        {
            return;
        }

        await store.MarkReadAsync(id, user.Email, clock.GetUtcNow(), cancellationToken);
        Changed?.Invoke();
    }

    public async Task MarkAllReadAsync(CancellationToken cancellationToken = default)
    {
        var user = await currentUserAccessor.GetAsync(cancellationToken);
        if (user is null)
        {
            return;
        }

        await store.MarkAllReadAsync(user.Email, clock.GetUtcNow(), cancellationToken);
        Changed?.Invoke();
    }

    public async Task<IReadOnlyList<string>> GetApproversAsync(
        AccessRequest request,
        CancellationToken cancellationToken)
    {
        var all = await profiles.ListAsync(cancellationToken);
        var recipients = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var profile in all)
        {
            var inScope = request.Kind != RequestKind.Group
                          || profile.ManagedGroups.Contains(request.Scope);

            if (inScope && profile.Roles.Contains(AppRoles.Approver))
            {
                recipients.Add(profile.Email);
            }
        }

        if (request.Kind == RequestKind.Group)
        {
            var details = await directory.ReadGroupAsync(request.Scope, cancellationToken);
            var ownerAccount = details?.Group.OwnerAccountName;

            if (!string.IsNullOrWhiteSpace(ownerAccount))
            {
                var owner = await profiles.FindAsync(ownerAccount, cancellationToken);
                if (owner is not null)
                {
                    recipients.Add(owner.Email);
                }
            }
        }

        if (recipients.Count == 0)
        {
            foreach (var profile in all.Where(profile => profile.Roles.Contains(AppRoles.Approver)))
            {
                recipients.Add(profile.Email);
            }
        }

        recipients.Remove(request.RequesterEmail);
        return recipients.ToArray();
    }

    private async Task<bool> PublishAsync(
        SubmitNotification notification,
        CancellationToken cancellationToken,
        string? dedupeKey = null)
    {
        var createdAt = clock.GetUtcNow();
        var entry = new AccessNotification(
            Guid.NewGuid().ToString("N"),
            notification.RecipientEmail,
            notification.Title,
            notification.Body,
            notification.RequestId,
            notification.Kind,
            createdAt,
            null,
            _email.Enabled ? "pending" : "disabled",
            null,
            dedupeKey,
            0,
            _email.Enabled ? createdAt.AddMinutes(Math.Max(1, _email.RetryMinutes)) : null);

        if (!await store.AddAsync(entry, cancellationToken))
        {
            return false;
        }

        Changed?.Invoke();

        if (!_email.Enabled)
        {
            return true;
        }

        try
        {
            await emailSender.SendAsync(
                entry.RecipientEmail,
                entry.Title,
                entry.Body,
                cancellationToken);

            await store.MarkEmailAttemptAsync(
                entry.Id,
                "sent",
                null,
                null,
                clock.GetUtcNow(),
                1,
                cancellationToken);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Échec de l'envoi du courriel {NotificationId} à {Recipient}.",
                entry.Id,
                entry.RecipientEmail);

            await store.MarkEmailAttemptAsync(
                entry.Id,
                "failed",
                exception.Message,
                _email.MaxAttempts > 1
                    ? clock.GetUtcNow().AddMinutes(_email.RetryMinutes)
                    : (DateTimeOffset?)null,
                null,
                1,
                cancellationToken);
        }

        return true;
    }
}
