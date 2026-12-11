using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Guichet.Acces.Application.Auditing;
using Guichet.Acces.Application.Compliance;
using Guichet.Acces.Application.Maintenance;
using Guichet.Acces.Domain.AccessRequests;
using Guichet.Acces.Domain.Compliance;
using Guichet.Acces.Infrastructure.Auditing;
using Guichet.Acces.Infrastructure.Compliance;
using Guichet.Acces.Infrastructure.Directory;
using Guichet.Acces.Infrastructure.Persistence;
using Guichet.Acces.Web.Background;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Tests;

public sealed class ComplianceEvidenceP5Tests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        $"guichet-p5-tests-{Guid.NewGuid():N}");

    public ComplianceEvidenceP5Tests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task RecertificationCampaign_OpensDecidesAndAutoRevokesUnansweredItemsAtExpiry()
    {
        var db = CreateSqliteDb();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        var demoStore = new DemoDirectoryStore(clock);
        var reader = new DemoDirectoryGroupReader(demoStore);
        var writer = new DemoDirectoryMembershipWriter(demoStore);
        var recertStore = new SqliteRecertificationStore(db);
        var notifStore = new SqliteNotificationStore(db);
        var audit = new SqliteAuditLog(db, clock);

        var options = Options.Create(new RecertificationOptions
        {
            Enabled = true,
            Schedules =
            [
                new RecertificationScheduleConfig
                {
                    Name = "Revue trimestrielle Finance",
                    ScopePattern = "APP-Finance-*",
                    FrequencyDays = 90,
                    WindowDays = 14,
                    ExpiryAction = RecertificationExpiryAction.RevocationAutomatique,
                    DefaultReviewerEmail = "proprietaire.finance@exemple.org"
                }
            ]
        });

        var service = new RecertificationService(
            recertStore,
            reader,
            writer,
            notifStore,
            audit,
            options,
            clock,
            NullLogger<RecertificationService>.Instance);

        // 1. Le cycle planifié ouvre la campagne Finance.
        var openCycle = await service.ProcessScheduledAndOverdueAsync();
        Assert.Equal(1, openCycle.CampaignsOpened);

        var campaigns = await recertStore.ListCampaignsAsync();
        var campaign = Assert.Single(campaigns);
        var items = await recertStore.ListItemsAsync(campaign.Id);
        Assert.True(items.Count >= 3);

        // 2. Décision Maintenir sur le 1er membre, Revoquer sur le 2e, laisser les autres sans réponse.
        var keepItem = items[0];
        var revokeItem = items[1];
        var unansweredItem = items[2];

        var kept = await service.DecideItemAsync(
            keepItem.Id,
            RecertificationDecision.Maintenir,
            "proprietaire.finance@exemple.org",
            "Rôle toujours actif.");
        Assert.Equal(RecertificationDecision.Maintenir, kept!.Decision);

        var revoked = await service.DecideItemAsync(
            revokeItem.Id,
            RecertificationDecision.Revoquer,
            "proprietaire.finance@exemple.org",
            "Changement d'équipe.");
        Assert.True(revoked!.RevocationApplied);

        // 3. Avancer au-delà de l'échéance (15 jours) -> révocation automatique des sans-réponse.
        clock.Advance(TimeSpan.FromDays(15));
        var closeCycle = await service.ProcessScheduledAndOverdueAsync();
        Assert.Equal(1, closeCycle.CampaignsCompleted);
        Assert.True(closeCycle.AutoRevocations >= 1);

        var closedCampaign = await recertStore.FindCampaignAsync(campaign.Id);
        Assert.Equal(RecertificationCampaignStatus.Completed, closedCampaign!.Status);

        var reloadedUnanswered = await recertStore.FindItemAsync(unansweredItem.Id);
        Assert.Equal(RecertificationDecision.Revoquer, reloadedUnanswered!.Decision);
        Assert.True(reloadedUnanswered.RevocationApplied);

        // Vérifier que le membre maintenu est toujours présent dans le groupe et les révoqués retirés.
        var financeGroup = await reader.ReadGroupAsync("APP-Finance-Validation");
        Assert.Contains(financeGroup!.Members, m =>
            (m.Email ?? m.AccountName).Equals(keepItem.MemberIdentity, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(financeGroup.Members, m =>
            (m.Email ?? m.AccountName).Equals(revokeItem.MemberIdentity, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(financeGroup.Members, m =>
            (m.Email ?? m.AccountName).Equals(unansweredItem.MemberIdentity, StringComparison.OrdinalIgnoreCase));
        Assert.True(audit.VerifyChain());
    }

    [Fact]
    public async Task EvidenceDossier_GeneratesVerifiablePdfJsonSha256AndLocalX509SignatureAndDetectsTampering()
    {
        var db = CreateSqliteDb();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 7, 16, 0, 0, TimeSpan.Zero));
        var audit = new SqliteAuditLog(db, clock);
        var repo = new SqliteAccessRequestRepository(db);
        var recertStore = new SqliteRecertificationStore(db);

        await audit.AppendAsync(new AuditDraft(
            "auditeur@exemple.org", "Ajout", "APP-Finance-Validation", null,
            "claire.dupont@exemple.org", null, "absent", "membre", "CHG009876", "Succès", null));

        await repo.SaveAsync(new AccessRequest
        {
            Id = "D-2026-0777",
            Kind = RequestKind.Group,
            Title = "Accès au groupe",
            Scope = "APP-Finance-Validation",
            RequesterName = "Claire Dupont",
            RequesterInitials = "CD",
            RequesterRole = "Demandeur",
            RequesterEmail = "claire.dupont@exemple.org",
            TypeLabel = "Groupe AD · Finance",
            Duration = "30 jours",
            DueAt = clock.GetUtcNow().AddHours(24),
            Risk = RequestRisk.High,
            Justification = "Validation financière trimestrielle.",
            SubmittedAt = clock.GetUtcNow().AddHours(-1),
            TicketNumber = "CHG009876",
            ApprovalSteps =
            [
                new ApprovalStep(1, "Gestionnaire", "Approbateur", "mgr@exemple.org", null, clock.GetUtcNow().AddHours(12), ApprovalStepStatus.Approved, "mgr@exemple.org", clock.GetUtcNow()),
                new ApprovalStep(2, "Sécurité", "Approbateur", "sec@exemple.org", null, clock.GetUtcNow().AddHours(24), ApprovalStepStatus.Approved, "sec@exemple.org", clock.GetUtcNow())
            ],
            SodWarnings =
            [
                new SodViolation("SOD-WARN-1", "Finance/RH", "APP-Finance-Validation", "APP-RH-Consultation", "Adhésion active", SodEnforcementMode.Warning, "Vigilance")
            ]
        });

        using var selfSignedCert = CreateSelfSignedTestCertificate("CN=Guichet Evidence Test, O=Organisation");
        var signer = new LocalX509EvidenceSigner(selfSignedCert);
        var dossierService = new EvidenceDossierService(audit, repo, recertStore, signer, clock);

        var package = await dossierService.GenerateAsync(
            new EvidenceDossierRequest(
                clock.GetUtcNow().AddDays(-1),
                clock.GetUtcNow().AddDays(1),
                OrganizationName: "Organisation"),
            "auditeur@exemple.org");

        Assert.True(package.AuditChainValid);
        Assert.StartsWith("%PDF-1.4", Encoding.Latin1.GetString(package.PdfBytes));
        Assert.Contains("%%EOF", Encoding.Latin1.GetString(package.PdfBytes));
        Assert.Contains("CHG009876", package.ManifestJson);
        Assert.Contains("SOD-WARN-1", package.ManifestJson);
        Assert.NotNull(package.SignatureCmsBase64);
        Assert.Equal(selfSignedCert.Thumbprint, package.SignerThumbprint);

        // Vérification cryptographique nominale -> valide.
        var verified = dossierService.Verify(package, selfSignedCert.Thumbprint);
        Assert.True(verified.IsValid, verified.Summary);
        Assert.True(verified.ManifestHashValid);
        Assert.True(verified.PdfHashValid);
        Assert.True(verified.PackageHashValid);
        Assert.True(verified.SignatureValid);

        // Détection d'altération (tampering) sur le manifeste JSON.
        var tamperedManifest = package with { ManifestJson = package.ManifestJson.Replace("CHG009876", "CHG000000") };
        var tamperedManifestCheck = dossierService.Verify(tamperedManifest, selfSignedCert.Thumbprint);
        Assert.False(tamperedManifestCheck.IsValid);
        Assert.False(tamperedManifestCheck.ManifestHashValid);
        Assert.False(tamperedManifestCheck.SignatureValid);

        // Détection d'altération (tampering) sur le PDF.
        var alteredPdf = (byte[])package.PdfBytes.Clone();
        alteredPdf[^1] ^= 0xFF;
        var tamperedPdf = package with { PdfBytes = alteredPdf };
        var tamperedPdfCheck = dossierService.Verify(tamperedPdf, selfSignedCert.Thumbprint);
        Assert.False(tamperedPdfCheck.IsValid);
        Assert.False(tamperedPdfCheck.PdfHashValid);

        // Vérification de l'archive ZIP exportable.
        var zipBytes = package.BuildZipArchive();
        using var zip = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read);
        var entryNames = zip.Entries.Select(e => e.FullName).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("dossier-audit.pdf", entryNames);
        Assert.Contains("manifest.json", entryNames);
        Assert.Contains("SHA256SUMS.txt", entryNames);
        Assert.Contains("manifest.json.p7s", entryNames);
        Assert.True(audit.VerifyChain());
    }

    [Fact]
    public async Task RecertificationWorker_RespectsDistributedLeaseAndPostgresSchemaDefinesTables()
    {
        var db = CreateSqliteDb();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 7, 16, 0, 0, TimeSpan.Zero));
        var leaseStore = new SqliteDistributedLeaseStore(db, clock);

        var services = new ServiceCollection();
        services.AddSingleton<IRecertificationStore>(new SqliteRecertificationStore(db));
        var demo = new DemoDirectoryStore(clock);
        services.AddSingleton<Guichet.Acces.Application.Directory.IDirectoryGroupReader>(new DemoDirectoryGroupReader(demo));
        services.AddSingleton<Guichet.Acces.Application.Directory.IDirectoryMembershipWriter>(new DemoDirectoryMembershipWriter(demo));
        services.AddSingleton<Guichet.Acces.Application.Notifications.INotificationStore>(new SqliteNotificationStore(db));
        services.AddSingleton<IAuditLog>(new SqliteAuditLog(db, clock));
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton(Options.Create(new RecertificationOptions { Enabled = true }));
        services.AddSingleton<Microsoft.Extensions.Logging.ILogger<RecertificationService>>(NullLogger<RecertificationService>.Instance);
        services.AddScoped<RecertificationService>();
        using var provider = services.BuildServiceProvider();

        var worker = new RecertificationWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            leaseStore,
            Options.Create(new DistributedLeaseOptions { InstanceId = "node-2", DefaultDurationSeconds = 120 }),
            Options.Create(new RecertificationOptions { Enabled = true }),
            NullLogger<RecertificationWorker>.Instance);

        await using (var foreignLease = await leaseStore.TryAcquireAsync(
            RecertificationWorker.LeaseName,
            "node-1",
            TimeSpan.FromMinutes(5)))
        {
            Assert.NotNull(foreignLease);
            Assert.False(await worker.RunCycleAsync(CancellationToken.None));
        }

        Assert.True(await worker.RunCycleAsync(CancellationToken.None));
        Assert.Contains("CREATE TABLE IF NOT EXISTS recertification_campaigns", PostgresDatabase.PostgresSchema);
        Assert.Contains("CREATE TABLE IF NOT EXISTS recertification_items", PostgresDatabase.PostgresSchema);
    }

    private SqliteDatabase CreateSqliteDb()
    {
        var db = new SqliteDatabase(Path.Combine(_root, $"guichet-p5-{Guid.NewGuid():N}.db"));
        db.Initialize();
        return db;
    }

    private static X509Certificate2 CreateSelfSignedTestCertificate(string subjectName)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest(subjectName, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), password: null);
    }

    private sealed class MutableTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }
}
