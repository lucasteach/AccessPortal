using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text.Json;
using Guichet.Acces.Application.Auditing;
using Guichet.Acces.Application.Directory;
using Guichet.Acces.Application.Expirations;
using Guichet.Acces.Application.Notifications;
using Guichet.Acces.Application.Security;
using Guichet.Acces.Infrastructure.Auditing;
using Guichet.Acces.Infrastructure.Directory;
using Guichet.Acces.Infrastructure.Persistence;
using Guichet.Acces.Web.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Tests;

public sealed class PerimeterSecurityRbacTests(GuichetWebTestHost host)
    : IClassFixture<GuichetWebTestHost>
{
    [Theory]
    [InlineData(AppRoles.Requester, "GuichetUser", true)]
    [InlineData(AppRoles.Approver, "GuichetUser", true)]
    [InlineData(AppRoles.Owner, "GuichetUser", true)]
    [InlineData(AppRoles.Auditor, "GuichetUser", true)]
    [InlineData(null, "GuichetUser", false)]
    [InlineData(AppRoles.Requester, "GuichetGovernance", false)]
    [InlineData(AppRoles.Approver, "GuichetGovernance", true)]
    [InlineData(AppRoles.Owner, "GuichetGovernance", true)]
    [InlineData(AppRoles.Auditor, "GuichetGovernance", true)]
    [InlineData(null, "GuichetGovernance", false)]
    [InlineData(AppRoles.Requester, "GuichetOwner", false)]
    [InlineData(AppRoles.Approver, "GuichetOwner", false)]
    [InlineData(AppRoles.Owner, "GuichetOwner", true)]
    [InlineData(AppRoles.Auditor, "GuichetOwner", false)]
    [InlineData(null, "GuichetOwner", false)]
    [InlineData(AppRoles.Requester, "GuichetAuditor", false)]
    [InlineData(AppRoles.Approver, "GuichetAuditor", false)]
    [InlineData(AppRoles.Owner, "GuichetAuditor", false)]
    [InlineData(AppRoles.Auditor, "GuichetAuditor", true)]
    [InlineData(null, "GuichetAuditor", false)]
    public async Task AuthorizationPolicies_EnforceCompleteRbacMatrix(
        string? role,
        string policyName,
        bool expectedAllowed)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorization(options =>
        {
            options.AddPolicy("GuichetUser", policy => policy
                .RequireAuthenticatedUser()
                .RequireRole(AppRoles.Approver, AppRoles.Owner, AppRoles.Auditor, AppRoles.Requester));
            options.AddPolicy("GuichetGovernance", policy => policy
                .RequireAuthenticatedUser()
                .RequireRole(AppRoles.Approver, AppRoles.Owner, AppRoles.Auditor));
            options.AddPolicy("GuichetOwner", policy => policy
                .RequireAuthenticatedUser()
                .RequireRole(AppRoles.Owner));
            options.AddPolicy("GuichetAuditor", policy => policy
                .RequireAuthenticatedUser()
                .RequireRole(AppRoles.Auditor));
        });

        await using var provider = services.BuildServiceProvider();
        var authService = provider.GetRequiredService<IAuthorizationService>();

        var claims = new List<Claim> { new(ClaimTypes.Name, "utilisateur.test@exemple.org") };
        if (role is not null)
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
        var result = await authService.AuthorizeAsync(principal, resource: null, policyName);

        Assert.Equal(expectedAllowed, result.Succeeded);
    }

    [Fact]
    public async Task AuthorizationResultHandler_RedirectsAuthenticatedForbiddenUserToAccesRefuse()
    {
        var handler = new GuichetAuthorizationResultHandler();
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "invite@exemple.org")], "TestAuth"))
        };
        context.Request.Path = "/imports";
        var policy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().RequireRole(AppRoles.Owner).Build();

        await handler.HandleAsync(
            _ => Task.CompletedTask,
            context,
            policy,
            PolicyAuthorizationResult.Forbid());

        Assert.Equal(StatusCodes.Status302Found, context.Response.StatusCode);
        Assert.Equal("/acces-refuse", context.Response.Headers.Location.ToString());
    }

    [Theory]
    [InlineData("/audit/export.csv")]
    [InlineData("/revues-acces/rev-2026-q4-01/export.csv")]
    [InlineData("/compliance/dossier.zip")]
    public async Task AuthorizationResultHandler_Returns403ForbiddenForExportEndpoints(string path)
    {
        var handler = new GuichetAuthorizationResultHandler();
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "demandeur@exemple.org")], "TestAuth"))
        };
        context.Request.Path = path;
        var policy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().RequireRole(AppRoles.Auditor).Build();

        await handler.HandleAsync(
            _ => Task.CompletedTask,
            context,
            policy,
            PolicyAuthorizationResult.Forbid());

        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
        Assert.False(context.Response.Headers.ContainsKey("Location"));
    }

    [Fact]
    public async Task SecurityHeadersMiddleware_SetsAllHeadersAndStripsServerFingerprints()
    {
        var context = new DefaultHttpContext();
        context.Response.Headers["Server"] = "Kestrel";
        context.Response.Headers["X-Powered-By"] = "ASP.NET";

        var middleware = new SecurityHeadersMiddleware(_ => Task.CompletedTask);
        await middleware.InvokeAsync(context);

        Assert.Equal("nosniff", context.Response.Headers["X-Content-Type-Options"].ToString());
        Assert.Equal("DENY", context.Response.Headers["X-Frame-Options"].ToString());
        Assert.Equal("strict-origin-when-cross-origin", context.Response.Headers["Referrer-Policy"].ToString());
        Assert.Equal("camera=(), microphone=(), geolocation=()", context.Response.Headers["Permissions-Policy"].ToString());
        var csp = context.Response.Headers["Content-Security-Policy"].ToString();
        Assert.Contains("font-src 'self'", csp);
        Assert.Contains("frame-ancestors 'none'", csp);
        Assert.DoesNotContain("fonts.googleapis.com", csp, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("fonts.gstatic.com", csp, StringComparison.OrdinalIgnoreCase);
        Assert.False(context.Response.Headers.ContainsKey("Server"));
        Assert.False(context.Response.Headers.ContainsKey("X-Powered-By"));
    }

    [Theory]
    [InlineData(AppRoles.Approver)]
    [InlineData(AppRoles.Auditor)]
    public async Task ApprobateurAndAuditeur_CannotWriteMembersOrExpirationsInApplicationLayer(string role)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"guichet-rbac-app-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var db = new SqliteDatabase(Path.Combine(tempDir, "guichet.db"));
            db.Initialize();
            var audit = new SqliteAuditLog(db, TimeProvider.System);
            var expirationStore = new SqliteMembershipExpirationStore(db);
            var store = new DemoDirectoryStore(TimeProvider.System);
            var cache = new CachedDirectoryGroupReader(
                new DemoDirectoryGroupReader(store),
                TimeProvider.System,
                TimeSpan.FromMinutes(5));
            var writer = new DemoDirectoryMembershipWriter(store);
            var dirOptions = Options.Create(new DirectoryOptions { Mode = DirectoryMode.Demo, WritesEnabled = true });

            var nonOwnerUser = new CurrentUserContext(
                "readonly@exemple.org",
                "Lecture Seule",
                "LS",
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { role },
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "APP-Portail-Web-Éditeurs" });
            var accessor = new FixedCurrentUserAccessor(nonOwnerUser);
            var groupService = new DirectoryGroupService(cache, accessor, TimeProvider.System);
            var membershipService = new MembershipService(groupService, writer, audit, accessor, cache, dirOptions);
            var expirationService = new MembershipExpirationService(
                groupService,
                cache,
                writer,
                expirationStore,
                new NoOpExpirationNotifier(),
                audit,
                new EmptyUserProfileStore(),
                accessor,
                cache,
                new ExpirationRunGate(),
                Options.Create(new ExpirationOptions { Enabled = true }),
                dirOptions,
                TimeProvider.System,
                NullLogger<MembershipExpirationService>.Instance);

            var addResult = await membershipService.AddAsync(
                "APP-Portail-Web-Éditeurs",
                "pascale.leclerc",
                "Tentative non autorisée");
            Assert.False(addResult.Succeeded);

            var removeResult = await membershipService.RemoveAsync(
                "APP-Portail-Web-Éditeurs",
                "thomas.bergeron",
                "Tentative non autorisée");
            Assert.False(removeResult.Succeeded);

            var scheduleResult = await expirationService.ScheduleAsync(
                "APP-Portail-Web-Éditeurs",
                "thomas.bergeron",
                DateTimeOffset.UtcNow.AddDays(10),
                "Tentative non autorisée");
            Assert.False(scheduleResult.Succeeded);

            var existingExpiration = new MembershipExpiration(
                "exp-test-1",
                "APP-Portail-Web-Éditeurs",
                "thomas.bergeron",
                "Thomas Bergeron",
                DateTimeOffset.UtcNow.AddDays(5),
                "Motif initial",
                MembershipExpirationStatus.Scheduled,
                DateTimeOffset.UtcNow.AddDays(-1),
                NoticeSentAt: null,
                CompletedAt: null,
                LastError: null);
            await expirationStore.SaveAsync(existingExpiration);

            var extendResult = await expirationService.ExtendAsync(
                existingExpiration.Id,
                DateTimeOffset.UtcNow.AddDays(20),
                "Tentative prolongation");
            Assert.False(extendResult.Succeeded);

            var cancelResult = await expirationService.CancelAsync(
                existingExpiration.Id,
                "Tentative annulation");
            Assert.False(cancelResult.Succeeded);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public async Task Startup_FailsFast_WhenTestAuthenticationEnabledOutsideDevelopment(string environmentName)
    {
        var (exitCode, output) = await GuichetWebTestHost.RunStartupProbeAsync(
            environmentName,
            new Dictionary<string, string?>
            {
                ["Guichet__Authentication__Mode"] = "Test",
                ["Guichet__SeedDemoData"] = "false"
            });

        Assert.NotEqual(0, exitCode);
        Assert.Contains("Guichet:Authentication:Mode=Test", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public async Task Startup_FailsFast_WhenSeedDemoDataEnabledOutsideDevelopment(string environmentName)
    {
        var (exitCode, output) = await GuichetWebTestHost.RunStartupProbeAsync(
            environmentName,
            new Dictionary<string, string?>
            {
                ["Guichet__Authentication__Mode"] = "Windows",
                ["Guichet__SeedDemoData"] = "true"
            });

        Assert.NotEqual(0, exitCode);
        Assert.Contains("Guichet:SeedDemoData", output, StringComparison.Ordinal);
    }

    [Fact]
    public void BaseAppSettings_ContainsNoDemoAccountsAndDefaultsToWindowsAuth()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        Assert.True(File.Exists(path), $"appsettings.json introuvable : {path}");

        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var guichet = doc.RootElement.GetProperty("Guichet");

        Assert.False(guichet.GetProperty("SeedDemoData").GetBoolean());
        Assert.Equal("Windows", guichet.GetProperty("Authentication").GetProperty("Mode").GetString());
        Assert.Empty(guichet.GetProperty("Users").EnumerateObject());

        var roleGroups = guichet.GetProperty("RoleGroups");
        foreach (var prop in roleGroups.EnumerateObject())
        {
            Assert.Equal(JsonValueKind.Array, prop.Value.ValueKind);
            Assert.Empty(prop.Value.EnumerateArray());
        }
    }

    [Theory]
    [InlineData("demandeur", "/", true)]
    [InlineData("demandeur", "/demandes", true)]
    [InlineData("demandeur", "/roles-entra", true)]
    [InlineData("demandeur", "/approbations", false)]
    [InlineData("demandeur", "/expirations", false)]
    [InlineData("demandeur", "/groupes", false)]
    [InlineData("demandeur", "/revues-acces", false)]
    [InlineData("demandeur", "/administration", false)]
    [InlineData("demandeur", "/imports", false)]
    [InlineData("demandeur", "/audit", false)]
    [InlineData("approbateur", "/", true)]
    [InlineData("approbateur", "/approbations", true)]
    [InlineData("approbateur", "/expirations", true)]
    [InlineData("approbateur", "/groupes", true)]
    [InlineData("approbateur", "/revues-acces", true)]
    [InlineData("approbateur", "/administration", true)]
    [InlineData("approbateur", "/imports", false)]
    [InlineData("approbateur", "/audit", false)]
    [InlineData("proprietaire", "/", true)]
    [InlineData("proprietaire", "/approbations", true)]
    [InlineData("proprietaire", "/expirations", true)]
    [InlineData("proprietaire", "/groupes", true)]
    [InlineData("proprietaire", "/revues-acces", true)]
    [InlineData("proprietaire", "/administration", true)]
    [InlineData("proprietaire", "/imports", true)]
    [InlineData("proprietaire", "/audit", false)]
    [InlineData("auditeur", "/", true)]
    [InlineData("auditeur", "/approbations", true)]
    [InlineData("auditeur", "/expirations", true)]
    [InlineData("auditeur", "/groupes", true)]
    [InlineData("auditeur", "/revues-acces", true)]
    [InlineData("auditeur", "/administration", true)]
    [InlineData("auditeur", "/imports", false)]
    [InlineData("auditeur", "/audit", true)]
    [InlineData("sans-role", "/", false)]
    [InlineData("sans-role", "/demandes", false)]
    [InlineData("sans-role", "/approbations", false)]
    [InlineData("sans-role", "/imports", false)]
    [InlineData("sans-role", "/audit", false)]
    public async Task HttpRbacMatrix_EnforcesPoliciesAndRedirectsDeniedUsersToAccesRefuse(
        string persona,
        string path,
        bool expectedAllowed)
    {
        using var client = await host.CreateAuthenticatedClientAsync(persona);
        using var response = await client.GetAsync(path);

        if (expectedAllowed)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        else
        {
            Assert.Equal(HttpStatusCode.Found, response.StatusCode);
            Assert.Equal("/acces-refuse", response.Headers.Location?.OriginalString);
        }
    }

    [Theory]
    [InlineData("demandeur", "/audit/export.csv", false)]
    [InlineData("approbateur", "/audit/export.csv", false)]
    [InlineData("proprietaire", "/audit/export.csv", false)]
    [InlineData("auditeur", "/audit/export.csv", true)]
    [InlineData("sans-role", "/audit/export.csv", false)]
    [InlineData("demandeur", "/revues-acces/rev-2026-q4-01/export.csv", false)]
    [InlineData("approbateur", "/revues-acces/rev-2026-q4-01/export.csv", true)]
    [InlineData("proprietaire", "/revues-acces/rev-2026-q4-01/export.csv", true)]
    [InlineData("auditeur", "/revues-acces/rev-2026-q4-01/export.csv", true)]
    [InlineData("sans-role", "/revues-acces/rev-2026-q4-01/export.csv", false)]
    [InlineData("demandeur", "/compliance/dossier.zip", false)]
    [InlineData("approbateur", "/compliance/dossier.zip", false)]
    [InlineData("proprietaire", "/compliance/dossier.zip", false)]
    [InlineData("auditeur", "/compliance/dossier.zip", true)]
    [InlineData("sans-role", "/compliance/dossier.zip", false)]
    public async Task HttpExportEndpoints_Return403ForbiddenForUnauthorizedRoles(
        string persona,
        string path,
        bool expectedAllowed)
    {
        using var client = await host.CreateAuthenticatedClientAsync(persona);
        using var response = await client.GetAsync(path);

        if (expectedAllowed)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        else
        {
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Null(response.Headers.Location);
        }
    }

    [Theory]
    [InlineData("approbateur")]
    [InlineData("auditeur")]
    public async Task HttpReadOnlyViews_ApprobateurAndAuditeur_CannotSeeWriteBackupOrCacheControls(string persona)
    {
        using var client = await host.CreateAuthenticatedClientAsync(persona);

        var adminHtml = WebUtility.HtmlDecode(await client.GetStringAsync("/administration"));
        Assert.Contains("Lecture seule", adminHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("Créer une sauvegarde vérifiée", adminHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("Vider le cache annuaire AD", adminHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("Enregistrer la personnalisation", adminHtml, StringComparison.Ordinal);

        var expirationsHtml = WebUtility.HtmlDecode(await client.GetStringAsync("/expirations"));
        Assert.Contains("Lecture seule", expirationsHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("Planifier l'expiration", expirationsHtml, StringComparison.Ordinal);

        var groupesHtml = WebUtility.HtmlDecode(await client.GetStringAsync("/groupes"));
        Assert.DoesNotContain("Ajouter au groupe", groupesHtml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HttpAdminView_Proprietaire_SeesMaintenanceAndBrandingControls()
    {
        using var client = await host.CreateAuthenticatedClientAsync("proprietaire");

        var adminHtml = WebUtility.HtmlDecode(await client.GetStringAsync("/administration"));
        Assert.Contains("Créer une sauvegarde vérifiée", adminHtml, StringComparison.Ordinal);
        Assert.Contains("Vider le cache annuaire AD", adminHtml, StringComparison.Ordinal);
        Assert.Contains("Enregistrer la personnalisation", adminHtml, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/health/live")]
    [InlineData("/health/ready")]
    [InlineData("/connexion")]
    [InlineData("/acces-refuse")]
    public async Task HttpSecurityHeaders_PresentAndServerHeadersStripped(string path)
    {
        using var client = host.CreateAnonymousClient();
        using var response = await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("nosniff", GetHeader(response, "X-Content-Type-Options"));
        Assert.Equal("DENY", GetHeader(response, "X-Frame-Options"));
        Assert.Equal("strict-origin-when-cross-origin", GetHeader(response, "Referrer-Policy"));
        Assert.Equal("camera=(), microphone=(), geolocation=()", GetHeader(response, "Permissions-Policy"));

        var csp = GetHeader(response, "Content-Security-Policy");
        Assert.Contains("font-src 'self'", csp);
        Assert.Contains("frame-ancestors 'none'", csp);
        Assert.DoesNotContain("fonts.googleapis.com", csp, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("fonts.gstatic.com", csp, StringComparison.OrdinalIgnoreCase);

        Assert.False(response.Headers.Contains("Server"), $"En-tête Server présent sur {path}.");
        Assert.False(response.Headers.Contains("X-Powered-By"), $"En-tête X-Powered-By présent sur {path}.");
    }

    private static string GetHeader(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? string.Join(", ", values) : "";

    private sealed class FixedCurrentUserAccessor(CurrentUserContext user) : ICurrentUserAccessor
    {
        public Task<CurrentUserContext?> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<CurrentUserContext?>(user);
    }

    private sealed class EmptyUserProfileStore : IUserProfileStore
    {
        public Task<UserProfile?> FindAsync(string email, CancellationToken cancellationToken = default) =>
            Task.FromResult<UserProfile?>(null);

        public Task<IReadOnlyList<UserProfile>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<UserProfile>>([]);
    }

    private sealed class NoOpExpirationNotifier : IMembershipExpirationNotifier
    {
        public Task NotifyAsync(
            string recipient,
            DirectoryGroupSummary group,
            string memberIdentity,
            string memberDisplayName,
            DateTimeOffset endsAt,
            ExpirationNoticeKind kind,
            string? detail,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}

public sealed class PerimeterRateLimitingTests : IAsyncLifetime
{
    private readonly GuichetWebTestHost _host = new();

    public Task InitializeAsync() => _host.InitializeAsync();

    public Task DisposeAsync() => _host.DisposeAsync();

    [Fact]
    public async Task HealthEndpoints_Return429After60RequestsPerMinute()
    {
        using var client = _host.CreateAnonymousClient();

        for (var i = 1; i <= 60; i++)
        {
            using var ok = await client.GetAsync("/health/live");
            Assert.True(
                ok.StatusCode == HttpStatusCode.OK,
                $"Requête /health/live #{i} attendue 200, reçu {(int)ok.StatusCode}.");
        }

        using var throttled = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.TooManyRequests, throttled.StatusCode);
        Assert.False(throttled.Headers.Contains("Server"));
    }

    [Fact]
    public async Task CsvExports_Return429After20RequestsPerMinute()
    {
        using var auditorClient = await _host.CreateAuthenticatedClientAsync("auditeur");

        for (var i = 1; i <= 20; i++)
        {
            using var ok = await auditorClient.GetAsync("/audit/export.csv");
            Assert.True(
                ok.StatusCode == HttpStatusCode.OK,
                $"Requête /audit/export.csv #{i} attendue 200, reçu {(int)ok.StatusCode}.");
        }

        using var auditThrottled = await auditorClient.GetAsync("/audit/export.csv");
        Assert.Equal(HttpStatusCode.TooManyRequests, auditThrottled.StatusCode);

        using var approverClient = await _host.CreateAuthenticatedClientAsync("approbateur");

        for (var i = 1; i <= 20; i++)
        {
            using var ok = await approverClient.GetAsync("/revues-acces/rev-2026-q4-01/export.csv");
            Assert.True(
                ok.StatusCode == HttpStatusCode.OK,
                $"Requête /revues-acces/.../export.csv #{i} attendue 200, reçu {(int)ok.StatusCode}.");
        }

        using var reviewThrottled = await approverClient.GetAsync("/revues-acces/rev-2026-q4-01/export.csv");
        Assert.Equal(HttpStatusCode.TooManyRequests, reviewThrottled.StatusCode);
    }
}

public sealed class GuichetWebTestHost : IAsyncLifetime
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        $"guichet-web-host-{Guid.NewGuid():N}");

    private Process? _process;
    private readonly List<string> _stderr = [];

    public Uri BaseAddress { get; private set; } = new("http://127.0.0.1");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        var port = GetFreeTcpPort();
        BaseAddress = new Uri($"http://127.0.0.1:{port}");

        var webDll = Path.Combine(AppContext.BaseDirectory, "Guichet.Acces.Web.dll");
        if (!File.Exists(webDll))
        {
            throw new FileNotFoundException($"Binaire web introuvable : {webDll}");
        }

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
        psi.Environment["Guichet__Storage__DatabasePath"] = Path.Combine(_root, "guichet.db");
        psi.Environment["Guichet__Backup__Directory"] = Path.Combine(_root, "backups");
        psi.Environment["Guichet__Backup__RunOnStartup"] = "false";
        psi.Environment["Guichet__Logging__FilePath"] = Path.Combine(_root, "logs");
        psi.Environment["Guichet__DataProtection__KeysPath"] = Path.Combine(_root, "keys");
        psi.Environment["Guichet__Siem__FilePath"] = Path.Combine(_root, "siem");
        psi.Environment["Guichet__Provisioning__RunOnStartup"] = "false";
        psi.Environment["Guichet__Expirations__RunOnStartup"] = "false";

        _process = Process.Start(psi) ?? throw new InvalidOperationException("Impossible de démarrer Guichet.Acces.Web.");
        _process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                lock (_stderr)
                {
                    _stderr.Add(e.Data);
                }
            }
        };
        _process.BeginErrorReadLine();
        _process.BeginOutputReadLine();

        using var probeClient = new HttpClient { BaseAddress = BaseAddress, Timeout = TimeSpan.FromSeconds(2) };
        var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (_process.HasExited)
            {
                throw new InvalidOperationException(
                    $"Guichet.Acces.Web s'est arrêté prématurément (code {_process.ExitCode}) : {string.Join(Environment.NewLine, _stderr)}");
            }

            try
            {
                using var response = await probeClient.GetAsync("/connexion");
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    return;
                }
            }
            catch
            {
                // En attente du démarrage de Kestrel.
            }

            await Task.Delay(150);
        }

        throw new TimeoutException($"Guichet.Acces.Web n'a pas démarré dans les délais sur {BaseAddress}.");
    }

    public Task DisposeAsync()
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
                // Processus déjà terminé.
            }
            finally
            {
                _process.Dispose();
                _process = null;
            }
        }

        SqliteConnection.ClearAllPools();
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

        return Task.CompletedTask;
    }

    public HttpClient CreateAnonymousClient() =>
        new(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = BaseAddress,
            Timeout = TimeSpan.FromSeconds(10)
        };

    public async Task<HttpClient> CreateAuthenticatedClientAsync(string persona)
    {
        var cookies = new CookieContainer();
        var client = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            CookieContainer = cookies,
            UseCookies = true
        })
        {
            BaseAddress = BaseAddress,
            Timeout = TimeSpan.FromSeconds(10)
        };

        using var signIn = await client.GetAsync($"/test/connexion/{persona}");
        if (signIn.StatusCode != HttpStatusCode.Found)
        {
            client.Dispose();
            throw new InvalidOperationException(
                $"Connexion de test '{persona}' échouée : HTTP {(int)signIn.StatusCode}.");
        }

        return client;
    }

    public static async Task<(int ExitCode, string Output)> RunStartupProbeAsync(
        string environmentName,
        IReadOnlyDictionary<string, string?> extraEnvironment)
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"guichet-probe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var webDll = Path.Combine(AppContext.BaseDirectory, "Guichet.Acces.Web.dll");
            var port = GetFreeTcpPort();
            var psi = new ProcessStartInfo(ResolveDotnetExecutable(), $"\"{webDll}\"")
            {
                WorkingDirectory = AppContext.BaseDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };

            psi.Environment["ASPNETCORE_ENVIRONMENT"] = environmentName;
            psi.Environment["ASPNETCORE_URLS"] = $"http://127.0.0.1:{port}";
            psi.Environment["Guichet__Directory__Mode"] = "Demo";
            psi.Environment["Guichet__Storage__DatabasePath"] = Path.Combine(tempRoot, "guichet.db");
            psi.Environment["Guichet__Backup__Directory"] = Path.Combine(tempRoot, "backups");
            psi.Environment["Guichet__Logging__FilePath"] = Path.Combine(tempRoot, "logs");
            psi.Environment["Guichet__DataProtection__KeysPath"] = Path.Combine(tempRoot, "keys");
            psi.Environment["Guichet__Siem__FilePath"] = Path.Combine(tempRoot, "siem");

            foreach (var (key, value) in extraEnvironment)
            {
                if (value is not null)
                {
                    psi.Environment[key] = value;
                }
            }

            using var process = Process.Start(psi)
                ?? throw new InvalidOperationException("Impossible de lancer la sonde de démarrage.");

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                await process.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                throw new TimeoutException(
                    $"L'application n'a pas échoué rapidement (fail-fast) en environnement {environmentName}.");
            }

            var output = await stdoutTask + Environment.NewLine + await stderrTask;
            return (process.ExitCode, output);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot))
            {
                try
                {
                    Directory.Delete(tempRoot, recursive: true);
                }
                catch
                {
                    // Nettoyage best-effort.
                }
            }
        }
    }

    private static int GetFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string ResolveDotnetExecutable()
    {
        if (!string.IsNullOrWhiteSpace(Environment.ProcessPath)
            && Path.GetFileNameWithoutExtension(Environment.ProcessPath)
                .Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return Environment.ProcessPath;
        }

        if (File.Exists("/opt/homebrew/bin/dotnet"))
        {
            return "/opt/homebrew/bin/dotnet";
        }

        if (File.Exists("/usr/local/share/dotnet/dotnet"))
        {
            return "/usr/local/share/dotnet/dotnet";
        }

        return "dotnet";
    }
}
