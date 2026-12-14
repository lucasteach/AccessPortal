using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Guichet.Acces.Application.Approvals;
using Guichet.Acces.Application.Auditing;
using Guichet.Acces.Application.Directory;
using Guichet.Acces.Application.Entra;
using Guichet.Acces.Application.Expirations;
using Guichet.Acces.Application.Maintenance;
using Guichet.Acces.Application.Notifications;
using Guichet.Acces.Application.Security;
using Guichet.Acces.Domain.AccessRequests;
using Guichet.Acces.Infrastructure.Auditing;
using Guichet.Acces.Infrastructure.Persistence;
using Guichet.Acces.Web.Background;
using Guichet.Acces.Web.Components.Pages;
using Guichet.Acces.Web.Configuration;
using Guichet.Acces.Web.Formatting;
using Guichet.Acces.Web.Health;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;

namespace Guichet.Acces.Tests;

public sealed class PersistenceWorkersHealthQaTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        $"guichet-iter6-qa-{Guid.NewGuid():N}");

    public PersistenceWorkersHealthQaTests() => Directory.CreateDirectory(_root);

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
            }
        }
    }

    // =========================================================================
    // 1. PERSISTENCIA SQLITE WAL Y BACKUPS VERIFICADOS
    // =========================================================================

    [Fact]
    public async Task SqliteDatabase_Initialize_EnablesWalModeAndAppliesBusyTimeoutOnEveryConnection()
    {
        var dbPath = Path.Combine(_root, "wal-check.db");
        var database = new SqliteDatabase(dbPath);
        database.Initialize();

        using (var first = database.Open())
        {
            using var journalCmd = first.CreateCommand();
            journalCmd.CommandText = "PRAGMA journal_mode;";
            var journalMode = Convert.ToString(journalCmd.ExecuteScalar());
            Assert.Equal("wal", journalMode, ignoreCase: true);

            using var timeoutCmd = first.CreateCommand();
            timeoutCmd.CommandText = "PRAGMA busy_timeout;";
            Assert.Equal(5000, Convert.ToInt32(timeoutCmd.ExecuteScalar()));

            // Ouverture d'une deuxième connexion simultanée pendant qu'une première est ouverte.
            using var second = database.Open();
            using var secondTimeoutCmd = second.CreateCommand();
            secondTimeoutCmd.CommandText = "PRAGMA busy_timeout;";
            Assert.Equal(5000, Convert.ToInt32(secondTimeoutCmd.ExecuteScalar()));
        }

        // Vérifie la lecture/écriture concurrente sous WAL sans SQLITE_BUSY.
        var repo = new SqliteAccessRequestRepository(database);
        var writes = Enumerable.Range(1, 5)
            .Select(i => repo.SaveAsync(CreateRequest($"D-2026-60{i:D2}", ProvisioningState.Applied)))
            .ToArray();
        await Task.WhenAll(writes);

        var saved = await repo.ListAsync();
        Assert.Equal(5, saved.Count);
    }

    [Fact]
    public async Task SqliteBackupService_CreateAsync_ExecutesVacuumIntoIntegrityCheckAndPrunesByRetention()
    {
        var dbPath = Path.Combine(_root, "source.db");
        var database = new SqliteDatabase(dbPath);
        database.Initialize();

        var repo = new SqliteAccessRequestRepository(database);
        await repo.SaveAsync(CreateRequest("D-2026-6101", ProvisioningState.Applied));

        var now = new DateTimeOffset(2026, 12, 7, 15, 30, 0, TimeSpan.Zero);
        var clock = new MutableClock(now);
        var audit = new SqliteAuditLog(database, clock);
        await audit.AppendAsync(new AuditDraft(
            "proprietaire@exemple.org",
            "Ajout de membre",
            "APP-Test",
            "CN=APP-Test,OU=Groupes,DC=exemple,DC=org",
            "jdupont",
            null,
            "absent",
            "membre",
            "Test sauvegarde WAL",
            "succès",
            null));

        var backupDir = Path.Combine(_root, "backups");
        Directory.CreateDirectory(backupDir);

        // Pré-peuple : 2 anciennes sauvegardes expirées, 1 récente et 1 fichier étranger ancien.
        var expiredOld = Path.Combine(backupDir, "guichet-20261110-010000-000.db");
        var expiredEdge = Path.Combine(backupDir, "guichet-20261122-010000-000.db");
        var recentKept = Path.Combine(backupDir, "guichet-20261202-010000-000.db");
        var unrelatedFile = Path.Combine(backupDir, "notes-exploitation.txt");

        File.WriteAllText(expiredOld, "old-1");
        File.WriteAllText(expiredEdge, "old-2");
        File.WriteAllText(recentKept, "recent");
        File.WriteAllText(unrelatedFile, "do-not-delete");

        File.SetLastWriteTimeUtc(expiredOld, now.AddDays(-27).UtcDateTime);
        File.SetLastWriteTimeUtc(expiredEdge, now.AddDays(-15).UtcDateTime);
        File.SetLastWriteTimeUtc(recentKept, now.AddDays(-5).UtcDateTime);
        File.SetLastWriteTimeUtc(unrelatedFile, now.AddDays(-90).UtcDateTime);

        var service = new SqliteBackupService(
            database,
            Options.Create(new BackupOptions
            {
                Enabled = true,
                Directory = backupDir,
                RetentionDays = 14
            }),
            clock,
            NullLogger<SqliteBackupService>.Instance);

        var result = await service.CreateAsync();

        Assert.True(result.Succeeded, result.Message);
        Assert.NotNull(result.Path);
        Assert.True(File.Exists(result.Path));
        Assert.True(result.Bytes > 0);
        Assert.Equal(now, result.CreatedAt);

        // Politique de rétention : fichiers guichet-*.db > 14 j purgés, récent et fichier tiers conservés.
        Assert.False(File.Exists(expiredOld));
        Assert.False(File.Exists(expiredEdge));
        Assert.True(File.Exists(recentKept));
        Assert.True(File.Exists(unrelatedFile));

        // GetLatest retourne bien la sauvegarde fraîchement créée.
        var latest = service.GetLatest();
        Assert.NotNull(latest);
        Assert.Equal(result.Path, latest.Path);

        // Vérifie que la copie issue de VACUUM INTO passe PRAGMA integrity_check et contient les données.
        using var verifyConn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = result.Path,
            Mode = SqliteOpenMode.ReadOnly
        }.ToString());
        verifyConn.Open();

        using var integrityCmd = verifyConn.CreateCommand();
        integrityCmd.CommandText = "PRAGMA integrity_check;";
        Assert.Equal("ok", Convert.ToString(integrityCmd.ExecuteScalar()), ignoreCase: true);

        using var reqCountCmd = verifyConn.CreateCommand();
        reqCountCmd.CommandText = "SELECT COUNT(*) FROM access_requests;";
        Assert.Equal(1, Convert.ToInt32(reqCountCmd.ExecuteScalar()));

        using var auditCountCmd = verifyConn.CreateCommand();
        auditCountCmd.CommandText = "SELECT COUNT(*) FROM audit_entries;";
        Assert.Equal(1, Convert.ToInt32(auditCountCmd.ExecuteScalar()));
    }

    [Fact]
    public async Task SqliteBackupService_WhenDisabledOrDirectoryEmpty_BehavesSafely()
    {
        var database = new SqliteDatabase(Path.Combine(_root, "disabled.db"));
        database.Initialize();
        var missingDir = Path.Combine(_root, "no-backups-yet");

        var disabledService = new SqliteBackupService(
            database,
            Options.Create(new BackupOptions
            {
                Enabled = false,
                Directory = missingDir
            }),
            TimeProvider.System,
            NullLogger<SqliteBackupService>.Instance);

        Assert.Null(disabledService.GetLatest());

        var result = await disabledService.CreateAsync();

        Assert.False(result.Succeeded);
        Assert.Null(result.Path);
        Assert.False(Directory.Exists(missingDir));
    }

    [Fact]
    public async Task SqliteBackupService_WhenSourceDatabaseUnreadable_ReturnsFailureWithoutThrowing()
    {
        var backupDir = Path.Combine(_root, "backups-fail");
        var service = new SqliteBackupService(
            new SqliteDatabase(_root), // Répertoire au lieu d'un fichier DB -> erreur SQLite à l'ouverture.
            Options.Create(new BackupOptions
            {
                Enabled = true,
                Directory = backupDir,
                RetentionDays = 14
            }),
            TimeProvider.System,
            NullLogger<SqliteBackupService>.Instance);

        var result = await service.CreateAsync();

        Assert.False(result.Succeeded);
        Assert.Null(result.Path);
        Assert.False(string.IsNullOrWhiteSpace(result.Message));
    }

    [Theory]
    [InlineData("", 24, 14, 36, 1)]
    [InlineData("App_Data/backups", 0, 14, 36, 1)]
    [InlineData("App_Data/backups", 721, 14, 36, 1)]
    [InlineData("App_Data/backups", 24, 0, 36, 1)]
    [InlineData("App_Data/backups", 24, 3651, 36, 1)]
    [InlineData("App_Data/backups", 24, 14, 0, 1)]
    [InlineData("App_Data/backups", 24, 14, 721, 1)]
    [InlineData("App_Data/backups", 24, 14, 36, 0)]
    public void BackupOptions_Validate_EnforcesSafeBounds(
        string directory,
        int intervalHours,
        int retentionDays,
        int maxAgeHours,
        int expectedErrorCount)
    {
        var options = new BackupOptions
        {
            Directory = directory,
            IntervalHours = intervalHours,
            RetentionDays = retentionDays,
            MaxAgeHours = maxAgeHours
        };

        var errors = options.Validate();

        Assert.Equal(expectedErrorCount, errors.Count);
    }

    // =========================================================================
    // 2. WORKERS EN SEGUNDO PLANO (IDEMPOTENCIA, RESILIENCIA Y EXPIRACIONES)
    // =========================================================================

    [Fact]
    public async Task ProvisioningWorker_RunCycleAsync_IsIdempotentAndSurvivesExceptionsWithoutStoppingHost()
    {
        var db = CreateDatabase("worker-prov.db");
        var clock = new MutableClock(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));
        var leaseStore = new SqliteDistributedLeaseStore(db, clock);
        var fakeService = new ConfigurableProvisioningService();

        var services = new ServiceCollection();
        services.AddScoped<IAccessProvisioningService>(_ => fakeService);
        await using var provider = services.BuildServiceProvider();

        var worker = new ProvisioningWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            leaseStore,
            Options.Create(new DistributedLeaseOptions { InstanceId = "node-prov", DefaultDurationSeconds = 60 }),
            Options.Create(new ProvisioningOptions { Enabled = true, RunOnStartup = true, ReconcileMinutes = 60 }),
            NullLogger<ProvisioningWorker>.Instance);

        // Cycle 1 & Cycle 2 : exécutions idempotentes.
        Assert.True(await worker.RunCycleAsync(CancellationToken.None));
        Assert.True(await worker.RunCycleAsync(CancellationToken.None));
        Assert.Equal(2, fakeService.Calls);

        // Cycle 3 : exception non gérée dans le service -> capturée sans arrêter l'hôte, bail libéré.
        fakeService.ThrowNext = true;
        Assert.False(await worker.RunCycleAsync(CancellationToken.None));
        Assert.Equal(3, fakeService.Calls);

        // Cycle 4 : reprise normale preuve que le bail distribué a bien été libéré après l'exception.
        fakeService.ThrowNext = false;
        Assert.True(await worker.RunCycleAsync(CancellationToken.None));
        Assert.Equal(4, fakeService.Calls);

        // Vérifie que ExecuteAsync désactivé démarre et s'arrête proprement sans appeler le service.
        var disabledWorker = new ProvisioningWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            leaseStore,
            Options.Create(new DistributedLeaseOptions { InstanceId = "node-prov-off" }),
            Options.Create(new ProvisioningOptions { Enabled = false, RunOnStartup = true }),
            NullLogger<ProvisioningWorker>.Instance);

        await disabledWorker.StartAsync(CancellationToken.None);
        await disabledWorker.StopAsync(CancellationToken.None);
        Assert.Equal(4, fakeService.Calls);
    }

    [Fact]
    public async Task MembershipExpirationWorker_ProcessesDueExpirationsRespectsCancelAndExtendAndIsIdempotent()
    {
        var db = CreateDatabase("worker-exp.db");
        var start = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
        var clock = new MutableClock(start);
        var leaseStore = new SqliteDistributedLeaseStore(db, clock);
        var expStore = new SqliteMembershipExpirationStore(db);
        var audit = new SqliteAuditLog(db, clock);
        var writer = new RecordingDirectoryWriter();
        var notifier = new RecordingExpirationNotifier();
        var cache = new NullCacheInvalidator();
        var runGate = new ExpirationRunGate();

        var owner = new CurrentUserContext(
            "proprietaire@exemple.org",
            "Propriétaire Test",
            "PT",
            new HashSet<string>([AppRoles.Owner], StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(["APP-Finance"], StringComparer.OrdinalIgnoreCase));

        var reader = new MutableDirectoryReader(
            "APP-Finance",
            "CN=APP-Finance,OU=Groupes,DC=exemple,DC=org",
            [
                new DirectoryMember("Membre Échu", "m.due", "m.due@exemple.org", "CN=m.due,OU=Users,DC=exemple,DC=org", true),
                new DirectoryMember("Membre Annulé", "m.cancelled", "m.cancelled@exemple.org", "CN=m.cancelled,OU=Users,DC=exemple,DC=org", true),
                new DirectoryMember("Membre Prolongé", "m.extended", "m.extended@exemple.org", "CN=m.extended,OU=Users,DC=exemple,DC=org", true)
            ],
            writer);

        var dirOptions = Options.Create(new DirectoryOptions
        {
            Mode = DirectoryMode.Demo,
            WritesEnabled = true,
            ManagedGroupPrefix = "APP-"
        });
        var expOptions = Options.Create(new ExpirationOptions
        {
            Enabled = true,
            RunOnStartup = false,
            SweepMinutes = 60,
            NoticeDays = 7
        });

        var currentUserAccessor = new StaticCurrentUserAccessor(owner);
        var groupService = new DirectoryGroupService(reader, currentUserAccessor, clock);
        var expirationService = new MembershipExpirationService(
            groupService,
            reader,
            writer,
            expStore,
            notifier,
            audit,
            new StaticUserProfileStore(),
            currentUserAccessor,
            cache,
            runGate,
            expOptions,
            dirOptions,
            clock,
            NullLogger<MembershipExpirationService>.Instance);

        // Planifie 3 expirations pour T + 2h.
        var initialEnd = start.AddHours(2);
        Assert.True((await expirationService.ScheduleAsync("APP-Finance", "m.due", initialEnd, "Accès temporaire")).Succeeded);
        Assert.True((await expirationService.ScheduleAsync("APP-Finance", "m.cancelled", initialEnd, "Mission annulée")).Succeeded);
        Assert.True((await expirationService.ScheduleAsync("APP-Finance", "m.extended", initialEnd, "Mission prolongée")).Succeeded);

        var scheduled = await expStore.ListAsync();
        var cancelledId = scheduled.Single(x => x.MemberIdentity == "m.cancelled").Id;
        var extendedId = scheduled.Single(x => x.MemberIdentity == "m.extended").Id;

        // Annule m.cancelled et prolonge m.extended de 30 jours avant l'échéance.
        Assert.True((await expirationService.CancelAsync(cancelledId, "Rôle devenu permanent")).Succeeded);
        Assert.True((await expirationService.ExtendAsync(extendedId, start.AddDays(30), "Prolongation contrat")).Succeeded);

        // Avance l'horloge après l'échéance initiale (T + 3h).
        clock.Advance(TimeSpan.FromHours(3));

        var services = new ServiceCollection();
        services.AddScoped(_ => expirationService);
        await using var provider = services.BuildServiceProvider();

        var worker = new MembershipExpirationWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            leaseStore,
            Options.Create(new DistributedLeaseOptions { InstanceId = "node-exp", DefaultDurationSeconds = 60 }),
            expOptions,
            NullLogger<MembershipExpirationWorker>.Instance);

        // Cycle 1 : seul m.due doit être retiré ; m.cancelled et m.extended restent intacts.
        Assert.True(await worker.RunCycleAsync(CancellationToken.None));

        Assert.Single(writer.RemovedMembers);
        Assert.Equal(("APP-Finance", "m.due"), writer.RemovedMembers[0]);

        var afterFirst = await expStore.ListAsync();
        Assert.Equal(MembershipExpirationStatus.Completed, afterFirst.Single(x => x.MemberIdentity == "m.due").Status);
        Assert.Equal(MembershipExpirationStatus.Cancelled, afterFirst.Single(x => x.MemberIdentity == "m.cancelled").Status);
        Assert.Equal(MembershipExpirationStatus.Scheduled, afterFirst.Single(x => x.MemberIdentity == "m.extended").Status);

        // Cycle 2 (idempotence) : aucun retrait supplémentaire.
        Assert.True(await worker.RunCycleAsync(CancellationToken.None));
        Assert.Single(writer.RemovedMembers);

        // Résilience aux exceptions : si le fournisseur de scope lève une exception, le worker ne crashe pas.
        var brokenServices = new ServiceCollection().BuildServiceProvider();
        var failingWorker = new MembershipExpirationWorker(
            brokenServices.GetRequiredService<IServiceScopeFactory>(),
            leaseStore,
            Options.Create(new DistributedLeaseOptions { InstanceId = "node-exp-fail", DefaultDurationSeconds = 60 }),
            expOptions,
            NullLogger<MembershipExpirationWorker>.Instance);

        Assert.False(await failingWorker.RunCycleAsync(CancellationToken.None));

        // Le bail a bien été relâché malgré l'exception.
        await using var verifyLease = await leaseStore.TryAcquireAsync(
            MembershipExpirationWorker.LeaseName,
            "node-other",
            TimeSpan.FromMinutes(1));
        Assert.NotNull(verifyLease);
    }

    [Fact]
    public async Task NotificationWorker_RunCycleAsync_RunsIdempotentlyAndSurvivesExceptions()
    {
        var db = CreateDatabase("worker-notif.db");
        var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var clock = new MutableClock(now);
        var leaseStore = new SqliteDistributedLeaseStore(db, clock);
        var notifStore = new SqliteNotificationStore(db);
        await notifStore.AddAsync(new AccessNotification(
            "n-iter6-1",
            "approbateur@exemple.org",
            "Nouvelle demande",
            "Merci de réviser la demande D-2026-6201.",
            "D-2026-6201",
            NotificationKind.RequestSubmitted,
            now.AddMinutes(-5),
            null,
            "pending",
            null,
            "dedupe-iter6-1",
            0,
            now.AddMinutes(-1),
            null));

        var emailSender = new CountingEmailSender();
        var emailOptions = Options.Create(new EmailOptions
        {
            Enabled = true,
            Host = "smtp.exemple.local",
            Port = 25,
            From = "guichet@exemple.org",
            MaxAttempts = 3,
            RetryMinutes = 5
        });
        var notifOptions = Options.Create(new NotificationOptions
        {
            OutboxPollSeconds = 30,
            RemindersEnabled = false
        });

        var outbox = new NotificationOutboxService(
            notifStore,
            emailSender,
            emailOptions,
            notifOptions,
            clock,
            NullLogger<NotificationOutboxService>.Instance);

        var notificationService = new NotificationService(
            notifStore,
            emailSender,
            emailOptions,
            new StaticUserProfileStore(),
            new MutableDirectoryReader("APP-Test", "CN=APP-Test", [], new RecordingDirectoryWriter()),
            new StaticCurrentUserAccessor(null),
            clock,
            NullLogger<NotificationService>.Instance);

        var reminders = new NotificationReminderService(
            new SqliteAccessRequestRepository(db),
            notificationService,
            notifOptions,
            clock,
            NullLogger<NotificationReminderService>.Instance);

        var services = new ServiceCollection();
        services.AddScoped(_ => outbox);
        services.AddScoped(_ => reminders);
        await using var provider = services.BuildServiceProvider();

        var worker = new NotificationWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            leaseStore,
            Options.Create(new DistributedLeaseOptions { InstanceId = "node-notif", DefaultDurationSeconds = 60 }),
            notifOptions,
            NullLogger<NotificationWorker>.Instance);

        // Cycle 1 : envoie le courriel en file d'attente.
        Assert.True(await worker.RunCycleAsync(CancellationToken.None));
        Assert.Equal(1, emailSender.SentCount);

        // Cycle 2 (idempotence) : le courriel déjà envoyé n'est pas renvoyé.
        Assert.True(await worker.RunCycleAsync(CancellationToken.None));
        Assert.Equal(1, emailSender.SentCount);

        // Résilience aux exceptions : scope cassé -> retourne false sans lever d'exception, bail libéré.
        await using var emptyProvider = new ServiceCollection().BuildServiceProvider();
        var brokenWorker = new NotificationWorker(
            emptyProvider.GetRequiredService<IServiceScopeFactory>(),
            leaseStore,
            Options.Create(new DistributedLeaseOptions { InstanceId = "node-notif-fail", DefaultDurationSeconds = 60 }),
            notifOptions,
            NullLogger<NotificationWorker>.Instance);

        Assert.False(await brokenWorker.RunCycleAsync(CancellationToken.None));
        await using var verifyLease = await leaseStore.TryAcquireAsync(
            NotificationWorker.LeaseName,
            "node-next",
            TimeSpan.FromMinutes(1));
        Assert.NotNull(verifyLease);
    }

    [Fact]
    public async Task BackupWorker_RunCycleAsync_HandlesSuccessFailureAndExceptionsWithoutStoppingHost()
    {
        var db = CreateDatabase("worker-backup.db");
        var clock = new MutableClock(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));
        var leaseStore = new SqliteDistributedLeaseStore(db, clock);
        var backupService = new ConfigurableBackupService();

        var worker = new BackupWorker(
            backupService,
            leaseStore,
            Options.Create(new DistributedLeaseOptions { InstanceId = "node-bkp", DefaultDurationSeconds = 60 }),
            Options.Create(new BackupOptions { Enabled = true, RunOnStartup = false, IntervalHours = 24 }),
            NullLogger<BackupWorker>.Instance);

        // Cycle 1 : succès.
        Assert.True(await worker.RunCycleAsync(CancellationToken.None));
        Assert.Equal(1, backupService.Calls);

        // Cycle 2 : résultat Failure métier (non-exception) -> cycle terminé proprement.
        backupService.ReturnFailure = true;
        Assert.True(await worker.RunCycleAsync(CancellationToken.None));
        Assert.Equal(2, backupService.Calls);

        // Cycle 3 : exception IO -> capturée sans arrêter l'hôte, bail libéré.
        backupService.ReturnFailure = false;
        backupService.ThrowException = true;
        Assert.False(await worker.RunCycleAsync(CancellationToken.None));
        Assert.Equal(3, backupService.Calls);

        // Cycle 4 : reprise normale.
        backupService.ThrowException = false;
        Assert.True(await worker.RunCycleAsync(CancellationToken.None));
        Assert.Equal(4, backupService.Calls);

        // Worker désactivé ne lance aucune sauvegarde au démarrage.
        var disabledWorker = new BackupWorker(
            backupService,
            leaseStore,
            Options.Create(new DistributedLeaseOptions { InstanceId = "node-bkp-off" }),
            Options.Create(new BackupOptions { Enabled = false, RunOnStartup = true }),
            NullLogger<BackupWorker>.Instance);

        await disabledWorker.StartAsync(CancellationToken.None);
        await disabledWorker.StopAsync(CancellationToken.None);
        Assert.Equal(4, backupService.Calls);
    }

    // =========================================================================
    // 3. SONDAS DE SALUD (UNITARIAS) Y HEALTH RESPONSE WRITER
    // =========================================================================

    [Fact]
    public async Task BackupFreshnessHealthCheck_EvaluatesDisabledMissingFreshBoundaryAndStale()
    {
        var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var clock = new MutableClock(now);
        var ctx = new HealthCheckContext();

        var disabled = new BackupFreshnessHealthCheck(
            new StubBackupService(null),
            Options.Create(new BackupOptions { Enabled = false, MaxAgeHours = 36 }),
            clock);
        Assert.Equal(HealthStatus.Healthy, (await disabled.CheckHealthAsync(ctx)).Status);

        var missing = new BackupFreshnessHealthCheck(
            new StubBackupService(null),
            Options.Create(new BackupOptions { Enabled = true, MaxAgeHours = 36 }),
            clock);
        Assert.Equal(HealthStatus.Degraded, (await missing.CheckHealthAsync(ctx)).Status);

        var exactLimit = new BackupFreshnessHealthCheck(
            new StubBackupService(new BackupFile("/tmp/b.db", 512, now.AddHours(-36).UtcDateTime)),
            Options.Create(new BackupOptions { Enabled = true, MaxAgeHours = 36 }),
            clock);
        Assert.Equal(HealthStatus.Healthy, (await exactLimit.CheckHealthAsync(ctx)).Status);

        var expired = new BackupFreshnessHealthCheck(
            new StubBackupService(new BackupFile("/tmp/b.db", 512, now.AddHours(-36).AddMinutes(-1).UtcDateTime)),
            Options.Create(new BackupOptions { Enabled = true, MaxAgeHours = 36 }),
            clock);
        Assert.Equal(HealthStatus.Degraded, (await expired.CheckHealthAsync(ctx)).Status);
    }

    [Fact]
    public async Task ReadinessHealthChecks_ReportUnhealthyOnDbDiskAndGraphFailures()
    {
        var ctx = new HealthCheckContext();

        // 1. SQLite Unhealthy : chemin pointant vers un répertoire existant (impossible à ouvrir en base).
        var brokenSqlite = new SqliteReadinessHealthCheck(
            new SqliteDatabase(_root),
            NullLogger<SqliteReadinessHealthCheck>.Instance);
        var sqliteResult = await brokenSqlite.CheckHealthAsync(ctx);
        Assert.Equal(HealthStatus.Unhealthy, sqliteResult.Status);
        Assert.NotNull(sqliteResult.Exception);

        // 2. Disk Healthy vs Unhealthy.
        var env = new FakeWebHostEnvironment(_root);
        var diskHealthy = new DiskSpaceHealthCheck(
            Options.Create(new HealthOptions { MinFreeMegabytes = 1 }),
            env);
        Assert.Equal(HealthStatus.Healthy, (await diskHealthy.CheckHealthAsync(ctx)).Status);

        var diskUnhealthy = new DiskSpaceHealthCheck(
            Options.Create(new HealthOptions { MinFreeMegabytes = int.MaxValue }),
            env);
        Assert.Equal(HealthStatus.Unhealthy, (await diskUnhealthy.CheckHealthAsync(ctx)).Status);

        // 3. Graph Healthy vs Unhealthy.
        var graphOk = new GraphReadinessHealthCheck(
            new StubGraphConnector(throwOnCheck: false),
            NullLogger<GraphReadinessHealthCheck>.Instance);
        Assert.Equal(HealthStatus.Healthy, (await graphOk.CheckHealthAsync(ctx)).Status);

        var graphFail = new GraphReadinessHealthCheck(
            new StubGraphConnector(throwOnCheck: true),
            NullLogger<GraphReadinessHealthCheck>.Instance);
        var graphResult = await graphFail.CheckHealthAsync(ctx);
        Assert.Equal(HealthStatus.Unhealthy, graphResult.Status);
        Assert.NotNull(graphResult.Exception);
    }

    [Fact]
    public async Task HealthResponseWriter_SerializesStatusChecksAndNeverLeaksExceptionMessages()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();

        var secretLeak = "SENSITIVE_INTERNAL_EXCEPTION_SECRET_1234";
        var entries = new Dictionary<string, HealthReportEntry>
        {
            ["sqlite"] = new(HealthStatus.Healthy, "SQLite répond.", TimeSpan.FromMilliseconds(3), null, null),
            ["graph"] = new(
                HealthStatus.Unhealthy,
                "Microsoft Graph est inaccessible.",
                TimeSpan.FromMilliseconds(12),
                new InvalidOperationException(secretLeak),
                null)
        };
        var report = new HealthReport(entries, HealthStatus.Unhealthy, TimeSpan.FromMilliseconds(15));

        await HealthResponseWriter.WriteAsync(context, report);

        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();

        Assert.Equal("application/json; charset=utf-8", context.Response.ContentType);
        Assert.DoesNotContain(secretLeak, body, StringComparison.Ordinal);

        using var doc = JsonDocument.Parse(body);
        Assert.Equal("Unhealthy", doc.RootElement.GetProperty("status").GetString());
        Assert.Equal(2, doc.RootElement.GetProperty("checks").GetArrayLength());
    }

    // =========================================================================
    // 4. INTEGRACIÓN HTTP: /health/live, /health/ready Y /administration SIN SECRETOS
    // =========================================================================

    [Fact]
    public async Task HealthEndpoints_Return200Live_200DegradedWithoutBackup_200HealthyWithBackup_And503UnhealthyOnDiskFailure()
    {
        // A. Hôte sans sauvegarde au démarrage -> /health/live 200 Healthy, /health/ready 200 Degraded (backup).
        await using (var degradedHost = await IsolatedWebHost.StartAsync(new Dictionary<string, string?>
        {
            ["Guichet__Backup__RunOnStartup"] = "false"
        }))
        {
            using var client = degradedHost.CreateAnonymousClient();

            using var liveRes = await client.GetAsync("/health/live");
            Assert.Equal(HttpStatusCode.OK, liveRes.StatusCode);
            Assert.False(liveRes.Headers.Contains("Server"));
            using var liveDoc = JsonDocument.Parse(await liveRes.Content.ReadAsStringAsync());
            Assert.Equal("Healthy", liveDoc.RootElement.GetProperty("status").GetString());
            Assert.Equal(0, liveDoc.RootElement.GetProperty("checks").GetArrayLength());

            using var readyRes = await client.GetAsync("/health/ready");
            Assert.Equal(HttpStatusCode.OK, readyRes.StatusCode);
            using var readyDoc = JsonDocument.Parse(await readyRes.Content.ReadAsStringAsync());
            Assert.Equal("Degraded", readyDoc.RootElement.GetProperty("status").GetString());

            var checks = readyDoc.RootElement.GetProperty("checks")
                .EnumerateArray()
                .ToDictionary(c => c.GetProperty("name").GetString()!, c => c.GetProperty("status").GetString()!);
            Assert.Equal("Healthy", checks["sqlite"]);
            Assert.Equal("Healthy", checks["disk"]);
            Assert.Equal("Degraded", checks["backup"]);
            Assert.Equal("Healthy", checks["provisioning"]);
        }

        // B. Hôte avec sauvegarde au démarrage -> /health/ready 200 Healthy.
        await using (var healthyHost = await IsolatedWebHost.StartAsync(new Dictionary<string, string?>
        {
            ["Guichet__Backup__RunOnStartup"] = "true"
        }))
        {
            using var client = healthyHost.CreateAnonymousClient();

            // Attend brièvement la fin de la sauvegarde asynchrone de démarrage si besoin.
            string? readyStatus = null;
            for (var attempt = 0; attempt < 20; attempt++)
            {
                using var res = await client.GetAsync("/health/ready");
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                readyStatus = doc.RootElement.GetProperty("status").GetString();
                if (readyStatus == "Healthy")
                {
                    break;
                }

                await Task.Delay(150);
            }

            Assert.Equal("Healthy", readyStatus);

            // Injecte une demande en dérive AD dans la base SQLite -> /health/ready bascule à 200 Degraded (provisioning).
            var db = new SqliteDatabase(healthyHost.DatabasePath);
            await new SqliteAccessRequestRepository(db).SaveAsync(
                CreateRequest("D-2026-DRIFT", ProvisioningState.Drift));

            using var driftRes = await client.GetAsync("/health/ready");
            Assert.Equal(HttpStatusCode.OK, driftRes.StatusCode);
            using var driftDoc = JsonDocument.Parse(await driftRes.Content.ReadAsStringAsync());
            Assert.Equal("Degraded", driftDoc.RootElement.GetProperty("status").GetString());
            var driftChecks = driftDoc.RootElement.GetProperty("checks")
                .EnumerateArray()
                .ToDictionary(c => c.GetProperty("name").GetString()!, c => c.GetProperty("status").GetString()!);
            Assert.Equal("Degraded", driftChecks["provisioning"]);
            Assert.Equal("Healthy", driftChecks["backup"]);
        }

        // C. Hôte avec seuil disque impossible -> /health/ready 503 Unhealthy.
        await using (var unhealthyHost = await IsolatedWebHost.StartAsync(new Dictionary<string, string?>
        {
            ["Guichet__Backup__RunOnStartup"] = "false",
            ["Guichet__Health__MinFreeMegabytes"] = int.MaxValue.ToString()
        }))
        {
            using var client = unhealthyHost.CreateAnonymousClient();
            using var res = await client.GetAsync("/health/ready");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Equal("Unhealthy", doc.RootElement.GetProperty("status").GetString());
        }
    }

    [Fact]
    public async Task Administration_EnforcesRbacAndNeverExposesSecretsInHtmlHealthOrLogs()
    {
        const string certPwd = "SENTINEL_CERT_PASSWORD_9911";
        const string clientSecret = "SENTINEL_CLIENT_SECRET_8822";
        const string smtpPwd = "SENTINEL_SMTP_PASSWORD_7733";
        const string webhookToken = "SENTINEL_WEBHOOK_TOKEN_6644";
        const string webhookUrlSecret = "SENTINEL_WEBHOOK_URL_QUERY_5555";
        const string ldapBindPwd = "SENTINEL_LDAP_BIND_PWD_4466";

        string[] allSecrets = [certPwd, clientSecret, smtpPwd, webhookToken, webhookUrlSecret, ldapBindPwd];

        await using var host = await IsolatedWebHost.StartAsync(new Dictionary<string, string?>
        {
            ["Guichet__Backup__RunOnStartup"] = "true",
            ["Guichet__Entra__Mode"] = "Demo",
            ["Guichet__Entra__CertificatePassword"] = certPwd,
            ["Guichet__Entra__ClientSecret"] = clientSecret,
            ["Guichet__Email__Enabled"] = "true",
            ["Guichet__Email__Host"] = "smtp.interne.local",
            ["Guichet__Email__Port"] = "587",
            ["Guichet__Email__From"] = "guichet@interne.local",
            ["Guichet__Email__Password"] = smtpPwd,
            ["Guichet__Siem__Enabled"] = "true",
            ["Guichet__Siem__WebhookUrl"] = $"https://siem.interne.local/ingest?key={webhookUrlSecret}",
            ["Guichet__Siem__WebhookBearerToken"] = webhookToken,
            ["Guichet__Directory__BindPassword"] = ldapBindPwd
        });

        // 1. RBAC sur /administration : anonyme -> 302 /connexion ; demandeur -> 302 /acces-refuse ; gouvernance -> 200.
        using (var anon = host.CreateAnonymousClient())
        using (var res = await anon.GetAsync("/administration"))
        {
            Assert.Equal(HttpStatusCode.Found, res.StatusCode);
            var location = res.Headers.Location;
            Assert.NotNull(location);
            var path = location.IsAbsoluteUri ? location.AbsolutePath : location.OriginalString;
            Assert.StartsWith("/connexion", path, StringComparison.Ordinal);
        }

        using (var requester = await host.CreateAuthenticatedClientAsync("demandeur"))
        using (var res = await requester.GetAsync("/administration"))
        {
            Assert.Equal(HttpStatusCode.Found, res.StatusCode);
            Assert.Equal("/acces-refuse", res.Headers.Location?.OriginalString);
        }

        using (var approver = await host.CreateAuthenticatedClientAsync("approbateur"))
        using (var res = await approver.GetAsync("/administration"))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var html = await res.Content.ReadAsStringAsync();
            Assert.Contains("Lecture seule", html);
            foreach (var secret in allSecrets)
            {
                Assert.DoesNotContain(secret, html, StringComparison.Ordinal);
            }
        }

        using (var auditor = await host.CreateAuthenticatedClientAsync("auditeur"))
        using (var res = await auditor.GetAsync("/administration"))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var html = await res.Content.ReadAsStringAsync();
            Assert.Contains("Lecture seule", html);
            foreach (var secret in allSecrets)
            {
                Assert.DoesNotContain(secret, html, StringComparison.Ordinal);
            }
        }

        using (var owner = await host.CreateAuthenticatedClientAsync("proprietaire"))
        using (var res = await owner.GetAsync("/administration"))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var html = await res.Content.ReadAsStringAsync();
            Assert.Contains("smtp.interne.local:587", html);
            Assert.Contains("SQLite", html);
            foreach (var secret in allSecrets)
            {
                Assert.DoesNotContain(secret, html, StringComparison.Ordinal);
            }
        }

        // 2. Aucun secret dans /health/ready.
        using (var anon = host.CreateAnonymousClient())
        using (var readyRes = await anon.GetAsync("/health/ready"))
        {
            var json = await readyRes.Content.ReadAsStringAsync();
            foreach (var secret in allSecrets)
            {
                Assert.DoesNotContain(secret, json, StringComparison.Ordinal);
            }
        }

        // 3. Aucun secret dans les fichiers de journaux applicatifs ni dans stderr.
        var logFiles = Directory.Exists(host.LogsDirectory)
            ? Directory.GetFiles(host.LogsDirectory, "guichet-*.log")
            : [];
        Assert.NotEmpty(logFiles);

        foreach (var logFile in logFiles)
        {
            var content = await File.ReadAllTextAsync(logFile);
            foreach (var secret in allSecrets)
            {
                Assert.DoesNotContain(secret, content, StringComparison.Ordinal);
            }
        }

        foreach (var secret in allSecrets)
        {
            Assert.DoesNotContain(secret, host.GetStderr(), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("PostgreSql", "Host=pg01.internal;Database=guichet;Username=app;Password=SENTINEL_PG_PWD", "PostgreSQL", "PostgreSQL (ConnectionStrings:Guichet)", "SQL Server")]
    [InlineData("SqlServer", "Server=sql01.internal;Database=Guichet;Password=SENTINEL_SQL_PWD;", "SQL Server", "SQL Server (ConnectionStrings:Guichet)", "PostgreSQL")]
    [InlineData("Sqlite", null, "SQLite WAL", "SQLite (App_Data/guichet.db)", "PostgreSQL")]
    public async Task Administration_RendersActiveDatabaseProviderViaResolverWithoutLeakingConnectionString(
        string configuredProvider,
        string? connectionString,
        string expectedEngineLabel,
        string expectedPersistenceLabel,
        string unexpectedEngineLabel)
    {
        var configValues = new Dictionary<string, string?>
        {
            ["Guichet:Storage:Provider"] = configuredProvider
        };
        if (connectionString is not null)
        {
            configValues["ConnectionStrings:Guichet"] = connectionString;
        }

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(configValues)
            .Build();

        var brandingDir = Path.Combine(_root, $"branding-{configuredProvider}");
        var portalSettings = new PortalSettingsStore(brandingDir, "Organisation Test", "America/Toronto");
        var displayClock = new DisplayClock(portalSettings);
        var owner = new CurrentUserContext(
            "proprietaire@exemple.org",
            "Propriétaire Test",
            "PT",
            new HashSet<string>([AppRoles.Owner], StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHealthChecks();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IBackupService>(new StubBackupService(null));
        services.AddSingleton<IDirectoryCacheInvalidator>(new NullCacheInvalidator());
        services.AddSingleton(portalSettings);
        services.AddSingleton(displayClock);
        services.AddSingleton<TimeProvider>(new MutableClock(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero)));
        services.AddSingleton<IWebHostEnvironment>(new FakeWebHostEnvironment(_root));
        services.AddSingleton<ICurrentUserAccessor>(new StaticCurrentUserAccessor(owner));
        services.AddSingleton(new UiLanguage());
        services.AddSingleton<IJSRuntime>(new NoOpJsRuntime());
        services.AddSingleton(Options.Create(new DirectoryOptions()));
        services.AddSingleton(Options.Create(new EntraOptions()));
        services.AddSingleton(Options.Create(new SiemOptions()));
        services.AddSingleton(Options.Create(new BackupOptions()));
        services.AddSingleton(Options.Create(new ExpirationOptions()));
        services.AddSingleton(Options.Create(new EmailOptions()));

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);

        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<Administration>();
            return output.ToHtmlString();
        });

        Assert.Contains($"<strong>{expectedEngineLabel}</strong>", html, StringComparison.Ordinal);
        Assert.Contains(expectedPersistenceLabel, html, StringComparison.Ordinal);
        Assert.DoesNotContain($"<strong>{unexpectedEngineLabel}</strong>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("SENTINEL_PG_PWD", html, StringComparison.Ordinal);
        Assert.DoesNotContain("SENTINEL_SQL_PWD", html, StringComparison.Ordinal);
    }

    // =========================================================================
    // HELPERS ET FAKES INTERNES
    // =========================================================================

    private SqliteDatabase CreateDatabase(string fileName)
    {
        var db = new SqliteDatabase(Path.Combine(_root, fileName));
        db.Initialize();
        return db;
    }

    private static AccessRequest CreateRequest(string id, ProvisioningState state) => new()
    {
        Id = id,
        Kind = RequestKind.Group,
        Title = "Accès au groupe",
        Scope = "APP-Test",
        RequesterName = "Amina Benali",
        RequesterInitials = "AB",
        RequesterRole = "Demandeuse",
        RequesterEmail = "amina@exemple.org",
        TypeLabel = "Groupe AD · Test",
        Duration = "30 jours",
        DueAt = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero),
        Risk = RequestRisk.Low,
        Justification = "Test QA itération 6.",
        SubmittedAt = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero),
        Status = RequestStatus.Approved,
        ProvisioningState = state
    };

    private sealed class MutableClock(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    private sealed class ConfigurableProvisioningService : IAccessProvisioningService
    {
        public int Calls { get; private set; }
        public bool ThrowNext { get; set; }

        public Task<ProvisioningResult> ProvisionAsync(
            string requestId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ReconciliationResult> ReconcileAsync(CancellationToken cancellationToken = default)
        {
            Calls++;
            if (ThrowNext)
            {
                throw new InvalidOperationException("Annuaire AD temporairement indisponible.");
            }

            return Task.FromResult(new ReconciliationResult(0, 1, 0, 0, DateTimeOffset.UtcNow));
        }
    }

    private sealed class ConfigurableBackupService : IBackupService
    {
        public int Calls { get; private set; }
        public bool ReturnFailure { get; set; }
        public bool ThrowException { get; set; }
        public string BackupDirectory => Path.GetTempPath();

        public Task<BackupResult> CreateAsync(CancellationToken cancellationToken = default)
        {
            Calls++;
            if (ThrowException)
            {
                throw new IOException("Disque plein simulé.");
            }

            if (ReturnFailure)
            {
                return Task.FromResult(BackupResult.Failure("Échec métier simulé."));
            }

            return Task.FromResult(new BackupResult(true, "OK", "/tmp/guichet.db", 1024, DateTimeOffset.UtcNow));
        }

        public BackupFile? GetLatest() => null;
    }

    private sealed class StubBackupService(BackupFile? latest) : IBackupService
    {
        public string BackupDirectory => Path.GetTempPath();
        public Task<BackupResult> CreateAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(BackupResult.Failure("Non utilisé."));
        public BackupFile? GetLatest() => latest;
    }

    private sealed class StubGraphConnector(bool throwOnCheck) : IEntraGraphConnector
    {
        public Task<string> CheckConnectivityAsync(CancellationToken cancellationToken = default)
        {
            if (throwOnCheck)
            {
                throw new HttpRequestException("Microsoft Graph injoignable.");
            }

            return Task.FromResult("Microsoft Graph répond.");
        }

        public Task<IReadOnlyList<EntraGroupSummary>> ListGroupsAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<EntraGroupSummary?> GetGroupAsync(string groupIdOrName, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<EntraGroupWriteResult> AddCloudGroupMemberAsync(string groupId, string memberUpn, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<PimEligibility>> ListPimEligibilitiesAsync(string? principalUpn = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<PimActivationRecord>> ListPimActivationsAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<PimActivationRecord> ActivatePimRoleAsync(PimActivationRequest request, bool isBreakGlass, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<AccessPackageSummary>> ListAccessPackagesAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<AccessPackageRequestResult> RequestAccessPackageAsync(string packageId, string requestorUpn, string justification, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<AccessReviewSummary>> ListAccessReviewsAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<AccessReviewDecisionItem>> ListAccessReviewDecisionsAsync(string reviewId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<AccessReviewDecisionItem?> SubmitAccessReviewDecisionAsync(string reviewId, string decisionId, AccessReviewDecisionKind decision, string justification, string reviewerUpn, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeWebHostEnvironment(string contentRootPath) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Guichet.Acces.Web";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = contentRootPath;
        public string EnvironmentName { get; set; } = "Production";
        public string ContentRootPath { get; set; } = contentRootPath;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class RecordingDirectoryWriter : IDirectoryMembershipWriter
    {
        public List<(string Group, string Member)> RemovedMembers { get; } = [];

        public Task<MembershipWriteResult> AddMemberAsync(
            string groupName,
            string memberIdentity,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new MembershipWriteResult(true, "Ajouté."));

        public Task<MembershipWriteResult> RemoveMemberAsync(
            string groupName,
            string memberIdentity,
            CancellationToken cancellationToken = default)
        {
            RemovedMembers.Add((groupName, memberIdentity));
            return Task.FromResult(new MembershipWriteResult(true, "Retiré."));
        }
    }

    private sealed class MutableDirectoryReader(
        string groupName,
        string groupDn,
        IReadOnlyList<DirectoryMember> initialMembers,
        RecordingDirectoryWriter writer) : IDirectoryGroupReader
    {
        private DirectoryGroupSummary GroupSummary => new(
            groupName,
            groupDn,
            "Groupe de test",
            "OU=Groupes",
            "Propriétaire Test",
            "proprietaire",
            CurrentMembers.Count,
            DateTimeOffset.UtcNow);

        private List<DirectoryMember> CurrentMembers => initialMembers
            .Where(m => !writer.RemovedMembers.Any(r =>
                r.Group.Equals(groupName, StringComparison.OrdinalIgnoreCase)
                && r.Member.Equals(m.AccountName, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        public Task<DirectorySnapshot> ReadGroupsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new DirectorySnapshot(
                [GroupSummary],
                DateTimeOffset.UtcNow));

        public Task<DirectoryGroupDetails?> ReadGroupAsync(
            string name,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<DirectoryGroupDetails?>(
                name.Equals(groupName, StringComparison.OrdinalIgnoreCase)
                    ? new DirectoryGroupDetails(GroupSummary, CurrentMembers, DateTimeOffset.UtcNow)
                    : null);

        public Task<IReadOnlySet<string>> GetManagedGroupsAsync(
            string accountName,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<string>>(new HashSet<string>([groupName], StringComparer.OrdinalIgnoreCase));
    }

    private sealed class RecordingExpirationNotifier : IMembershipExpirationNotifier
    {
        public int Calls { get; private set; }

        public Task NotifyAsync(
            string recipientEmail,
            DirectoryGroupSummary group,
            string memberDisplayName,
            string memberIdentity,
            DateTimeOffset endsAt,
            ExpirationNoticeKind kind,
            string? detail = null,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.CompletedTask;
        }
    }

    private sealed class NullCacheInvalidator : IDirectoryCacheInvalidator
    {
        public void Invalidate() { }
    }

    private sealed class StaticCurrentUserAccessor(CurrentUserContext? user) : ICurrentUserAccessor
    {
        public Task<CurrentUserContext?> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(user);
    }

    private sealed class StaticUserProfileStore : IUserProfileStore
    {
        public Task<UserProfile?> FindAsync(string identity, CancellationToken cancellationToken = default) =>
            Task.FromResult<UserProfile?>(null);

        public Task<IReadOnlyList<UserProfile>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<UserProfile>>([]);
    }

    private sealed class NoOpJsRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            ValueTask.FromResult(default(TValue)!);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            ValueTask.FromResult(default(TValue)!);
    }

    private sealed class CountingEmailSender : IEmailSender
    {
        public int SentCount { get; private set; }

        public Task SendAsync(
            string recipientEmail,
            string subject,
            string body,
            CancellationToken cancellationToken = default)
        {
            SentCount++;
            return Task.CompletedTask;
        }
    }

    private sealed class IsolatedWebHost : IAsyncDisposable
    {
        private readonly string _root;
        private Process? _process;
        private readonly List<string> _stderr = [];

        public Uri BaseAddress { get; }
        public string LogsDirectory { get; }
        public string DatabasePath { get; }

        private IsolatedWebHost(string root, Uri baseAddress, Process process)
        {
            _root = root;
            BaseAddress = baseAddress;
            LogsDirectory = Path.Combine(root, "logs");
            DatabasePath = Path.Combine(root, "guichet.db");
            _process = process;
        }

        public static async Task<IsolatedWebHost> StartAsync(
            IReadOnlyDictionary<string, string?> extraEnv)
        {
            var root = Path.Combine(Path.GetTempPath(), $"guichet-iter6-host-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);

            var port = GetFreeTcpPort();
            var baseAddress = new Uri($"http://127.0.0.1:{port}");
            var webDll = Path.Combine(AppContext.BaseDirectory, "Guichet.Acces.Web.dll");

            var psi = new ProcessStartInfo(ResolveDotnetExecutable(), $"\"{webDll}\"")
            {
                WorkingDirectory = AppContext.BaseDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };

            psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
            psi.Environment["ASPNETCORE_URLS"] = baseAddress.ToString().TrimEnd('/');
            psi.Environment["Guichet__ReverseProxy__DisableHttpsRedirection"] = "true";
            psi.Environment["Guichet__Storage__DatabasePath"] = Path.Combine(root, "guichet.db");
            psi.Environment["Guichet__Backup__Directory"] = Path.Combine(root, "backups");
            psi.Environment["Guichet__Logging__FilePath"] = Path.Combine(root, "logs");
            psi.Environment["Guichet__DataProtection__KeysPath"] = Path.Combine(root, "keys");
            psi.Environment["Guichet__Siem__FilePath"] = Path.Combine(root, "siem");
            psi.Environment["Guichet__Provisioning__RunOnStartup"] = "false";
            psi.Environment["Guichet__Expirations__RunOnStartup"] = "false";

            foreach (var (key, value) in extraEnv)
            {
                if (value is not null)
                {
                    psi.Environment[key] = value;
                }
            }

            var process = Process.Start(psi)
                ?? throw new InvalidOperationException("Impossible de démarrer Guichet.Acces.Web.");

            var host = new IsolatedWebHost(root, baseAddress, process);
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not null)
                {
                    lock (host._stderr)
                    {
                        host._stderr.Add(e.Data);
                    }
                }
            };
            process.BeginErrorReadLine();
            process.BeginOutputReadLine();

            using var probe = new HttpClient { BaseAddress = baseAddress, Timeout = TimeSpan.FromSeconds(2) };
            var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
            while (DateTimeOffset.UtcNow < deadline)
            {
                if (process.HasExited)
                {
                    var err = host.GetStderr();
                    await host.DisposeAsync();
                    throw new InvalidOperationException(
                        $"Guichet.Acces.Web s'est arrêté prématurément (code {process.ExitCode}) : {err}");
                }

                try
                {
                    using var res = await probe.GetAsync("/connexion");
                    if (res.StatusCode == HttpStatusCode.OK)
                    {
                        return host;
                    }
                }
                catch
                {
                }

                await Task.Delay(150);
            }

            await host.DisposeAsync();
            throw new TimeoutException($"Guichet.Acces.Web n'a pas démarré dans les délais sur {baseAddress}.");
        }

        public string GetStderr()
        {
            lock (_stderr)
            {
                return string.Join(Environment.NewLine, _stderr);
            }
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
                throw new InvalidOperationException($"Connexion test '{persona}' échouée : HTTP {(int)signIn.StatusCode}.");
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

            if (Directory.Exists(_root))
            {
                try
                {
                    Directory.Delete(_root, recursive: true);
                }
                catch
                {
                }
            }

            return ValueTask.CompletedTask;
        }

        private static int GetFreeTcpPort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        private static string ResolveDotnetExecutable()
        {
            var candidates = new[]
            {
                "/opt/homebrew/bin/dotnet",
                "/usr/local/share/dotnet/dotnet",
                "dotnet"
            };
            return candidates.FirstOrDefault(path => path == "dotnet" || File.Exists(path)) ?? "dotnet";
        }
    }
}
