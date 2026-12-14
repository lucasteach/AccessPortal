using Guichet.Acces.Application.Approvals;
using Guichet.Acces.Application.Auditing;
using Guichet.Acces.Application.Directory;
using Guichet.Acces.Application.Entra;
using Guichet.Acces.Application.Governance;
using Guichet.Acces.Application.Notifications;
using Guichet.Acces.Application.Security;
using Guichet.Acces.Domain.AccessRequests;
using Guichet.Acces.Infrastructure.Auditing;
using Guichet.Acces.Infrastructure.Directory;
using Guichet.Acces.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Tests;

public sealed class MultiLevelSodP3Tests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        $"guichet-p3-tests-{Guid.NewGuid():N}");

    public MultiLevelSodP3Tests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task MultiLevelApproval_AdvancesAcrossThreeStepsBlocksSelfAndDuplicateApproverAndProvisionsOnlyAtEnd()
    {
        var (db, repo, _, _, clock) = CreateSqliteHarness();
        var directory = new DemoDirectoryGroupReader(new DemoDirectoryStore(clock));
        var provisioning = new SpyProvisioningService();
        var notifier = new NoOpAccessRequestNotifier();
        var currentUser = new MutableUserAccessor();

        var workflowOptions = Options.Create(new ApprovalWorkflowOptions
        {
            AllowSameApproverAcrossSteps = false,
            DefaultEscalationEmail = "escalade.securite@exemple.org",
            Policies =
            [
                new ApprovalPolicyConfig
                {
                    ScopePattern = "APP-Finance-*",
                    MinRisk = RequestRisk.High,
                    Steps =
                    [
                        new ApprovalStepConfig { Name = "Gestionnaire direct", RequiredRole = AppRoles.Approver, SlaHours = 12 },
                        new ApprovalStepConfig { Name = "Propriétaire du groupe", RequiredRole = AppRoles.Owner, SlaHours = 24 },
                        new ApprovalStepConfig { Name = "Sécurité TI", RequiredRole = AppRoles.Approver, SlaHours = 24 }
                    ]
                }
            ]
        });

        currentUser.User = MakeUser("amina.benali@exemple.org", "Amina Benali", [AppRoles.Requester], []);
        var requestService = new AccessRequestService(
            repo,
            directory,
            currentUser,
            notifier,
            Options.Create(new ApprovalOptions { TargetHours = 48 }),
            clock,
            workflowOptions: workflowOptions);

        var submitted = await requestService.SubmitGroupAccessAsync(
            "APP-Finance-Validation",
            "Besoin temporaire de validation des engagements financiers pour le trimestre.",
            "30 jours",
            RequestRisk.High);

        Assert.True(submitted.Succeeded, submitted.Error);
        var req = submitted.Request!;
        Assert.True(req.IsMultiLevel);
        Assert.Equal(3, req.ApprovalSteps.Count);
        Assert.Equal(0, req.CurrentStepIndex);

        var approvalService = new ApprovalService(
            repo,
            provisioning,
            clock,
            currentUser,
            notifier,
            workflowOptions: workflowOptions);

        // Anti-autoapprobation par le demandeur (même s'il porte un rôle approbateur).
        currentUser.User = MakeUser("amina.benali@exemple.org", "Amina Benali", [AppRoles.Approver], ["APP-Finance-Validation"]);
        var selfAttempt = await approvalService.ApproveAsync(req.Id, "Auto-validation");
        Assert.False(selfAttempt.Succeeded);
        Assert.Contains("propre demande", selfAttempt.Error!, StringComparison.OrdinalIgnoreCase);

        // Palier 1 : Gestionnaire direct approuve -> reste Pending, aucun provisionnement AD.
        currentUser.User = MakeUser("manager@exemple.org", "Gestionnaire", [AppRoles.Approver], ["APP-Finance-Validation"]);
        var step1 = await approvalService.ApproveAsync(req.Id, "Validé par le gestionnaire");
        Assert.True(step1.Succeeded, step1.Error);
        Assert.Equal(RequestStatus.Pending, step1.Request!.Status);
        Assert.Equal(1, step1.Request.CurrentStepIndex);
        Assert.Equal(0, provisioning.Calls);

        // Anti-double-approbation : manager@exemple.org ne peut pas valider le palier 2.
        var duplicateApprover = await approvalService.ApproveAsync(req.Id, "Deuxième palier");
        Assert.False(duplicateApprover.Succeeded);
        Assert.Contains("plusieurs paliers", duplicateApprover.Error!, StringComparison.OrdinalIgnoreCase);

        // Palier 2 : Propriétaire approuve -> avance au palier 3, toujours aucun provisionnement AD.
        currentUser.User = MakeUser("proprietaire@exemple.org", "Propriétaire", [AppRoles.Owner], ["APP-Finance-Validation"]);
        var step2 = await approvalService.ApproveAsync(req.Id, "Validé par le propriétaire");
        Assert.True(step2.Succeeded, step2.Error);
        Assert.Equal(RequestStatus.Pending, step2.Request!.Status);
        Assert.Equal(2, step2.Request.CurrentStepIndex);
        Assert.Equal(0, provisioning.Calls);

        // Palier 3 : Sécurité TI approuve -> statut Approved et provisionnement déclenché exactement 1 fois.
        currentUser.User = MakeUser("securite@exemple.org", "Sécurité TI", [AppRoles.Approver], ["APP-Finance-Validation"]);
        var step3 = await approvalService.ApproveAsync(req.Id, "Contrôle sécurité conforme");
        Assert.True(step3.Succeeded, step3.Error);
        Assert.Equal(RequestStatus.Approved, step3.Request!.Status);
        Assert.Equal(1, provisioning.Calls);
        Assert.All(step3.Request.ApprovalSteps, s => Assert.Equal(ApprovalStepStatus.Approved, s.Status));
    }

    [Fact]
    public async Task MultiLevelApproval_RefusalOnIntermediateStepClosesRequestWithoutProvisioning()
    {
        var (_, repo, _, _, clock) = CreateSqliteHarness();
        var provisioning = new SpyProvisioningService();
        var notifier = new NoOpAccessRequestNotifier();
        var currentUser = new MutableUserAccessor();

        var start = clock.GetUtcNow();
        var request = new AccessRequest
        {
            Id = "D-2026-0900",
            Kind = RequestKind.Group,
            Title = "Accès au groupe",
            Scope = "APP-Finance-Validation",
            RequesterName = "Amina Benali",
            RequesterInitials = "AB",
            RequesterRole = "Demandeur",
            RequesterEmail = "amina.benali@exemple.org",
            TypeLabel = "Groupe AD · Finance",
            Duration = "30 jours",
            DueAt = start.AddHours(12),
            Risk = RequestRisk.High,
            Justification = "Besoin financier trimestriel documenté.",
            SubmittedAt = start,
            ApprovalSteps =
            [
                new ApprovalStep(1, "Gestionnaire", AppRoles.Approver, null, "escalade@exemple.org", start.AddHours(12)),
                new ApprovalStep(2, "Sécurité", AppRoles.Approver, null, "escalade@exemple.org", start.AddHours(36))
            ]
        };
        await repo.SaveAsync(request);

        var approvalService = new ApprovalService(repo, provisioning, clock, currentUser, notifier);

        currentUser.User = MakeUser("manager@exemple.org", "Gestionnaire", [AppRoles.Approver], ["APP-Finance-Validation"]);
        Assert.True((await approvalService.ApproveAsync(request.Id, "OK palier 1")).Succeeded);

        currentUser.User = MakeUser("securite@exemple.org", "Sécurité", [AppRoles.Approver], ["APP-Finance-Validation"]);
        var refused = await approvalService.RefuseAsync(request.Id, "Périmètre trop large pour ce mandat.");
        Assert.True(refused.Succeeded);
        Assert.Equal(RequestStatus.Refused, refused.Request!.Status);
        Assert.Equal(0, provisioning.Calls);
    }

    [Fact]
    public async Task ApprovalEscalationService_EscalatesOverdueStepOnceAndAudits()
    {
        var (_, repo, notifStore, audit, clock) = CreateSqliteHarness();
        var start = clock.GetUtcNow();

        var request = new AccessRequest
        {
            Id = "D-2026-0910",
            Kind = RequestKind.Group,
            Title = "Accès au groupe",
            Scope = "APP-Finance-Validation",
            RequesterName = "Amina Benali",
            RequesterInitials = "AB",
            RequesterRole = "Demandeur",
            RequesterEmail = "amina.benali@exemple.org",
            TypeLabel = "Groupe AD · Finance",
            Duration = "30 jours",
            DueAt = start.AddHours(12),
            Risk = RequestRisk.High,
            Justification = "Remplacement temporaire approuvé par le service.",
            SubmittedAt = start,
            ApprovalSteps =
            [
                new ApprovalStep(1, "Gestionnaire", AppRoles.Approver, "manager@exemple.org", "directeur.ti@exemple.org", start.AddHours(12)),
                new ApprovalStep(2, "Sécurité", AppRoles.Approver, "sec@exemple.org", "ciso@exemple.org", start.AddHours(36))
            ]
        };
        await repo.SaveAsync(request);

        var escalationService = new ApprovalEscalationService(
            repo,
            notifStore,
            audit,
            Options.Create(new ApprovalWorkflowOptions { DefaultEscalationEmail = "escalade@exemple.org" }),
            clock,
            NullLogger<ApprovalEscalationService>.Instance);

        // Avant échéance : aucune escalade.
        clock.Advance(TimeSpan.FromHours(6));
        Assert.Equal(0, (await escalationService.RunAsync()).Escalated);

        // Après échéance : escalade vers directeur.ti@exemple.org + notification + trace d'audit.
        clock.Advance(TimeSpan.FromHours(7));
        var run = await escalationService.RunAsync();
        Assert.Equal(1, run.Escalated);

        var reloaded = await repo.FindAsync(request.Id);
        Assert.Equal("directeur.ti@exemple.org", reloaded!.CurrentStep!.AssignedApproverEmail);
        Assert.NotNull(reloaded.CurrentStep.EscalatedAt);
        Assert.Single(await notifStore.ListForAsync("directeur.ti@exemple.org"));
        Assert.True(audit.VerifyChain());

        // Idempotence : un second cycle ne ré-escalade pas le même palier.
        Assert.Equal(0, (await escalationService.RunAsync()).Escalated);
    }

    [Fact]
    public async Task SodEngine_BlocksConflictingDirectoryMembershipAndPendingRequestsAndEmitsSiemAndAudit()
    {
        var (db, repo, _, audit, clock) = CreateSqliteHarness();
        var ruleStore = new SqliteSodRuleStore(db);
        await ruleStore.SaveAsync(new SodRule(
            "SOD-FIN-01",
            "Séparation Finance / Approvisionnement",
            "APP-Finance-Validation",
            "APP-Approvisionnement-Lecture",
            SodEnforcementMode.Block,
            "Un utilisateur ne peut cumuler validation financière et approvisionnement."));

        var directory = new DemoDirectoryGroupReader(new DemoDirectoryStore(clock));
        var siem = new SpySiemEmitter();
        var sodEvaluator = new SodEvaluationService(
            ruleStore,
            directory,
            repo,
            audit,
            siem,
            Options.Create(new SodOptions()),
            clock);

        var currentUser = new MutableUserAccessor
        {
            // Jean Lavoie est déjà membre de APP-Finance-Validation dans DemoDirectoryStore.
            User = MakeUser("jean.lavoie@exemple.org", "Jean Lavoie", [AppRoles.Requester], [])
        };

        var requestService = new AccessRequestService(
            repo,
            directory,
            currentUser,
            new NoOpAccessRequestNotifier(),
            Options.Create(new ApprovalOptions()),
            clock,
            sodEvaluator: sodEvaluator);

        var blocked = await requestService.SubmitGroupAccessAsync(
            "APP-Approvisionnement-Lecture",
            "Consultation des contrats fournisseurs pour audit trimestriel.",
            "30 jours",
            RequestRisk.Medium);

        Assert.False(blocked.Succeeded);
        Assert.Contains("SoD", blocked.Error!, StringComparison.OrdinalIgnoreCase);
        Assert.Single(siem.Events);
        Assert.Equal("High", siem.Events[0].Severity);
        Assert.True(audit.VerifyChain());

        // Condition de course : utilisateur sans adhésion AD qui soumet les deux demandes en parallèle.
        currentUser.User = MakeUser("youssef.amrani@exemple.org", "Youssef Amrani", [AppRoles.Requester], []);
        var first = await requestService.SubmitGroupAccessAsync(
            "APP-Finance-Validation",
            "Besoin ponctuel sur les bons de commande du service.",
            "30 jours",
            RequestRisk.Medium);
        Assert.True(first.Succeeded, first.Error);

        var secondRace = await requestService.SubmitGroupAccessAsync(
            "APP-Approvisionnement-Lecture",
            "Besoin ponctuel sur les contrats d'approvisionnement.",
            "30 jours",
            RequestRisk.Medium);
        Assert.False(secondRace.Succeeded);
        Assert.Contains("SoD", secondRace.Error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SodEngine_WarningModeRequiresReinforcedJustificationAndRecordsWarning()
    {
        var (db, repo, _, audit, clock) = CreateSqliteHarness();
        var ruleStore = new SqliteSodRuleStore(db);
        await ruleStore.SaveAsync(new SodRule(
            "SOD-WARN-01",
            "Vigilance Finance / RH",
            "APP-Finance-Validation",
            "APP-RH-Consultation",
            SodEnforcementMode.Warning,
            "Cumul Finance et RH soumis à justification renforcée."));

        var directory = new DemoDirectoryGroupReader(new DemoDirectoryStore(clock));
        var siem = new SpySiemEmitter();
        var sodEvaluator = new SodEvaluationService(
            ruleStore,
            directory,
            repo,
            audit,
            siem,
            Options.Create(new SodOptions { WarningMinimumJustificationLength = 35 }),
            clock);

        var currentUser = new MutableUserAccessor
        {
            User = MakeUser("jean.lavoie@exemple.org", "Jean Lavoie", [AppRoles.Requester], [])
        };

        var requestService = new AccessRequestService(
            repo,
            directory,
            currentUser,
            new NoOpAccessRequestNotifier(),
            Options.Create(new ApprovalOptions()),
            clock,
            sodEvaluator: sodEvaluator,
            sodOptions: Options.Create(new SodOptions { WarningMinimumJustificationLength = 35 }));

        // Justification trop courte (< 35 caractères) -> refusée avec consigne renforcée.
        var tooShort = await requestService.SubmitGroupAccessAsync(
            "APP-RH-Consultation",
            "Consultation rapide RH.",
            "30 jours",
            RequestRisk.Low);
        Assert.False(tooShort.Succeeded);
        Assert.Contains("35 caractères", tooShort.Error!, StringComparison.OrdinalIgnoreCase);

        // Justification renforcée -> acceptée avec SodWarnings et alerte SIEM Medium.
        var accepted = await requestService.SubmitGroupAccessAsync(
            "APP-RH-Consultation",
            "Audit croisé trimestriel validé par la direction financière et les ressources humaines.",
            "30 jours",
            RequestRisk.Low);
        Assert.True(accepted.Succeeded, accepted.Error);
        Assert.Single(accepted.Request!.SodWarnings);
        Assert.Contains(siem.Events, e => e.Severity == "Medium" && e.Category == "SoD");
        Assert.True(audit.VerifyChain());
    }

    [Fact]
    public async Task SodRuleStore_PersistsCrudAndSchemasExistAcrossAllDatabaseEngines()
    {
        var (db, _, _, _, _) = CreateSqliteHarness();
        var store = new SqliteSodRuleStore(db);

        var rule = new SodRule(
            "SOD-IT-01",
            "Sécurité / Administration",
            "APP-SOC-Lecture",
            "APP-Direction-Indicateurs",
            SodEnforcementMode.Block,
            "Séparation des rôles d'analyse sécurité et de pilotage.");

        await store.SaveAsync(rule);
        Assert.Single(await store.ListAsync());

        await store.DeleteAsync(rule.Id);
        Assert.Empty(await store.ListAsync());

        Assert.Contains("CREATE TABLE IF NOT EXISTS sod_rules", PostgresDatabase.PostgresSchema);
    }

    private (
        SqliteDatabase Db,
        SqliteAccessRequestRepository Repo,
        SqliteNotificationStore Notifications,
        SqliteAuditLog Audit,
        MutableTimeProvider Clock) CreateSqliteHarness()
    {
        var db = new SqliteDatabase(Path.Combine(_root, $"guichet-p3-{Guid.NewGuid():N}.db"));
        db.Initialize();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 7, 14, 0, 0, TimeSpan.Zero));
        return (
            db,
            new SqliteAccessRequestRepository(db),
            new SqliteNotificationStore(db),
            new SqliteAuditLog(db, clock),
            clock);
    }

    private static CurrentUserContext MakeUser(
        string email,
        string displayName,
        IReadOnlyCollection<string> roles,
        IReadOnlyCollection<string> managedGroups) =>
        new(
            email,
            displayName,
            "UT",
            roles.ToHashSet(StringComparer.OrdinalIgnoreCase),
            managedGroups.ToHashSet(StringComparer.OrdinalIgnoreCase));

    private sealed class MutableTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class MutableUserAccessor : ICurrentUserAccessor
    {
        public CurrentUserContext? User { get; set; }
        public Task<CurrentUserContext?> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(User);
    }

    private sealed class NoOpAccessRequestNotifier : IAccessRequestNotifier
    {
        public Task NotifySubmittedAsync(AccessRequest request, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task NotifyDecisionAsync(AccessRequest request, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> NotifyReminderAsync(AccessRequest request, string recipientEmail, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    private sealed class SpyProvisioningService : IAccessProvisioningService
    {
        public int Calls { get; private set; }
        public Task<ProvisioningResult> ProvisionAsync(string requestId, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new ProvisioningResult(true, true, "OK"));
        }

        public Task<ReconciliationResult> ReconcileAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ReconciliationResult(0, 0, 0, 0, DateTimeOffset.UtcNow));
    }

    private sealed class SpySiemEmitter : ISiemEmitter
    {
        public List<SiemEvent> Events { get; } = [];
        public Task EmitAsync(SiemEvent @event, CancellationToken cancellationToken = default)
        {
            Events.Add(@event);
            return Task.CompletedTask;
        }
    }
}
