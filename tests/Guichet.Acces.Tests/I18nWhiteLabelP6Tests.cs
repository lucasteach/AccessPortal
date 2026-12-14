using System.Text;
using Guichet.Acces.Application.Auditing;
using Guichet.Acces.Application.Compliance;
using Guichet.Acces.Application.Localization;
using Guichet.Acces.Infrastructure.Auditing;
using Guichet.Acces.Infrastructure.Compliance;
using Guichet.Acces.Infrastructure.Persistence;
using Guichet.Acces.Web.Configuration;
using Guichet.Acces.Web.Formatting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Tests;

public sealed class I18nWhiteLabelP6Tests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        $"guichet-p6-tests-{Guid.NewGuid():N}");

    public I18nWhiteLabelP6Tests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void LocalizerAndUiLanguage_SupportFrEnEsWithSafeFallbackToFrench()
    {
        Assert.Equal("fr", GuichetLocalizer.Normalize(null));
        Assert.Equal("fr", GuichetLocalizer.Normalize(""));
        Assert.Equal("fr", GuichetLocalizer.Normalize("de-DE"));
        Assert.Equal("fr", GuichetLocalizer.Normalize("fr-CA"));
        Assert.Equal("en", GuichetLocalizer.Normalize("en-US"));
        Assert.Equal("es", GuichetLocalizer.Normalize("es-MX"));

        Assert.Equal("Guichet des accès", GuichetLocalizer.Get("portal.title", "fr"));
        Assert.Equal("Access Portal", GuichetLocalizer.Get("portal.title", "en"));
        Assert.Equal("Portal de accesos", GuichetLocalizer.Get("portal.title", "es"));
        Assert.Equal("Guichet des accès", GuichetLocalizer.Get("portal.title", "zz"));

        var ui = new UiLanguage();
        Assert.Equal("fr", ui.Code);
        Assert.Equal("Bonjour", ui.T("Bonjour", "Hello", "Hola"));

        Assert.Equal("en", ui.Toggle());
        Assert.True(ui.IsEnglish);
        Assert.Equal("Hello", ui.T("Bonjour", "Hello", "Hola"));

        Assert.Equal("es", ui.Toggle());
        Assert.True(ui.IsSpanish);
        Assert.Equal("Hola", ui.T("Bonjour", "Hello", "Hola"));
        Assert.Equal("Portal de accesos", ui.L("portal.title"));

        Assert.Equal("fr", ui.Toggle());
        Assert.True(ui.IsFrench);
    }

    [Fact]
    public async Task EvidenceDossier_LocalizesPdfOutputInFrenchEnglishAndSpanish()
    {
        var db = CreateSqliteDb();
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 7, 17, 0, 0, TimeSpan.Zero));
        var audit = new SqliteAuditLog(db, clock);
        var repo = new SqliteAccessRequestRepository(db);
        var recert = new SqliteRecertificationStore(db);
        var signer = new LocalX509EvidenceSigner(Options.Create(new EvidenceSigningOptions { Enabled = false }));
        var service = new EvidenceDossierService(audit, repo, recert, signer, clock);

        var fr = await service.GenerateAsync(
            new EvidenceDossierRequest(clock.GetUtcNow().AddDays(-1), clock.GetUtcNow().AddDays(1), OrganizationName: "Organisation", Language: "fr"),
            "auditeur@exemple.org");
        var en = await service.GenerateAsync(
            new EvidenceDossierRequest(clock.GetUtcNow().AddDays(-1), clock.GetUtcNow().AddDays(1), OrganizationName: "Organisation", Language: "en"),
            "auditeur@exemple.org");
        var es = await service.GenerateAsync(
            new EvidenceDossierRequest(clock.GetUtcNow().AddDays(-1), clock.GetUtcNow().AddDays(1), OrganizationName: "Organisation", Language: "es"),
            "auditeur@exemple.org");

        Assert.Contains("Dossier de preuves d'audit", Encoding.Latin1.GetString(fr.PdfBytes));
        Assert.Contains("Audit Evidence Dossier", Encoding.Latin1.GetString(en.PdfBytes));
        Assert.Contains("Expediente de evidencias", Encoding.Latin1.GetString(es.PdfBytes));
    }

    [Fact]
    public async Task PortalSettingsStore_PersistsMultiNodeWhiteLabelSettingsAndLightDarkLogosInSharedDatabase()
    {
        var db = CreateSqliteDb();
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 7, 17, 0, 0, TimeSpan.Zero));
        var sharedRepo = new SqlitePortalSettingsRepository(db, clock);

        // Nœud 1 : configure la marque blanche complète et téléverse les logos clair + sombre.
        var node1 = new PortalSettingsStore(Path.Combine(_root, "node1"), "Organisation", "UTC", "support@exemple.org", sharedRepo);
        node1.Update(
            portalTitle: "Portail Entreprise",
            organizationName: "Groupe Horizon",
            timeZone: "Europe/Paris",
            accentColor: "#0d5c9f",
            supportEmail: "ti@horizon.exemple.org",
            supportUrl: "https://support.horizon.exemple.org",
            announcementBanner: "Maintenance planifiée dimanche.",
            defaultEmailDomain: "horizon.exemple.org",
            primaryColor: "#14213d",
            footerText: "Groupe Horizon — Gouvernance IAM",
            welcomeText: "Bienvenue sur votre espace sécurisé.",
            defaultLanguage: "es");

        var lightSvg = "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 10 10\"><rect width=\"10\" height=\"10\"/></svg>";
        var darkSvg = "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 10 10\"><circle cx=\"5\" cy=\"5\" r=\"4\"/></svg>";

        var lightRes = await node1.SaveLogoAsync(new MemoryStream(Encoding.UTF8.GetBytes(lightSvg)), "brand.svg", isDark: false);
        var darkRes = await node1.SaveLogoAsync(new MemoryStream(Encoding.UTF8.GetBytes(darkSvg)), "brand-dark.svg", isDark: true);
        Assert.True(lightRes.Succeeded, lightRes.Message);
        Assert.True(darkRes.Succeeded, darkRes.Message);

        // Nœud 2 (répertoire local vide) : recharge depuis la base de données partagée.
        var node2 = new PortalSettingsStore(Path.Combine(_root, "node2"), "Organisation", "UTC", "", sharedRepo);
        Assert.Equal("Portail Entreprise", node2.Current.PortalTitle);
        Assert.Equal("Groupe Horizon", node2.Current.OrganizationName);
        Assert.Equal("horizon.exemple.org", node2.Current.DefaultEmailDomain);
        Assert.Equal("#14213d", node2.Current.PrimaryColor);
        Assert.Equal("#0d5c9f", node2.Current.AccentColor);
        Assert.Equal("Groupe Horizon — Gouvernance IAM", node2.Current.FooterText);
        Assert.Equal("es", node2.Current.DefaultLanguage);

        var resolvedLight = node2.ResolveLogo(isDark: false);
        var resolvedDark = node2.ResolveLogo(isDark: true);
        Assert.NotNull(resolvedLight);
        Assert.NotNull(resolvedDark);
        Assert.Equal("image/svg+xml", resolvedLight!.ContentType);
        Assert.Contains("<rect", Encoding.UTF8.GetString(resolvedLight.Bytes));
        Assert.Contains("<circle", Encoding.UTF8.GetString(resolvedDark!.Bytes));
    }

    [Fact]
    public async Task PortalSettingsStore_RejectsMaliciousSvgInvalidExtensionAndOversizedLogo()
    {
        var store = new PortalSettingsStore(Path.Combine(_root, "sec"), "Organisation", "UTC");

        var xssSvg = "<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>";
        var xssResult = await store.SaveLogoAsync(new MemoryStream(Encoding.UTF8.GetBytes(xssSvg)), "evil.svg", isDark: true);
        Assert.False(xssResult.Succeeded);

        var badExt = await store.SaveLogoAsync(new MemoryStream([1, 2, 3]), "malware.exe");
        Assert.False(badExt.Succeeded);

        var oversized = new byte[PortalSettingsStore.MaxLogoBytes + 1];
        var sizeResult = await store.SaveLogoAsync(new MemoryStream(oversized), "huge.png");
        Assert.False(sizeResult.Succeeded);

        Assert.Contains("CREATE TABLE IF NOT EXISTS portal_settings", PostgresDatabase.PostgresSchema);
    }

    private SqliteDatabase CreateSqliteDb()
    {
        var db = new SqliteDatabase(Path.Combine(_root, $"guichet-p6-{Guid.NewGuid():N}.db"));
        db.Initialize();
        return db;
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
