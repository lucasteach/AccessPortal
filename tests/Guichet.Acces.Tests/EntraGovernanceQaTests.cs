using System.Net;
using System.Text;
using System.Text.Json;
using Guichet.Acces.Application.Approvals;
using Guichet.Acces.Application.Auditing;
using Guichet.Acces.Application.Directory;
using Guichet.Acces.Application.Entra;
using Guichet.Acces.Application.Security;
using Guichet.Acces.Domain.AccessRequests;
using Guichet.Acces.Infrastructure.Auditing;
using Guichet.Acces.Infrastructure.Directory;
using Guichet.Acces.Infrastructure.Entra;
using Guichet.Acces.Infrastructure.Persistence;
using Guichet.Acces.Web.Formatting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Tests;

public sealed class EntraGovernanceQaTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        $"guichet-entra-qa-{Guid.NewGuid():N}");

    public EntraGovernanceQaTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // 1. Activation de rôles PIM
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(0, 8, false)]
    [InlineData(-2, 8, false)]
    [InlineData(9, 8, false)]
    [InlineData(1, 8, true)]
    [InlineData(8, 8, true)]
    [InlineData(4, 4, true)]
    [InlineData(5, 4, false)]
    public async Task Req08_PimActivation_EnforcesAllowedDurationBounds(
        int durationHours,
        int maxActivationHours,
        bool expectedSuccess)
    {
        var fixedNow = new DateTimeOffset(2026, 12, 7, 15, 30, 0, TimeSpan.Zero);
        var (service, _, siem, _) = CreateService(
            maxActivationHours: maxActivationHours,
            clock: new FixedClock(fixedNow));

        var result = await service.RequestPimActivationAsync(new PimActivationRequest(
            RoleDefinitionId: "9b895d92-2cd3-44c7-9d02-a6ac2d5ea5c3",
            RoleDisplayName: "Administrateur d'applications",
            PrincipalUpn: "sophie.gagnon@exemple.org",
            Justification: "Maintenance applicative planifiée",
            TicketNumber: "CHG-2026-101",
            MfaConfirmed: true,
            DurationHours: durationHours));

        Assert.Equal(expectedSuccess, result.Succeeded);
        if (expectedSuccess)
        {
            Assert.NotNull(result.Record);
            Assert.Equal(fixedNow, result.Record.ActivatedAt);
            Assert.Equal(fixedNow.AddHours(durationHours), result.Record.ExpiresAt);
            Assert.False(result.Record.IsBreakGlass);
            Assert.Single(siem.Events);
        }
        else
        {
            Assert.Null(result.Record);
            Assert.Empty(siem.Events);
        }
    }

    [Theory]
    [InlineData("", "Administrateur d'applications", "Justification", "INC-1", true)]
    [InlineData("role-1", "   ", "Justification", "INC-1", true)]
    [InlineData("role-1", "Administrateur d'applications", "", "INC-1", true)]
    [InlineData("role-1", "Administrateur d'applications", "   ", "INC-1", true)]
    [InlineData("role-1", "Administrateur d'applications", "Justification", "", true)]
    [InlineData("role-1", "Administrateur d'applications", "Justification", "   ", true)]
    [InlineData("role-1", "Administrateur d'applications", "Justification", "INC-1", false)]
    public async Task Req08_PimActivation_RejectsMissingMandatoryFieldsOrUnconfirmedMfa(
        string roleId,
        string roleName,
        string justification,
        string ticket,
        bool mfaConfirmed)
    {
        var (service, audit, siem, _) = CreateService();

        var result = await service.RequestPimActivationAsync(new PimActivationRequest(
            RoleDefinitionId: roleId,
            RoleDisplayName: roleName,
            PrincipalUpn: "sophie.gagnon@exemple.org",
            Justification: justification,
            TicketNumber: ticket,
            MfaConfirmed: mfaConfirmed,
            DurationHours: 2));

        Assert.False(result.Succeeded);
        Assert.False(result.BlockedByPermanentPolicy);
        Assert.Null(result.Record);
        Assert.Empty(siem.Events);
        Assert.Empty(await audit.SnapshotAsync());
    }

    [Fact]
    public async Task Req08_PimActivation_RejectsWhenModuleDisabledOrWritesDisabled()
    {
        var (disabledService, disabledAudit, disabledSiem, _) = CreateService(mode: EntraMode.Disabled);
        var disabledRes = await disabledService.RequestPimActivationAsync(new PimActivationRequest(
            "role-1", "App Admin", "sophie.gagnon@exemple.org", "Fix", "INC-1", true, 2));
        Assert.False(disabledRes.Succeeded);
        Assert.Empty(disabledSiem.Events);
        Assert.Empty(await disabledAudit.SnapshotAsync());

        var (readOnlyService, readOnlyAudit, readOnlySiem, _) = CreateService(writesEnabled: false);
        var roRes = await readOnlyService.RequestPimActivationAsync(new PimActivationRequest(
            "9b895d92-2cd3-44c7-9d02-a6ac2d5ea5c3", "Administrateur d'applications", "sophie.gagnon@exemple.org", "Fix", "INC-1", true, 2));
        Assert.False(roRes.Succeeded);
        Assert.Contains("WritesEnabled=false", roRes.Message);
        Assert.Empty(readOnlySiem.Events);
        Assert.Empty(await readOnlyAudit.SnapshotAsync());
    }

    [Fact]
    public async Task Req08_PimActivation_RejectsNonEligibleRoleWithRefusAudit()
    {
        var (service, audit, siem, _) = CreateService();

        // Rôle inexistant pour Sophie
        var unknownRole = await service.RequestPimActivationAsync(new PimActivationRequest(
            "role-non-eligible",
            "Administrateur sécurité",
            "sophie.gagnon@exemple.org",
            "Intervention",
            "INC-2026-301",
            MfaConfirmed: true,
            DurationHours: 2));

        Assert.False(unknownRole.Succeeded);
        Assert.Contains("pas éligible", unknownRole.Message);
        Assert.Null(unknownRole.Record);
        Assert.Empty(siem.Events);

        // Rôle éligible pour Marie-Claude, mais demandé par Sophie (non éligible)
        var otherUserRole = await service.RequestPimActivationAsync(new PimActivationRequest(
            "fe930be7-5e62-47db-91af-98c3a49a38b1",
            "Administrateur d'utilisateurs",
            "sophie.gagnon@exemple.org",
            "Intervention",
            "INC-2026-302",
            MfaConfirmed: true,
            DurationHours: 2));

        Assert.False(otherUserRole.Succeeded);
        Assert.Contains("pas éligible", otherUserRole.Message);
        Assert.Empty(siem.Events);

        var entries = await audit.SnapshotAsync();
        Assert.Equal(2, entries.Count);
        Assert.All(entries, entry =>
        {
            Assert.Equal("Refus activation rôle PIM", entry.Action);
            Assert.Equal("refus", entry.Result);
        });
    }

    [Theory]
    [InlineData("marie-claude.boisvert@exemple.org", "fe930be7-5e62-47db-91af-98c3a49a38b1", "Administrateur d'utilisateurs", 8, 4, true)]  // min(8, 4) = 4
    [InlineData("marie-claude.boisvert@exemple.org", "fe930be7-5e62-47db-91af-98c3a49a38b1", "Administrateur d'utilisateurs", 8, 5, false)] // dépasse 4 h du rôle
    [InlineData("marie-claude.boisvert@exemple.org", "fe930be7-5e62-47db-91af-98c3a49a38b1", "Administrateur d'utilisateurs", 3, 3, true)]  // min(3, 4) = 3
    [InlineData("marie-claude.boisvert@exemple.org", "fe930be7-5e62-47db-91af-98c3a49a38b1", "Administrateur d'utilisateurs", 3, 4, false)] // dépasse 3 h global
    [InlineData("secours.admin@exemple.org", "62e90394-69f5-4237-9190-012177145e10", "Administrateur général", 8, 2, true)]                 // min(8, 2) = 2
    [InlineData("secours.admin@exemple.org", "62e90394-69f5-4237-9190-012177145e10", "Administrateur général", 8, 3, false)]                // dépasse 2 h du rôle
    public async Task Req08_PimActivation_EnforcesMinimumOfGlobalAndRoleEligibilityMaxDuration(
        string principalUpn,
        string roleDefinitionId,
        string roleDisplayName,
        int globalMaxHours,
        int requestedHours,
        bool expectedSuccess)
    {
        var (service, _, siem, _) = CreateService(maxActivationHours: globalMaxHours);

        var result = await service.RequestPimActivationAsync(new PimActivationRequest(
            RoleDefinitionId: roleDefinitionId,
            RoleDisplayName: roleDisplayName,
            PrincipalUpn: principalUpn,
            Justification: "Intervention planifiée",
            TicketNumber: "CHG-2026-404",
            MfaConfirmed: true,
            DurationHours: requestedHours));

        Assert.Equal(expectedSuccess, result.Succeeded);
        if (expectedSuccess)
        {
            Assert.NotNull(result.Record);
            Assert.Single(siem.Events);
        }
        else
        {
            Assert.Null(result.Record);
            Assert.Empty(siem.Events);
        }
    }

    [Theory]
    [InlineData("America/Toronto", 2026, 12, 7, 16, 0, 3, "14 h 00", "19 h 00 UTC", "14:00", "19:00 UTC")] // EST (UTC-5)
    [InlineData("America/Toronto", 2026, 7, 15, 16, 0, 2, "14 h 00", "18 h 00 UTC", "14:00", "18:00 UTC")] // EDT (UTC-4)
    [InlineData("Europe/Paris", 2026, 12, 7, 16, 0, 2, "19 h 00", "18 h 00 UTC", "19:00", "18:00 UTC")]    // CET (UTC+1)
    public async Task Req08_PimActivation_ExposesCoherentLocalAndUtcExpirationWithDisplayClockAndSiem(
        string timeZoneId,
        int year,
        int month,
        int day,
        int hourUtc,
        int minuteUtc,
        int durationHours,
        string expectedLocalFr,
        string expectedUtcFr,
        string expectedLocalEn,
        string expectedUtcEn)
    {
        var nowUtc = new DateTimeOffset(year, month, day, hourUtc, minuteUtc, 0, TimeSpan.Zero);
        var fixedClock = new FixedClock(nowUtc);
        var (service, audit, siem, _) = CreateService(clock: fixedClock);

        var result = await service.RequestPimActivationAsync(new PimActivationRequest(
            RoleDefinitionId: "9b895d92-2cd3-44c7-9d02-a6ac2d5ea5c3",
            RoleDisplayName: "Administrateur d'applications",
            PrincipalUpn: "", // doit retomber sur l'acteur courant
            Justification: "  Correctif urgence  ",
            TicketNumber: "  INC-2026-777  ",
            MfaConfirmed: true,
            DurationHours: durationHours));

        Assert.True(result.Succeeded);
        Assert.NotNull(result.Record);
        Assert.Equal("sophie.gagnon@exemple.org", result.Record.PrincipalUpn);
        Assert.Equal("Correctif urgence", result.Record.Justification);
        Assert.Equal("INC-2026-777", result.Record.TicketNumber);

        var expectedExpirationUtc = nowUtc.AddHours(durationHours);
        Assert.Equal(expectedExpirationUtc, result.Record.ExpiresAt);

        var displayClock = new DisplayClock(timeZoneId);
        var formattedFr = displayClock.FormatDateTimeWithUtc(result.Record.ExpiresAt!.Value, english: false);
        var formattedEn = displayClock.FormatDateTimeWithUtc(result.Record.ExpiresAt!.Value, english: true);

        Assert.Contains(expectedLocalFr, formattedFr);
        Assert.Contains(expectedUtcFr, formattedFr);
        Assert.Contains(expectedLocalEn, formattedEn);
        Assert.Contains(expectedUtcEn, formattedEn);

        var siemEvent = Assert.Single(siem.Events);
        Assert.Equal(nowUtc, siemEvent.TimestampUtc);
        Assert.Equal("Informational", siemEvent.Severity);
        Assert.Equal("PIM", siemEvent.Category);
        Assert.Equal("Activation rôle PIM", siemEvent.Action);
        Assert.Equal("sophie.gagnon@exemple.org", siemEvent.Actor);
        Assert.Equal("sophie.gagnon@exemple.org", siemEvent.Target);
        Assert.Equal("Administrateur d'applications", siemEvent.Resource);
        Assert.Equal("INC-2026-777", siemEvent.TicketNumber);
        Assert.Equal("Activated", siemEvent.Outcome);

        var auditEntry = Assert.Single(await audit.SnapshotAsync());
        Assert.Equal("Activation rôle PIM", auditEntry.Action);
        Assert.Equal("succès", auditEntry.Result);
        Assert.Contains(expectedExpirationUtc.ToString("O"), auditEntry.Detail);
    }

    // -------------------------------------------------------------------------
    // 2. Blocage accès privilégié permanent & exception Break-Glass
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Req12_PermanentAttempt_NonBreakGlass_IsAlwaysBlockedWithCriticalSiemEvenWhenWritesDisabled()
    {
        var nowUtc = new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero);
        var (service, audit, siem, _) = CreateService(
            writesEnabled: false,
            breakGlass: ["secours.admin@exemple.org"],
            clock: new FixedClock(nowUtc));

        var result = await service.RequestPimActivationAsync(new PimActivationRequest(
            RoleDefinitionId: "role-ga",
            RoleDisplayName: "Administrateur général",
            PrincipalUpn: "sophie.gagnon@exemple.org",
            Justification: "",
            TicketNumber: "",
            MfaConfirmed: false,
            DurationHours: 0,
            IsPermanentAttempt: true));

        Assert.False(result.Succeeded);
        Assert.True(result.BlockedByPermanentPolicy);
        Assert.Null(result.Record);

        var siemEvent = Assert.Single(siem.Events);
        Assert.Equal(nowUtc, siemEvent.TimestampUtc);
        Assert.Equal("Critical", siemEvent.Severity);
        Assert.Equal("PrivilegedAccess", siemEvent.Category);
        Assert.Equal("Attribution permanente bloquée", siemEvent.Action);
        Assert.Equal("Blocked", siemEvent.Outcome);
        Assert.Null(siemEvent.TicketNumber);

        var auditEntry = Assert.Single(await audit.SnapshotAsync());
        Assert.Equal("Blocage attribution permanente Entra", auditEntry.Action);
        Assert.Equal("refus", auditEntry.Result);
    }

    [Fact]
    public async Task Req12_BreakGlassAccount_CaseInsensitiveAndTrimmed_RequiresTicketJustificationAndWritesEnabled_AndEmitsHighSiem()
    {
        var nowUtc = new DateTimeOffset(2026, 12, 7, 19, 0, 0, TimeSpan.Zero);
        var (roService, _, roSiem, _) = CreateService(
            writesEnabled: false,
            breakGlass: ["  secours.admin@exemple.org  "],
            clock: new FixedClock(nowUtc));

        var roResult = await roService.RequestPimActivationAsync(new PimActivationRequest(
            "role-ga", "Administrateur général", "SECOURS.ADMIN@EXEMPLE.ORG",
            "Urgence tenant", "INC-BG-1", MfaConfirmed: false, DurationHours: 0, IsPermanentAttempt: true));
        Assert.False(roResult.Succeeded);
        Assert.False(roResult.BlockedByPermanentPolicy);
        Assert.Empty(roSiem.Events);

        var (service, audit, siem, _) = CreateService(
            writesEnabled: true,
            breakGlass: ["  secours.admin@exemple.org  "],
            clock: new FixedClock(nowUtc));

        var missingTicket = await service.RequestPimActivationAsync(new PimActivationRequest(
            "role-ga", "Administrateur général", "SECOURS.ADMIN@EXEMPLE.ORG",
            "Urgence tenant", "", MfaConfirmed: false, DurationHours: 0, IsPermanentAttempt: true));
        Assert.False(missingTicket.Succeeded);
        Assert.Empty(siem.Events);

        var missingJustification = await service.RequestPimActivationAsync(new PimActivationRequest(
            "role-ga", "Administrateur général", "SECOURS.ADMIN@EXEMPLE.ORG",
            "", "INC-BG-1", MfaConfirmed: false, DurationHours: 0, IsPermanentAttempt: true));
        Assert.False(missingJustification.Succeeded);
        Assert.Empty(siem.Events);

        var allowed = await service.RequestPimActivationAsync(new PimActivationRequest(
            "role-ga", "Administrateur général", "  SECOURS.ADMIN@EXEMPLE.ORG  ",
            "Procédure break-glass approuvée", "INC-BG-2026", MfaConfirmed: false, DurationHours: 0, IsPermanentAttempt: true));

        Assert.True(allowed.Succeeded);
        Assert.False(allowed.BlockedByPermanentPolicy);
        Assert.NotNull(allowed.Record);
        Assert.True(allowed.Record.IsBreakGlass);
        Assert.Null(allowed.Record.ExpiresAt);
        Assert.Equal("BreakGlassActive", allowed.Record.Status);

        var siemEvent = Assert.Single(siem.Events);
        Assert.Equal("High", siemEvent.Severity);
        Assert.Equal("PrivilegedAccess", siemEvent.Category);
        Assert.Equal("AllowedBreakGlass", siemEvent.Outcome);
        Assert.Equal("INC-BG-2026", siemEvent.TicketNumber);

        var auditEntry = Assert.Single(await audit.SnapshotAsync());
        Assert.Equal("Exception compte de secours Entra", auditEntry.Action);
        Assert.Equal("succès", auditEntry.Result);
    }

    // -------------------------------------------------------------------------
    // 3. Paquets d'accès & Garde hybride
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Req09_AccessPackage_ValidatesInputsResolvesByNameAndAudits()
    {
        var (service, audit, _, _) = CreateService();

        var emptyPkg = await service.RequestAccessPackageAsync("", "amina.benali@exemple.org", "Besoin");
        Assert.False(emptyPkg.Succeeded);

        var emptyJustification = await service.RequestAccessPackageAsync("pkg-001", "amina.benali@exemple.org", "   ");
        Assert.False(emptyJustification.Succeeded);

        var unknownPkg = await service.RequestAccessPackageAsync("pkg-inexistant", "amina.benali@exemple.org", "Besoin");
        Assert.False(unknownPkg.Succeeded);

        var (roService, _, _, _) = CreateService(writesEnabled: false);
        var roPkg = await roService.RequestAccessPackageAsync("pkg-001", "amina.benali@exemple.org", "Besoin");
        Assert.False(roPkg.Succeeded);
        Assert.Contains("WritesEnabled=false", roPkg.Message);

        // Résolution par DisplayName insensible à la casse + fallback requestorUpn=null -> acteur courant
        var ok = await service.RequestAccessPackageAsync(
            "  paquet accès — analytique power bi  ",
            requestorUpn: null,
            justification: "Analyse financière T4");

        Assert.True(ok.Succeeded);
        Assert.NotNull(ok.AssignmentRequestId);
        Assert.NotNull(ok.ExpiresAt);

        var entry = Assert.Single(await audit.SnapshotAsync());
        Assert.Equal("Demande paquet d'accès Entra", entry.Action);
        Assert.Equal("sophie.gagnon@exemple.org", entry.Target);
        Assert.Equal("succès", entry.Result);
    }

    [Fact]
    public async Task Req09_AccessProvisioningService_RoutesApprovedPackageRequestToEntra()
    {
        var db = new SqliteDatabase(Path.Combine(_root, $"prov-{Guid.NewGuid():N}.db"));
        db.Initialize();
        var repo = new SqliteAccessRequestRepository(db);
        var audit = new SqliteAuditLog(db, TimeProvider.System);
        var siem = new InMemorySiemEmitter();
        var demoEntra = new DemoEntraConnector();
        var entraService = new EntraGovernanceService(
            demoEntra,
            siem,
            audit,
            new FixedUserAccessor(CreateUser([AppRoles.Owner])),
            Options.Create(new EntraOptions { Mode = EntraMode.Demo, WritesEnabled = true }),
            TimeProvider.System);

        var now = new DateTimeOffset(2026, 12, 7, 15, 0, 0, TimeSpan.Zero);
        var request = new AccessRequest
        {
            Id = "DEM-PKG-001",
            Kind = RequestKind.Package,
            Title = "Paquet Power BI",
            Scope = "pkg-002",
            RequesterName = "Amina Benali",
            RequesterInitials = "AB",
            RequesterRole = "Analyste",
            RequesterEmail = "amina.benali@exemple.org",
            TypeLabel = "Paquet d'accès Entra",
            Duration = "90 jours",
            DueAt = now.AddHours(48),
            Risk = RequestRisk.Low,
            Justification = "Accès Power BI",
            SubmittedAt = now.AddHours(-2),
            Status = RequestStatus.Approved,
            DecidedBy = "sophie.gagnon@exemple.org",
            DecidedAt = now.AddHours(-1),
            ProvisioningState = ProvisioningState.Pending
        };
        await repo.SaveAsync(request);

        var dirStore = new DemoDirectoryStore(TimeProvider.System);
        var dirReader = new DemoDirectoryGroupReader(dirStore);
        var dirWriter = new DemoDirectoryMembershipWriter(dirStore);

        var provisioning = new AccessProvisioningService(
            repo,
            dirReader,
            dirWriter,
            dirWriter,
            audit,
            new NoOpCacheInvalidator(),
            Options.Create(new DirectoryOptions { WritesEnabled = true }),
            TimeProvider.System,
            NullLogger<AccessProvisioningService>.Instance,
            entraService);

        var provResult = await provisioning.ProvisionAsync(request.Id);

        Assert.True(provResult.Succeeded);
        var stored = await repo.FindAsync(request.Id);
        Assert.NotNull(stored);
        Assert.Equal(ProvisioningState.Applied, stored.ProvisioningState);

        var entries = await audit.SnapshotAsync();
        Assert.Contains(entries, e => e.Action == "Demande paquet d'accès Entra" && e.Result == "succès");
    }

    [Fact]
    public async Task Req10_HybridGuard_BlocksSyncedGroupEvenWhenWritesDisabled_AndValidatesCloudGroups()
    {
        var (roService, roAudit, _, _) = CreateService(writesEnabled: false);

        // SourceLabel cohérent
        var groups = await roService.ListGroupsAsync();
        Assert.Contains(groups, g => g.OnPremisesSyncEnabled && g.SourceLabel == "Synchronisé AD");
        Assert.Contains(groups, g => !g.OnPremisesSyncEnabled && g.SourceLabel == "Entra Cloud");

        // Groupe Synchronisé AD bloqué même avec WritesEnabled=false (par ID et par DisplayName)
        var hybridById = await roService.AddCloudGroupMemberAsync("grp-hybrid-001", "amina.benali@exemple.org", "Test");
        Assert.False(hybridById.Succeeded);
        Assert.True(hybridById.BlockedHybridSync);
        Assert.Equal("/groupes", hybridById.RedirectUrl);

        var hybridByName = await roService.AddCloudGroupMemberAsync("APP-Finance-Validation", "amina.benali@exemple.org", "Test");
        Assert.False(hybridByName.Succeeded);
        Assert.True(hybridByName.BlockedHybridSync);
        Assert.Equal("/groupes", hybridByName.RedirectUrl);

        var roEntries = await roAudit.SnapshotAsync();
        Assert.Equal(2, roEntries.Count(e => e.Action == "Protection groupe hybride Entra" && e.Result == "refus"));

        // Groupe Entra Cloud refusé si WritesEnabled=false
        var cloudRo = await roService.AddCloudGroupMemberAsync("grp-cloud-001", "amina.benali@exemple.org", "Test");
        Assert.False(cloudRo.Succeeded);
        Assert.False(cloudRo.BlockedHybridSync);
        Assert.Contains("WritesEnabled=false", cloudRo.Message);

        // Validations champs requis & groupe introuvable
        var (service, audit, _, _) = CreateService(writesEnabled: true);
        Assert.False((await service.AddCloudGroupMemberAsync("", "a@b.org", "motif")).Succeeded);
        Assert.False((await service.AddCloudGroupMemberAsync("grp-cloud-001", "", "motif")).Succeeded);
        Assert.False((await service.AddCloudGroupMemberAsync("grp-cloud-001", "a@b.org", "  ")).Succeeded);
        Assert.False((await service.AddCloudGroupMemberAsync("grp-inexistant", "a@b.org", "motif")).Succeeded);

        // Groupe Entra Cloud autorisé
        var cloudOk = await service.AddCloudGroupMemberAsync("grp-cloud-002", "amina.benali@exemple.org", "Pilote Copilot");
        Assert.True(cloudOk.Succeeded);
        Assert.False(cloudOk.BlockedHybridSync);
        Assert.Null(cloudOk.RedirectUrl);

        var entry = Assert.Single(await audit.SnapshotAsync());
        Assert.Equal("Ajout membre groupe Entra Cloud", entry.Action);
        Assert.Equal("succès", entry.Result);
    }

    [Theory]
    [InlineData(AppRoles.Requester)]
    [InlineData(AppRoles.Approver)]
    [InlineData(AppRoles.Auditor)]
    [InlineData(null)]
    public async Task AddCloudGroupMember_RejectsNonOwnerRolesAndAnonymous(string? role)
    {
        var (service, audit, _, _) = CreateService(
            writesEnabled: true,
            roles: role is null ? [] : [role]);

        var result = await service.AddCloudGroupMemberAsync("grp-cloud-002", "amina.benali@exemple.org", "Tentative non autorisée");

        Assert.False(result.Succeeded);
        Assert.Contains("Propriétaire", result.Message);

        var entry = Assert.Single(await audit.SnapshotAsync());
        Assert.Equal("Ajout membre groupe Entra Cloud", entry.Action);
        Assert.Equal("refus", entry.Result);
    }

    // -------------------------------------------------------------------------
    // 4. Revues d'accès périodiques (RBAC, validations, CSV anti-formule)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(AppRoles.Requester)]
    [InlineData(AppRoles.Approver)]
    [InlineData(AppRoles.Auditor)]
    [InlineData(null)]
    public async Task Req11_AccessReviewDecision_RejectsNonOwnerRolesAndAnonymous(string? role)
    {
        var (service, audit, _, _) = CreateService(
            roles: role is null ? null : [role],
            anonymous: role is null);

        var result = await service.RecordReviewDecisionAsync(
            "rev-2026-q4-01",
            "dec-001",
            AccessReviewDecisionKind.Approved,
            "Tentative non autorisée");

        Assert.False(result.Succeeded);
        Assert.Contains("propriétaire", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(result.Item);
        Assert.Empty(await audit.SnapshotAsync());
    }

    [Fact]
    public async Task Req11_AccessReviewDecision_ValidatesInputsUpdatesCountersAndAudits()
    {
        var (service, audit, _, _) = CreateService(roles: [AppRoles.Owner]);

        var pendingErr = await service.RecordReviewDecisionAsync(
            "rev-2026-q4-01", "dec-001", AccessReviewDecisionKind.Pending, "Motif");
        Assert.False(pendingErr.Succeeded);

        var emptyJustif = await service.RecordReviewDecisionAsync(
            "rev-2026-q4-01", "dec-001", AccessReviewDecisionKind.Approved, "   ");
        Assert.False(emptyJustif.Succeeded);

        var unknownItem = await service.RecordReviewDecisionAsync(
            "rev-2026-q4-01", "dec-999", AccessReviewDecisionKind.Approved, "Motif");
        Assert.False(unknownItem.Succeeded);

        var (roService, _, _, _) = CreateService(roles: [AppRoles.Owner], writesEnabled: false);
        var roErr = await roService.RecordReviewDecisionAsync(
            "rev-2026-q4-01", "dec-001", AccessReviewDecisionKind.Approved, "Motif");
        Assert.False(roErr.Succeeded);

        var before = Assert.Single(await service.ListAccessReviewsAsync());
        Assert.Equal(2, before.PendingDecisions);
        Assert.Equal(1, before.CertifiedCount);
        Assert.Equal(0, before.RevokedCount);

        var cert = await service.RecordReviewDecisionAsync(
            "rev-2026-q4-01", "dec-001", AccessReviewDecisionKind.Approved, "Toujours dans l'équipe");
        Assert.True(cert.Succeeded);

        var rev = await service.RecordReviewDecisionAsync(
            "rev-2026-q4-01", "dec-002", AccessReviewDecisionKind.Denied, "Changement de poste");
        Assert.True(rev.Succeeded);

        var after = Assert.Single(await service.ListAccessReviewsAsync());
        Assert.Equal(0, after.PendingDecisions);
        Assert.Equal(2, after.CertifiedCount);
        Assert.Equal(1, after.RevokedCount);

        var entries = await audit.SnapshotAsync();
        Assert.Equal(2, entries.Count);
        Assert.Contains(entries, e => e.Action == "Certification revue d'accès" && e.After == "Certifié");
        Assert.Contains(entries, e => e.Action == "Révocation revue d'accès" && e.After == "Révoqué");
    }

    [Theory]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("+CMD|' /C calc'!A0", "'+CMD|' /C calc'!A0")]
    [InlineData("-2+3", "'-2+3")]
    [InlineData("@SUM(A1:A2)", "'@SUM(A1:A2)")]
    [InlineData("\t=1+1", "'\t=1+1")]
    [InlineData("\r=1+1", "\"'\r=1+1\"")]
    [InlineData("\n=HYPERLINK(\"http://evil\")", "\"'\n=HYPERLINK(\"\"http://evil\"\")\"")]
    [InlineData("  =1+1", "'  =1+1")]
    [InlineData("  +CMD()", "'  +CMD()")]
    [InlineData("texte;avec;points-virgules", "\"texte;avec;points-virgules\"")]
    [InlineData("texte \"entre guillemets\"", "\"texte \"\"entre guillemets\"\"\"")]
    public void Req11_AccessReviewCsv_NeutralizesAllFormulaInjectionsAndEscapesCsvDelimiters(
        string rawJustification,
        string expectedCsvCell)
    {
        var review = new AccessReviewSummary(
            "rev-1",
            "Revue Q4",
            "Scope",
            "owner@exemple.org",
            new DateTimeOffset(2026, 12, 31, 23, 59, 0, TimeSpan.Zero),
            "En cours",
            1, 0, 1, 0);

        var items = new[]
        {
            new AccessReviewDecisionItem(
                "dec-1",
                "rev-1",
                "user@exemple.org",
                "Utilisateur Test",
                "ENTRA-PowerBI",
                AccessReviewDecisionKind.Approved,
                rawJustification,
                "owner@exemple.org",
                new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero))
        };

        var csv = AccessReviewCsv.Build(review, items);
        Assert.Contains(expectedCsvCell, csv);
    }

    // -------------------------------------------------------------------------
    // 5. GraphEntraConnector : couverture complète des endpoints et cas limites
    // -------------------------------------------------------------------------

    [Fact]
    public async Task GraphEntraConnector_PimBreakGlassAndListActivations_ParsesScheduleExpirationCorrectly()
    {
        var now = new DateTimeOffset(2026, 12, 7, 14, 0, 0, TimeSpan.Zero);
        string? capturedPostBody = null;

        var handler = new StubHttpMessageHandler(req =>
        {
            var uri = req.RequestUri!.ToString();
            if (req.Method == HttpMethod.Get && uri.Contains("/users/"))
            {
                return JsonResponse("""{"id":"u-bg-1","userPrincipalName":"secours@tenant.onmicrosoft.com"}""");
            }

            if (req.Method == HttpMethod.Post && uri.Contains("/roleAssignmentScheduleRequests"))
            {
                capturedPostBody = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return JsonResponse("""{"id":"req-bg-1","status":"Provisioned"}""");
            }

            if (req.Method == HttpMethod.Get && uri.Contains("/roleAssignmentScheduleRequests"))
            {
                return JsonResponse("""
                    {
                      "value": [
                        {
                          "id": "act-dur",
                          "roleDefinitionId": "rd-1",
                          "principalId": "u-1",
                          "justification": "Maintenance",
                          "status": "Provisioned",
                          "createdDateTime": "2026-12-07T14:00:00Z",
                          "ticketInfo": { "ticketNumber": "INC-10" },
                          "scheduleInfo": {
                            "startDateTime": "2026-12-07T14:00:00Z",
                            "expiration": { "type": "afterDuration", "duration": "PT4H" }
                          }
                        },
                        {
                          "id": "act-end",
                          "roleDefinitionId": "rd-2",
                          "principalId": "u-2",
                          "justification": "Audit",
                          "status": "Provisioned",
                          "createdDateTime": "2026-12-07T14:00:00Z",
                          "scheduleInfo": {
                            "startDateTime": "2026-12-07T14:00:00Z",
                            "expiration": { "type": "afterDateTime", "endDateTime": "2026-12-07T17:30:00Z" }
                          }
                        },
                        {
                          "id": "act-bg",
                          "roleDefinitionId": "rd-ga",
                          "principalId": "u-bg",
                          "justification": "Urgence",
                          "status": "Provisioned",
                          "createdDateTime": "2026-12-07T14:00:00Z",
                          "scheduleInfo": {
                            "startDateTime": "2026-12-07T14:00:00Z",
                            "expiration": { "type": "noExpiration" }
                          }
                        }
                      ]
                    }
                    """);
            }

            return JsonResponse("{}");
        });

        var connector = CreateGraphConnector(handler, writesEnabled: true, clock: new FixedClock(now));

        // Break-glass envoie adminAssign + noExpiration
        var bgRecord = await connector.ActivatePimRoleAsync(
            new PimActivationRequest("rd-ga", "Global Admin", "secours@tenant.onmicrosoft.com", "Urgence", "INC-BG", false, 0, true),
            isBreakGlass: true);

        Assert.True(bgRecord.IsBreakGlass);
        Assert.Null(bgRecord.ExpiresAt);
        Assert.NotNull(capturedPostBody);
        using (var postDoc = JsonDocument.Parse(capturedPostBody))
        {
            Assert.Equal("adminAssign", postDoc.RootElement.GetProperty("action").GetString());
            Assert.Equal("noExpiration", postDoc.RootElement.GetProperty("scheduleInfo").GetProperty("expiration").GetProperty("type").GetString());
        }

        // ListPimActivationsAsync parse afterDuration, afterDateTime et noExpiration
        var activations = await connector.ListPimActivationsAsync();
        Assert.Equal(3, activations.Count);

        var dur = Assert.Single(activations, a => a.Id == "act-dur");
        Assert.Equal(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero), dur.ExpiresAt);
        Assert.False(dur.IsBreakGlass);

        var end = Assert.Single(activations, a => a.Id == "act-end");
        Assert.Equal(new DateTimeOffset(2026, 12, 7, 17, 30, 0, TimeSpan.Zero), end.ExpiresAt);
        Assert.False(end.IsBreakGlass);

        var bg = Assert.Single(activations, a => a.Id == "act-bg");
        Assert.Null(bg.ExpiresAt);
        Assert.True(bg.IsBreakGlass);
    }

    [Fact]
    public async Task GraphEntraConnector_HandlesMissingUser404AndAccessPackagesAndReviews()
    {
        var seenCalls = new List<string>();
        var handler = new StubHttpMessageHandler(req =>
        {
            var uri = req.RequestUri!.ToString();
            seenCalls.Add($"{req.Method} {uri}");

            if (uri.Contains("/users/inconnu"))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (uri.Contains("/users/"))
            {
                return JsonResponse("""{"id":"u-42","userPrincipalName":"alice@tenant.onmicrosoft.com"}""");
            }

            if (req.Method == HttpMethod.Post && uri.Contains("/members/$ref"))
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            if (req.Method == HttpMethod.Post && uri.Contains("/entitlementManagement/assignmentRequests"))
            {
                return JsonResponse("""{"id":"em-req-99"}""");
            }

            if (req.Method == HttpMethod.Get && uri.Contains("/accessReviews/definitions/rev-1/instances/inst-1/decisions"))
            {
                return JsonResponse("""
                    {
                      "value": [
                        {
                          "id": "d-1",
                          "decision": "Approve",
                          "justification": "OK",
                          "principal": { "userPrincipalName": "alice@tenant.onmicrosoft.com", "displayName": "Alice" },
                          "resource": { "displayName": "ENTRA-Cloud" }
                        }
                      ]
                    }
                    """);
            }

            if (req.Method == HttpMethod.Get && uri.Contains("/accessReviews/definitions/rev-1/instances"))
            {
                return JsonResponse("""{"value":[{"id":"inst-1"}]}""");
            }

            if (req.Method == HttpMethod.Patch && uri.Contains("/decisions/d-1"))
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            return JsonResponse("{}");
        });

        var connector = CreateGraphConnector(handler, writesEnabled: true);

        // 404 utilisateur retourne un échec contrôlé (et non une exception HTTP 404 générique)
        var missingMember = await connector.AddCloudGroupMemberAsync("grp-1", "inconnu@tenant.onmicrosoft.com");
        Assert.False(missingMember.Succeeded);
        Assert.Contains("introuvable", missingMember.Message);

        var missingPkgUser = await connector.RequestAccessPackageAsync("pkg-1", "inconnu@tenant.onmicrosoft.com", "Besoin");
        Assert.False(missingPkgUser.Succeeded);
        Assert.Contains("introuvable", missingPkgUser.Message);

        // Chemins heureux Graph
        var added = await connector.AddCloudGroupMemberAsync("grp-1", "alice@tenant.onmicrosoft.com");
        Assert.True(added.Succeeded);
        Assert.Contains(seenCalls, c => c.StartsWith("POST https://graph.microsoft.com/v1.0/groups/grp-1/members/$ref"));

        var pkgReq = await connector.RequestAccessPackageAsync("pkg-1", "alice@tenant.onmicrosoft.com", "Besoin métier");
        Assert.True(pkgReq.Succeeded);
        Assert.Equal("em-req-99", pkgReq.AssignmentRequestId);

        var decisions = await connector.ListAccessReviewDecisionsAsync("rev-1");
        var decision = Assert.Single(decisions);
        Assert.Equal("inst-1:d-1", decision.Id);
        Assert.Equal(AccessReviewDecisionKind.Approved, decision.Decision);

        // Format invalide de decisionId retourne null sans appeler Graph
        Assert.Null(await connector.SubmitAccessReviewDecisionAsync("rev-1", "sans-deux-points", AccessReviewDecisionKind.Denied, "Fin", "owner@tenant.onmicrosoft.com"));

        var submitted = await connector.SubmitAccessReviewDecisionAsync("rev-1", "inst-1:d-1", AccessReviewDecisionKind.Denied, "Fin de mandat", "owner@tenant.onmicrosoft.com");
        Assert.NotNull(submitted);
        Assert.Equal(AccessReviewDecisionKind.Denied, submitted.Decision);
        Assert.Contains(seenCalls, c => c.StartsWith("PATCH https://graph.microsoft.com/v1.0/identityGovernance/accessReviews/definitions/rev-1/instances/inst-1/decisions/d-1"));
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private (EntraGovernanceService Service, SqliteAuditLog Audit, InMemorySiemEmitter Siem, DemoEntraConnector Connector) CreateService(
        IReadOnlyCollection<string>? roles = null,
        List<string>? breakGlass = null,
        EntraMode mode = EntraMode.Demo,
        bool writesEnabled = true,
        int maxActivationHours = 8,
        TimeProvider? clock = null,
        bool anonymous = false)
    {
        var effectiveClock = clock ?? TimeProvider.System;
        var db = new SqliteDatabase(Path.Combine(_root, $"entra-qa-{Guid.NewGuid():N}.db"));
        db.Initialize();
        var audit = new SqliteAuditLog(db, effectiveClock);
        var siem = new InMemorySiemEmitter();
        var connector = new DemoEntraConnector(effectiveClock);
        var user = anonymous ? null : CreateUser(roles ?? [AppRoles.Owner]);

        var service = new EntraGovernanceService(
            connector,
            siem,
            audit,
            new FixedUserAccessor(user),
            Options.Create(new EntraOptions
            {
                Mode = mode,
                WritesEnabled = writesEnabled,
                MaxActivationHours = maxActivationHours,
                BreakGlassAccounts = breakGlass ?? []
            }),
            effectiveClock);

        return (service, audit, siem, connector);
    }

    private static CurrentUserContext CreateUser(IReadOnlyCollection<string> roles) => new(
        "sophie.gagnon@exemple.org",
        "Sophie Gagnon",
        "SG",
        new HashSet<string>(roles, StringComparer.OrdinalIgnoreCase),
        new HashSet<string>(["APP-Portail-Web-Éditeurs"], StringComparer.OrdinalIgnoreCase));

    private static GraphEntraConnector CreateGraphConnector(
        HttpMessageHandler handler,
        bool writesEnabled,
        TimeProvider? clock = null) =>
        new(
            new HttpClient(handler),
            new StubTokenProvider(),
            Options.Create(new EntraOptions
            {
                Mode = EntraMode.Graph,
                WritesEnabled = writesEnabled,
                TenantId = "tenant-qa",
                ClientId = "client-qa",
                ClientSecret = "secret-qa"
            }),
            clock ?? TimeProvider.System,
            NullLogger<GraphEntraConnector>.Instance);

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class InMemorySiemEmitter : ISiemEmitter
    {
        public List<SiemEvent> Events { get; } = [];
        public Task EmitAsync(SiemEvent @event, CancellationToken cancellationToken = default)
        {
            Events.Add(@event);
            return Task.CompletedTask;
        }
    }

    private sealed class FixedUserAccessor(CurrentUserContext? user) : ICurrentUserAccessor
    {
        public Task<CurrentUserContext?> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(user);
    }

    private sealed class StubTokenProvider : IEntraTokenProvider
    {
        public Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult("fake-token");
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class NoOpCacheInvalidator : IDirectoryCacheInvalidator
    {
        public void Invalidate() { }
    }
}

public sealed class EntraGovernanceWebIntegrationTests(GuichetWebTestHost host)
    : IClassFixture<GuichetWebTestHost>
{
    [Theory]
    [InlineData("proprietaire")]
    [InlineData("approbateur")]
    [InlineData("auditeur")]
    public async Task AccessReviewCsvExport_ReturnsUtf8BomCsvWithExpectedHeadersForGovernanceRoles(string persona)
    {
        using var client = await host.CreateAuthenticatedClientAsync(persona);
        using var response = await client.GetAsync("/revues-acces/rev-2026-q4-01/export.csv");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/csv", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("utf-8", response.Content.Headers.ContentType?.CharSet);
        Assert.Contains("revue-acces-rev-2026-q4-01-", response.Content.Headers.ContentDisposition?.FileName ?? "");

        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.True(bytes.Length >= 3);
        // Vérifie la présence stricte du BOM UTF-8 (EF BB BF)
        Assert.Equal(0xEF, bytes[0]);
        Assert.Equal(0xBB, bytes[1]);
        Assert.Equal(0xBF, bytes[2]);

        var text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        Assert.StartsWith("Revue;Périmètre;Échéance UTC;Identité;Nom affiché;Accès;Décision;Justification;Décideur;Date décision UTC", text);
        Assert.Contains("amina.benali@exemple.org", text);
        Assert.Contains("sophie.gagnon@exemple.org", text);
    }

    [Fact]
    public async Task AccessReviewCsvExport_Returns404ForUnknownReviewAnd403ForRequester()
    {
        using var ownerClient = await host.CreateAuthenticatedClientAsync("proprietaire");
        using var notFound = await ownerClient.GetAsync("/revues-acces/rev-inexistante/export.csv");
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);

        using var requesterClient = await host.CreateAuthenticatedClientAsync("demandeur");
        using var forbidden = await requesterClient.GetAsync("/revues-acces/rev-2026-q4-01/export.csv");
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    [Fact]
    public async Task RevuesAccesPage_EnforcesReadOnlyForApproverAndAuditor_AndAllowsOwnerCertification()
    {
        using var ownerClient = await host.CreateAuthenticatedClientAsync("proprietaire");
        var ownerHtml = WebUtility.HtmlDecode(await ownerClient.GetStringAsync("/revues-acces"));
        Assert.Contains("Certifier", ownerHtml);
        Assert.Contains("Révoquer", ownerHtml);
        Assert.Contains("id=\"review-justification\"", ownerHtml);
        Assert.Contains("/revues-acces/rev-2026-q4-01/export.csv", ownerHtml);

        using var approverClient = await host.CreateAuthenticatedClientAsync("approbateur");
        var approverHtml = WebUtility.HtmlDecode(await approverClient.GetStringAsync("/revues-acces"));
        Assert.Contains("Lecture seule", approverHtml);
        Assert.DoesNotContain("id=\"review-justification\"", approverHtml);

        using var auditorClient = await host.CreateAuthenticatedClientAsync("auditeur");
        var auditorHtml = WebUtility.HtmlDecode(await auditorClient.GetStringAsync("/revues-acces"));
        Assert.Contains("Lecture seule", auditorHtml);
        Assert.DoesNotContain("id=\"review-justification\"", auditorHtml);
    }

    [Fact]
    public async Task RolesEntraPage_DisplaysUnifiedSourceLabels_SynchroniseAdAndEntraCloud()
    {
        using var ownerClient = await host.CreateAuthenticatedClientAsync("proprietaire");
        var html = WebUtility.HtmlDecode(await ownerClient.GetStringAsync("/roles-entra"));

        Assert.Contains("Synchronisé AD", html);
        Assert.Contains("Entra Cloud", html);
        Assert.DoesNotContain("Hybride (AD maître)", html);
        Assert.DoesNotContain("Cloud natif", html);
    }
}
