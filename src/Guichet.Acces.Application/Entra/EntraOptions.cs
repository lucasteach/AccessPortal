namespace Guichet.Acces.Application.Entra;

public enum EntraMode
{
    Disabled = 0,
    Demo = 1,
    Graph = 2
}

public sealed class EntraOptions
{
    public EntraMode Mode { get; set; } = EntraMode.Disabled;

    public bool WritesEnabled { get; set; }

    public string TenantId { get; set; } = "";

    public string ClientId { get; set; } = "";

    public string? ClientSecret { get; set; }

    public string? CertificatePath { get; set; }

    public string? CertificatePassword { get; set; }

    public string AuthorityBaseUrl { get; set; } = "https://login.microsoftonline.com";

    public string GraphBaseUrl { get; set; } = "https://graph.microsoft.com/v1.0";

    public int TimeoutSeconds { get; set; } = 15;

    public int MaxActivationHours { get; set; } = 8;

    public List<string> BreakGlassAccounts { get; set; } = [];

    public bool IsEnabled => Mode != EntraMode.Disabled;

    public bool IsBreakGlassAccount(string? principalUpn) =>
        !string.IsNullOrWhiteSpace(principalUpn)
        && BreakGlassAccounts.Any(account =>
            !string.IsNullOrWhiteSpace(account)
            && string.Equals(account.Trim(), principalUpn.Trim(), StringComparison.OrdinalIgnoreCase));

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();

        if (TimeoutSeconds is < 2 or > 120)
        {
            errors.Add("Guichet:Entra:TimeoutSeconds doit être compris entre 2 et 120.");
        }

        if (MaxActivationHours is < 1 or > 24)
        {
            errors.Add("Guichet:Entra:MaxActivationHours doit être compris entre 1 et 24.");
        }

        if (Mode != EntraMode.Graph)
        {
            return errors;
        }

        if (string.IsNullOrWhiteSpace(TenantId))
        {
            errors.Add("Guichet:Entra:TenantId est requis lorsque Guichet:Entra:Mode vaut Graph.");
        }

        if (string.IsNullOrWhiteSpace(ClientId))
        {
            errors.Add("Guichet:Entra:ClientId est requis lorsque Guichet:Entra:Mode vaut Graph.");
        }

        if (string.IsNullOrWhiteSpace(ClientSecret) && string.IsNullOrWhiteSpace(CertificatePath))
        {
            errors.Add("Guichet:Entra:CertificatePath ou Guichet:Entra:ClientSecret est requis en mode Graph.");
        }

        if (!Uri.TryCreate(GraphBaseUrl, UriKind.Absolute, out var graphUri)
            || !string.Equals(graphUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add("Guichet:Entra:GraphBaseUrl doit être une URL HTTPS valide.");
        }

        if (!Uri.TryCreate(AuthorityBaseUrl, UriKind.Absolute, out var authorityUri)
            || !string.Equals(authorityUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add("Guichet:Entra:AuthorityBaseUrl doit être une URL HTTPS valide.");
        }

        return errors;
    }
}

public sealed class SiemOptions
{
    public bool Enabled { get; set; } = true;

    public string FilePath { get; set; } = "App_Data/siem";

    public int RetainedDays { get; set; } = 90;

    public string? WebhookUrl { get; set; }

    public string? WebhookBearerToken { get; set; }

    public int TimeoutSeconds { get; set; } = 10;

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();

        if (RetainedDays is < 1 or > 3650)
        {
            errors.Add("Guichet:Siem:RetainedDays doit être compris entre 1 et 3650.");
        }

        if (TimeoutSeconds is < 2 or > 60)
        {
            errors.Add("Guichet:Siem:TimeoutSeconds doit être compris entre 2 et 60.");
        }

        if (Enabled && string.IsNullOrWhiteSpace(FilePath) && string.IsNullOrWhiteSpace(WebhookUrl))
        {
            errors.Add("Guichet:Siem:FilePath ou Guichet:Siem:WebhookUrl est requis lorsque Guichet:Siem:Enabled vaut true.");
        }

        if (!string.IsNullOrWhiteSpace(WebhookUrl)
            && (!Uri.TryCreate(WebhookUrl, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)))
        {
            errors.Add("Guichet:Siem:WebhookUrl doit être une URL HTTP ou HTTPS valide.");
        }

        return errors;
    }
}
