using System.Security.Claims;
using System.Text.Json;
using Guichet.Acces.Application.Directory;
using Guichet.Acces.Application.Maintenance;
using Guichet.Acces.Application.Notifications;
using Guichet.Acces.Application.Security;
using Guichet.Acces.Infrastructure.Persistence;
using Guichet.Acces.Web.Health;
using Guichet.Acces.Web.Logging;
using Guichet.Acces.Web.Security;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Tests;

public sealed class ProductionReadinessTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        $"guichet-prod-tests-{Guid.NewGuid():N}");

    public ProductionReadinessTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task ProfileRoleClaimsTransformation_MapsAdRoleGroupsWithoutStaticProfile()
    {
        var store = new ConfigurationUserProfileStore(BuildConfig(new Dictionary<string, string?>()));
        var roleGroups = new StaticOptionsMonitor<RoleGroupOptions>(new RoleGroupOptions
        {
            Proprietaire = ["GUICHET\\GG-Guichet-Proprietaires"],
            Auditeur = ["S-1-5-21-999-1001"]
        });
        var transformation = new ProfileRoleClaimsTransformation(store, roleGroups);

        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, "GUICHET\\alice.martin"),
            new Claim(ClaimTypes.Role, "GUICHET\\GG-Guichet-Proprietaires"),
            new Claim(ClaimTypes.GroupSid, "S-1-5-21-999-1001")
        ], "Negotiate"));

        var transformed = await transformation.TransformAsync(principal);

        Assert.True(transformed.IsInRole(AppRoles.Owner));
        Assert.True(transformed.IsInRole(AppRoles.Auditor));
        Assert.False(transformed.IsInRole(AppRoles.Approver));
    }

    [Fact]
    public async Task ProfileRoleClaimsTransformation_CombinesStaticProfileAndAdRoleGroups()
    {
        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["Guichet:Users:alice.martin@exemple.org:DisplayName"] = "Alice Martin",
            ["Guichet:Users:alice.martin@exemple.org:Roles:0"] = AppRoles.Requester
        });
        var store = new ConfigurationUserProfileStore(config);
        var roleGroups = new StaticOptionsMonitor<RoleGroupOptions>(new RoleGroupOptions
        {
            Approbateur = ["GG-Guichet-Approbateurs"]
        });
        var transformation = new ProfileRoleClaimsTransformation(store, roleGroups);

        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, "GUICHET\\alice.martin"),
            new Claim(ClaimTypes.Role, "GG-Guichet-Approbateurs")
        ], "Negotiate"));

        var transformed = await transformation.TransformAsync(principal);

        Assert.True(transformed.IsInRole(AppRoles.Requester));
        Assert.True(transformed.IsInRole(AppRoles.Approver));
        Assert.Single(transformed.FindAll(ClaimTypes.Role), c => c.Value == AppRoles.Requester);
    }

    [Fact]
    public async Task ProfileRoleClaimsTransformation_UnmappedUserGetsNoAppRoles()
    {
        var store = new ConfigurationUserProfileStore(BuildConfig(new Dictionary<string, string?>()));
        var roleGroups = new StaticOptionsMonitor<RoleGroupOptions>(new RoleGroupOptions
        {
            Proprietaire = ["GG-Guichet-Proprietaires"]
        });
        var transformation = new ProfileRoleClaimsTransformation(store, roleGroups);

        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, "GUICHET\\inconnu"),
            new Claim(ClaimTypes.Role, "Domain Users")
        ], "Negotiate"));

        var transformed = await transformation.TransformAsync(principal);

        Assert.False(transformed.IsInRole(AppRoles.Owner));
        Assert.False(transformed.IsInRole(AppRoles.Approver));
        Assert.False(transformed.IsInRole(AppRoles.Auditor));
        Assert.False(transformed.IsInRole(AppRoles.Requester));
    }

    [Fact]
    public async Task CurrentUserAccessor_ResolvesAdGroupUserWithLdapManagedGroups()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, "GUICHET\\claire.dupont"),
            new Claim(ClaimTypes.Email, "claire.dupont@exemple.org"),
            new Claim(ClaimTypes.GivenName, "Claire"),
            new Claim(ClaimTypes.Surname, "Dupont"),
            new Claim(ClaimTypes.Role, AppRoles.Owner)
        ], "Negotiate"));

        var httpContext = new DefaultHttpContext { User = principal };
        var accessor = new AuthenticationStateCurrentUserAccessor(
            new StaticAuthenticationStateProvider(principal),
            new ConfigurationUserProfileStore(BuildConfig(new Dictionary<string, string?>())),
            new HttpContextAccessor { HttpContext = httpContext },
            new FakeManagedGroupReader(["APP-Finance-Validation"]),
            Options.Create(new DirectoryOptions { Mode = DirectoryMode.Ldap }));

        var user = await accessor.GetAsync();

        Assert.NotNull(user);
        Assert.Equal("claire.dupont@exemple.org", user.Email);
        Assert.Equal("Claire Dupont", user.DisplayName);
        Assert.Equal("CD", user.Initials);
        Assert.Contains(AppRoles.Owner, user.Roles);
        Assert.Contains("APP-Finance-Validation", user.ManagedGroups);
    }

    [Fact]
    public async Task CurrentUserAccessor_ReturnsNullWithoutProfileOrKnownAppRole()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, "GUICHET\\sans.role"),
            new Claim(ClaimTypes.Role, "Domain Users")
        ], "Negotiate"));

        var httpContext = new DefaultHttpContext { User = principal };
        var accessor = new AuthenticationStateCurrentUserAccessor(
            new StaticAuthenticationStateProvider(principal),
            new ConfigurationUserProfileStore(BuildConfig(new Dictionary<string, string?>())),
            new HttpContextAccessor { HttpContext = httpContext },
            new FakeManagedGroupReader([]),
            Options.Create(new DirectoryOptions { Mode = DirectoryMode.Demo }));

        var user = await accessor.GetAsync();

        Assert.Null(user);
    }

    [Fact]
    public void SqliteDatabase_OpenAppliesBusyTimeoutOnEveryConnection()
    {
        var database = new SqliteDatabase(Path.Combine(_root, "busy.db"));
        database.Initialize();

        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA busy_timeout;";
        var timeout = Convert.ToInt32(command.ExecuteScalar());

        Assert.Equal(5000, timeout);
    }

    [Fact]
    public async Task SqliteReadinessHealthCheck_ReturnsHealthyOnInitializedDatabase()
    {
        var database = new SqliteDatabase(Path.Combine(_root, "ready.db"));
        database.Initialize();

        var check = new SqliteReadinessHealthCheck(
            database,
            NullLogger<SqliteReadinessHealthCheck>.Instance);

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, result.Status);
    }

    [Fact]
    public async Task BackupFreshnessHealthCheck_UsesIBackupServiceAbstraction()
    {
        var now = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var clock = new FixedTimeProvider(now);
        var options = Options.Create(new BackupOptions { Enabled = true, MaxAgeHours = 36 });

        var freshCheck = new BackupFreshnessHealthCheck(
            new FakeBackupService(new BackupFile("/tmp/guichet.bak", 1024, now.AddHours(-2).UtcDateTime)),
            options,
            clock);
        var staleCheck = new BackupFreshnessHealthCheck(
            new FakeBackupService(new BackupFile("/tmp/guichet.bak", 1024, now.AddHours(-48).UtcDateTime)),
            options,
            clock);

        var fresh = await freshCheck.CheckHealthAsync(new HealthCheckContext());
        var stale = await staleCheck.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, fresh.Status);
        Assert.Equal(HealthStatus.Degraded, stale.Status);
    }

    [Fact]
    public void RollingFileLoggerProvider_WritesDailyFileAndPrunesExpiredFiles()
    {
        var logDir = Path.Combine(_root, "logs");
        Directory.CreateDirectory(logDir);
        var expiredFile = Path.Combine(logDir, "guichet-20260901.log");
        var recentFile = Path.Combine(logDir, "guichet-20261120.log");
        File.WriteAllText(expiredFile, "ancien");
        File.WriteAllText(recentFile, "recent");

        var now = new DateTimeOffset(2026, 11, 28, 15, 30, 0, TimeSpan.Zero);
        using var provider = new RollingFileLoggerProvider(
            logDir,
            retainedDays: 30,
            minLevel: LogLevel.Information,
            clock: new FixedTimeProvider(now));

        var logger = provider.CreateLogger("Guichet.Test");
        logger.LogInformation("Démarrage vérifié.");
        logger.LogError(new InvalidOperationException("Erreur simulée"), "Échec contrôlé.");

        var todayFile = Path.Combine(logDir, "guichet-20261128.log");
        Assert.True(File.Exists(todayFile));
        Assert.False(File.Exists(expiredFile));
        Assert.True(File.Exists(recentFile));

        var content = File.ReadAllText(todayFile);
        Assert.Contains("[INF] Guichet.Test : Démarrage vérifié.", content);
        Assert.Contains("[ERR] Guichet.Test : Échec contrôlé.", content);
        Assert.Contains("Erreur simulée", content);
    }

    [Fact]
    public async Task SecurityHeadersMiddleware_SetsHardeningHeaders()
    {
        var context = new DefaultHttpContext();
        var nextCalled = false;
        var middleware = new SecurityHeadersMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled);
        Assert.Equal("nosniff", context.Response.Headers["X-Content-Type-Options"].ToString());
        Assert.Equal("DENY", context.Response.Headers["X-Frame-Options"].ToString());
        Assert.Equal("strict-origin-when-cross-origin", context.Response.Headers["Referrer-Policy"].ToString());
        Assert.Contains("frame-ancestors 'none'", context.Response.Headers["Content-Security-Policy"].ToString());
        Assert.Contains("font-src 'self'", context.Response.Headers["Content-Security-Policy"].ToString());
        Assert.Contains("object-src 'none'", context.Response.Headers["Content-Security-Policy"].ToString());
    }

    [Fact]
    public void EmailOptions_Validate_ChecksEnabledConfiguration()
    {
        var disabled = new EmailOptions { Enabled = false, Host = "" };
        Assert.Empty(disabled.Validate());

        var invalidEnabled = new EmailOptions
        {
            Enabled = true,
            Host = "",
            Port = 0,
            From = "",
            MaxAttempts = 0,
            RetryMinutes = 0
        };
        var errors = invalidEnabled.Validate();
        Assert.True(errors.Count >= 5);
    }

    [Fact]
    public void FileLoggingOptions_Validate_ChecksPathAndRetention()
    {
        Assert.Empty(new FileLoggingOptions().Validate());

        var invalid = new FileLoggingOptions
        {
            FileEnabled = true,
            FilePath = "",
            RetainedDays = 0
        };
        Assert.Equal(2, invalid.Validate().Count);
    }

    [Fact]
    public void DataProtectionOptions_Validate_RequiresKeysPath()
    {
        Assert.Empty(new GuichetDataProtectionOptions().Validate());
        Assert.Single(new GuichetDataProtectionOptions { KeysPath = "   " }.Validate());
    }

    [Fact]
    public void DisplayClock_FormatsAmericaTorontoLocalAndUtc()
    {
        var clock = new Guichet.Acces.Web.Formatting.DisplayClock("America/Toronto");
        var utc = new DateTimeOffset(2026, 11, 29, 4, 17, 0, TimeSpan.Zero);

        var formatted = clock.FormatDateTimeWithUtc(utc);

        Assert.Contains("28 nov. 2026, 23 h 17", formatted);
        Assert.Contains("04 h 17 UTC", formatted);
    }

    [Fact]
    public async Task PortalSettingsStore_PersistsBrandingUpdatesLiveTimezoneAndBlocksDangerousSvg()
    {
        var dir = Path.Combine(_root, "branding");
        var store = new Guichet.Acces.Web.Configuration.PortalSettingsStore(
            dir, "Mon organisation", "America/Toronto");
        var clock = new Guichet.Acces.Web.Formatting.DisplayClock(store);

        Assert.Equal("", store.Current.SupportEmail);

        store.Update(
            portalTitle: "Portail Exemple",
            organizationName: "Organisation Exemple — TI",
            timeZone: "America/Vancouver",
            accentColor: "#0d5c9f",
            supportEmail: "ti@organisation.example",
            supportUrl: "https://soutien.organisation.example",
            announcementBanner: "Maintenance dimanche");

        Assert.Equal("America/Vancouver", clock.TimeZone.Id);

        var reloaded = new Guichet.Acces.Web.Configuration.PortalSettingsStore(
            dir, "Fallback", "UTC");
        Assert.Equal("Organisation Exemple — TI", reloaded.Current.OrganizationName);
        Assert.Equal("#0d5c9f", reloaded.Current.AccentColor);
        Assert.Equal("Maintenance dimanche", reloaded.Current.AnnouncementBanner);

        using var badSvg = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("<svg><script>alert(1)</script></svg>"));
        var rejected = await reloaded.SaveLogoAsync(badSvg, "bad.svg");
        Assert.False(rejected.Succeeded);

        using var goodSvg = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 10 10\"></svg>"));
        var accepted = await reloaded.SaveLogoAsync(goodSvg, "logo.svg");
        Assert.True(accepted.Succeeded);
        Assert.NotNull(reloaded.ResolveLogoFile());

        reloaded.RemoveLogo();
        Assert.Null(reloaded.ResolveLogoFile());
    }

    [Fact]
    public void BaseAppSettings_ContainsNoHardcodedDemoUsers()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        Assert.True(File.Exists(path), $"appsettings.json introuvable : {path}");

        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var guichet = document.RootElement.GetProperty("Guichet");

        Assert.False(guichet.GetProperty("SeedDemoData").GetBoolean());
        var users = guichet.GetProperty("Users");
        Assert.Equal(JsonValueKind.Object, users.ValueKind);
        Assert.Empty(users.EnumerateObject());
    }

    private static IConfiguration BuildConfig(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class StaticAuthenticationStateProvider(ClaimsPrincipal principal)
        : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(principal));
    }

    private sealed class FakeManagedGroupReader(IReadOnlyCollection<string> managedGroups)
        : IDirectoryGroupReader
    {
        public Task<DirectorySnapshot> ReadGroupsAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<DirectoryGroupDetails?> ReadGroupAsync(
            string name,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlySet<string>> GetManagedGroupsAsync(
            string accountName,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<string>>(
                new HashSet<string>(managedGroups, StringComparer.OrdinalIgnoreCase));
    }

    private sealed class FakeBackupService(BackupFile? latest) : IBackupService
    {
        public string BackupDirectory => "/tmp";

        public Task<BackupResult> CreateAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(BackupResult.Failure("Non utilisé."));

        public BackupFile? GetLatest() => latest;
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
