using System.Security.Claims;
using System.Text.RegularExpressions;
using Guichet.Acces.Application.Approvals;
using Guichet.Acces.Application.Auditing;
using Guichet.Acces.Application.Compliance;
using Guichet.Acces.Application.Directory;
using Guichet.Acces.Application.Expirations;
using Guichet.Acces.Application.Maintenance;
using Guichet.Acces.Application.Notifications;
using Guichet.Acces.Application.Security;
using Guichet.Acces.Infrastructure.Auditing;
using Guichet.Acces.Infrastructure.Directory;
using Guichet.Acces.Infrastructure.Persistence;
using Guichet.Acces.Web.Background;
using Guichet.Acces.Web.Security;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Tests;

public sealed class HaOidcDockerQaTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        $"guichet-qa-iter7-{Guid.NewGuid():N}");

    public HaOidcDockerQaTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // 1. Persistencia Multi-BD y Leases Distribuidos (P1)
    // -------------------------------------------------------------------------

    [Fact]
    public void MultiDatabaseSchema_MaintainsFullTableAndImmutabilityParityAcrossSqlitePostgresAndSqlServer()
    {
        var expectedTables = new[]
        {
            "access_requests",
            "notifications",
            "membership_expirations",
            "audit_entries",
            "distributed_leases",
            "data_protection_keys",
            "sod_rules",
            "recertification_campaigns",
            "recertification_items",
            "portal_settings"
        };

        var db = CreateSqliteDb();
        var sqliteTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sqliteTriggers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        using (var connection = db.Open())
        {
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table'";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    sqliteTables.Add(reader.GetString(0));
                }
            }

            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'trigger'";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    sqliteTriggers.Add(reader.GetString(0));
                }
            }
        }

        foreach (var table in expectedTables)
        {
            Assert.Contains(table, sqliteTables);
            Assert.Contains($"CREATE TABLE IF NOT EXISTS {table}", PostgresDatabase.PostgresSchema, StringComparison.OrdinalIgnoreCase);
            Assert.Contains($"CREATE TABLE {table}", SqlServerDatabase.SqlServerSchema, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("trg_audit_entries_no_update", sqliteTriggers);
        Assert.Contains("trg_audit_entries_no_delete", sqliteTriggers);

        Assert.Contains("trg_audit_entries_no_update", PostgresDatabase.ImmutabilityTriggersSql);
        Assert.Contains("trg_audit_entries_no_delete", PostgresDatabase.ImmutabilityTriggersSql);

        Assert.Contains("trg_audit_entries_no_update", SqlServerDatabase.TriggerNoUpdateSql);
        Assert.Contains("trg_audit_entries_no_delete", SqlServerDatabase.TriggerNoDeleteSql);

        // Vérifie la présence des colonnes critiques d'immuabilité/baux/clés sur SQLite.
        Assert.Contains("previous_hash", GetSqliteColumns(db, "audit_entries"));
        Assert.Contains("hash", GetSqliteColumns(db, "audit_entries"));
        Assert.Contains("lease_name", GetSqliteColumns(db, "distributed_leases"));
        Assert.Contains("owner_id", GetSqliteColumns(db, "distributed_leases"));
        Assert.Contains("expires_at", GetSqliteColumns(db, "distributed_leases"));
        Assert.Contains("friendly_name", GetSqliteColumns(db, "data_protection_keys"));
        Assert.Contains("xml", GetSqliteColumns(db, "data_protection_keys"));
        Assert.Contains("cancelled_at", GetSqliteColumns(db, "membership_expirations"));
        Assert.Contains("cancellation_reason", GetSqliteColumns(db, "membership_expirations"));
        Assert.Contains("dedupe_key", GetSqliteColumns(db, "notifications"));
    }

    [Fact]
    public async Task SqliteAuditLog_ConcurrentWritesAcrossTwoInstances_PreserveSha256HashChain()
    {
        var dbPath = Path.Combine(_root, $"concurrent-audit-{Guid.NewGuid():N}.db");
        var dbNodeA = new SqliteDatabase(dbPath);
        dbNodeA.Initialize();
        var dbNodeB = new SqliteDatabase(dbPath);

        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 7, 15, 0, 0, TimeSpan.Zero));
        var auditNodeA = new SqliteAuditLog(dbNodeA, clock);
        var auditNodeB = new SqliteAuditLog(dbNodeB, clock);

        var tasks = new List<Task<AuditEntry>>();
        for (var i = 0; i < 12; i++)
        {
            var index = i;
            tasks.Add(Task.Run(() => auditNodeA.AppendAsync(new AuditDraft(
                $"actor-a-{index}", "Ajout", "APP-Finance", null, $"user-{index}", null,
                "absent", "membre", $"Concurrence A-{index}", "Succès", null))));
            tasks.Add(Task.Run(() => auditNodeB.AppendAsync(new AuditDraft(
                $"actor-b-{index}", "Ajout", "APP-Finance", null, $"user-{index}", null,
                "absent", "membre", $"Concurrence B-{index}", "Succès", null))));
        }

        var written = await Task.WhenAll(tasks);

        Assert.Equal(24, written.Length);
        Assert.Equal(24, written.Select(e => e.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(24, written.Select(e => e.Hash).Distinct(StringComparer.Ordinal).Count());

        Assert.True(auditNodeA.VerifyChain());
        Assert.True(auditNodeB.VerifyChain());

        var snapshot = await auditNodeA.SnapshotAsync();
        Assert.Equal(24, snapshot.Count);
        Assert.Equal("GENESE", snapshot[0].PreviousHash);
        for (var i = 1; i < snapshot.Count; i++)
        {
            Assert.Equal(snapshot[i - 1].Hash, snapshot[i].PreviousHash);
        }
    }

    [Theory]
    [InlineData("sqlite", null, DatabaseProvider.Sqlite)]
    [InlineData("SQLITE", "", DatabaseProvider.Sqlite)]
    [InlineData("mssql", "Server=sql01;Database=Guichet;", DatabaseProvider.SqlServer)]
    [InlineData("SqlServer", "Server=sql01;Database=Guichet;", DatabaseProvider.SqlServer)]
    [InlineData("postgres", "Host=pg01;Database=guichet;", DatabaseProvider.PostgreSql)]
    [InlineData("pgsql", "Host=pg01;Database=guichet;", DatabaseProvider.PostgreSql)]
    [InlineData("npgsql", "Host=pg01;Database=guichet;", DatabaseProvider.PostgreSql)]
    [InlineData("PostgreSql", "Host=pg01;Database=guichet;", DatabaseProvider.PostgreSql)]
    [InlineData(null, "postgres://user:pass@pg01:5432/guichet", DatabaseProvider.PostgreSql)]
    public void DatabaseProviderResolver_ResolvesAliasesAndConnectionStrings(
        string? configuredProvider,
        string? connectionString,
        DatabaseProvider expected)
    {
        Assert.Equal(expected, DatabaseProviderResolver.Resolve(configuredProvider, connectionString));
    }

    [Theory]
    [InlineData(ProvisioningWorker.LeaseName)]
    [InlineData(MembershipExpirationWorker.LeaseName)]
    [InlineData(NotificationWorker.LeaseName)]
    [InlineData(BackupWorker.LeaseName)]
    [InlineData(RecertificationWorker.LeaseName)]
    public async Task DistributedLeaseStore_ContentionAndTtlTakeover_WorksForEveryWorkerLease(string leaseName)
    {
        var db = CreateSqliteDb();
        var start = new DateTimeOffset(2026, 12, 7, 14, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(start);
        var storeNodeA = new SqliteDistributedLeaseStore(db, clock);
        var storeNodeB = new SqliteDistributedLeaseStore(db, clock);

        // Deux instances en compétition simultanée : une seule acquiert le bail.
        var results = await Task.WhenAll(
            Task.Run(() => storeNodeA.TryAcquireAsync(leaseName, "replica-A", TimeSpan.FromSeconds(60))),
            Task.Run(() => storeNodeB.TryAcquireAsync(leaseName, "replica-B", TimeSpan.FromSeconds(60))));

        var winner = results.Single(r => r is not null)!;
        var loserId = winner.OwnerId == "replica-A" ? "replica-B" : "replica-A";
        var loserStore = winner.OwnerId == "replica-A" ? storeNodeB : storeNodeA;

        // Le perdant ne peut ni acquérir ni renouveler tant que le TTL n'a pas expiré.
        Assert.Null(await loserStore.TryAcquireAsync(leaseName, loserId, TimeSpan.FromSeconds(60)));
        Assert.False(await loserStore.RenewAsync(leaseName, loserId, TimeSpan.FromSeconds(60)));

        // Renouvellement par le détenteur : met à jour ExpiresAt selon l'horloge injectée.
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.True(await winner.RenewAsync(TimeSpan.FromSeconds(60)));
        Assert.Equal(start.AddSeconds(90), winner.ExpiresAt);

        // À T+89s (1s avant expiration), le perdant reste bloqué.
        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.Null(await loserStore.TryAcquireAsync(leaseName, loserId, TimeSpan.FromSeconds(60)));

        // À T+90s (TTL expiré), la seconde instance prend le relais.
        clock.Advance(TimeSpan.FromSeconds(1));
        var takeover = await loserStore.TryAcquireAsync(leaseName, loserId, TimeSpan.FromSeconds(60));
        Assert.NotNull(takeover);
        Assert.Equal(loserId, takeover!.OwnerId);

        // La libération tardive de l'ancien détenteur ne doit pas supprimer le bail du nouveau détenteur.
        await winner.DisposeAsync();
        Assert.Null(await storeNodeA.TryAcquireAsync(leaseName, winner.OwnerId, TimeSpan.FromSeconds(60)));

        await takeover.DisposeAsync();
    }

    [Fact]
    public async Task Workers_ExpirationNotificationAndRecertification_SkipWhenLeaseHeldAndTakeOverAfterExpiry()
    {
        Assert.Equal("worker:provisioning", ProvisioningWorker.LeaseName);
        Assert.Equal("worker:expiration", MembershipExpirationWorker.LeaseName);
        Assert.Equal("worker:notification", NotificationWorker.LeaseName);
        Assert.Equal("worker:backup", BackupWorker.LeaseName);
        Assert.Equal("worker:recertification", RecertificationWorker.LeaseName);

        var db = CreateSqliteDb();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 7, 16, 0, 0, TimeSpan.Zero));
        var leaseStore = new SqliteDistributedLeaseStore(db, clock);
        var leaseOptions = Options.Create(new DistributedLeaseOptions
        {
            InstanceId = "node-2",
            DefaultDurationSeconds = 60
        });

        var demoStore = new DemoDirectoryStore(clock);
        var directoryReader = new DemoDirectoryGroupReader(demoStore);
        var directoryWriter = new DemoDirectoryMembershipWriter(demoStore);
        var audit = new SqliteAuditLog(db, clock);
        var expirationStore = new SqliteMembershipExpirationStore(db);
        var notificationStore = new SqliteNotificationStore(db);
        var requestRepo = new SqliteAccessRequestRepository(db);
        var recertStore = new SqliteRecertificationStore(db);
        var emptyConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        var profiles = new ConfigurationUserProfileStore(emptyConfig);
        var currentUser = new StaticCurrentUserAccessor();
        var notificationService = new NotificationService(
            notificationStore,
            new NoOpEmailSender(),
            Options.Create(new EmailOptions { Enabled = false }),
            profiles,
            directoryReader,
            currentUser,
            clock,
            NullLogger<NotificationService>.Instance);

        var services = new ServiceCollection();
        services.AddScoped(_ => new MembershipExpirationService(
            new DirectoryGroupService(directoryReader, currentUser, clock),
            directoryReader,
            directoryWriter,
            expirationStore,
            notificationService,
            audit,
            profiles,
            currentUser,
            new NoOpDirectoryCacheInvalidator(),
            new ExpirationRunGate(),
            Options.Create(new ExpirationOptions { Enabled = true }),
            Options.Create(new DirectoryOptions { Mode = DirectoryMode.Demo }),
            clock,
            NullLogger<MembershipExpirationService>.Instance));
        services.AddScoped(_ => new NotificationOutboxService(
            notificationStore,
            new NoOpEmailSender(),
            Options.Create(new EmailOptions { Enabled = false }),
            Options.Create(new NotificationOptions()),
            clock,
            NullLogger<NotificationOutboxService>.Instance));
        services.AddScoped(_ => new NotificationReminderService(
            requestRepo,
            notificationService,
            Options.Create(new NotificationOptions()),
            clock,
            NullLogger<NotificationReminderService>.Instance));
        services.AddScoped(_ => new RecertificationService(
            recertStore,
            directoryReader,
            directoryWriter,
            notificationStore,
            audit,
            Options.Create(new RecertificationOptions { Enabled = false }),
            clock,
            NullLogger<RecertificationService>.Instance));

        using var provider = services.BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

        var expirationWorker = new MembershipExpirationWorker(
            scopeFactory, leaseStore, leaseOptions,
            Options.Create(new ExpirationOptions { Enabled = true }),
            NullLogger<MembershipExpirationWorker>.Instance);
        var notificationWorker = new NotificationWorker(
            scopeFactory, leaseStore, leaseOptions,
            Options.Create(new NotificationOptions()),
            NullLogger<NotificationWorker>.Instance);
        var recertWorker = new RecertificationWorker(
            scopeFactory, leaseStore, leaseOptions,
            Options.Create(new RecertificationOptions { Enabled = true }),
            NullLogger<RecertificationWorker>.Instance);

        // Tant que node-1 détient chaque bail, node-2 ignore le cycle.
        var l1 = await leaseStore.TryAcquireAsync(MembershipExpirationWorker.LeaseName, "node-1", TimeSpan.FromSeconds(30));
        var l2 = await leaseStore.TryAcquireAsync(NotificationWorker.LeaseName, "node-1", TimeSpan.FromSeconds(30));
        var l3 = await leaseStore.TryAcquireAsync(RecertificationWorker.LeaseName, "node-1", TimeSpan.FromSeconds(30));
        Assert.NotNull(l1);
        Assert.NotNull(l2);
        Assert.NotNull(l3);

        Assert.False(await expirationWorker.RunCycleAsync(CancellationToken.None));
        Assert.False(await notificationWorker.RunCycleAsync(CancellationToken.None));
        Assert.False(await recertWorker.RunCycleAsync(CancellationToken.None));

        // Après expiration du TTL (sans libération explicite = panne de node-1), node-2 prend le relais.
        clock.Advance(TimeSpan.FromSeconds(31));

        Assert.True(await expirationWorker.RunCycleAsync(CancellationToken.None));
        Assert.True(await notificationWorker.RunCycleAsync(CancellationToken.None));
        Assert.True(await recertWorker.RunCycleAsync(CancellationToken.None));
    }

    [Fact]
    public void DataProtection_SharedDatabaseKeys_ProtectOnNodeAAndUnprotectOnNodeB()
    {
        var dbPath = Path.Combine(_root, $"dp-shared-{Guid.NewGuid():N}.db");
        var dbNodeA = new SqliteDatabase(dbPath);
        dbNodeA.Initialize();
        var dbNodeB = new SqliteDatabase(dbPath);

        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 7, 17, 0, 0, TimeSpan.Zero));
        var keyStoreA = new SqliteDataProtectionKeyStore(dbNodeA, clock);
        var keyStoreB = new SqliteDataProtectionKeyStore(dbNodeB, clock);

        using var nodeA = BuildDataProtectionNode(keyStoreA);
        using var nodeB = BuildDataProtectionNode(keyStoreB);

        var protectorA = nodeA.GetRequiredService<IDataProtectionProvider>().CreateProtector("Guichet.Auth.Cookie");
        var protectorB = nodeB.GetRequiredService<IDataProtectionProvider>().CreateProtector("Guichet.Auth.Cookie");

        var ciphertext = protectorA.Protect("session-payload-v3-ha");
        var plaintext = protectorB.Unprotect(ciphertext);

        Assert.Equal("session-payload-v3-ha", plaintext);
        Assert.NotEmpty(keyStoreB.GetAll());
    }

    [Fact]
    public void DataProtectionOptions_EnforcesSafeFallbackAndValidation()
    {
        var auto = new GuichetDataProtectionOptions { StorageMode = "Auto", KeysPath = "App_Data/keys" };
        Assert.Empty(auto.Validate());
        Assert.False(auto.UseDatabaseStorage(isMultiNodeDatabase: false));
        Assert.True(auto.UseDatabaseStorage(isMultiNodeDatabase: true));
        Assert.Equal(OperatingSystem.IsWindows(), auto.ShouldProtectWithDpapi(useDatabaseStorage: false));
        Assert.False(auto.ShouldProtectWithDpapi(useDatabaseStorage: true));

        var fileSystem = new GuichetDataProtectionOptions { StorageMode = "FileSystem", KeysPath = "App_Data/keys" };
        Assert.Empty(fileSystem.Validate());
        Assert.False(fileSystem.UseDatabaseStorage(isMultiNodeDatabase: true));

        var fileSystemMissingPath = new GuichetDataProtectionOptions { StorageMode = "FileSystem", KeysPath = "   " };
        Assert.NotEmpty(fileSystemMissingPath.Validate());

        var explicitDpapiOverride = new GuichetDataProtectionOptions { StorageMode = "Database", ProtectWithDpapi = true };
        Assert.True(explicitDpapiOverride.ShouldProtectWithDpapi(useDatabaseStorage: true));
    }

    // -------------------------------------------------------------------------
    // 2. Autenticación OIDC / Entra ID PKCE (P2)
    // -------------------------------------------------------------------------

    [Fact]
    public void AuthenticationOptions_OidcFailClosed_RejectsInvalidAuthorityMissingClientIdOrDisabledHttpsMetadata()
    {
        // Mode par défaut = Windows, OIDC désactivé, valide en production.
        var defaults = new GuichetAuthenticationOptions();
        Assert.Equal(GuichetAuthenticationOptions.WindowsMode, defaults.Mode);
        Assert.False(defaults.IsOidcEnabled);
        Assert.Empty(defaults.Validate(isDevelopment: false));

        // Authority relative rejetée.
        var relativeAuthority = new GuichetAuthenticationOptions
        {
            Mode = GuichetAuthenticationOptions.OidcMode,
            Oidc = new OidcAuthenticationOptions
            {
                Enabled = true,
                Authority = "/oidc/v2.0",
                ClientId = "guichet-client"
            }
        };
        Assert.Contains(relativeAuthority.Validate(isDevelopment: false), e => e.Contains("Authority", StringComparison.Ordinal));

        // RequireHttpsMetadata=false interdit hors Development même avec Authority HTTPS.
        var insecureMetadataProd = new GuichetAuthenticationOptions
        {
            Mode = GuichetAuthenticationOptions.OidcMode,
            Oidc = new OidcAuthenticationOptions
            {
                Enabled = true,
                Authority = "https://idp.exemple.org/v2.0",
                ClientId = "guichet-client",
                RequireHttpsMetadata = false
            }
        };
        Assert.Contains(
            insecureMetadataProd.Validate(isDevelopment: false),
            e => e.Contains("RequireHttpsMetadata", StringComparison.Ordinal));
        Assert.Empty(insecureMetadataProd.Validate(isDevelopment: true));

        // HTTP Authority rejetée même en Development si RequireHttpsMetadata=true.
        var httpWithHttpsMetadataInDev = new GuichetAuthenticationOptions
        {
            Mode = GuichetAuthenticationOptions.OidcMode,
            Oidc = new OidcAuthenticationOptions
            {
                Enabled = true,
                Authority = "http://idp.exemple.local/v2.0",
                ClientId = "guichet-client",
                RequireHttpsMetadata = true
            }
        };
        Assert.Contains(
            httpWithHttpsMetadataInDev.Validate(isDevelopment: true),
            e => e.Contains("Authority", StringComparison.Ordinal));

        // Mode dual (Windows + OIDC activé) incomplet => échec au démarrage.
        var incompleteDual = new GuichetAuthenticationOptions
        {
            Mode = GuichetAuthenticationOptions.WindowsMode,
            Oidc = new OidcAuthenticationOptions
            {
                Enabled = true,
                Authority = "https://idp.exemple.org/v2.0",
                ClientId = ""
            }
        };
        Assert.Contains(incompleteDual.Validate(isDevelopment: false), e => e.Contains("ClientId", StringComparison.Ordinal));

        // CallbackPath / SignedOutCallbackPath invalides.
        var badCallbacks = new GuichetAuthenticationOptions
        {
            Mode = GuichetAuthenticationOptions.OidcMode,
            Oidc = new OidcAuthenticationOptions
            {
                Enabled = true,
                Authority = "https://idp.exemple.org/v2.0",
                ClientId = "guichet-client",
                CallbackPath = "signin-oidc",
                SignedOutCallbackPath = "signout-oidc"
            }
        };
        var callbackErrors = badCallbacks.Validate(isDevelopment: false);
        Assert.Contains(callbackErrors, e => e.Contains("CallbackPath", StringComparison.Ordinal));
        Assert.Contains(callbackErrors, e => e.Contains("SignedOutCallbackPath", StringComparison.Ordinal));

        // Mode Test interdit hors Development ; mode inconnu rejeté.
        Assert.NotEmpty(new GuichetAuthenticationOptions { Mode = GuichetAuthenticationOptions.TestMode }.Validate(isDevelopment: false));
        Assert.NotEmpty(new GuichetAuthenticationOptions { Mode = "Basic" }.Validate(isDevelopment: true));
    }

    [Theory]
    [InlineData(null, "/")]
    [InlineData("", "/")]
    [InlineData("   ", "/")]
    [InlineData("//evil.com", "/")]
    [InlineData("//evil.com/phish", "/")]
    [InlineData("/\\evil.com", "/")]
    [InlineData("\\\\evil.com", "/")]
    [InlineData("https://evil.com", "/")]
    [InlineData("http://evil.com/login", "/")]
    [InlineData("javascript:alert(1)", "/")]
    [InlineData("evil.com/approbations", "/")]
    [InlineData("/%2f/evil.com", "/")]
    [InlineData("/%2fevil.com", "/")]
    [InlineData("/%2Fevil.com", "/")]
    [InlineData("/%5cevil.com", "/")]
    [InlineData("/%5Cevil.com", "/")]
    [InlineData("/%252f/evil.com", "/")]
    [InlineData("/%252fevil.com", "/")]
    [InlineData("/%255cevil.com", "/")]
    [InlineData("/%25252fevil.com", "/")]
    [InlineData("/\t/evil.com", "/")]
    [InlineData("/%09/evil.com", "/")]
    [InlineData("/approbations\r\nLocation: https://evil.com", "/")]
    [InlineData("/approbations\0", "/")]
    [InlineData("/", "/")]
    [InlineData("/approbations", "/approbations")]
    [InlineData("/groupes?q=finance", "/groupes?q=finance")]
    [InlineData("/demandes?group=GG%20RH&page=2", "/demandes?group=GG%20RH&page=2")]
    [InlineData("/audit#top", "/audit#top")]
    public void NormalizeLocalReturnUrl_BlocksAdversarialOpenRedirectsAndPreservesValidLocalUrls(
        string? input,
        string expected)
    {
        Assert.Equal(expected, OidcAuthenticationEndpoints.NormalizeLocalReturnUrl(input));
    }

    [Theory]
    [InlineData("preferred_username", "alice.martin@exemple.org")]
    [InlineData("upn", "alice.martin@exemple.org")]
    [InlineData("email", "alice.martin@exemple.org")]
    public async Task ProfileRoleClaimsTransformation_ResolvesProfileFromOidcIdentityClaims(
        string claimType,
        string claimValue)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Guichet:Users:alice.martin@exemple.org:DisplayName"] = "Alice Martin",
                ["Guichet:Users:alice.martin@exemple.org:Initials"] = "AM",
                ["Guichet:Users:alice.martin@exemple.org:Roles:0"] = AppRoles.Requester
            })
            .Build();

        var transformer = new ProfileRoleClaimsTransformation(
            new ConfigurationUserProfileStore(config),
            new StaticRoleGroupMonitor(new RoleGroupOptions()),
            Options.Create(new GuichetAuthenticationOptions
            {
                Mode = GuichetAuthenticationOptions.OidcMode,
                Oidc = new OidcAuthenticationOptions { Enabled = true }
            }));

        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(claimType, claimValue)],
            "OpenIdConnect",
            nameType: "preferred_username",
            roleType: "roles"));

        var transformed = await transformer.TransformAsync(principal);

        Assert.True(transformed.IsInRole(AppRoles.Requester));
    }

    [Fact]
    public async Task OidcClaims_MapGroupsAndRolesAndResolveCurrentUserAccessorWithMapInboundClaimsDisabled()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        var profiles = new ConfigurationUserProfileStore(config);
        var roleGroups = new StaticRoleGroupMonitor(new RoleGroupOptions
        {
            Proprietaire = ["11111111-2222-3333-4444-555555555555"],
            Approbateur = ["gg-approbateurs"]
        });
        var authOptions = Options.Create(new GuichetAuthenticationOptions
        {
            Mode = GuichetAuthenticationOptions.OidcMode,
            Oidc = new OidcAuthenticationOptions
            {
                Enabled = true,
                NameClaimType = "preferred_username",
                GroupClaimType = "groups",
                RoleClaimType = "roles"
            }
        });

        var transformer = new ProfileRoleClaimsTransformation(profiles, roleGroups, authOptions);

        // Simule un jeton OIDC avec MapInboundClaims=false (aucun ClaimTypes.Name ni ClaimTypes.Email).
        var rawPrincipal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("preferred_username", "nadia.bernard@exemple.org"),
            new Claim("email", "nadia.bernard@exemple.org"),
            new Claim("given_name", "Nadia"),
            new Claim("family_name", "Bernard"),
            new Claim("groups", "11111111-2222-3333-4444-555555555555"),
            new Claim("groups", "gg-approbateurs"),
            new Claim("roles", "auditeur"),
            new Claim("roles", "RoleInconnuIgnore")
        ], "OpenIdConnect", nameType: "preferred_username", roleType: "roles"));

        var transformed = await transformer.TransformAsync(rawPrincipal);

        Assert.Equal("nadia.bernard@exemple.org", transformed.Identity?.Name);
        Assert.True(transformed.IsInRole(AppRoles.Owner));
        Assert.True(transformed.IsInRole(AppRoles.Approver));
        Assert.True(transformed.IsInRole(AppRoles.Auditor));
        Assert.False(transformed.IsInRole(AppRoles.Requester));

        var httpContext = new DefaultHttpContext { User = transformed };
        var accessor = new AuthenticationStateCurrentUserAccessor(
            new StaticAuthStateProvider(transformed),
            profiles,
            new HttpContextAccessor { HttpContext = httpContext },
            new DemoDirectoryGroupReader(new DemoDirectoryStore(TimeProvider.System)),
            Options.Create(new DirectoryOptions { Mode = DirectoryMode.Demo }));

        var currentUser = await accessor.GetAsync();

        Assert.NotNull(currentUser);
        Assert.Equal("nadia.bernard@exemple.org", currentUser!.Email);
        Assert.Equal("Nadia Bernard", currentUser.DisplayName);
        Assert.Equal("NB", currentUser.Initials);
        Assert.Contains(AppRoles.Owner, currentUser.Roles);
        Assert.Contains(AppRoles.Approver, currentUser.Roles);
        Assert.Contains(AppRoles.Auditor, currentUser.Roles);
        Assert.DoesNotContain("RoleInconnuIgnore", currentUser.Roles);
    }

    // -------------------------------------------------------------------------
    // 3. Artefactos Docker y Neutralidad Multi-Organización (P2)
    // -------------------------------------------------------------------------

    [Fact]
    public void DockerArtifacts_EnforceNonRootHealthcheckNoLeakedSecretsAndValidConfigKeys()
    {
        var repoRoot = FindRepoRoot();
        var dockerfile = File.ReadAllText(Path.Combine(repoRoot, "Dockerfile"));
        var compose = File.ReadAllText(Path.Combine(repoRoot, "docker-compose.yml"));
        var envExample = File.ReadAllText(Path.Combine(repoRoot, ".env.example"));

        // Dockerfile : non-root, /health/live, diagnostics désactivés, pas de retour vers USER root.
        var userIdx = dockerfile.IndexOf("USER $APP_UID", StringComparison.Ordinal);
        Assert.True(userIdx > 0);
        Assert.DoesNotContain("USER root", dockerfile[userIdx..], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("--chown=$APP_UID:$APP_UID", dockerfile);
        Assert.Contains("DOTNET_EnableDiagnostics=0", dockerfile);
        Assert.Contains("HEALTHCHECK", dockerfile);
        Assert.Contains("http://127.0.0.1:8080/health/live", dockerfile);

        // docker-compose.yml : liaison correcte Directory__SearchBase, PKCE obligatoire, pas de secret réel.
        Assert.Contains("Guichet__Directory__SearchBase:", compose);
        Assert.DoesNotContain("Guichet__Directory__BaseDn:", compose);
        Assert.Contains("Guichet__Authentication__Oidc__UsePkce: \"true\"", compose);
        Assert.Contains("Guichet__Authentication__Oidc__ClientSecret: ${GUICHET_OIDC_CLIENT_SECRET:-}", compose);
        Assert.Contains("Guichet__Entra__ClientSecret: ${GUICHET_ENTRA_CLIENT_SECRET:-}", compose);

        // .env.example : aucun secret réel prérempli.
        Assert.Matches(new Regex(@"^GUICHET_OIDC_CLIENT_SECRET=\s*$", RegexOptions.Multiline), envExample);
        Assert.Matches(new Regex(@"^GUICHET_ENTRA_CLIENT_SECRET=\s*$", RegexOptions.Multiline), envExample);
        Assert.Matches(new Regex(@"^GUICHET_ITSM_API_TOKEN=\s*$", RegexOptions.Multiline), envExample);
        Assert.Matches(new Regex(@"^GUICHET_EVIDENCE_SIGNING_PFX_PASSWORD=\s*$", RegexOptions.Multiline), envExample);
    }

    [Fact]
    public void MultiOrganizationNeutrality_ZeroMunicipalReferencesInCodeViewsSeedsAndManuals()
    {
        var repoRoot = FindRepoRoot();
        var forbiddenTerms = new[]
        {
            "municipal",
            "mairie",
            "ville de",
            "hôtel de ville",
            "hotel de ville"
        };

        var filesToScan = new List<string>
        {
            Path.Combine(repoRoot, "Dockerfile"),
            Path.Combine(repoRoot, "docker-compose.yml"),
            Path.Combine(repoRoot, ".env.example"),
            Path.Combine(repoRoot, "README.md"),
            Path.Combine(repoRoot, "docs", "appsettings.Production.example.json")
        };

        filesToScan.AddRange(Directory.EnumerateFiles(
            Path.Combine(repoRoot, "docs", "manuels"),
            "*.md",
            SearchOption.AllDirectories));

        var sourceExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".cs", ".razor", ".json" };
        foreach (var file in Directory.EnumerateFiles(Path.Combine(repoRoot, "src"), "*", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                || file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                || file.Contains($"{Path.DirectorySeparatorChar}App_Data{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (sourceExtensions.Contains(Path.GetExtension(file)))
            {
                filesToScan.Add(file);
            }
        }

        Assert.True(filesToScan.Count > 20, "Le balayage doit couvrir le code source, les vues, les seeds et les manuels.");

        var violations = new List<string>();
        foreach (var file in filesToScan)
        {
            var content = File.ReadAllText(file);
            foreach (var term in forbiddenTerms)
            {
                if (content.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    violations.Add($"{Path.GetRelativePath(repoRoot, file)} contient « {term} »");
                }
            }
        }

        Assert.Empty(violations);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private SqliteDatabase CreateSqliteDb()
    {
        var db = new SqliteDatabase(Path.Combine(_root, $"guichet-{Guid.NewGuid():N}.db"));
        db.Initialize();
        return db;
    }

    private static HashSet<string> GetSqliteColumns(SqliteDatabase db, string table)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var connection = db.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({table})";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            columns.Add(reader.GetString(1));
        }

        return columns;
    }

    private static ServiceProvider BuildDataProtectionNode(IDataProtectionKeyStore keyStore)
    {
        var services = new ServiceCollection();
        services.AddDataProtection().SetApplicationName("Guichet.Acces");
        services.AddSingleton(keyStore);
        services.AddOptions<KeyManagementOptions>()
            .Configure<IDataProtectionKeyStore>((options, store) =>
                options.XmlRepository = new DatabaseXmlRepository(store));
        return services.BuildServiceProvider();
    }

    private static string FindRepoRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "Guichet.Acces.slnx")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new InvalidOperationException("Racine du dépôt introuvable.");
    }

    private sealed class MutableTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class NoOpEmailSender : IEmailSender
    {
        public Task SendAsync(
            string recipientEmail,
            string subject,
            string body,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StaticRoleGroupMonitor(RoleGroupOptions value) : IOptionsMonitor<RoleGroupOptions>
    {
        public RoleGroupOptions CurrentValue => value;

        public RoleGroupOptions Get(string? name) => value;

        public IDisposable? OnChange(Action<RoleGroupOptions, string?> listener) => null;
    }

    private sealed class StaticAuthStateProvider(ClaimsPrincipal principal) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(principal));
    }

    private sealed class StaticCurrentUserAccessor : ICurrentUserAccessor
    {
        public Task<CurrentUserContext?> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<CurrentUserContext?>(null);
    }

    private sealed class NoOpDirectoryCacheInvalidator : IDirectoryCacheInvalidator
    {
        public void Invalidate()
        {
        }
    }
}
