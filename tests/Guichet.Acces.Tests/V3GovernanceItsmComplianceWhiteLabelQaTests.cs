using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Guichet.Acces.Application.Approvals;
using Guichet.Acces.Application.Auditing;
using Guichet.Acces.Application.Compliance;
using Guichet.Acces.Application.Directory;
using Guichet.Acces.Application.Entra;
using Guichet.Acces.Application.Governance;
using Guichet.Acces.Application.Itsm;
using Guichet.Acces.Application.Localization;
using Guichet.Acces.Application.Maintenance;
using Guichet.Acces.Application.Notifications;
using Guichet.Acces.Application.Security;
using Guichet.Acces.Domain.AccessRequests;
using Guichet.Acces.Domain.Compliance;
using Guichet.Acces.Infrastructure.Auditing;
using Guichet.Acces.Infrastructure.Compliance;
using Guichet.Acces.Infrastructure.Directory;
using Guichet.Acces.Infrastructure.Entra;
using Guichet.Acces.Infrastructure.Itsm;
using Guichet.Acces.Infrastructure.Persistence;
using Guichet.Acces.Web.Background;
using Guichet.Acces.Web.Configuration;
using Guichet.Acces.Web.Formatting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Tests;

public sealed class V3GovernanceItsmComplianceWhiteLabelQaTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        $"guichet-iter8-qa-{Guid.NewGuid():N}");

    public V3GovernanceItsmComplianceWhiteLabelQaTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch
            {
                // Nettoyage best-effort.
            }
        }
    }

    // -------------------------------------------------------------------------
    // 1. P3 — Approbation Multiniveau, Identités, Escalade Worker & Moteur SoD
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("j.dupont@organisation.example")]
    [InlineData("J.DUPONT@ORGANISATION.EXAMPLE")]
    [InlineData("  j.dupont@organisation.example  ")]
    [InlineData("GUICHET\\j.dupont")]
    [InlineData("guichet\\J.DUPONT")]
    [InlineData("j.dupont")]
    [InlineData("CN=j.dupont,OU=Utilisateurs,DC=guichet,DC=lab")]
    public void MultiLevelApproval_BlocksSelfApprovalAcrossIdentityFormatVariants(string approverVariant)
    {
        var now = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
        var request = CreateMultiLevelRequest(
            id: "D-2026-9001",
            requesterEmail: "j.dupont@organisation.example",
            now: now);

        var result = request.Approve(approverVariant, "Auto-validation tentée", now.AddMinutes(5));

        Assert.False(result.Succeeded);
        Assert.Contains("propre demande", result.Error ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("approbateur1@organisation.example")]
    [InlineData("APPROBATEUR1@ORGANISATION.EXAMPLE")]
    [InlineData("GUICHET\\approbateur1")]
    [InlineData("approbateur1")]
    [InlineData("CN=approbateur1,OU=DSI,DC=guichet,DC=lab")]
    public void MultiLevelApproval_BlocksSameApproverAcrossStepsWithIdentityVariants(string secondStepApproverVariant)
    {
        var now = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
        var request = CreateMultiLevelRequest(
            id: "D-2026-9002",
            requesterEmail: "demandeur@organisation.example",
            now: now);

        var step1 = request.Approve("approbateur1@organisation.example", "Palier 1 OK", now.AddMinutes(5));
        Assert.True(step1.Succeeded, step1.Error);
        Assert.Equal(RequestStatus.Pending, step1.Request!.Status);
        Assert.Equal(1, step1.Request.CurrentStepIndex);

        var step2 = step1.Request.Approve(secondStepApproverVariant, "Tentative double validation", now.AddMinutes(10));
        Assert.False(step2.Succeeded);
        Assert.Contains("plusieurs paliers", step2.Error ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MultiLevelApproval_AllowsDistinctDomainsWithSameLocalPart()
    {
        var now = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
        var request = CreateMultiLevelRequest(
            id: "D-2026-9003",
            requesterEmail: "alex@filiale-a.example",
            now: now);

        var step1 = request.Approve("alex@filiale-b.example", "Palier 1 OK", now.AddMinutes(5));
        Assert.True(step1.Succeeded, step1.Error);

        var step2 = step1.Request!.Approve("alex@filiale-c.example", "Palier 2 OK", now.AddMinutes(10));
        Assert.True(step2.Succeeded, step2.Error);
        Assert.Equal(RequestStatus.Approved, step2.Request!.Status);
    }

    [Fact]
    public async Task NotificationWorker_EscalatesOverdueMultiLevelStepIdempotentlyUnderDistributedLease()
    {
        var db = CreateSqliteDb();
        var clock = new MutableClock(new DateTimeOffset(2026, 12, 7, 9, 0, 0, TimeSpan.Zero));
        var repo = new SqliteAccessRequestRepository(db);
        var notifStore = new SqliteNotificationStore(db);
        var audit = new SqliteAuditLog(db, clock);
        var leaseStore = new SqliteDistributedLeaseStore(db, clock);

        var workflowOptions = Options.Create(new ApprovalWorkflowOptions
        {
            DefaultEscalationEmail = "escalade-sec@organisation.example",
            Policies =
            [
                new ApprovalPolicyConfig
                {
                    ScopePattern = "GG-FIN-*",
                    Steps =
                    [
                        new ApprovalStepConfig { Name = "Gestionnaire", RequiredRole = AppRoles.Approver, SlaHours = 4 },
                        new ApprovalStepConfig { Name = "Propriétaire", RequiredRole = AppRoles.Owner, SlaHours = 8 }
                    ]
                }
            ]
        });

        var request = CreateMultiLevelRequest(
            id: "D-2026-9010",
            requesterEmail: "amina@organisation.example",
            now: clock.GetUtcNow(),
            scope: "GG-FIN-Appro",
            firstStepSlaHours: 4,
            escalationEmail: "escalade-sec@organisation.example");
        await repo.SaveAsync(request);

        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<IAccessRequestRepository>(repo);
        services.AddSingleton<INotificationStore>(notifStore);
        services.AddSingleton<IAuditLog>(audit);
        services.AddSingleton<IOptions<ApprovalWorkflowOptions>>(workflowOptions);
        services.AddSingleton<IOptions<EmailOptions>>(Options.Create(new EmailOptions { Enabled = false }));
        services.AddSingleton<IOptions<NotificationOptions>>(Options.Create(new NotificationOptions
        {
            RemindersEnabled = false,
            ReminderAfterHours = 48
        }));
        services.AddSingleton<IEmailSender>(new NoOpEmailSender());
        services.AddSingleton<IAccessRequestNotifier>(new NoOpNotifier());
        services.AddSingleton<IUserProfileStore>(new EmptyUserProfileStore());
        services.AddSingleton<IDirectoryGroupReader>(new DemoDirectoryGroupReader(new DemoDirectoryStore(clock)));
        services.AddSingleton<ICurrentUserAccessor>(new MutableUserAccessor());
        services.AddLogging();
        services.AddScoped<NotificationService>();
        services.AddScoped<NotificationOutboxService>();
        services.AddScoped<NotificationReminderService>();
        services.AddScoped<ApprovalEscalationService>();

        await using var provider = services.BuildServiceProvider();
        var worker = new NotificationWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            leaseStore,
            Options.Create(new DistributedLeaseOptions { DefaultDurationSeconds = 60, InstanceId = "replica-1" }),
            Options.Create(new NotificationOptions { OutboxPollSeconds = 30 }),
            NullLogger<NotificationWorker>.Instance);

        // Avant l'échéance (t+2h) : aucune escalade.
        clock.Advance(TimeSpan.FromHours(2));
        Assert.True(await worker.RunCycleAsync(CancellationToken.None));
        var beforeDue = await repo.FindAsync(request.Id);
        Assert.Null(beforeDue!.CurrentStep!.EscalatedAt);

        // Après l'échéance (t+5h) : escalade exécutée une seule fois.
        clock.Advance(TimeSpan.FromHours(3));
        Assert.True(await worker.RunCycleAsync(CancellationToken.None));

        // Exécutions répétées du worker : strictement idempotent.
        clock.Advance(TimeSpan.FromMinutes(15));
        Assert.True(await worker.RunCycleAsync(CancellationToken.None));
        clock.Advance(TimeSpan.FromMinutes(30));
        Assert.True(await worker.RunCycleAsync(CancellationToken.None));

        var afterCycles = await repo.FindAsync(request.Id);
        Assert.NotNull(afterCycles!.CurrentStep!.EscalatedAt);
        Assert.Equal("escalade-sec@organisation.example", afterCycles.CurrentStep.AssignedApproverEmail);

        var escalatedNotifs = (await notifStore.ListForAsync("escalade-sec@organisation.example"))
            .Where(n => n.Kind == NotificationKind.RequestEscalated && n.RequestId == request.Id)
            .ToArray();
        Assert.Single(escalatedNotifs);

        var escalationAudits = (await audit.QueryAsync(new AuditFilter(), limit: 50))
            .Where(a => a.Action == "Escalade d'approbation" && (a.Detail?.Contains(request.Id) ?? false))
            .ToArray();
        Assert.Single(escalationAudits);
    }

    [Fact]
    public async Task SodEngine_ReEvaluatesAtApprovalTimeDetectsRaceConditionAndEmitsSiemAndAudit()
    {
        var db = CreateSqliteDb();
        var clock = new MutableClock(new DateTimeOffset(2026, 12, 7, 11, 0, 0, TimeSpan.Zero));
        var repo = new SqliteAccessRequestRepository(db);
        var sodStore = new SqliteSodRuleStore(db);
        var audit = new SqliteAuditLog(db, clock);
        var siem = new CapturingSiemEmitter();
        var directory = new DemoDirectoryGroupReader(new DemoDirectoryStore(clock));
        var provisioning = new RecordingProvisioningService();
        var userAccessor = new MutableUserAccessor();

        var sodService = new SodEvaluationService(
            sodStore,
            directory,
            repo,
            audit,
            siem,
            Options.Create(new SodOptions()),
            clock);

        var requestService = new AccessRequestService(
            repo,
            directory,
            userAccessor,
            new NoOpNotifier(),
            Options.Create(new ApprovalOptions()),
            clock,
            sodService,
            Options.Create(new SodOptions()));

        var approvalService = new ApprovalService(
            repo,
            provisioning,
            clock,
            userAccessor,
            new NoOpNotifier(),
            sodService,
            audit: audit);

        // 1. Aucune règle SoD au moment de la soumission de deux demandes en parallèle.
        userAccessor.User = new CurrentUserContext(
            "m.gagne",
            "Marc Gagné",
            "m.gagne@organisation.example",
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { AppRoles.Requester },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        var reqA = await requestService.SubmitGroupAccessAsync(
            "APP-Finance-Validation",
            "Accès comptabilité pour clôture mensuelle.",
            "30 jours",
            RequestRisk.Medium);
        Assert.True(reqA.Succeeded, reqA.Error);

        var reqB = await requestService.SubmitGroupAccessAsync(
            "APP-Approvisionnement-Lecture",
            "Accès approbation pour suppléance temporaire.",
            "30 jours",
            RequestRisk.Medium);
        Assert.True(reqB.Succeeded, reqB.Error);

        // 2. Une règle SoD bloquante est activée avant la décision d'approbation (condition de course / réévaluation).
        await sodStore.SaveAsync(new SodRule(
            "SOD-RACE-01",
            "Finance / Approvisionnement",
            "APP-Finance-Validation",
            "APP-Approvisionnement-Lecture",
            SodEnforcementMode.Block,
            "Cumul interdit entre validation financière et approvisionnement."));

        userAccessor.User = new CurrentUserContext(
            "approbateur.fin",
            "Claire Approbateur",
            "claire.approbateur@organisation.example",
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { AppRoles.Approver },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "APP-Finance-Validation", "APP-Approvisionnement-Lecture" });

        var decision = await approvalService.ApproveAsync(reqB.Request!.Id, "Tentative d'approbation");
        Assert.False(decision.Succeeded);
        Assert.Contains("SoD", decision.Error ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.Empty(provisioning.ProvisionedIds);

        // 3. Vérifier émission SIEM et journal d'audit immuable.
        var sodSiem = Assert.Single(siem.Events, e => e.Category == "SoD" && e.Action == "SodConflictDetected");
        Assert.Equal("High", sodSiem.Severity);
        Assert.Equal("APP-Approvisionnement-Lecture", sodSiem.Resource);
        Assert.Contains("Demande en attente", sodSiem.Detail);

        var sodAudit = (await audit.QueryAsync(new AuditFilter(), limit: 50))
            .Where(e => e.Action == "Contrôle SoD" && e.Result == "Bloqué (SoD)")
            .ToArray();
        Assert.Single(sodAudit);
        Assert.True(audit.VerifyChain());
    }

    // -------------------------------------------------------------------------
    // 2. P4 — Connecteurs ITSM (ServiceNow & Jira) : Fail-Closed & Timeout
    // -------------------------------------------------------------------------

    [Fact]
    public async Task ServiceNowConnector_RejectsTimeoutMissingRequesterAndSubstringSpoofFailClosed()
    {
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            var url = request.RequestUri!.ToString();
            if (url.Contains("CHG-TIMEOUT"))
            {
                throw new TaskCanceledException("Simulated HttpClient timeout.");
            }

            if (url.Contains("CHG-NOREQ"))
            {
                return JsonResponse("""
                    {
                      "result": [{
                        "sys_id": { "value": "sys-1" },
                        "state": { "value": "-3", "display_value": "Authorize" },
                        "short_description": { "display_value": "Ticket sans demandeur" }
                      }]
                    }
                    """);
            }

            if (url.Contains("CHG-SPOOF"))
            {
                return JsonResponse("""
                    {
                      "result": [{
                        "sys_id": { "value": "sys-2" },
                        "state": { "value": "-3", "display_value": "Authorize" },
                        "requested_by": { "display_value": "alice.martin@organisation.example" }
                      }]
                    }
                    """);
            }

            return JsonResponse("""{ "result": [] }""");
        });

        var options = Options.Create(new ItsmOptions
        {
            Enabled = true,
            Provider = ItsmProvider.ServiceNow,
            BaseUrl = "https://itsm.organisation.example",
            Username = "svc",
            ApiToken = "tok",
            RequireRequesterMatch = true
        });

        var connector = new ServiceNowItsmConnector(new HttpClient(handler), options);

        // Timeout -> échec propre fail-closed (pas d'exception TaskCanceledException non gérée).
        var timedOut = await connector.ValidateTicketAsync("CHG-TIMEOUT", "al@organisation.example");
        Assert.False(timedOut.IsValid);

        // Demandeur absent dans le billet -> rejeté quand RequireRequesterMatch=true.
        var noReq = await connector.ValidateTicketAsync("CHG-NOREQ", "al@organisation.example");
        Assert.False(noReq.IsValid);

        // Substring spoof : "al@..." ne doit PAS correspondre à "alice.martin@...".
        var spoof = await connector.ValidateTicketAsync("CHG-SPOOF", "al@organisation.example");
        Assert.False(spoof.IsValid);

        // Billet inexistant (résultat vide) -> rejeté.
        var missing = await connector.ValidateTicketAsync("CHG-404", "al@organisation.example");
        Assert.False(missing.IsValid);

        // Timeout sur AddAuditCommentAsync -> ItsmCommentResult.Failure propre.
        var commentTimeout = await connector.AddAuditCommentAsync("CHG-TIMEOUT", "Audit");
        Assert.False(commentTimeout.Succeeded);
    }

    [Fact]
    public async Task JiraConnector_RejectsTimeoutMissingReporterAndWrongRequesterFailClosed()
    {
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            var url = request.RequestUri!.ToString();
            if (url.Contains("ITSM-TIMEOUT"))
            {
                throw new TaskCanceledException("Simulated Jira timeout.");
            }

            if (url.Contains("ITSM-NOREPORTER"))
            {
                return JsonResponse("""
                    {
                      "key": "ITSM-NOREPORTER",
                      "fields": {
                        "summary": "Ticket sans reporter",
                        "status": { "name": "Open", "statusCategory": { "key": "new" } }
                      }
                    }
                    """);
            }

            if (url.Contains("ITSM-OTHER"))
            {
                return JsonResponse("""
                    {
                      "key": "ITSM-OTHER",
                      "fields": {
                        "summary": "Ticket autre utilisateur",
                        "status": { "name": "Open", "statusCategory": { "key": "new" } },
                        "reporter": { "emailAddress": "autre@organisation.example" }
                      }
                    }
                    """);
            }

            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });

        var options = Options.Create(new ItsmOptions
        {
            Enabled = true,
            Provider = ItsmProvider.JiraServiceManagement,
            BaseUrl = "https://jira.organisation.example",
            Username = "svc@organisation.example",
            ApiToken = "tok",
            RequireRequesterMatch = true
        });

        var connector = new JiraServiceManagementConnector(new HttpClient(handler), options);

        var timedOut = await connector.ValidateTicketAsync("ITSM-TIMEOUT", "amina@organisation.example");
        Assert.False(timedOut.IsValid);

        var noReporter = await connector.ValidateTicketAsync("ITSM-NOREPORTER", "amina@organisation.example");
        Assert.False(noReporter.IsValid);

        var otherUser = await connector.ValidateTicketAsync("ITSM-OTHER", "amina@organisation.example");
        Assert.False(otherUser.IsValid);

        var http500 = await connector.ValidateTicketAsync("ITSM-500", "amina@organisation.example");
        Assert.False(http500.IsValid);

        var comment500 = await connector.AddAuditCommentAsync("ITSM-500", "Audit");
        Assert.False(comment500.Succeeded);
    }

    [Fact]
    public async Task ItsmAuditBridge_IsolatesHttp500AndTimeoutWithoutCorruptingDecisionOrAuditChain()
    {
        var db = CreateSqliteDb();
        var clock = new MutableClock(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));
        var repo = new SqliteAccessRequestRepository(db);
        var audit = new SqliteAuditLog(db, clock);
        var provisioning = new RecordingProvisioningService();
        var userAccessor = new MutableUserAccessor();

        var jira500Handler = new StubHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var jiraConnector = new JiraServiceManagementConnector(
            new HttpClient(jira500Handler),
            Options.Create(new ItsmOptions
            {
                Enabled = true,
                Provider = ItsmProvider.JiraServiceManagement,
                BaseUrl = "https://jira.organisation.example",
                Username = "svc",
                ApiToken = "tok"
            }));

        var bridge = new ItsmAuditBridge(jiraConnector, NullLogger<ItsmAuditBridge>.Instance);

        var pending = new AccessRequest
        {
            Id = "D-2026-9100",
            Kind = RequestKind.Group,
            Title = "Accès au groupe",
            Scope = "GG-FIN-Appro",
            RequesterName = "Amina",
            RequesterInitials = "AM",
            RequesterRole = "Demandeur",
            RequesterEmail = "amina@organisation.example",
            TypeLabel = "Groupe AD",
            Duration = "30 jours",
            DueAt = clock.GetUtcNow().AddHours(24),
            Risk = RequestRisk.High,
            Justification = "Besoin métier validé par ticket ITSM.",
            SubmittedAt = clock.GetUtcNow(),
            TicketNumber = "ITSM-500"
        };
        await repo.SaveAsync(pending);

        userAccessor.User = new CurrentUserContext(
            "approbateur",
            "Marc Approbateur",
            "marc.approbateur@organisation.example",
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { AppRoles.Approver },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "GG-FIN-Appro" });

        var approvalService = new ApprovalService(
            repo,
            provisioning,
            clock,
            userAccessor,
            new NoOpNotifier(),
            itsmBridge: bridge,
            audit: audit);

        var decision = await approvalService.ApproveAsync(pending.Id, "Approuvé malgré panne ITSM");
        Assert.True(decision.Succeeded, decision.Error);
        Assert.Equal(RequestStatus.Approved, decision.Request!.Status);
        Assert.Contains(pending.Id, provisioning.ProvisionedIds);

        var saved = await repo.FindAsync(pending.Id);
        Assert.Equal(RequestStatus.Approved, saved!.Status);
        Assert.True(audit.VerifyChain());
        var entries = await audit.QueryAsync(new AuditFilter(), limit: 20);
        Assert.Contains(entries, e => e.Action == "Approbation de demande" && (e.Detail?.Contains(pending.Id) ?? false));
    }

    // -------------------------------------------------------------------------
    // 3. P5 — Recertification (Maintenir/Révoquer/Expiration) & Dossier X.509
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Recertification_ScheduledOpeningIdempotentAndNotificationOnlyExpiryPreservesDirectory()
    {
        var db = CreateSqliteDb();
        var clock = new MutableClock(new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero));
        var store = new SqliteRecertificationStore(db);
        var notifStore = new SqliteNotificationStore(db);
        var audit = new SqliteAuditLog(db, clock);
        var demoStore = new DemoDirectoryStore(clock);
        var reader = new DemoDirectoryGroupReader(demoStore);
        var writer = new DemoDirectoryMembershipWriter(demoStore);

        var recertOptions = Options.Create(new RecertificationOptions
        {
            Enabled = true,
            Schedules =
            [
                new RecertificationScheduleConfig
                {
                    Name = "Revue trimestrielle RH",
                    ScopePattern = "APP-RH-*",
                    FrequencyDays = 90,
                    WindowDays = 7,
                    ExpiryAction = RecertificationExpiryAction.NotificationSeulement,
                    DefaultReviewerEmail = "rh-owner@organisation.example"
                }
            ]
        });

        var service = new RecertificationService(
            store,
            reader,
            writer,
            notifStore,
            audit,
            recertOptions,
            clock,
            NullLogger<RecertificationService>.Instance);

        // Ouverture planifiée initiale.
        var cycle1 = await service.ProcessScheduledAndOverdueAsync();
        Assert.Equal(1, cycle1.CampaignsOpened);
        Assert.Equal(0, cycle1.CampaignsCompleted);

        // Relance immédiate : ne duplique pas la campagne active.
        var cycle2 = await service.ProcessScheduledAndOverdueAsync();
        Assert.Equal(0, cycle2.CampaignsOpened);

        var campaign = Assert.Single(await store.ListCampaignsAsync());
        var items = await store.ListItemsAsync(campaign.Id);
        Assert.NotEmpty(items);
        var initialMemberCount = items.Count;

        // Décider Maintenir sur le 1er élément, laisser les autres sans réponse.
        var kept = await service.DecideItemAsync(
            items[0].Id,
            RecertificationDecision.Maintenir,
            "rh-owner@organisation.example",
            "Membre actif confirmé");
        Assert.NotNull(kept);
        Assert.Equal(RecertificationDecision.Maintenir, kept!.Decision);
        Assert.False(kept.RevocationApplied);

        // Avancer au-delà de l'échéance (J+8) : clôture avec NotificationSeulement sans révocation AD.
        clock.Advance(TimeSpan.FromDays(8));
        var expiryCycle = await service.ProcessScheduledAndOverdueAsync();
        Assert.Equal(1, expiryCycle.CampaignsCompleted);
        Assert.Equal(0, expiryCycle.AutoRevocations);

        var closed = await store.FindCampaignAsync(campaign.Id);
        Assert.Equal(RecertificationCampaignStatus.Completed, closed!.Status);
        Assert.NotNull(closed.CompletedAt);

        // Vérifier que les membres AD sont toujours présents (NotificationSeulement ne révoque pas).
        var groupDetails = await reader.ReadGroupAsync(items[0].GroupName);
        Assert.NotNull(groupDetails);
        Assert.Equal(initialMemberCount, groupDetails!.Members.Count);

        // Dans la fenêtre FrequencyDays (J+30 < 90) : aucune nouvelle campagne ne s'ouvre.
        clock.Advance(TimeSpan.FromDays(22));
        var midCycle = await service.ProcessScheduledAndOverdueAsync();
        Assert.Equal(0, midCycle.CampaignsOpened);
    }

    [Fact]
    public async Task EvidenceDossier_DetectsSingleBitTamperingAndStrippedSignature()
    {
        var db = CreateSqliteDb();
        var clock = new MutableClock(new DateTimeOffset(2026, 12, 7, 14, 0, 0, TimeSpan.Zero));
        var audit = new SqliteAuditLog(db, clock);
        var repo = new SqliteAccessRequestRepository(db);
        var recertStore = new SqliteRecertificationStore(db);

        using var cert = CreateSelfSignedCert("CN=Guichet QA BitFlip Signer");
        var signer = new LocalX509EvidenceSigner(cert);
        var service = new EvidenceDossierService(audit, repo, recertStore, signer, clock);

        var pkg = await service.GenerateAsync(
            new EvidenceDossierRequest(
                clock.GetUtcNow().AddDays(-30),
                clock.GetUtcNow().AddDays(1),
                OrganizationName: "Org QA",
                Language: "fr"),
            "auditeur@organisation.example");

        // Vérification intacte avec thumbprint attendu.
        var ok = service.Verify(pkg, cert.Thumbprint);
        Assert.True(ok.IsValid);
        Assert.True(ok.SignatureValid);

        // 1. Altération 1 bit dans les octets PDF.
        var flippedPdf = (byte[])pkg.PdfBytes.Clone();
        flippedPdf[flippedPdf.Length / 2] ^= 0x01;
        var pdfCheck = service.Verify(pkg with { PdfBytes = flippedPdf }, cert.Thumbprint);
        Assert.False(pdfCheck.IsValid);
        Assert.False(pdfCheck.PdfHashValid);

        // 2. Altération 1 bit dans la signature PKCS#7/CMS.
        var sigBytes = Convert.FromBase64String(pkg.SignatureCmsBase64!);
        sigBytes[^1] ^= 0x01;
        var sigCheck = service.Verify(pkg with { SignatureCmsBase64 = Convert.ToBase64String(sigBytes) }, cert.Thumbprint);
        Assert.False(sigCheck.IsValid);
        Assert.Equal(false, sigCheck.SignatureValid);

        // 3. Suppression de la signature (stripping) alors qu'un thumbprint est exigé -> doit ÉCHOUER.
        var strippedCheck = service.Verify(pkg with { SignatureCmsBase64 = null }, cert.Thumbprint);
        Assert.False(strippedCheck.IsValid);
        Assert.Equal(false, strippedCheck.SignatureValid);
    }

    [Fact]
    public async Task ComplianceDossierEndpoint_EnforcesRbacGeneratesSignedZipLocalizesAndRateLimits()
    {
        var pfxPath = Path.Combine(_root, "evidence-signer.pfx");
        const string pfxPassword = "QaSigningPassword!2026";
        string expectedThumbprint;
        using (var cert = CreateSelfSignedCert("CN=Guichet HTTP Endpoint Signer"))
        {
            expectedThumbprint = cert.Thumbprint;
            await File.WriteAllBytesAsync(pfxPath, cert.Export(X509ContentType.Pfx, pfxPassword));
        }

        await using var host = new ComplianceWebHost(_root, pfxPath, pfxPassword);
        await host.StartAsync();

        // 1. RBAC : anonyme, demandeur, approbateur et propriétaire sont refusés.
        using (var anon = host.CreateAnonymousClient())
        {
            using var resp = await anon.GetAsync("/compliance/dossier.zip");
            Assert.NotEqual(HttpStatusCode.OK, resp.StatusCode);
        }

        foreach (var persona in new[] { "demandeur", "approbateur", "proprietaire" })
        {
            using var deniedClient = await host.CreateAuthenticatedClientAsync(persona);
            using var resp = await deniedClient.GetAsync("/compliance/dossier.zip");
            Assert.NotEqual(HttpStatusCode.OK, resp.StatusCode);
        }

        // 2. Auditeur : HTTP 200 application/zip avec PDF, manifest.json, SHA256SUMS.txt et manifest.json.p7s.
        using var auditorClient = await host.CreateAuthenticatedClientAsync("auditeur");
        using var okResp = await auditorClient.GetAsync("/compliance/dossier.zip?lang=es");
        Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
        Assert.Equal("application/zip", okResp.Content.Headers.ContentType?.MediaType);

        var zipBytes = await okResp.Content.ReadAsByteArrayAsync();
        using var ms = new MemoryStream(zipBytes);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);

        Assert.NotNull(zip.GetEntry("dossier-audit.pdf"));
        Assert.NotNull(zip.GetEntry("manifest.json"));
        Assert.NotNull(zip.GetEntry("SHA256SUMS.txt"));
        Assert.NotNull(zip.GetEntry("manifest.json.p7s"));

        var pdfBytes = ReadZipEntry(zip, "dossier-audit.pdf");
        var manifestBytes = ReadZipEntry(zip, "manifest.json");
        var sumsText = Encoding.UTF8.GetString(ReadZipEntry(zip, "SHA256SUMS.txt"));
        var p7sBytes = ReadZipEntry(zip, "manifest.json.p7s");

        Assert.StartsWith("%PDF-1.4", Encoding.ASCII.GetString(pdfBytes));
        Assert.Contains("Expediente de evidencias", Encoding.Latin1.GetString(pdfBytes));
        Assert.Contains(EvidenceDossierPackage.ComputeSha256Hex(pdfBytes), sumsText);
        Assert.Contains(EvidenceDossierPackage.ComputeSha256Hex(manifestBytes), sumsText);

        using var manifestDoc = JsonDocument.Parse(manifestBytes);
        Assert.True(manifestDoc.RootElement.GetProperty("auditIntegrity").GetProperty("chainVerified").GetBoolean());

        var verifier = new LocalX509EvidenceSigner(Options.Create(new EvidenceSigningOptions()));
        var p7sB64 = Convert.ToBase64String(p7sBytes);
        Assert.True(verifier.VerifyDetached(manifestBytes, p7sB64, expectedThumbprint));

        // Manipulation 1 bit sur le manifeste extrait du ZIP -> signature invalide.
        var tamperedManifest = (byte[])manifestBytes.Clone();
        tamperedManifest[0] ^= 0x01;
        Assert.False(verifier.VerifyDetached(tamperedManifest, p7sB64, expectedThumbprint));

        // 3. Rate-limiting (politique "export" = 20 req/min ; 1 déjà envoyée, 19 suivantes passent, la 21e -> 429).
        for (var i = 2; i <= 20; i++)
        {
            using var r = await auditorClient.GetAsync("/compliance/dossier.zip");
            Assert.True(
                r.StatusCode == HttpStatusCode.OK,
                $"Requête /compliance/dossier.zip #{i} attendue 200, reçu {(int)r.StatusCode}.");
        }

        using var throttled = await auditorClient.GetAsync("/compliance/dossier.zip");
        Assert.Equal(HttpStatusCode.TooManyRequests, throttled.StatusCode);
    }

    // -------------------------------------------------------------------------
    // 4. P6 — i18n FR/EN/ES & Marque Blanche Multi-Nœuds / Sécurité Logos
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("fr", "fr")]
    [InlineData("fr-CA", "fr")]
    [InlineData("FR-FR", "fr")]
    [InlineData("en", "en")]
    [InlineData("en-US", "en")]
    [InlineData("en-GB", "en")]
    [InlineData("es", "es")]
    [InlineData("es-ES", "es")]
    [InlineData("es-MX", "es")]
    [InlineData("es-CO", "es")]
    [InlineData("de-DE", "fr")]
    [InlineData("pt-BR", "fr")]
    [InlineData("", "fr")]
    [InlineData(null, "fr")]
    public void LocalizerAndUiLanguage_NormalizeRegionalCodesAndFallbackSafelyToFrench(string? input, string expected)
    {
        Assert.Equal(expected, GuichetLocalizer.Normalize(input));

        var ui = new UiLanguage();
        ui.Set(input);
        Assert.Equal(expected, ui.Code);
    }

    [Theory]
    [InlineData("notif.submitted.title", "fr", "Nouvelle demande")]
    [InlineData("notif.submitted.title", "en-US", "New access request")]
    [InlineData("notif.submitted.title", "es-CO", "Nueva solicitud de acceso")]
    [InlineData("sod.blocked", "fr", "séparation des tâches")]
    [InlineData("sod.blocked", "en", "Segregation of Duties")]
    [InlineData("sod.blocked", "es", "segregación de funciones")]
    [InlineData("itsm.ticket.required", "fr", "billet ITSM")]
    [InlineData("itsm.ticket.required", "en", "ITSM ticket")]
    [InlineData("itsm.ticket.required", "es", "ticket ITSM")]
    public void Localizer_ResolvesNotificationsSodAndItsmMessagesInFrEnEs(string key, string lang, string expectedFragment)
    {
        var text = GuichetLocalizer.Get(key, lang, "D-2026-0001");
        Assert.Contains(expectedFragment, text, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>", "script.svg")]
    [InlineData("<svg xmlns=\"http://www.w3.org/2000/svg\" onload=\"alert(1)\"><rect/></svg>", "onload.svg")]
    [InlineData("<svg xmlns=\"http://www.w3.org/2000/svg\"><image href=\"x\" onerror = \"alert(1)\"/></svg>", "onerror.svg")]
    [InlineData("<svg xmlns=\"http://www.w3.org/2000/svg\"><foreignObject><body xmlns=\"http://www.w3.org/1999/xhtml\">XSS</body></foreignObject></svg>", "foreign.svg")]
    [InlineData("<svg xmlns=\"http://www.w3.org/2000/svg\"><a href=\"javascript:alert(1)\"><text>click</text></a></svg>", "js-href.svg")]
    [InlineData("<svg xmlns=\"http://www.w3.org/2000/svg\"><iframe src=\"https://evil.example\"/></svg>", "iframe.svg")]
    [InlineData("<html><body>not an svg</body></html>", "not-svg.svg")]
    public async Task PortalSettingsStore_BlocksMaliciousSvgPayloadsIncludingForeignObjectAndEventHandlers(
        string payload,
        string fileName)
    {
        var store = new PortalSettingsStore(Path.Combine(_root, "svg-sec"), "Organisation", "UTC");
        var res = await store.SaveLogoAsync(new MemoryStream(Encoding.UTF8.GetBytes(payload)), fileName, isDark: false);
        Assert.False(res.Succeeded, $"Le payload malveillant {fileName} aurait dû être bloqué.");
    }

    [Fact]
    public async Task PortalSettingsStore_BlocksMimeSpoofingOversizedAndEmptyAndSyncsLiveBetweenNodes()
    {
        var db = CreateSqliteDb();
        var clock = new MutableClock(new DateTimeOffset(2026, 12, 7, 16, 0, 0, TimeSpan.Zero));
        var sharedRepo = new SqlitePortalSettingsRepository(db, clock);

        var node1 = new PortalSettingsStore(Path.Combine(_root, "sync-n1"), "Org", "UTC", "", sharedRepo);
        var node2 = new PortalSettingsStore(Path.Combine(_root, "sync-n2"), "Org", "UTC", "", sharedRepo);

        // MIME spoofing : HTML renommé en .png/.jpg/.webp -> bloqué.
        var htmlBytes = Encoding.UTF8.GetBytes("<html><script>alert(1)</script></html>");
        Assert.False((await node1.SaveLogoAsync(new MemoryStream(htmlBytes), "spoof.png")).Succeeded);
        Assert.False((await node1.SaveLogoAsync(new MemoryStream(htmlBytes), "spoof.jpg")).Succeeded);
        Assert.False((await node1.SaveLogoAsync(new MemoryStream(htmlBytes), "spoof.webp")).Succeeded);

        // Fichier vide -> bloqué.
        Assert.False((await node1.SaveLogoAsync(new MemoryStream([]), "empty.png")).Succeeded);

        // Taille > 512 KiB -> bloqué.
        var tooLarge = new byte[PortalSettingsStore.MaxLogoBytes + 1];
        tooLarge[0] = 0x89; tooLarge[1] = 0x50; tooLarge[2] = 0x4E; tooLarge[3] = 0x47;
        tooLarge[4] = 0x0D; tooLarge[5] = 0x0A; tooLarge[6] = 0x1A; tooLarge[7] = 0x0A;
        Assert.False((await node1.SaveLogoAsync(new MemoryStream(tooLarge), "too-big.png")).Succeeded);

        // PNG valide (en-tête magique PNG) -> accepté et synchronisé en direct vers node2 via ReloadFromSharedDatabase().
        byte[] validPng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D];
        node1.Update(
            portalTitle: "Portal Multi-Nœud",
            organizationName: "Entreprise Alpha",
            timeZone: "America/Toronto",
            accentColor: "#1d4ed8",
            supportEmail: "ti@alpha.example",
            supportUrl: "",
            announcementBanner: "",
            primaryColor: "#0f172a",
            footerText: "Alpha IGA",
            defaultLanguage: "es-MX");

        var savedPng = await node1.SaveLogoAsync(new MemoryStream(validPng), "alpha.png", isDark: false);
        Assert.True(savedPng.Succeeded, savedPng.Message);

        // Nœud 2 (déjà instancié) recharge depuis la BD partagée.
        node2.ReloadFromSharedDatabase();
        Assert.Equal("Portal Multi-Nœud", node2.Current.PortalTitle);
        Assert.Equal("Entreprise Alpha", node2.Current.OrganizationName);
        Assert.Equal("es", node2.Current.DefaultLanguage);
        var resolved = node2.ResolveLogo(isDark: false);
        Assert.NotNull(resolved);
        Assert.Equal("image/png", resolved!.ContentType);
        Assert.Equal(validPng, resolved.Bytes);
    }

    // -------------------------------------------------------------------------
    // 5. Clôture DISC-3, DISC-1 et DISC-2
    // -------------------------------------------------------------------------

    [Fact]
    public async Task ApprovalService_EnforcesStepRequiredRoleAndAssignedApproverIdentity()
    {
        var db = CreateSqliteDb();
        var clock = new MutableClock(new DateTimeOffset(2026, 12, 7, 13, 0, 0, TimeSpan.Zero));
        var repo = new SqliteAccessRequestRepository(db);
        var provisioning = new RecordingProvisioningService();
        var userAccessor = new MutableUserAccessor();

        var request = new AccessRequest
        {
            Id = "D-2026-9301",
            Kind = RequestKind.Group,
            Title = "Accès au groupe",
            Scope = "APP-Finance-Validation",
            RequesterName = "Amina Benali",
            RequesterInitials = "AB",
            RequesterRole = "Demandeur",
            RequesterEmail = "amina@organisation.example",
            TypeLabel = "Groupe AD",
            Duration = "30 jours",
            DueAt = clock.GetUtcNow().AddHours(12),
            Risk = RequestRisk.High,
            Justification = "Justification métier complète pour test de palier strict.",
            SubmittedAt = clock.GetUtcNow(),
            ApprovalSteps =
            [
                new ApprovalStep(1, "Gestionnaire assigné", AppRoles.Approver, "manager.stage1@organisation.example", null, clock.GetUtcNow().AddHours(12)),
                new ApprovalStep(2, "Propriétaire du groupe", AppRoles.Owner, null, null, clock.GetUtcNow().AddHours(24))
            ],
            CurrentStepIndex = 0
        };
        await repo.SaveAsync(request);

        var service = new ApprovalService(repo, provisioning, clock, userAccessor, new NoOpNotifier());

        // 1. Un autre approbateur (ou propriétaire) ne peut pas décider un palier assigné explicitement à manager.stage1.
        userAccessor.User = new CurrentUserContext(
            "autre.owner",
            "Autre Propriétaire",
            "autre.owner@organisation.example",
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { AppRoles.Owner, AppRoles.Approver },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "APP-Finance-Validation" });
        var wrongAssigned = await service.ApproveAsync(request.Id, "Tentative hors assignation");
        Assert.False(wrongAssigned.Succeeded);
        Assert.Contains("assigné", wrongAssigned.Error ?? "", StringComparison.OrdinalIgnoreCase);

        // 2. L'approbateur assigné (même sous format DOMAIN\account) avec le rôle requis valide le palier 1.
        userAccessor.User = new CurrentUserContext(
            "GUICHET\\manager.stage1",
            "Manager Stage 1",
            "GUICHET\\manager.stage1",
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { AppRoles.Approver },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "APP-Finance-Validation" });
        var step1 = await service.ApproveAsync(request.Id, "Palier 1 validé");
        Assert.True(step1.Succeeded, step1.Error);
        Assert.Equal(1, step1.Request!.CurrentStepIndex);
        Assert.Empty(provisioning.ProvisionedIds);

        // 3. Un autre Approbateur (sans rôle Propriétaire) est rejeté au palier 2 (RequiredRole = Owner).
        userAccessor.User = new CurrentUserContext(
            "autre.approbateur",
            "Autre Approbateur",
            "autre.approbateur@organisation.example",
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { AppRoles.Approver },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "APP-Finance-Validation" });
        var wrongRole = await service.ApproveAsync(request.Id, "Tentative sans rôle Owner");
        Assert.False(wrongRole.Succeeded);
        Assert.Contains("requiert le rôle", wrongRole.Error ?? "", StringComparison.OrdinalIgnoreCase);

        // 4. Un Propriétaire valide le palier 2 -> approbation finale et provisionnement AD déclenché.
        userAccessor.User = new CurrentUserContext(
            "owner.fin",
            "Owner Finance",
            "owner.fin@organisation.example",
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { AppRoles.Owner },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "APP-Finance-Validation" });
        var step2 = await service.ApproveAsync(request.Id, "Palier 2 validé par propriétaire");
        Assert.True(step2.Succeeded, step2.Error);
        Assert.Equal(RequestStatus.Approved, step2.Request!.Status);
        Assert.Single(provisioning.ProvisionedIds);
    }

    [Fact]
    public async Task EntraGovernanceService_ValidatesItsmTicketOnPimActivationAndPublishesAuditComment()
    {
        var db = CreateSqliteDb();
        var clock = new MutableClock(new DateTimeOffset(2026, 12, 7, 15, 0, 0, TimeSpan.Zero));
        var audit = new SqliteAuditLog(db, clock);
        var siem = new CapturingSiemEmitter();
        var entraConnector = new DemoEntraConnector(clock);
        var userAccessor = new MutableUserAccessor
        {
            User = new CurrentUserContext(
                "sophie.gagnon@exemple.org",
                "Sophie Gagnon",
                "SG",
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { AppRoles.Owner },
                new HashSet<string>(StringComparer.OrdinalIgnoreCase))
        };

        var publishedComments = new List<(string Ticket, string Comment)>();
        var handler = new StubHttpMessageHandler((request, body) =>
        {
            var url = request.RequestUri!.ToString();
            if (request.Method == HttpMethod.Get && url.Contains("ITSM-CLOSED"))
            {
                return JsonResponse("""
                    {
                      "key": "ITSM-CLOSED",
                      "fields": {
                        "summary": "Ticket fermé",
                        "status": { "name": "Done", "statusCategory": { "key": "done" } },
                        "reporter": { "emailAddress": "sophie.gagnon@exemple.org" }
                      }
                    }
                    """);
            }

            if (request.Method == HttpMethod.Get && url.Contains("ITSM-PIM-42"))
            {
                return JsonResponse("""
                    {
                      "key": "ITSM-PIM-42",
                      "fields": {
                        "summary": "Activation PIM autorisée",
                        "status": { "name": "Open", "statusCategory": { "key": "new" } },
                        "reporter": { "emailAddress": "sophie.gagnon@exemple.org" }
                      }
                    }
                    """);
            }

            if (request.Method == HttpMethod.Post && url.Contains("/ITSM-PIM-42/comment"))
            {
                publishedComments.Add(("ITSM-PIM-42", body ?? ""));
                return JsonResponse("""{ "id": "c-1" }""");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var jiraConnector = new JiraServiceManagementConnector(
            new HttpClient(handler),
            Options.Create(new ItsmOptions
            {
                Enabled = true,
                Provider = ItsmProvider.JiraServiceManagement,
                BaseUrl = "https://jira.organisation.example",
                Username = "svc",
                ApiToken = "tok"
            }));
        var itsmBridge = new ItsmAuditBridge(jiraConnector, NullLogger<ItsmAuditBridge>.Instance);

        var service = new EntraGovernanceService(
            entraConnector,
            siem,
            audit,
            userAccessor,
            Options.Create(new EntraOptions { Mode = EntraMode.Demo, WritesEnabled = true, MaxActivationHours = 8 }),
            clock,
            jiraConnector,
            itsmBridge);

        var eligibilities = await service.ListPimEligibilitiesAsync("sophie.gagnon@exemple.org");
        Assert.NotEmpty(eligibilities);
        var role = eligibilities[0];

        // 1. Billet fermé -> refus fail-closed avant activation PIM.
        var rejected = await service.RequestPimActivationAsync(new PimActivationRequest(
            RoleDefinitionId: role.RoleDefinitionId,
            RoleDisplayName: role.RoleDisplayName,
            PrincipalUpn: "sophie.gagnon@exemple.org",
            Justification: "Intervention de maintenance planifiée.",
            TicketNumber: "ITSM-CLOSED",
            MfaConfirmed: true,
            DurationHours: 2));
        Assert.False(rejected.Succeeded);
        Assert.Empty(publishedComments);

        // 2. Billet ouvert du demandeur -> activation PIM réussie + commentaire d'audit ITSM publié.
        var activated = await service.RequestPimActivationAsync(new PimActivationRequest(
            RoleDefinitionId: role.RoleDefinitionId,
            RoleDisplayName: role.RoleDisplayName,
            PrincipalUpn: "sophie.gagnon@exemple.org",
            Justification: "Intervention de maintenance planifiée.",
            TicketNumber: "ITSM-PIM-42",
            MfaConfirmed: true,
            DurationHours: 2));
        Assert.True(activated.Succeeded, activated.Message);
        var published = Assert.Single(publishedComments);
        Assert.Equal("ITSM-PIM-42", published.Ticket);
        using var adfDoc = JsonDocument.Parse(published.Comment);
        var adfText = adfDoc.RootElement
            .GetProperty("body").GetProperty("content")[0]
            .GetProperty("content")[0].GetProperty("text").GetString();
        Assert.Contains("Activation rôle PIM", adfText ?? "");
    }

    [Theory]
    [InlineData("en", "A valid ITSM ticket is required", "Request blocked by Segregation of Duties", "New access request", "Access request approved", "Approval escalation", "Recertification campaign opened")]
    [InlineData("es", "Se requiere un ticket ITSM", "Solicitud bloqueada por segregación de funciones", "Nueva solicitud de acceso", "Solicitud de acceso aprobada", "Escalamiento de aprobación", "Campaña de recertificación abierta")]
    public async Task ServiceMessagesAndUiLanguage_LocalizeInEnglishAndSpanishAndFallbackEsToEnOnTwoArgT(
        string language,
        string expectedItsm,
        string expectedSod,
        string expectedSubmittedTitle,
        string expectedApprovedTitle,
        string expectedEscalatedTitle,
        string expectedRecertTitle)
    {
        // Vérification UiLanguage.T(fr, en) : "es" -> "en", "en" -> "en", "fr" -> "fr".
        var ui = new UiLanguage();
        ui.Set("fr");
        Assert.Equal("Bonjour", ui.T("Bonjour", "Hello"));
        ui.Set("en");
        Assert.Equal("Hello", ui.T("Bonjour", "Hello"));
        ui.Set("es");
        Assert.Equal("Hello", ui.T("Bonjour", "Hello"));

        var langProvider = new FixedLanguageProvider(language);
        var db = CreateSqliteDb();
        var clock = new MutableClock(new DateTimeOffset(2026, 12, 7, 16, 0, 0, TimeSpan.Zero));
        var repo = new SqliteAccessRequestRepository(db);
        var notifStore = new SqliteNotificationStore(db);
        var sodStore = new SqliteSodRuleStore(db);
        var recertStore = new SqliteRecertificationStore(db);
        var audit = new SqliteAuditLog(db, clock);
        var demoStore = new DemoDirectoryStore(clock);
        var reader = new DemoDirectoryGroupReader(demoStore);
        var writer = new DemoDirectoryMembershipWriter(demoStore);
        var userAccessor = new MutableUserAccessor
        {
            User = new CurrentUserContext(
                "m.gagne@organisation.example",
                "Marc Gagné",
                "MG",
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { AppRoles.Requester },
                new HashSet<string>(StringComparer.OrdinalIgnoreCase))
        };

        // 1. AccessRequestService : message ITSM requis localisé.
        var itsmRequiredSvc = new AccessRequestService(
            repo,
            reader,
            userAccessor,
            new NoOpNotifier(),
            Options.Create(new ApprovalOptions()),
            clock,
            itsmOptions: Options.Create(new ItsmOptions { Enabled = true, RequireTicketForHighRisk = true }),
            languageProvider: langProvider);
        var missingTicket = await itsmRequiredSvc.SubmitGroupAccessAsync(
            "APP-Finance-Validation",
            "Justification complète pour accès finance.",
            "30 jours",
            RequestRisk.High);
        Assert.False(missingTicket.Succeeded);
        Assert.Contains(expectedItsm, missingTicket.Error ?? "");

        // 2. AccessRequestService : message SoD bloqué localisé.
        await sodStore.SaveAsync(new SodRule(
            "SOD-I18N",
            "Finance / Appro",
            "APP-Finance-Validation",
            "APP-Approvisionnement-Lecture",
            SodEnforcementMode.Block,
            "Conflit SoD"));
        var sodService = new SodEvaluationService(
            sodStore, reader, repo, audit, new CapturingSiemEmitter(), Options.Create(new SodOptions()), clock);
        var sodReqSvc = new AccessRequestService(
            repo, reader, userAccessor, new NoOpNotifier(), Options.Create(new ApprovalOptions()), clock,
            sodEvaluator: sodService,
            languageProvider: langProvider);
        var firstReq = await sodReqSvc.SubmitGroupAccessAsync(
            "APP-Finance-Validation",
            "Justification complète pour premier groupe.",
            "30 jours",
            RequestRisk.Medium);
        Assert.True(firstReq.Succeeded, firstReq.Error);
        var sodBlocked = await sodReqSvc.SubmitGroupAccessAsync(
            "APP-Approvisionnement-Lecture",
            "Justification complète pour groupe en conflit.",
            "30 jours",
            RequestRisk.Medium);
        Assert.False(sodBlocked.Succeeded);
        Assert.Contains(expectedSod, sodBlocked.Error ?? "");

        // 3. NotificationService : titres submitted et approved localisés.
        var notifSvc = new NotificationService(
            notifStore,
            new NoOpEmailSender(),
            Options.Create(new EmailOptions { Enabled = false }),
            new SingleApproverProfileStore("approver@organisation.example", "APP-Finance-Validation"),
            reader,
            userAccessor,
            clock,
            NullLogger<NotificationService>.Instance,
            langProvider);
        await notifSvc.NotifySubmittedAsync(firstReq.Request!);
        var submittedNotif = Assert.Single(await notifStore.ListForAsync("approver@organisation.example"));
        Assert.Contains(expectedSubmittedTitle, submittedNotif.Title);

        var approvedReq = firstReq.Request! with { Status = RequestStatus.Approved, DecidedBy = "approver@organisation.example" };
        await notifSvc.NotifyDecisionAsync(approvedReq);
        var decisionNotif = Assert.Single(await notifStore.ListForAsync("m.gagne@organisation.example"));
        Assert.Contains(expectedApprovedTitle, decisionNotif.Title);

        // 4. ApprovalEscalationService : titre escalade localisé.
        var overdueReq = CreateMultiLevelRequest(
            "D-2026-9400",
            "m.gagne@organisation.example",
            clock.GetUtcNow().AddHours(-20),
            firstStepSlaHours: 4,
            escalationEmail: "esc@organisation.example");
        await repo.SaveAsync(overdueReq);
        var escalationSvc = new ApprovalEscalationService(
            repo,
            notifStore,
            audit,
            Options.Create(new ApprovalWorkflowOptions { DefaultEscalationEmail = "esc@organisation.example" }),
            clock,
            NullLogger<ApprovalEscalationService>.Instance,
            langProvider);
        var escResult = await escalationSvc.RunAsync();
        Assert.Equal(1, escResult.Escalated);
        var escNotif = Assert.Single(await notifStore.ListForAsync("esc@organisation.example"));
        Assert.Contains(expectedEscalatedTitle, escNotif.Title);

        // 5. RecertificationService : titre ouverture campagne localisé.
        var recertSvc = new RecertificationService(
            recertStore,
            reader,
            writer,
            notifStore,
            audit,
            Options.Create(new RecertificationOptions()),
            clock,
            NullLogger<RecertificationService>.Instance,
            langProvider);
        await recertSvc.OpenCampaignAsync(
            "Q4 Review",
            "APP-RH-*",
            14,
            RecertificationExpiryAction.NotificationSeulement,
            "recert@organisation.example");
        var recertNotif = Assert.Single(await notifStore.ListForAsync("recert@organisation.example"));
        Assert.Contains(expectedRecertTitle, recertNotif.Title);
    }

    // -------------------------------------------------------------------------
    // Helpers & Doublures
    // -------------------------------------------------------------------------

    private SqliteDatabase CreateSqliteDb()
    {
        var db = new SqliteDatabase(Path.Combine(_root, $"guichet-qa-{Guid.NewGuid():N}.db"));
        db.Initialize();
        return db;
    }

    private static AccessRequest CreateMultiLevelRequest(
        string id,
        string requesterEmail,
        DateTimeOffset now,
        string scope = "GG-FIN-Appro",
        int firstStepSlaHours = 12,
        string? escalationEmail = "escalade@organisation.example") =>
        new()
        {
            Id = id,
            Kind = RequestKind.Group,
            Title = "Accès au groupe",
            Scope = scope,
            RequesterName = "Demandeur QA",
            RequesterInitials = "DQ",
            RequesterRole = "Demandeur",
            RequesterEmail = requesterEmail,
            TypeLabel = "Groupe AD",
            Duration = "30 jours",
            DueAt = now.AddHours(firstStepSlaHours),
            Risk = RequestRisk.High,
            Justification = "Justification métier complète pour test QA.",
            SubmittedAt = now,
            ApprovalSteps =
            [
                new ApprovalStep(1, "Gestionnaire", AppRoles.Approver, null, escalationEmail, now.AddHours(firstStepSlaHours)),
                new ApprovalStep(2, "Propriétaire", AppRoles.Owner, null, escalationEmail, now.AddHours(firstStepSlaHours + 12))
            ],
            CurrentStepIndex = 0
        };

    private static X509Certificate2 CreateSelfSignedCert(string subject)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
    }

    private static byte[] ReadZipEntry(ZipArchive zip, string entryName)
    {
        var entry = zip.GetEntry(entryName) ?? throw new InvalidOperationException($"Entrée ZIP absente : {entryName}");
        using var stream = entry.Open();
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class MutableUserAccessor : ICurrentUserAccessor
    {
        public CurrentUserContext? User { get; set; }
        public Task<CurrentUserContext?> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(User);
    }

    private sealed class NoOpNotifier : IAccessRequestNotifier
    {
        public Task NotifySubmittedAsync(AccessRequest request, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task NotifyDecisionAsync(AccessRequest request, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> NotifyReminderAsync(AccessRequest request, string recipientEmail, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    private sealed class NoOpEmailSender : IEmailSender
    {
        public Task SendAsync(
            string recipientEmail,
            string subject,
            string body,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class EmptyUserProfileStore : IUserProfileStore
    {
        public Task<UserProfile?> FindAsync(string identity, CancellationToken cancellationToken = default) =>
            Task.FromResult<UserProfile?>(null);

        public Task<IReadOnlyList<UserProfile>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<UserProfile>>([]);
    }

    private sealed class SingleApproverProfileStore(string email, string managedGroup) : IUserProfileStore
    {
        private readonly UserProfile _profile = new(
            email,
            "Approver QA",
            "AQ",
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { AppRoles.Approver },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { managedGroup });

        public Task<UserProfile?> FindAsync(string identity, CancellationToken cancellationToken = default) =>
            Task.FromResult<UserProfile?>(identity.Equals(email, StringComparison.OrdinalIgnoreCase) ? _profile : null);

        public Task<IReadOnlyList<UserProfile>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<UserProfile>>([_profile]);
    }

    private sealed class FixedLanguageProvider(string language) : IPortalLanguageProvider
    {
        public string CurrentLanguage => language;
    }

    private sealed class RecordingProvisioningService : IAccessProvisioningService
    {
        public List<string> ProvisionedIds { get; } = [];
        public Task<ProvisioningResult> ProvisionAsync(string requestId, CancellationToken cancellationToken = default)
        {
            ProvisionedIds.Add(requestId);
            return Task.FromResult(new ProvisioningResult(true, false, "OK"));
        }

        public Task<ReconciliationResult> ReconcileAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ReconciliationResult(0, 0, 0, 0, DateTimeOffset.UtcNow));
    }

    private sealed class CapturingSiemEmitter : ISiemEmitter
    {
        public List<SiemEvent> Events { get; } = [];
        public Task EmitAsync(SiemEvent @event, CancellationToken cancellationToken = default)
        {
            Events.Add(@event);
            return Task.CompletedTask;
        }
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return responder(request, body);
        }
    }

    private sealed class ComplianceWebHost(string root, string pfxPath, string pfxPassword) : IAsyncDisposable
    {
        private readonly string _hostRoot = Path.Combine(root, $"webhost-{Guid.NewGuid():N}");
        private readonly List<string> _stderr = [];
        private Process? _process;

        public Uri BaseAddress { get; private set; } = null!;

        public async Task StartAsync()
        {
            Directory.CreateDirectory(_hostRoot);
            BaseAddress = new Uri($"http://127.0.0.1:{FindFreePort()}/");

            var webDll = Path.Combine(AppContext.BaseDirectory, "Guichet.Acces.Web.dll");
            var psi = new ProcessStartInfo(ResolveDotnetExecutable(), $"\"{webDll}\"")
            {
                WorkingDirectory = AppContext.BaseDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };

            psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
            psi.Environment["ASPNETCORE_URLS"] = BaseAddress.ToString().TrimEnd('/');
            psi.Environment["Guichet__ReverseProxy__DisableHttpsRedirection"] = "true";
            psi.Environment["Guichet__Storage__DatabasePath"] = Path.Combine(_hostRoot, "guichet.db");
            psi.Environment["Guichet__Backup__Directory"] = Path.Combine(_hostRoot, "backups");
            psi.Environment["Guichet__Backup__RunOnStartup"] = "false";
            psi.Environment["Guichet__Logging__FilePath"] = Path.Combine(_hostRoot, "logs");
            psi.Environment["Guichet__DataProtection__KeysPath"] = Path.Combine(_hostRoot, "keys");
            psi.Environment["Guichet__Siem__FilePath"] = Path.Combine(_hostRoot, "siem");
            psi.Environment["Guichet__Provisioning__RunOnStartup"] = "false";
            psi.Environment["Guichet__Expirations__RunOnStartup"] = "false";
            psi.Environment["Guichet__Recertification__Enabled"] = "false";
            psi.Environment["Guichet__EvidenceSigning__Enabled"] = "true";
            psi.Environment["Guichet__EvidenceSigning__PfxPath"] = pfxPath;
            psi.Environment["Guichet__EvidenceSigning__PfxPassword"] = pfxPassword;

            _process = Process.Start(psi) ?? throw new InvalidOperationException("Impossible de démarrer Guichet.Acces.Web.");
            _process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not null)
                {
                    lock (_stderr) { _stderr.Add(e.Data); }
                }
            };
            _process.BeginErrorReadLine();
            _process.BeginOutputReadLine();

            using var probe = new HttpClient { BaseAddress = BaseAddress, Timeout = TimeSpan.FromSeconds(2) };
            var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
            while (DateTimeOffset.UtcNow < deadline)
            {
                if (_process.HasExited)
                {
                    throw new InvalidOperationException(
                        $"Guichet.Acces.Web arrêté prématurément ({_process.ExitCode}) : {string.Join(Environment.NewLine, _stderr)}");
                }

                try
                {
                    using var r = await probe.GetAsync("/connexion");
                    if (r.StatusCode == HttpStatusCode.OK)
                    {
                        return;
                    }
                }
                catch
                {
                }

                await Task.Delay(150);
            }

            throw new TimeoutException($"Guichet.Acces.Web n'a pas démarré sur {BaseAddress}.");
        }

        public HttpClient CreateAnonymousClient() =>
            new(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = BaseAddress };

        public async Task<HttpClient> CreateAuthenticatedClientAsync(string persona)
        {
            var cookies = new CookieContainer();
            var client = new HttpClient(new HttpClientHandler
            {
                CookieContainer = cookies,
                AllowAutoRedirect = false
            })
            {
                BaseAddress = BaseAddress
            };

            using var login = await client.GetAsync($"/test/connexion/{Uri.EscapeDataString(persona)}");
            if (login.StatusCode != HttpStatusCode.Found)
            {
                throw new InvalidOperationException($"Connexion persona '{persona}' échouée ({login.StatusCode}).");
            }

            return client;
        }

        public ValueTask DisposeAsync()
        {
            if (_process is not null)
            {
                try
                {
                    if (!_process.HasExited)
                    {
                        _process.Kill(entireProcessTree: true);
                        _process.WaitForExit(5000);
                    }
                }
                catch
                {
                }
                finally
                {
                    _process.Dispose();
                    _process = null;
                }
            }

            return ValueTask.CompletedTask;
        }

        private static int FindFreePort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        private static string ResolveDotnetExecutable()
        {
            var processPath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(processPath)
                && Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            {
                return processPath;
            }

            return "dotnet";
        }
    }
}
