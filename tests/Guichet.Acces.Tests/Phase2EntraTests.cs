using System.Net;
using System.Text;
using Guichet.Acces.Application.Auditing;
using Guichet.Acces.Application.Entra;
using Guichet.Acces.Application.Security;
using Guichet.Acces.Infrastructure.Auditing;
using Guichet.Acces.Infrastructure.Entra;
using Guichet.Acces.Infrastructure.Persistence;
using Guichet.Acces.Web.Health;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Tests;

public sealed class Phase2EntraTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        $"guichet-phase2-tests-{Guid.NewGuid():N}");

    public Phase2EntraTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Req08_PimActivation_RequiresJustificationTicketMfaAndBoundedDuration_AndEmitsSiem()
    {
        var (service, audit, siem) = CreateService();

        const string eligibleRoleId = "9b895d92-2cd3-44c7-9d02-a6ac2d5ea5c3";

        var noTicket = await service.RequestPimActivationAsync(new PimActivationRequest(
            eligibleRoleId, "Administrateur d'applications", "sophie.gagnon@exemple.org",
            "Intervention", "", MfaConfirmed: true, DurationHours: 2));
        Assert.False(noTicket.Succeeded);

        var noMfa = await service.RequestPimActivationAsync(new PimActivationRequest(
            eligibleRoleId, "Administrateur d'applications", "sophie.gagnon@exemple.org",
            "Intervention", "INC-100", MfaConfirmed: false, DurationHours: 2));
        Assert.False(noMfa.Succeeded);

        var tooLong = await service.RequestPimActivationAsync(new PimActivationRequest(
            eligibleRoleId, "Administrateur d'applications", "sophie.gagnon@exemple.org",
            "Intervention", "INC-100", MfaConfirmed: true, DurationHours: 12));
        Assert.False(tooLong.Succeeded);

        var ok = await service.RequestPimActivationAsync(new PimActivationRequest(
            eligibleRoleId, "Administrateur d'applications", "sophie.gagnon@exemple.org",
            "Correction app", "INC-2026-42", MfaConfirmed: true, DurationHours: 4));

        Assert.True(ok.Succeeded);
        Assert.NotNull(ok.Record);
        Assert.NotNull(ok.Record.ExpiresAt);
        Assert.Single(siem.Events);
        Assert.Equal("PIM", siem.Events[0].Category);
        Assert.Equal("INC-2026-42", siem.Events[0].TicketNumber);

        var entries = await audit.SnapshotAsync();
        Assert.Contains(entries, e => e.Action == "Activation rôle PIM" && e.Result == "succès");
    }

    [Fact]
    public async Task Req12_PermanentPrivilegedRole_IsBlockedWithCriticalSiemAlert_ExceptBreakGlass()
    {
        var (service, audit, siem) = CreateService(breakGlass: ["secours.admin@exemple.org"]);

        var blocked = await service.RequestPimActivationAsync(new PimActivationRequest(
            "role-ga", "Administrateur général", "sophie.gagnon@exemple.org",
            "Test permanent", "INC-999", MfaConfirmed: true, DurationHours: 0, IsPermanentAttempt: true));

        Assert.False(blocked.Succeeded);
        Assert.True(blocked.BlockedByPermanentPolicy);
        Assert.Single(siem.Events);
        Assert.Equal("Critical", siem.Events[0].Severity);
        Assert.Equal("Blocked", siem.Events[0].Outcome);

        var allowedBreakGlass = await service.RequestPimActivationAsync(new PimActivationRequest(
            "role-ga", "Administrateur général", "secours.admin@exemple.org",
            "Procédure secours documentée", "CHG-2026-01", MfaConfirmed: true, DurationHours: 0, IsPermanentAttempt: true));

        Assert.True(allowedBreakGlass.Succeeded);
        Assert.NotNull(allowedBreakGlass.Record);
        Assert.True(allowedBreakGlass.Record.IsBreakGlass);
        Assert.Null(allowedBreakGlass.Record.ExpiresAt);
        Assert.Equal(2, siem.Events.Count);
        Assert.Equal("High", siem.Events[1].Severity);
        Assert.Equal("AllowedBreakGlass", siem.Events[1].Outcome);

        var entries = await audit.SnapshotAsync();
        Assert.Contains(entries, e => e.Action == "Blocage attribution permanente Entra" && e.Result == "refus");
        Assert.Contains(entries, e => e.Action == "Exception compte de secours Entra" && e.Result == "succès");
    }

    [Fact]
    public async Task Req10_HybridSyncedGroupWrite_IsBlockedAndRedirectsToAdModule_WhileCloudGroupSucceeds()
    {
        var (service, audit, _) = CreateService();

        var hybrid = await service.AddCloudGroupMemberAsync(
            "APP-Portail-Web-Éditeurs",
            "amina.benali@exemple.org",
            "Ajout test");

        Assert.False(hybrid.Succeeded);
        Assert.True(hybrid.BlockedHybridSync);
        Assert.Equal("/groupes", hybrid.RedirectUrl);

        var cloud = await service.AddCloudGroupMemberAsync(
            "ENTRA-PowerBI-Analysts",
            "amina.benali@exemple.org",
            "Besoin Power BI");

        Assert.True(cloud.Succeeded);
        Assert.False(cloud.BlockedHybridSync);

        var entries = await audit.SnapshotAsync();
        Assert.Contains(entries, e => e.Action == "Protection groupe hybride Entra" && e.Result == "refus");
        Assert.Contains(entries, e => e.Action == "Ajout membre groupe Entra Cloud" && e.Result == "succès");
    }

    [Fact]
    public async Task Req09_AccessPackageRequest_SubmitsToEntitlementManagementAndAudits()
    {
        var (service, audit, _) = CreateService();
        var packages = await service.ListAccessPackagesAsync();
        Assert.NotEmpty(packages);

        var result = await service.RequestAccessPackageAsync(
            packages[0].Id,
            "amina.benali@exemple.org",
            "Nouvelle affectation équipe Web");

        Assert.True(result.Succeeded);
        Assert.NotNull(result.AssignmentRequestId);
        Assert.NotNull(result.ExpiresAt);

        var entries = await audit.SnapshotAsync();
        Assert.Contains(entries, e => e.Action == "Demande paquet d'accès Entra" && e.Result == "succès");
    }

    [Fact]
    public async Task Req11_AccessReview_CertifyRevokeAndExportFormulaSafeCsv()
    {
        var (service, audit, _) = CreateService(roles: [AppRoles.Owner]);
        var reviews = await service.ListAccessReviewsAsync();
        var review = Assert.Single(reviews);

        var certified = await service.RecordReviewDecisionAsync(
            review.Id, "dec-001", AccessReviewDecisionKind.Approved, "=1+1 confirme");
        Assert.True(certified.Succeeded);

        var revoked = await service.RecordReviewDecisionAsync(
            review.Id, "dec-002", AccessReviewDecisionKind.Denied, "Fin de mandat");
        Assert.True(revoked.Succeeded);

        var (exportedReview, csv) = await service.ExportReviewEvidenceCsvAsync(review.Id);
        Assert.NotNull(exportedReview);
        Assert.Contains("Revue;Périmètre", csv);
        Assert.Contains("'=1+1 confirme", csv);
        Assert.Contains("Certifié", csv);
        Assert.Contains("Révoqué", csv);

        var entries = await audit.SnapshotAsync();
        Assert.Contains(entries, e => e.Action == "Certification revue d'accès");
        Assert.Contains(entries, e => e.Action == "Révocation revue d'accès");
    }

    [Fact]
    public async Task GraphEntraConnector_CallsExpectedGraphEndpointsAndHonorsWritesFlag()
    {
        var seenUrls = new List<string>();
        var handler = new StubHttpMessageHandler(req =>
        {
            seenUrls.Add($"{req.Method} {req.RequestUri}");
            var uri = req.RequestUri!.ToString();
            if (uri.Contains("/organization"))
            {
                return JsonResponse("""{"value":[{"id":"org-1","displayName":"Tenant Test"}]}""");
            }

            if (uri.Contains("/groups?"))
            {
                return JsonResponse("""{"value":[{"id":"g1","displayName":"APP-Sync","onPremisesSyncEnabled":true,"securityEnabled":true,"mailEnabled":false}]}""");
            }

            if (uri.Contains("/users/"))
            {
                return JsonResponse("""{"id":"u-123","userPrincipalName":"alice@tenant.onmicrosoft.com"}""");
            }

            if (uri.Contains("/roleAssignmentScheduleRequests"))
            {
                return JsonResponse("""{"id":"req-pim-1","status":"Provisioned"}""");
            }

            return JsonResponse("{}");
        });

        var options = Options.Create(new EntraOptions
        {
            Mode = EntraMode.Graph,
            WritesEnabled = true,
            TenantId = "tenant-test",
            ClientId = "client-test",
            ClientSecret = "secret"
        });

        var connector = new GraphEntraConnector(
            new HttpClient(handler),
            new StubTokenProvider(),
            options,
            TimeProvider.System,
            NullLogger<GraphEntraConnector>.Instance);

        var health = await connector.CheckConnectivityAsync();
        Assert.Contains("Tenant Test", health);

        var groups = await connector.ListGroupsAsync();
        var group = Assert.Single(groups);
        Assert.True(group.OnPremisesSyncEnabled);

        var activated = await connector.ActivatePimRoleAsync(
            new PimActivationRequest("rd-1", "App Admin", "alice@tenant.onmicrosoft.com", "Fix", "INC-1", true, 2),
            isBreakGlass: false);
        Assert.Equal("req-pim-1", activated.Id);
        Assert.Contains(seenUrls, u => u.StartsWith("POST https://graph.microsoft.com/v1.0/roleManagement/directory/roleAssignmentScheduleRequests"));
    }

    [Fact]
    public async Task CompositeSiemEmitter_WritesJsonlAndPostsToWebhook()
    {
        var siemDir = Path.Combine(_root, "siem");
        string? postedBody = null;
        string? authHeader = null;
        var handler = new StubHttpMessageHandler(req =>
        {
            authHeader = req.Headers.Authorization?.ToString();
            postedBody = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        });

        var emitter = new CompositeSiemEmitter(
            new HttpClient(handler),
            Options.Create(new SiemOptions
            {
                Enabled = true,
                FilePath = siemDir,
                WebhookUrl = "https://siem.example.invalid/ingest",
                WebhookBearerToken = "tok-123"
            }),
            new FixedClock(new DateTimeOffset(2026, 11, 28, 21, 0, 0, TimeSpan.Zero)),
            NullLogger<CompositeSiemEmitter>.Instance);

        await emitter.EmitAsync(new SiemEvent(
            "SIEM-TEST1",
            new DateTimeOffset(2026, 11, 28, 21, 0, 0, TimeSpan.Zero),
            "Critical", "PrivilegedAccess", "Attribution permanente bloquée",
            "sophie@exemple.org", "sophie@exemple.org", "Global Admin", "INC-1", "Blocked", "Bloqué"));

        var file = Path.Combine(siemDir, "siem-20261128.jsonl");
        Assert.True(File.Exists(file));
        Assert.Contains("SIEM-TEST1", File.ReadAllText(file));
        Assert.Equal("Bearer tok-123", authHeader);
        Assert.Contains("SIEM-TEST1", postedBody);
    }

    [Fact]
    public async Task GraphReadinessHealthCheck_AndOptionsValidation_WorkCorrectly()
    {
        var healthy = await new GraphReadinessHealthCheck(
            new DemoEntraConnector(),
            NullLogger<GraphReadinessHealthCheck>.Instance)
            .CheckHealthAsync(new HealthCheckContext());
        Assert.Equal(HealthStatus.Healthy, healthy.Status);

        var invalidGraph = new EntraOptions { Mode = EntraMode.Graph, TenantId = "", ClientId = "" };
        Assert.True(invalidGraph.Validate().Count >= 3);

        var validDisabled = new EntraOptions { Mode = EntraMode.Disabled };
        Assert.Empty(validDisabled.Validate());

        var invalidSiemEmpty = new SiemOptions { Enabled = true, FilePath = "", WebhookUrl = "" };
        Assert.Single(invalidSiemEmpty.Validate());

        var invalidSiemScheme = new SiemOptions { Enabled = true, FilePath = "", WebhookUrl = "ftp://invalid" };
        Assert.Single(invalidSiemScheme.Validate());
    }

    private (EntraGovernanceService Service, SqliteAuditLog Audit, InMemorySiemEmitter Siem) CreateService(
        IReadOnlyCollection<string>? roles = null,
        List<string>? breakGlass = null)
    {
        var db = new SqliteDatabase(Path.Combine(_root, $"entra-{Guid.NewGuid():N}.db"));
        db.Initialize();
        var audit = new SqliteAuditLog(db, TimeProvider.System);
        var siem = new InMemorySiemEmitter();
        var user = new CurrentUserContext(
            "sophie.gagnon@exemple.org",
            "Sophie Gagnon",
            "SG",
            new HashSet<string>(roles ?? [AppRoles.Owner], StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(["APP-Portail-Web-Éditeurs"], StringComparer.OrdinalIgnoreCase));

        var service = new EntraGovernanceService(
            new DemoEntraConnector(),
            siem,
            audit,
            new FixedUserAccessor(user),
            Options.Create(new EntraOptions
            {
                Mode = EntraMode.Demo,
                WritesEnabled = true,
                MaxActivationHours = 8,
                BreakGlassAccounts = breakGlass ?? []
            }),
            TimeProvider.System);

        return (service, audit, siem);
    }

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

    private sealed class FixedUserAccessor(CurrentUserContext user) : ICurrentUserAccessor
    {
        public Task<CurrentUserContext?> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<CurrentUserContext?>(user);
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
}
