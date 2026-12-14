using Guichet.Acces.Application.Approvals;
using Guichet.Acces.Application.Auditing;
using Guichet.Acces.Application.Directory;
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

public sealed class RequestApprovalProvisioningTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 14, 0, 0, TimeSpan.Zero);
    private const string ManagedGroup = "APP-Portail-Web-Éditeurs";
    private const string OtherGroup = "APP-Finance-Validation";

    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        $"guichet-iter2-tests-{Guid.NewGuid():N}");

    public RequestApprovalProvisioningTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // 1. Solicitudes (/demandes) y Aprobaciones (ApprovalService)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("")]
    [InlineData("               ")]
    [InlineData("Trop court 123")]
    [InlineData("   14 caracteres!   ")]
    public async Task SubmitGroupAccess_RejectsMissingOrShortJustification(string justification)
    {
        var h = CreateSqliteHarness(Requester());

        var result = await h.Requests.SubmitGroupAccessAsync(
            ManagedGroup,
            justification,
            "30 jours",
            RequestRisk.Low);

        Assert.False(result.Succeeded);
        Assert.Contains("15 caractères", result.Error);
        Assert.Empty(await h.Repository.ListAsync());
        Assert.Equal(0, h.Notifier.SubmittedCount);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("APP-Groupe-Inconnu")]
    public async Task SubmitGroupAccess_RejectsEmptyOrUnknownScope(string scope)
    {
        var h = CreateSqliteHarness(Requester());

        var result = await h.Requests.SubmitGroupAccessAsync(
            scope,
            "Besoin métier légitime pour le projet.",
            "30 jours",
            RequestRisk.Low);

        Assert.False(result.Succeeded);
        Assert.NotNull(result.Error);
        Assert.Empty(await h.Repository.ListAsync());
    }

    [Theory]
    [InlineData("")]
    [InlineData("7 jours")]
    [InlineData("365 jours")]
    public async Task SubmitGroupAccess_RejectsInvalidDuration(string duration)
    {
        var h = CreateSqliteHarness(Requester());

        var result = await h.Requests.SubmitGroupAccessAsync(
            ManagedGroup,
            "Besoin métier légitime pour le projet.",
            duration,
            RequestRisk.Low);

        Assert.False(result.Succeeded);
        Assert.Contains("durée", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await h.Repository.ListAsync());
    }

    [Fact]
    public async Task SubmitGroupAccess_AcceptsExact15CharTrimmedJustificationAndTrims()
    {
        var h = CreateSqliteHarness(Requester());

        var result = await h.Requests.SubmitGroupAccessAsync(
            ManagedGroup,
            "   123456789012345   ",
            "90 jours",
            RequestRisk.Medium);

        Assert.True(result.Succeeded, result.Error);
        Assert.NotNull(result.Request);
        Assert.Equal("123456789012345", result.Request.Justification);
        Assert.Equal(ManagedGroup, result.Request.Scope);
        Assert.Equal(RequestStatus.Pending, result.Request.Status);
        Assert.Equal(1, h.Notifier.SubmittedCount);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ApproveAsync_AllowsOptionalComment_AndProvisionsEndToEnd(string? comment)
    {
        var h = CreateSqliteHarness(Requester("pascale.leclerc@exemple.org", "Pascale Leclerc"));
        var submitted = await h.Requests.SubmitGroupAccessAsync(
            ManagedGroup,
            "Publication des contenus du portail municipal.",
            "30 jours",
            RequestRisk.Low);
        Assert.True(submitted.Succeeded, submitted.Error);

        h.UserAccessor.Current = Approver(ManagedGroup);
        var approved = await h.Approvals.ApproveAsync(submitted.Request!.Id, comment);

        Assert.True(approved.Succeeded, approved.Error);
        Assert.Equal(RequestStatus.Approved, approved.Request?.Status);
        Assert.Null(approved.Request?.DecisionReason);
        Assert.Equal(1, h.Notifier.DecisionCount);

        var persisted = await h.Repository.FindAsync(submitted.Request.Id);
        Assert.NotNull(persisted);
        Assert.Equal(RequestStatus.Approved, persisted.Status);
        Assert.Equal(ProvisioningState.Applied, persisted.ProvisioningState);
        Assert.NotNull(persisted.ProvisionedAt);
        Assert.Equal(1, h.CountingWriter.AddCalls);

        var details = await h.Reader.ReadGroupAsync(ManagedGroup);
        Assert.Contains(details!.Members, m => m.AccountName == "pascale.leclerc");
        Assert.True(h.Audit.VerifyChain());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task RefuseAsync_WithoutReason_FailsValidationAndDoesNotNotifyOrProvision(string reason)
    {
        var h = CreateSqliteHarness(Requester());
        var submitted = await h.Requests.SubmitGroupAccessAsync(
            ManagedGroup,
            "Demande d'accès pour couverture estivale.",
            "30 jours",
            RequestRisk.Low);
        Assert.True(submitted.Succeeded);

        h.UserAccessor.Current = Approver(ManagedGroup);
        var refused = await h.Approvals.RefuseAsync(submitted.Request!.Id, reason);

        Assert.False(refused.Succeeded);
        Assert.Contains("motif", refused.Error, StringComparison.OrdinalIgnoreCase);

        var persisted = await h.Repository.FindAsync(submitted.Request.Id);
        Assert.Equal(RequestStatus.Pending, persisted?.Status);
        Assert.Equal(0, h.Notifier.DecisionCount);
        Assert.Equal(0, h.CountingWriter.AddCalls);
    }

    [Fact]
    public async Task RefuseAsync_WithReason_PersistsRefusal_Notifies_AndNeverProvisions()
    {
        var h = CreateSqliteHarness(Requester());
        var submitted = await h.Requests.SubmitGroupAccessAsync(
            ManagedGroup,
            "Demande d'accès pour couverture estivale.",
            "30 jours",
            RequestRisk.Low);
        Assert.True(submitted.Succeeded);

        h.UserAccessor.Current = Approver(ManagedGroup);
        var refused = await h.Approvals.RefuseAsync(submitted.Request!.Id, "  Périmètre métier non justifié.  ");

        Assert.True(refused.Succeeded, refused.Error);
        var persisted = await h.Repository.FindAsync(submitted.Request.Id);
        Assert.Equal(RequestStatus.Refused, persisted?.Status);
        Assert.Equal("Périmètre métier non justifié.", persisted?.DecisionReason);
        Assert.Equal(ProvisioningState.NotApplicable, persisted?.ProvisioningState);
        Assert.Equal(1, h.Notifier.DecisionCount);
        Assert.Equal(0, h.CountingWriter.AddCalls);
    }

    [Fact]
    public async Task DecideAsync_PreventsSelfDecisionAndDoubleDecision()
    {
        var h = CreateSqliteHarness(new CurrentUserContext(
            "double.casquette@exemple.org",
            "Double Casquette",
            "DC",
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { AppRoles.Requester, AppRoles.Approver },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ManagedGroup }));

        var submitted = await h.Requests.SubmitGroupAccessAsync(
            ManagedGroup,
            "Besoin métier légitime pour le projet.",
            "30 jours",
            RequestRisk.Low);
        Assert.True(submitted.Succeeded);

        var selfApprove = await h.Approvals.ApproveAsync(submitted.Request!.Id, "Auto-validation");
        Assert.False(selfApprove.Succeeded);
        Assert.Contains("propre demande", selfApprove.Error, StringComparison.OrdinalIgnoreCase);

        var selfRefuse = await h.Approvals.RefuseAsync(submitted.Request.Id, "Auto-refus");
        Assert.False(selfRefuse.Succeeded);

        // Un autre approbateur dans le périmètre décide une première fois.
        h.UserAccessor.Current = Approver(ManagedGroup);
        var first = await h.Approvals.RefuseAsync(submitted.Request.Id, "Refus initial");
        Assert.True(first.Succeeded);

        // Toute seconde décision échoue.
        var second = await h.Approvals.ApproveAsync(submitted.Request.Id, "Changement d'avis");
        Assert.False(second.Succeeded);
        Assert.Contains("déjà été traité", second.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(AppRoles.Approver)]
    [InlineData(AppRoles.Owner)]
    public async Task DecideAsync_OutOfScopeApproverOrOwner_CannotApproveOrRefuse(string role)
    {
        var h = CreateSqliteHarness(Requester());
        var submitted = await h.Requests.SubmitGroupAccessAsync(
            ManagedGroup,
            "Besoin métier légitime pour le projet.",
            "30 jours",
            RequestRisk.Low);
        Assert.True(submitted.Succeeded);

        // Utilisateur avec accès uniquement sur OtherGroup, pas sur ManagedGroup.
        h.UserAccessor.Current = new CurrentUserContext(
            "hors.perimetre@exemple.org",
            "Hors Périmètre",
            "HP",
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { role },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { OtherGroup });

        var approveAttempt = await h.Approvals.ApproveAsync(submitted.Request!.Id, "OK");
        Assert.False(approveAttempt.Succeeded);
        Assert.Contains("hors de votre périmètre", approveAttempt.Error, StringComparison.OrdinalIgnoreCase);

        var refuseAttempt = await h.Approvals.RefuseAsync(submitted.Request.Id, "Motif");
        Assert.False(refuseAttempt.Succeeded);
        Assert.Contains("hors de votre périmètre", refuseAttempt.Error, StringComparison.OrdinalIgnoreCase);

        var visible = await h.Approvals.GetVisibleAsync();
        Assert.Empty(visible);

        var persisted = await h.Repository.FindAsync(submitted.Request.Id);
        Assert.Equal(RequestStatus.Pending, persisted?.Status);
        Assert.Equal(0, h.CountingWriter.AddCalls);
    }

    [Fact]
    public async Task DecideAsync_OwnerCannotDecideNonGroupRequest()
    {
        var h = CreateSqliteHarness(Owner(ManagedGroup));
        var roleRequest = new AccessRequest
        {
            Id = "D-2026-9001",
            Kind = RequestKind.Role,
            Title = "Rôle privilégié",
            Scope = "Lecteur sécurité",
            RequesterName = "Amina Benali",
            RequesterInitials = "AB",
            RequesterRole = "Demandeur",
            RequesterEmail = "amina.benali@exemple.org",
            TypeLabel = "Rôle Entra ID",
            Duration = "30 jours",
            DueAt = Now.AddHours(48),
            Risk = RequestRisk.High,
            Justification = "Audit ponctuel de conformité.",
            SubmittedAt = Now.AddHours(-1)
        };
        await h.Repository.SaveAsync(roleRequest);

        var result = await h.Approvals.ApproveAsync(roleRequest.Id, "OK");

        Assert.False(result.Succeeded);
        Assert.Contains("Seul un approbateur", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DecideAsync_AuditsFinalApprovalIntermediateStepAndRefusalWithValidSha256Chain()
    {
        var h = CreateSqliteHarness(Requester("pascale.leclerc@exemple.org", "Pascale Leclerc"));

        // 1. Refus consigné dans audit_entries (avec motif, acteur, portée et ID).
        var reqRefuse = await h.Requests.SubmitGroupAccessAsync(
            ManagedGroup,
            "Besoin métier pour test de refus audité.",
            "30 jours",
            RequestRisk.Low);
        Assert.True(reqRefuse.Succeeded);

        h.UserAccessor.Current = Approver(ManagedGroup);
        var refused = await h.Approvals.RefuseAsync(reqRefuse.Request!.Id, "Hors budget projet.");
        Assert.True(refused.Succeeded);

        // 2. Approbation multiniveau (palier 1 intermédiaire + palier 2 final) consignée dans audit_entries.
        var multiReq = new AccessRequest
        {
            Id = "D-2026-8801",
            Kind = RequestKind.Group,
            Title = "Accès au groupe",
            Scope = ManagedGroup,
            RequesterName = "Pascale Leclerc",
            RequesterInitials = "PL",
            RequesterRole = "Demandeur",
            RequesterEmail = "pascale.leclerc@exemple.org",
            TypeLabel = "Groupe AD · Collaboration",
            Duration = "30 jours",
            DueAt = Now.AddHours(24),
            Risk = RequestRisk.High,
            Justification = "Accès sensible validé en deux paliers.",
            SubmittedAt = Now.AddHours(-1),
            ApprovalSteps =
            [
                new ApprovalStep(1, "Gestionnaire", AppRoles.Approver, "marie-claude.boisvert@exemple.org", null, Now.AddHours(24)),
                new ApprovalStep(2, "Propriétaire", AppRoles.Owner, "sophie.gagnon@exemple.org", null, Now.AddHours(48))
            ],
            CurrentStepIndex = 0
        };
        await h.Repository.SaveAsync(multiReq);

        var step1 = await h.Approvals.ApproveAsync(multiReq.Id, "Validé palier 1.");
        Assert.True(step1.Succeeded, step1.Error);
        Assert.Equal(RequestStatus.Pending, step1.Request?.Status);

        h.UserAccessor.Current = Owner(ManagedGroup);
        var step2 = await h.Approvals.ApproveAsync(multiReq.Id, "Validé palier final.");
        Assert.True(step2.Succeeded, step2.Error);
        Assert.Equal(RequestStatus.Approved, step2.Request?.Status);

        var entries = await h.Audit.SnapshotAsync();

        var refusalEntry = Assert.Single(entries, e => e.Action == "Refus de demande");
        Assert.Equal("marie-claude.boisvert@exemple.org", refusalEntry.Actor);
        Assert.Equal(ManagedGroup, refusalEntry.GroupName);
        Assert.Equal("Hors budget projet.", refusalEntry.Reason);
        Assert.Equal("refus", refusalEntry.Result);
        Assert.Contains(reqRefuse.Request.Id, refusalEntry.Detail);

        var step1Entry = Assert.Single(entries, e => e.Action == "Approbation de palier");
        Assert.Equal("marie-claude.boisvert@exemple.org", step1Entry.Actor);
        Assert.Equal(ManagedGroup, step1Entry.GroupName);
        Assert.Equal("Validé palier 1.", step1Entry.Reason);
        Assert.Equal("succès", step1Entry.Result);
        Assert.Contains(multiReq.Id, step1Entry.Detail);
        Assert.Contains("palier 1/2", step1Entry.Detail);

        var finalEntry = Assert.Single(entries, e => e.Action == "Approbation de demande");
        Assert.Equal("sophie.gagnon@exemple.org", finalEntry.Actor);
        Assert.Equal(ManagedGroup, finalEntry.GroupName);
        Assert.Equal("Validé palier final.", finalEntry.Reason);
        Assert.Equal("succès", finalEntry.Result);
        Assert.Contains(multiReq.Id, finalEntry.Detail);
        Assert.Contains("palier 2/2", finalEntry.Detail);

        Assert.True(h.Audit.VerifyChain());
        var csv = AuditCsv.Build(entries);
        Assert.Contains("Refus de demande", csv);
        Assert.Contains("Approbation de palier", csv);
        Assert.Contains("Approbation de demande", csv);
    }

    // -------------------------------------------------------------------------
    // 2. Provisionamiento AD (AccessProvisioningService, LdapDirectoryMembershipWriter)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task WritesEnabledFalse_GuaranteesZeroDirectoryWritesInProvisionAndReconcile()
    {
        var h = CreateSqliteHarness(Approver(ManagedGroup), writesEnabled: false);
        var request = ApprovedGroupRequest("D-2026-2001", "pascale.leclerc@exemple.org");
        await h.Repository.SaveAsync(request);

        var provResult = await h.Provisioning.ProvisionAsync(request.Id);
        Assert.False(provResult.Succeeded);
        Assert.False(provResult.Applied);
        Assert.Contains("désactivées", provResult.Message);
        Assert.Equal(0, h.CountingWriter.AddCalls);
        Assert.Equal(0, h.CountingWriter.RemoveCalls);

        var reconcileResult = await h.Provisioning.ReconcileAsync();
        Assert.Equal(0, reconcileResult.Applied);
        Assert.Equal(1, reconcileResult.Failed);
        Assert.Equal(0, h.CountingWriter.AddCalls);
        Assert.Equal(0, h.CountingWriter.RemoveCalls);

        var persisted = await h.Repository.FindAsync(request.Id);
        Assert.Equal(ProvisioningState.Pending, persisted?.ProvisioningState);
        Assert.Equal(0, persisted?.ProvisioningAttempts);
    }

    [Fact]
    public async Task LdapWriter_WhenWritesDisabled_FailsImmediatelyWithoutConnectingToLdap()
    {
        var ldapWriter = new LdapDirectoryMembershipWriter(
            Options.Create(new DirectoryOptions
            {
                Mode = DirectoryMode.Ldap,
                WritesEnabled = false,
                Server = "127.0.0.1",
                Port = 1,
                SearchBase = "OU=Groupes,DC=exemple,DC=local",
                TimeoutSeconds = 1
            }),
            NullLogger<LdapDirectoryMembershipWriter>.Instance);

        var addResult = await ldapWriter.AddMemberAsync(ManagedGroup, "pascale.leclerc");
        var removeResult = await ldapWriter.RemoveMemberAsync(ManagedGroup, "pascale.leclerc");

        Assert.False(addResult.Succeeded);
        Assert.Contains("désactivées", addResult.Message);
        Assert.False(removeResult.Succeeded);
        Assert.Contains("désactivées", removeResult.Message);
    }

    [Theory]
    [InlineData(new[] { "member" }, true)]
    [InlineData(new[] { "cn", "MEMBER", "description" }, true)]
    [InlineData(new[] { "cn", "description", "managedBy" }, false)]
    [InlineData(new string[0], false)]
    [InlineData(null, false)]
    public void LdapWriter_CanWriteMemberAttribute_ChecksAllowedAttributesEffective(
        string[]? allowedAttributes,
        bool expected)
    {
        var canWrite = LdapDirectoryMembershipWriter.CanWriteMemberAttribute(allowedAttributes);

        Assert.Equal(expected, canWrite);
    }

    [Fact]
    public async Task Provision_WhenAclPreCheckRefusesWriteMembers_MarksFailedAndAuditsOnce()
    {
        var aclDenialWriter = new FixedFailureWriter(
            "Le compte de service ne dispose pas du droit Write Members sur ce groupe.");
        var h = CreateSqliteHarness(Approver(ManagedGroup), customWriter: aclDenialWriter);
        var request = ApprovedGroupRequest("D-2026-2002", "pascale.leclerc@exemple.org");
        await h.Repository.SaveAsync(request);

        var first = await h.Provisioning.ProvisionAsync(request.Id);
        var second = await h.Provisioning.ProvisionAsync(request.Id);

        Assert.False(first.Succeeded);
        Assert.Contains("Write Members", first.Message);
        Assert.False(second.Succeeded);

        var persisted = await h.Repository.FindAsync(request.Id);
        Assert.Equal(ProvisioningState.Failed, persisted?.ProvisioningState);
        Assert.Equal(2, persisted?.ProvisioningAttempts);
        Assert.Contains("Write Members", persisted?.ProvisioningError);

        // Un seul enregistrement d'audit pour la transition vers Failed (pas de spam).
        var auditEntries = await h.Audit.SnapshotAsync();
        Assert.Single(auditEntries, e => e.Action == "Provisionnement d'adhésion" && e.Result == "refus");
    }

    [Fact]
    public async Task Reconcile_DetectsDriftWithoutDuplicatingAuditOrTimeline_AndRecovers()
    {
        var h = CreateSqliteHarness(Approver(ManagedGroup));
        var request = ApprovedGroupRequest("D-2026-2003", "pascale.leclerc@exemple.org");
        await h.Repository.SaveAsync(request);

        var prov = await h.Provisioning.ProvisionAsync(request.Id);
        Assert.True(prov.Succeeded);
        Assert.Equal(1, h.CountingWriter.AddCalls);

        // Retrait hors bande dans AD.
        await h.BaseWriter.RemoveMemberAsync(ManagedGroup, "pascale.leclerc");

        var firstDrift = await h.Provisioning.ReconcileAsync();
        var secondDrift = await h.Provisioning.ReconcileAsync();

        Assert.Equal(1, firstDrift.Drift);
        Assert.Equal(1, secondDrift.Drift);
        // La réconciliation ne ré-ajoute jamais automatiquement.
        Assert.Equal(1, h.CountingWriter.AddCalls);

        var drifted = await h.Repository.FindAsync(request.Id);
        Assert.Equal(ProvisioningState.Drift, drifted?.ProvisioningState);
        Assert.Single(drifted!.Timeline, t => t.Label.Contains("Dérive détectée", StringComparison.Ordinal));
        var driftAudits = (await h.Audit.SnapshotAsync())
            .Where(e => e.Action == "Provisionnement d'adhésion" && e.Result == "refus")
            .ToArray();
        Assert.Single(driftAudits);

        // Réintégration hors bande -> la réconciliation rétablit Applied.
        await h.BaseWriter.AddMemberAsync(ManagedGroup, "pascale.leclerc");
        var recovered = await h.Provisioning.ReconcileAsync();

        Assert.Equal(1, recovered.Verified);
        Assert.Equal(0, recovered.Drift);
        var restored = await h.Repository.FindAsync(request.Id);
        Assert.Equal(ProvisioningState.Applied, restored?.ProvisioningState);
        Assert.Null(restored?.ProvisioningError);
        Assert.Contains(restored!.Timeline, t => t.Label.Contains("Dérive résolue", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Provision_IsIdempotent_WhenAlreadyAppliedOrAlreadyMemberInDirectory()
    {
        var h = CreateSqliteHarness(Approver(ManagedGroup));
        var req1 = ApprovedGroupRequest("D-2026-2004", "pascale.leclerc@exemple.org");
        await h.Repository.SaveAsync(req1);

        var first = await h.Provisioning.ProvisionAsync(req1.Id);
        var second = await h.Provisioning.ProvisionAsync(req1.Id);
        var third = await h.Provisioning.ProvisionAsync(req1.Id);

        Assert.True(first.Succeeded);
        Assert.True(second.Succeeded);
        Assert.True(third.Succeeded);
        Assert.Equal(1, h.CountingWriter.AddCalls);

        var saved1 = await h.Repository.FindAsync(req1.Id);
        Assert.Equal(1, saved1?.ProvisioningAttempts);
        Assert.Single(saved1!.Timeline, t => t.Label.Contains("Adhésion appliquée", StringComparison.Ordinal));
        Assert.Single(await h.Audit.SnapshotAsync(), e => e.Action == "Provisionnement d'adhésion");

        // Cas 2 : l'utilisateur est déjà membre dans AD avant le provisionnement -> 0 écriture redondante.
        var req2 = ApprovedGroupRequest("D-2026-2005", "thomas.bergeron@exemple.org");
        await h.Repository.SaveAsync(req2);

        var alreadyMemberResult = await h.Provisioning.ProvisionAsync(req2.Id);
        Assert.True(alreadyMemberResult.Succeeded, alreadyMemberResult.Message);
        Assert.Equal(1, h.CountingWriter.AddCalls); // toujours 1 (aucun nouvel appel writer)
        var saved2 = await h.Repository.FindAsync(req2.Id);
        Assert.Equal(ProvisioningState.Applied, saved2?.ProvisioningState);
    }

    [Theory]
    [InlineData(RequestStatus.Pending)]
    [InlineData(RequestStatus.Refused)]
    public async Task Provision_RefusesUnapprovedRequestWithZeroWrites(RequestStatus status)
    {
        var h = CreateSqliteHarness(Approver(ManagedGroup));
        var req = ApprovedGroupRequest("D-2026-2006", "pascale.leclerc@exemple.org") with
        {
            Status = status,
            ProvisioningState = ProvisioningState.NotApplicable
        };
        await h.Repository.SaveAsync(req);

        var result = await h.Provisioning.ProvisionAsync(req.Id);

        Assert.False(result.Succeeded);
        Assert.Contains("approuvé", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, h.CountingWriter.AddCalls);
    }

    // -------------------------------------------------------------------------
    // Helpers & Harness SQLite réel
    // -------------------------------------------------------------------------

    private SqliteHarness CreateSqliteHarness(
        CurrentUserContext initialUser,
        bool writesEnabled = true,
        IDirectoryMembershipWriter? customWriter = null)
    {
        var clock = new FixedClock(Now);
        var dbPath = Path.Combine(_root, $"guichet-{Guid.NewGuid():N}.db");
        var db = new SqliteDatabase(dbPath);
        db.Initialize();

        var repository = new SqliteAccessRequestRepository(db);
        var audit = new SqliteAuditLog(db, clock);
        var store = new DemoDirectoryStore(clock);
        var reader = new DemoDirectoryGroupReader(store);
        var baseWriter = new DemoDirectoryMembershipWriter(store);
        var countingWriter = new CountingMembershipWriter(customWriter ?? baseWriter);
        var userAccessor = new MutableUserAccessor(initialUser);
        var notifier = new SpyNotifier();
        var dirOptions = Options.Create(new DirectoryOptions
        {
            Mode = DirectoryMode.Demo,
            WritesEnabled = writesEnabled
        });

        var provisioning = new AccessProvisioningService(
            repository,
            reader,
            baseWriter,
            countingWriter,
            audit,
            new NoOpCacheInvalidator(),
            dirOptions,
            clock,
            NullLogger<AccessProvisioningService>.Instance);

        var requests = new AccessRequestService(
            repository,
            reader,
            userAccessor,
            notifier,
            Options.Create(new ApprovalOptions { TargetHours = 48 }),
            clock);

        var approvals = new ApprovalService(
            repository,
            provisioning,
            clock,
            userAccessor,
            notifier,
            audit: audit);

        return new SqliteHarness(
            requests,
            approvals,
            provisioning,
            repository,
            audit,
            reader,
            baseWriter,
            countingWriter,
            userAccessor,
            notifier);
    }

    private static CurrentUserContext Requester(
        string email = "amina.benali@exemple.org",
        string displayName = "Amina Benali") => new(
        email,
        displayName,
        "AB",
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { AppRoles.Requester },
        new HashSet<string>(StringComparer.OrdinalIgnoreCase));

    private static CurrentUserContext Approver(params string[] groups) => new(
        "marie-claude.boisvert@exemple.org",
        "Marie-Claude Boisvert",
        "MC",
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { AppRoles.Approver },
        new HashSet<string>(groups, StringComparer.OrdinalIgnoreCase));

    private static CurrentUserContext Owner(params string[] groups) => new(
        "sophie.gagnon@exemple.org",
        "Sophie Gagnon",
        "SG",
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { AppRoles.Owner },
        new HashSet<string>(groups, StringComparer.OrdinalIgnoreCase));

    private static AccessRequest ApprovedGroupRequest(string id, string email) => new()
    {
        Id = id,
        Kind = RequestKind.Group,
        Title = "Accès au groupe",
        Scope = ManagedGroup,
        RequesterName = "Pascale Leclerc",
        RequesterInitials = "PL",
        RequesterRole = "Demandeur",
        RequesterEmail = email,
        TypeLabel = "Groupe AD · Collaboration",
        Duration = "30 jours",
        DueAt = Now.AddHours(48),
        Risk = RequestRisk.Low,
        Justification = "Besoin métier légitime pour le portail.",
        SubmittedAt = Now.AddHours(-2),
        Status = RequestStatus.Approved,
        DecidedBy = "marie-claude.boisvert@exemple.org",
        DecidedAt = Now.AddHours(-1),
        ProvisioningState = ProvisioningState.Pending
    };

    private sealed record SqliteHarness(
        AccessRequestService Requests,
        ApprovalService Approvals,
        AccessProvisioningService Provisioning,
        SqliteAccessRequestRepository Repository,
        SqliteAuditLog Audit,
        DemoDirectoryGroupReader Reader,
        DemoDirectoryMembershipWriter BaseWriter,
        CountingMembershipWriter CountingWriter,
        MutableUserAccessor UserAccessor,
        SpyNotifier Notifier);

    private sealed class MutableUserAccessor(CurrentUserContext? current) : ICurrentUserAccessor
    {
        public CurrentUserContext? Current { get; set; } = current;

        public Task<CurrentUserContext?> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Current);
    }

    private sealed class SpyNotifier : IAccessRequestNotifier
    {
        public int SubmittedCount { get; private set; }
        public int DecisionCount { get; private set; }

        public Task NotifySubmittedAsync(AccessRequest request, CancellationToken cancellationToken = default)
        {
            SubmittedCount++;
            return Task.CompletedTask;
        }

        public Task NotifyDecisionAsync(AccessRequest request, CancellationToken cancellationToken = default)
        {
            DecisionCount++;
            return Task.CompletedTask;
        }

        public Task<bool> NotifyReminderAsync(
            AccessRequest request,
            string reminderKey,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(false);
    }

    private sealed class CountingMembershipWriter(IDirectoryMembershipWriter inner) : IDirectoryMembershipWriter
    {
        public int AddCalls { get; private set; }
        public int RemoveCalls { get; private set; }

        public Task<MembershipWriteResult> AddMemberAsync(
            string groupName,
            string memberIdentity,
            CancellationToken cancellationToken = default)
        {
            AddCalls++;
            return inner.AddMemberAsync(groupName, memberIdentity, cancellationToken);
        }

        public Task<MembershipWriteResult> RemoveMemberAsync(
            string groupName,
            string memberIdentity,
            CancellationToken cancellationToken = default)
        {
            RemoveCalls++;
            return inner.RemoveMemberAsync(groupName, memberIdentity, cancellationToken);
        }
    }

    private sealed class FixedFailureWriter(string message) : IDirectoryMembershipWriter
    {
        public Task<MembershipWriteResult> AddMemberAsync(
            string groupName,
            string memberIdentity,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(MembershipWriteResult.Failure(message));

        public Task<MembershipWriteResult> RemoveMemberAsync(
            string groupName,
            string memberIdentity,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(MembershipWriteResult.Failure(message));
    }

    private sealed class NoOpCacheInvalidator : IDirectoryCacheInvalidator
    {
        public void Invalidate() { }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
