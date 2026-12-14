using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Guichet.Acces.Application.Configuration;
using Guichet.Acces.Application.Localization;

namespace Guichet.Acces.Web.Configuration;

public sealed record PortalSettings(
    string PortalTitle,
    string OrganizationName,
    string TimeZone,
    string AccentColor,
    string SupportEmail,
    string? SupportUrl,
    string? AnnouncementBanner,
    string? LogoFileName,
    string? LogoVersion,
    string DefaultEmailDomain = "exemple.org",
    string PrimaryColor = "#0f2b46",
    string FooterText = "Guichet des accès",
    string WelcomeText = "Plateforme de gouvernance des accès délégués et auditables.",
    string DefaultLanguage = "fr",
    string? DarkLogoFileName = null);

public sealed record LogoUploadResult(bool Succeeded, string Message);

public sealed record ResolvedLogo(byte[] Bytes, string ContentType);

public sealed partial class PortalSettingsStore : IPortalLanguageProvider
{
    public string CurrentLanguage => Current.DefaultLanguage;
    public const long MaxLogoBytes = 512 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private static readonly Dictionary<string, string> AllowedLogoContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".webp"] = "image/webp",
        [".svg"] = "image/svg+xml"
    };

    public static readonly IReadOnlyList<(string Label, string Hex)> AccentPresets =
    [
        ("Vert institutionnel", "#1e8a5a"),
        ("Bleu saphir", "#0d5c9f"),
        ("Indigo", "#4338ca"),
        ("Bordeaux", "#9f1239"),
        ("Ardoise", "#334155")
    ];

    public static readonly IReadOnlyList<(string Id, string Label)> SupportedTimeZones =
    [
        ("America/Toronto", "Est — Québec / Ontario (America/Toronto)"),
        ("America/Montreal", "Est — Montréal (America/Montreal)"),
        ("America/Halifax", "Atlantique (America/Halifax)"),
        ("America/Winnipeg", "Centre (America/Winnipeg)"),
        ("America/Edmonton", "Rocheuses (America/Edmonton)"),
        ("America/Vancouver", "Pacifique (America/Vancouver)"),
        ("Europe/Paris", "Europe centrale (Europe/Paris)"),
        ("UTC", "Temps universel coordonné (UTC)")
    ];

    private readonly string _directory;
    private readonly string _settingsFile;
    private readonly IPortalSettingsRepository? _dbRepository;
    private readonly PortalSettings _defaults;
    private readonly Lock _lock = new();
    private PortalSettings _current;
    private byte[]? _lightLogoBytes;
    private string? _lightLogoContentType;
    private byte[]? _darkLogoBytes;
    private string? _darkLogoContentType;

    public PortalSettingsStore(
        IConfiguration configuration,
        IWebHostEnvironment environment,
        IPortalSettingsRepository? dbRepository = null)
        : this(
            Path.Combine(environment.ContentRootPath, "App_Data", "branding"),
            configuration["Guichet:OrganizationName"] ?? "Organisation",
            configuration["Guichet:TimeZone"] ?? "America/Toronto",
            configuration["Guichet:Email:From"] ?? "",
            dbRepository)
    {
    }

    public PortalSettingsStore(
        string directory,
        string defaultOrganizationName,
        string defaultTimeZone,
        string defaultSupportEmail = "",
        IPortalSettingsRepository? dbRepository = null)
    {
        _directory = Path.GetFullPath(directory);
        _settingsFile = Path.Combine(_directory, "settings.json");
        _dbRepository = dbRepository;
        _defaults = new PortalSettings(
            PortalTitle: "Guichet des accès",
            OrganizationName: string.IsNullOrWhiteSpace(defaultOrganizationName) ? "Organisation" : defaultOrganizationName.Trim(),
            TimeZone: string.IsNullOrWhiteSpace(defaultTimeZone) ? "America/Toronto" : defaultTimeZone.Trim(),
            AccentColor: "#1e8a5a",
            SupportEmail: string.IsNullOrWhiteSpace(defaultSupportEmail) ? "" : defaultSupportEmail.Trim(),
            SupportUrl: null,
            AnnouncementBanner: null,
            LogoFileName: null,
            LogoVersion: null,
            DefaultEmailDomain: "exemple.org",
            PrimaryColor: "#0f2b46",
            FooterText: "Guichet des accès",
            WelcomeText: GuichetLocalizer.Get("portal.welcome", GuichetLocalizer.DefaultLanguage),
            DefaultLanguage: GuichetLocalizer.DefaultLanguage,
            DarkLogoFileName: null);

        _current = LoadInitial();
    }

    public event Action? Changed;

    public PortalSettings Current
    {
        get
        {
            lock (_lock)
            {
                return _current;
            }
        }
    }

    public void ReloadFromSharedDatabase()
    {
        if (_dbRepository is null)
        {
            return;
        }

        lock (_lock)
        {
            var loaded = TryLoadFromDatabaseLocked();
            if (loaded is not null)
            {
                _current = loaded;
            }
        }

        Changed?.Invoke();
    }

    public PortalSettings Update(
        string portalTitle,
        string organizationName,
        string timeZone,
        string accentColor,
        string supportEmail,
        string? supportUrl,
        string? announcementBanner,
        string? defaultEmailDomain = null,
        string? primaryColor = null,
        string? footerText = null,
        string? welcomeText = null,
        string? defaultLanguage = null)
    {
        var normalizedTitle = string.IsNullOrWhiteSpace(portalTitle) ? _defaults.PortalTitle : portalTitle.Trim();
        var normalizedOrg = string.IsNullOrWhiteSpace(organizationName) ? _defaults.OrganizationName : organizationName.Trim();
        var normalizedTz = string.IsNullOrWhiteSpace(timeZone) ? _defaults.TimeZone : timeZone.Trim();
        var normalizedAccent = HexColorRegex().IsMatch(accentColor?.Trim() ?? "")
            ? accentColor!.Trim().ToLowerInvariant()
            : _defaults.AccentColor;
        var normalizedPrimary = !string.IsNullOrWhiteSpace(primaryColor) && HexColorRegex().IsMatch(primaryColor.Trim())
            ? primaryColor.Trim().ToLowerInvariant()
            : _current.PrimaryColor;
        var normalizedEmail = string.IsNullOrWhiteSpace(supportEmail) ? "" : supportEmail.Trim();
        var normalizedDomain = string.IsNullOrWhiteSpace(defaultEmailDomain)
            ? _current.DefaultEmailDomain
            : defaultEmailDomain.Trim().TrimStart('@').ToLowerInvariant();
        var normalizedFooter = string.IsNullOrWhiteSpace(footerText)
            ? _current.FooterText
            : footerText.Trim();
        var normalizedWelcome = string.IsNullOrWhiteSpace(welcomeText)
            ? _current.WelcomeText
            : welcomeText.Trim();
        var normalizedLang = string.IsNullOrWhiteSpace(defaultLanguage)
            ? _current.DefaultLanguage
            : GuichetLocalizer.Normalize(defaultLanguage);

        string? normalizedUrl = null;
        if (!string.IsNullOrWhiteSpace(supportUrl)
            && Uri.TryCreate(supportUrl.Trim(), UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
        {
            normalizedUrl = uri.ToString();
        }

        var normalizedBanner = string.IsNullOrWhiteSpace(announcementBanner)
            ? null
            : announcementBanner.Trim().Length > 240
                ? announcementBanner.Trim()[..240]
                : announcementBanner.Trim();

        PortalSettings updated;
        lock (_lock)
        {
            updated = _current with
            {
                PortalTitle = normalizedTitle,
                OrganizationName = normalizedOrg,
                TimeZone = normalizedTz,
                AccentColor = normalizedAccent,
                PrimaryColor = normalizedPrimary,
                DefaultEmailDomain = normalizedDomain,
                FooterText = normalizedFooter,
                WelcomeText = normalizedWelcome,
                DefaultLanguage = normalizedLang,
                SupportEmail = normalizedEmail,
                SupportUrl = normalizedUrl,
                AnnouncementBanner = normalizedBanner
            };

            PersistLocked(updated);
            _current = updated;
        }

        Changed?.Invoke();
        return updated;
    }

    public Task<LogoUploadResult> SaveLogoAsync(
        Stream stream,
        string originalFileName,
        CancellationToken cancellationToken = default) =>
        SaveLogoAsync(stream, originalFileName, isDark: false, cancellationToken);

    public async Task<LogoUploadResult> SaveLogoAsync(
        Stream stream,
        string originalFileName,
        bool isDark,
        CancellationToken cancellationToken = default)
    {
        var extension = Path.GetExtension(originalFileName ?? "").ToLowerInvariant();
        if (!AllowedLogoContentTypes.TryGetValue(extension, out var contentType))
        {
            return new LogoUploadResult(false, "Format non pris en charge. Utilisez PNG, JPG, WEBP ou SVG.");
        }

        using var ms = new MemoryStream();
        var buffer = new byte[16384];
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            total += read;
            if (total > MaxLogoBytes)
            {
                return new LogoUploadResult(false, "Le logo dépasse la taille maximale autorisée de 512 Kio.");
            }

            ms.Write(buffer, 0, read);
        }

        if (total == 0)
        {
            return new LogoUploadResult(false, "Le fichier de logo est vide.");
        }

        var bytes = ms.ToArray();
        if (extension == ".svg")
        {
            var text = Encoding.UTF8.GetString(bytes);
            if (!text.Contains("<svg", StringComparison.OrdinalIgnoreCase)
                || DangerousSvgRegex().IsMatch(text))
            {
                return new LogoUploadResult(false, "Le fichier SVG est invalide ou contient du contenu actif interdit.");
            }
        }
        else if (!HasValidRasterSignature(extension, bytes))
        {
            return new LogoUploadResult(false, "Le contenu du fichier ne correspond pas au format d'image déclaré.");
        }

        var targetName = isDark ? $"logo-dark{extension}" : $"logo{extension}";
        lock (_lock)
        {
            Directory.CreateDirectory(_directory);
            DeleteLogoFilesLocked(isDark);
            File.WriteAllBytes(Path.Combine(_directory, targetName), bytes);

            if (isDark)
            {
                _darkLogoBytes = bytes;
                _darkLogoContentType = contentType;
            }
            else
            {
                _lightLogoBytes = bytes;
                _lightLogoContentType = contentType;
            }

            var version = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
            var updated = isDark
                ? _current with { DarkLogoFileName = targetName, LogoVersion = version }
                : _current with { LogoFileName = targetName, LogoVersion = version };

            PersistLocked(updated);
            _current = updated;
        }

        Changed?.Invoke();
        return new LogoUploadResult(true, "Le logo de l'organisation a été mis à jour.");
    }

    public void RemoveLogo(bool isDark = false)
    {
        lock (_lock)
        {
            DeleteLogoFilesLocked(isDark);
            if (isDark)
            {
                _darkLogoBytes = null;
                _darkLogoContentType = null;
            }
            else
            {
                _lightLogoBytes = null;
                _lightLogoContentType = null;
            }

            var updated = isDark
                ? _current with { DarkLogoFileName = null }
                : _current with { LogoFileName = null, LogoVersion = null };
            PersistLocked(updated);
            _current = updated;
        }

        Changed?.Invoke();
    }

    public void ResetToDefaults()
    {
        lock (_lock)
        {
            DeleteLogoFilesLocked(isDark: false);
            DeleteLogoFilesLocked(isDark: true);
            _lightLogoBytes = null;
            _lightLogoContentType = null;
            _darkLogoBytes = null;
            _darkLogoContentType = null;
            _dbRepository?.Clear();
            SaveToDisk(_defaults);
            _current = _defaults;
        }

        Changed?.Invoke();
    }

    public (string Path, string ContentType)? ResolveLogoFile()
    {
        lock (_lock)
        {
            if (string.IsNullOrWhiteSpace(_current.LogoFileName))
            {
                return null;
            }

            var safeName = Path.GetFileName(_current.LogoFileName);
            var ext = Path.GetExtension(safeName).ToLowerInvariant();
            if (!AllowedLogoContentTypes.TryGetValue(ext, out var contentType))
            {
                return null;
            }

            var fullPath = Path.Combine(_directory, safeName);
            return File.Exists(fullPath) ? (fullPath, contentType) : null;
        }
    }

    public ResolvedLogo? ResolveLogo(bool isDark = false)
    {
        lock (_lock)
        {
            if (isDark)
            {
                if (_darkLogoBytes is not null && !string.IsNullOrWhiteSpace(_darkLogoContentType))
                {
                    return new ResolvedLogo(_darkLogoBytes, _darkLogoContentType);
                }

                var darkDisk = ReadLogoFromDiskLocked(_current.DarkLogoFileName);
                if (darkDisk is not null)
                {
                    return darkDisk;
                }
            }

            if (_lightLogoBytes is not null && !string.IsNullOrWhiteSpace(_lightLogoContentType))
            {
                return new ResolvedLogo(_lightLogoBytes, _lightLogoContentType);
            }

            return ReadLogoFromDiskLocked(_current.LogoFileName);
        }
    }

    private ResolvedLogo? ReadLogoFromDiskLocked(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        var safeName = Path.GetFileName(fileName);
        var ext = Path.GetExtension(safeName).ToLowerInvariant();
        if (!AllowedLogoContentTypes.TryGetValue(ext, out var contentType))
        {
            return null;
        }

        var fullPath = Path.Combine(_directory, safeName);
        return File.Exists(fullPath) ? new ResolvedLogo(File.ReadAllBytes(fullPath), contentType) : null;
    }

    private PortalSettings LoadInitial()
    {
        var fromDb = TryLoadFromDatabaseLocked();
        return fromDb ?? LoadFromDisk();
    }

    private PortalSettings? TryLoadFromDatabaseLocked()
    {
        if (_dbRepository is null)
        {
            return null;
        }

        try
        {
            var snap = _dbRepository.Load();
            if (snap is null)
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(snap.LightLogoBase64) && !string.IsNullOrWhiteSpace(snap.LightLogoContentType))
            {
                _lightLogoBytes = Convert.FromBase64String(snap.LightLogoBase64);
                _lightLogoContentType = snap.LightLogoContentType;
            }

            if (!string.IsNullOrWhiteSpace(snap.DarkLogoBase64) && !string.IsNullOrWhiteSpace(snap.DarkLogoContentType))
            {
                _darkLogoBytes = Convert.FromBase64String(snap.DarkLogoBase64);
                _darkLogoContentType = snap.DarkLogoContentType;
            }

            return new PortalSettings(
                PortalTitle: string.IsNullOrWhiteSpace(snap.PortalTitle) ? _defaults.PortalTitle : snap.PortalTitle,
                OrganizationName: string.IsNullOrWhiteSpace(snap.OrganizationName) ? _defaults.OrganizationName : snap.OrganizationName,
                TimeZone: string.IsNullOrWhiteSpace(snap.TimeZone) ? _defaults.TimeZone : snap.TimeZone,
                AccentColor: !string.IsNullOrWhiteSpace(snap.AccentColor) && HexColorRegex().IsMatch(snap.AccentColor) ? snap.AccentColor : _defaults.AccentColor,
                SupportEmail: snap.SupportEmail?.Trim() ?? _defaults.SupportEmail,
                SupportUrl: snap.SupportUrl,
                AnnouncementBanner: snap.AnnouncementBanner,
                LogoFileName: snap.LightLogoFileName,
                LogoVersion: snap.LogoVersion,
                DefaultEmailDomain: string.IsNullOrWhiteSpace(snap.DefaultEmailDomain) ? _defaults.DefaultEmailDomain : snap.DefaultEmailDomain,
                PrimaryColor: !string.IsNullOrWhiteSpace(snap.PrimaryColor) && HexColorRegex().IsMatch(snap.PrimaryColor) ? snap.PrimaryColor : _defaults.PrimaryColor,
                FooterText: string.IsNullOrWhiteSpace(snap.FooterText) ? _defaults.FooterText : snap.FooterText,
                WelcomeText: string.IsNullOrWhiteSpace(snap.WelcomeText) ? _defaults.WelcomeText : snap.WelcomeText,
                DefaultLanguage: GuichetLocalizer.Normalize(snap.DefaultLanguage),
                DarkLogoFileName: snap.DarkLogoFileName);
        }
        catch
        {
            return null;
        }
    }

    private void PersistLocked(PortalSettings settings)
    {
        SaveToDisk(settings);

        if (_dbRepository is null)
        {
            return;
        }

        var snapshot = new PortalSettingsSnapshot(
            settings.PortalTitle,
            settings.OrganizationName,
            settings.DefaultEmailDomain,
            settings.TimeZone,
            settings.PrimaryColor,
            settings.AccentColor,
            settings.FooterText,
            settings.WelcomeText,
            settings.DefaultLanguage,
            settings.SupportEmail,
            settings.SupportUrl,
            settings.AnnouncementBanner,
            settings.LogoFileName,
            _lightLogoContentType,
            _lightLogoBytes is null ? null : Convert.ToBase64String(_lightLogoBytes),
            settings.DarkLogoFileName,
            _darkLogoContentType,
            _darkLogoBytes is null ? null : Convert.ToBase64String(_darkLogoBytes),
            settings.LogoVersion);

        _dbRepository.Save(snapshot);
    }

    private PortalSettings LoadFromDisk()
    {
        try
        {
            if (!File.Exists(_settingsFile))
            {
                return _defaults;
            }

            var loaded = JsonSerializer.Deserialize<PortalSettings>(
                File.ReadAllText(_settingsFile, Encoding.UTF8),
                JsonOptions);

            if (loaded is null)
            {
                return _defaults;
            }

            return new PortalSettings(
                PortalTitle: string.IsNullOrWhiteSpace(loaded.PortalTitle) ? _defaults.PortalTitle : loaded.PortalTitle,
                OrganizationName: string.IsNullOrWhiteSpace(loaded.OrganizationName) ? _defaults.OrganizationName : loaded.OrganizationName,
                TimeZone: string.IsNullOrWhiteSpace(loaded.TimeZone) ? _defaults.TimeZone : loaded.TimeZone,
                AccentColor: !string.IsNullOrWhiteSpace(loaded.AccentColor) && HexColorRegex().IsMatch(loaded.AccentColor) ? loaded.AccentColor : _defaults.AccentColor,
                SupportEmail: loaded.SupportEmail?.Trim() ?? _defaults.SupportEmail,
                SupportUrl: loaded.SupportUrl,
                AnnouncementBanner: loaded.AnnouncementBanner,
                LogoFileName: loaded.LogoFileName,
                LogoVersion: loaded.LogoVersion,
                DefaultEmailDomain: string.IsNullOrWhiteSpace(loaded.DefaultEmailDomain) ? _defaults.DefaultEmailDomain : loaded.DefaultEmailDomain,
                PrimaryColor: !string.IsNullOrWhiteSpace(loaded.PrimaryColor) && HexColorRegex().IsMatch(loaded.PrimaryColor) ? loaded.PrimaryColor : _defaults.PrimaryColor,
                FooterText: string.IsNullOrWhiteSpace(loaded.FooterText) ? _defaults.FooterText : loaded.FooterText,
                WelcomeText: string.IsNullOrWhiteSpace(loaded.WelcomeText) ? _defaults.WelcomeText : loaded.WelcomeText,
                DefaultLanguage: GuichetLocalizer.Normalize(loaded.DefaultLanguage),
                DarkLogoFileName: loaded.DarkLogoFileName);
        }
        catch
        {
            return _defaults;
        }
    }

    private void SaveToDisk(PortalSettings settings)
    {
        Directory.CreateDirectory(_directory);
        var temp = _settingsFile + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings, JsonOptions), Encoding.UTF8);
        File.Move(temp, _settingsFile, overwrite: true);
    }

    private void DeleteLogoFilesLocked(bool isDark)
    {
        if (!Directory.Exists(_directory))
        {
            return;
        }

        var pattern = isDark ? "logo-dark.*" : "logo.*";
        foreach (var file in Directory.EnumerateFiles(_directory, pattern))
        {
            if (!isDark && Path.GetFileName(file).StartsWith("logo-dark.", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                File.Delete(file);
            }
            catch
            {
            }
        }
    }

    private static bool HasValidRasterSignature(string extension, byte[] bytes) => extension switch
    {
        ".png" => bytes.Length >= 8
                  && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
                  && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A,
        ".jpg" or ".jpeg" => bytes.Length >= 3
                             && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF,
        ".webp" => bytes.Length >= 12
                   && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
                   && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P',
        _ => false
    };

    [GeneratedRegex("^#[0-9a-fA-F]{6}$")]
    private static partial Regex HexColorRegex();

    [GeneratedRegex("<script|<foreignObject|<iframe|<object|<embed|javascript:|on[a-z]+\\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex DangerousSvgRegex();
}
