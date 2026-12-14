using Guichet.Acces.Application.Auditing;
using Guichet.Acces.Application.Localization;
using Guichet.Acces.Application.Notifications;
using Guichet.Acces.Domain.AccessRequests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Application.Approvals;

public sealed record EscalationRunResult(int Escalated, int Checked, DateTimeOffset RanAt);

public sealed class ApprovalEscalationService(
    IAccessRequestRepository repository,
    INotificationStore notifications,
    IAuditLog audit,
    IOptions<ApprovalWorkflowOptions> workflowOptions,
    TimeProvider clock,
    ILogger<ApprovalEscalationService> logger,
    IPortalLanguageProvider? languageProvider = null)
{
    private readonly ApprovalWorkflowOptions _options = workflowOptions.Value;

    private string CurrentLanguage => languageProvider?.CurrentLanguage ?? GuichetLocalizer.DefaultLanguage;

    public async Task<EscalationRunResult> RunAsync(CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow();
        var pending = (await repository.ListAsync(cancellationToken))
            .Where(request => request.IsPending && request.IsMultiLevel)
            .ToArray();

        var escalatedCount = 0;
        foreach (var request in pending)
        {
            var result = request.EscalateCurrentStep(now, _options.DefaultEscalationEmail);
            if (!result.Escalated || string.IsNullOrWhiteSpace(result.EscalatedTo))
            {
                continue;
            }

            await repository.SaveAsync(result.Request, cancellationToken);

            var stepOrder = result.Request.CurrentStep?.Order ?? 1;
            var notification = new AccessNotification(
                Id: Guid.NewGuid().ToString("N"),
                RecipientEmail: result.EscalatedTo,
                Title: GuichetLocalizer.Get("notif.escalated.title", CurrentLanguage, request.Id),
                Body: $"Le palier {stepOrder} ({result.StepName}) de la demande {request.Id} "
                      + $"pour « {request.Scope} » (demandeur : {request.RequesterName}) a dépassé son délai et vous est escaladé.",
                RequestId: request.Id,
                Kind: NotificationKind.RequestEscalated,
                CreatedAt: now,
                ReadAt: null,
                EmailState: "pending",
                EmailError: null,
                DedupeKey: $"escalation:{request.Id}:step:{stepOrder}",
                EmailAttempts: 0,
                EmailNextAttemptAt: now,
                EmailSentAt: null);

            await notifications.AddAsync(notification, cancellationToken);

            await audit.AppendAsync(
                new AuditDraft(
                    Actor: "système:escalade",
                    Action: "Escalade d'approbation",
                    GroupName: request.Scope,
                    GroupDistinguishedName: null,
                    Target: request.RequesterEmail,
                    TargetDistinguishedName: null,
                    Before: $"Palier {stepOrder} en retard",
                    After: $"Escaladé vers {result.EscalatedTo}",
                    Reason: "Échéance du palier d'approbation dépassée",
                    Result: "Succès",
                    Detail: $"Demande {request.Id}, palier {stepOrder} ({result.StepName})."),
                cancellationToken);

            logger.LogInformation(
                "Demande {RequestId} (palier {Step}) escaladée vers {Target}.",
                request.Id,
                result.StepName,
                result.EscalatedTo);

            escalatedCount++;
        }

        return new EscalationRunResult(escalatedCount, pending.Length, now);
    }
}
