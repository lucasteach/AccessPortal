namespace Guichet.Acces.Application.Configuration;

public sealed record PortalSettingsSnapshot(
    string PortalTitle,
    string OrganizationName,
    string DefaultEmailDomain,
    string TimeZone,
    string PrimaryColor,
    string AccentColor,
    string FooterText,
    string WelcomeText,
    string DefaultLanguage,
    string SupportEmail,
    string? SupportUrl,
    string? AnnouncementBanner,
    string? LightLogoFileName,
    string? LightLogoContentType,
    string? LightLogoBase64,
    string? DarkLogoFileName,
    string? DarkLogoContentType,
    string? DarkLogoBase64,
    string? LogoVersion);

public interface IPortalSettingsRepository
{
    PortalSettingsSnapshot? Load();

    void Save(PortalSettingsSnapshot snapshot);

    void Clear();
}
