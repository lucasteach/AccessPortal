using System.Xml.Linq;
using Guichet.Acces.Application.Approvals;
using Guichet.Acces.Application.Auditing;
using Guichet.Acces.Application.Expirations;
using Guichet.Acces.Application.Maintenance;
using Guichet.Acces.Application.Notifications;
using Guichet.Acces.Infrastructure.Auditing;
using Guichet.Acces.Infrastructure.Persistence;
using Guichet.Acces.Web.Background;
using Guichet.Acces.Web.Security;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Tests;

public sealed class HighAvailabilityP1Tests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        $"guichet-ha-p1-tests-{Guid.NewGuid():N}");

    public HighAvailabilityP1Tests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void DatabaseProviderResolver_PreservesV2BackwardCompatibilityAndSupportsPostgres()
    {
        Assert.Equal(DatabaseProvider.Sqlite, DatabaseProviderResolver.Resolve(null, null));
        Assert.Equal(DatabaseProvider.Sqlite, DatabaseProviderResolver.Resolve("", "   "));
        Assert.Equal(
            DatabaseProvider.SqlServer,
            DatabaseProviderResolver.Resolve(null, "Server=sql01;Database=Guichet;Trusted_Connection=True;"));
        Assert.Equal(
            DatabaseProvider.PostgreSql,
            DatabaseProviderResolver.Resolve(null, "Host=pg01;Port=5432;Database=guichet;Username=app;Password=secret"));
        Assert.Equal(
            DatabaseProvider.PostgreSql,
            DatabaseProviderResolver.Resolve(null, "postgresql://app:secret@pg01:5432/guichet"));
        Assert.Equal(
            DatabaseProvider.PostgreSql,
            DatabaseProviderResolver.Resolve("PostgreSql", "Host=localhost;Database=guichet"));
        Assert.Equal(
            DatabaseProvider.SqlServer,
            DatabaseProviderResolver.Resolve("SqlServer", "Server=localhost;Database=Guichet"));
    }

    [Fact]
    public void DatabaseProviderResolver_FailsClosedOnMissingConnectionStringOrUnknownProvider()
    {
        Assert.Throws<InvalidOperationException>(() => DatabaseProviderResolver.Resolve("PostgreSql", ""));
        Assert.Throws<InvalidOperationException>(() => DatabaseProviderResolver.Resolve("SqlServer", null));
        Assert.Throws<InvalidOperationException>(() => DatabaseProviderResolver.Resolve("Oracle", "Host=db"));
    }

    [Fact]
    public async Task DistributedLeaseStore_OnlyOneNodeAcquiresLeaseUnderConcurrency()
    {
        var db = CreateSqliteDb();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));
        var store = new SqliteDistributedLeaseStore(db, clock);

        var tasks = Enumerable.Range(1, 8)
            .Select(i => Task.Run(() => store.TryAcquireAsync(
                "worker:provisioning",
                $"node-{i}",
                TimeSpan.FromMinutes(5))))
            .ToArray();

        var leases = await Task.WhenAll(tasks);
        var winners = leases.Where(l => l is not null).ToList();

        Assert.Single(winners);
        await winners[0]!.DisposeAsync();
    }

    [Fact]
    public async Task DistributedLeaseStore_AllowsTakeoverAfterExpirationAndSupportsRenewAndRelease()
    {
        var db = CreateSqliteDb();
        var start = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(start);
        var store = new SqliteDistributedLeaseStore(db, clock);

        var leaseNodeA = await store.TryAcquireAsync("worker:backup", "node-A", TimeSpan.FromSeconds(60));
        Assert.NotNull(leaseNodeA);

        // Un autre nœud ne peut pas acquérir le bail actif.
        Assert.Null(await store.TryAcquireAsync("worker:backup", "node-B", TimeSpan.FromSeconds(60)));
        Assert.False(await store.RenewAsync("worker:backup", "node-B", TimeSpan.FromSeconds(60)));

        // Renouvellement par le détenteur avant expiration.
        clock.Advance(TimeSpan.FromSeconds(45));
        Assert.True(await leaseNodeA!.RenewAsync(TimeSpan.FromSeconds(60)));

        // À T+70s, le bail initial aurait expiré mais le renouvellement le prolonge jusqu'à T+105s.
        clock.Advance(TimeSpan.FromSeconds(25));
        Assert.Null(await store.TryAcquireAsync("worker:backup", "node-B", TimeSpan.FromSeconds(60)));

        // Après expiration (T+106s), node-B prend le relais.
        clock.Advance(TimeSpan.FromSeconds(36));
        var leaseNodeB = await store.TryAcquireAsync("worker:backup", "node-B", TimeSpan.FromSeconds(60));
        Assert.NotNull(leaseNodeB);

        // Après libération par node-B, node-A peut reprendre le bail immédiatement.
        await leaseNodeB!.DisposeAsync();
        await using var leaseNodeAAgain = await store.TryAcquireAsync("worker:backup", "node-A", TimeSpan.FromSeconds(60));
        Assert.NotNull(leaseNodeAAgain);
    }

    [Fact]
    public async Task BackupWorker_SkipsExecutionWhenLeaseIsHeldByAnotherNode()
    {
        var db = CreateSqliteDb();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));
        var leaseStore = new SqliteDistributedLeaseStore(db, clock);
        var backupSpy = new SpyBackupService();

        var worker = new BackupWorker(
            backupSpy,
            leaseStore,
            Options.Create(new DistributedLeaseOptions { InstanceId = "node-2", DefaultDurationSeconds = 120 }),
            Options.Create(new BackupOptions { Enabled = true }),
            NullLogger<BackupWorker>.Instance);

        await using (var foreignLease = await leaseStore.TryAcquireAsync(
            BackupWorker.LeaseName,
            "node-1",
            TimeSpan.FromMinutes(5)))
        {
            Assert.NotNull(foreignLease);
            var ran = await worker.RunCycleAsync(CancellationToken.None);
            Assert.False(ran);
            Assert.Equal(0, backupSpy.Calls);
        }

        // Une fois le bail libéré, node-2 exécute le cycle et libère son bail.
        var ranAfterRelease = await worker.RunCycleAsync(CancellationToken.None);
        Assert.True(ranAfterRelease);
        Assert.Equal(1, backupSpy.Calls);

        await using var followUp = await leaseStore.TryAcquireAsync(
            BackupWorker.LeaseName,
            "node-1",
            TimeSpan.FromMinutes(5));
        Assert.NotNull(followUp);
    }

    [Fact]
    public async Task ProvisioningWorker_SkipsExecutionWhenLeaseIsHeldByAnotherNode()
    {
        var db = CreateSqliteDb();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));
        var leaseStore = new SqliteDistributedLeaseStore(db, clock);
        var provisioningSpy = new SpyProvisioningService();

        var services = new ServiceCollection();
        services.AddScoped<IAccessProvisioningService>(_ => provisioningSpy);
        using var provider = services.BuildServiceProvider();

        var worker = new ProvisioningWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            leaseStore,
            Options.Create(new DistributedLeaseOptions { InstanceId = "node-2", DefaultDurationSeconds = 120 }),
            Options.Create(new ProvisioningOptions { Enabled = true }),
            NullLogger<ProvisioningWorker>.Instance);

        await using (var foreignLease = await leaseStore.TryAcquireAsync(
            ProvisioningWorker.LeaseName,
            "node-1",
            TimeSpan.FromMinutes(5)))
        {
            Assert.NotNull(foreignLease);
            Assert.False(await worker.RunCycleAsync(CancellationToken.None));
            Assert.Equal(0, provisioningSpy.Calls);
        }

        Assert.True(await worker.RunCycleAsync(CancellationToken.None));
        Assert.Equal(1, provisioningSpy.Calls);
    }

    [Fact]
    public void DatabaseXmlRepository_PersistsAndReloadsDataProtectionKeys()
    {
        var db = CreateSqliteDb();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));
        var keyStore = new SqliteDataProtectionKeyStore(db, clock);
        var repository = new DatabaseXmlRepository(keyStore);

        var keyElement = new XElement("key",
            new XAttribute("id", Guid.NewGuid().ToString("D")),
            new XAttribute("version", "1"),
            new XElement("value", "test-material"));

        repository.StoreElement(keyElement, "key-v3-ha");

        var loaded = repository.GetAllElements();
        Assert.Single(loaded);
        Assert.Equal("test-material", loaded.Single().Element("value")?.Value);
    }

    [Fact]
    public void DataProtectionOptions_AutoSelectsDatabaseForMultiNodeAndFileSystemForSqlite()
    {
        var options = new GuichetDataProtectionOptions();
        Assert.Empty(options.Validate());
        Assert.False(options.UseDatabaseStorage(isMultiNodeDatabase: false));
        Assert.True(options.UseDatabaseStorage(isMultiNodeDatabase: true));
        Assert.False(options.ShouldProtectWithDpapi(useDatabaseStorage: true));

        var explicitDb = new GuichetDataProtectionOptions { StorageMode = "Database", KeysPath = "" };
        Assert.Empty(explicitDb.Validate());
        Assert.True(explicitDb.UseDatabaseStorage(isMultiNodeDatabase: false));

        var invalid = new GuichetDataProtectionOptions { StorageMode = "InvalidMode" };
        Assert.NotEmpty(invalid.Validate());
    }

    [Fact]
    public async Task SqliteUpgrade_PreservesAuditSha256ChainAndImmutabilityTriggers()
    {
        var db = CreateSqliteDb();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));
        var audit = new SqliteAuditLog(db, clock);

        await audit.AppendAsync(new AuditDraft(
            "alice", "Ajout", "GG-Finance", null, "bob", null,
            "absent", "membre", "Ticket #100", "Succès", null));
        clock.Advance(TimeSpan.FromSeconds(5));
        await audit.AppendAsync(new AuditDraft(
            "alice", "Retrait", "GG-Finance", null, "bob", null,
            "membre", "absent", "Expiration", "Succès", null));

        // Ré-initialisation idempotente (simule montée de version v2.0 -> v3.0).
        db.Initialize();

        Assert.True(audit.VerifyChain());

        using var connection = db.Open();
        using var deleteCommand = connection.CreateCommand();
        deleteCommand.CommandText = "DELETE FROM audit_entries";
        Assert.Throws<SqliteException>(() => deleteCommand.ExecuteNonQuery());
    }

    [Fact]
    public void PostgresSchema_DefinesAllHaTablesAndImmutabilityTriggers()
    {
        Assert.Contains("CREATE TABLE IF NOT EXISTS distributed_leases", PostgresDatabase.PostgresSchema);
        Assert.Contains("CREATE TABLE IF NOT EXISTS data_protection_keys", PostgresDatabase.PostgresSchema);
        Assert.Contains("seq BIGSERIAL NOT NULL", PostgresDatabase.PostgresSchema);
        Assert.Contains("trg_audit_entries_no_update", PostgresDatabase.ImmutabilityTriggersSql);
        Assert.Contains("trg_audit_entries_no_delete", PostgresDatabase.ImmutabilityTriggersSql);
    }

    [Fact]
    public async Task PostgresLiveIntegration_WorksEndToEndWhenConnectionStringIsProvided()
    {
        var connectionString = Environment.GetEnvironmentVariable("GUICHET_TEST_POSTGRES_CS");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return;
        }

        var db = new PostgresDatabase(connectionString);
        db.Initialize();

        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));
        var leaseStore = new PostgresDistributedLeaseStore(db, clock);
        var leaseName = $"test:lease:{Guid.NewGuid():N}";

        await using (var lease = await leaseStore.TryAcquireAsync(leaseName, "pg-node-1", TimeSpan.FromMinutes(2)))
        {
            Assert.NotNull(lease);
            Assert.Null(await leaseStore.TryAcquireAsync(leaseName, "pg-node-2", TimeSpan.FromMinutes(2)));
        }

        await using (var lease2 = await leaseStore.TryAcquireAsync(leaseName, "pg-node-2", TimeSpan.FromMinutes(2)))
        {
            Assert.NotNull(lease2);
        }

        var keyStore = new PostgresDataProtectionKeyStore(db, clock);
        var xmlRepo = new DatabaseXmlRepository(keyStore);
        var keyId = Guid.NewGuid().ToString("D");
        xmlRepo.StoreElement(new XElement("key", new XAttribute("id", keyId)), $"pg-key-{keyId}");
        Assert.Contains(xmlRepo.GetAllElements(), e => e.Attribute("id")?.Value == keyId);

        var audit = new PostgresAuditLog(db, clock);
        await audit.AppendAsync(new AuditDraft(
            "pg-admin", "Ajout", "GG-HA", null, "pg-user", null,
            "absent", "membre", "Recette P1 PostgreSQL", "Succès", null));
        Assert.True(audit.VerifyChain());

        var backup = new PostgresBackupService(
            db,
            Options.Create(new BackupOptions { Enabled = true, Directory = Path.Combine(_root, "pg-backups") }),
            clock,
            NullLogger<PostgresBackupService>.Instance);
        var backupResult = await backup.CreateAsync();
        Assert.True(backupResult.Succeeded, backupResult.Message);
        Assert.NotNull(backup.GetLatest());
    }

    private SqliteDatabase CreateSqliteDb()
    {
        var db = new SqliteDatabase(Path.Combine(_root, $"guichet-{Guid.NewGuid():N}.db"));
        db.Initialize();
        return db;
    }

    private sealed class MutableTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class SpyBackupService : IBackupService
    {
        public int Calls { get; private set; }

        public string BackupDirectory => Path.GetTempPath();

        public Task<BackupResult> CreateAsync(CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new BackupResult(true, "OK", "test.db", 128, DateTimeOffset.UtcNow));
        }

        public BackupFile? GetLatest() => null;
    }

    private sealed class SpyProvisioningService : IAccessProvisioningService
    {
        public int Calls { get; private set; }

        public Task<ProvisioningResult> ProvisionAsync(string requestId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ProvisioningResult(true, true, "OK"));

        public Task<ReconciliationResult> ReconcileAsync(CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new ReconciliationResult(0, 0, 0, 0, DateTimeOffset.UtcNow));
        }
    }
}
