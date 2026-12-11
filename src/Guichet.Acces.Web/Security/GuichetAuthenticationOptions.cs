namespace Guichet.Acces.Web.Security;

public sealed class OidcAuthenticationOptions
{
    public bool Enabled { get; set; }

    public string? Authority { get; set; }

    public string? ClientId { get; set; }

    public string? ClientSecret { get; set; }

    public string CallbackPath { get; set; } = "/signin-oidc";

    public string SignedOutCallbackPath { get; set; } = "/signout-callback-oidc";

    public bool RequireHttpsMetadata { get; set; } = true;

    public bool UsePkce { get; set; } = true;

    public bool SaveTokens { get; set; }

    public string NameClaimType { get; set; } = "preferred_username";

    public string GroupClaimType { get; set; } = "groups";

    public string RoleClaimType { get; set; } = "roles";

    public List<string> Scopes { get; set; } = ["openid", "profile", "email"];

    public IReadOnlyList<string> Validate(bool isDevelopment)
    {
        if (!Enabled)
        {
            return [];
        }

        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(Authority))
        {
            errors.Add("Guichet:Authentication:Oidc:Authority est requis lorsque OIDC est activé.");
        }
        else if (!Uri.TryCreate(Authority.Trim(), UriKind.Absolute, out var authorityUri)
                 || (authorityUri.Scheme != Uri.UriSchemeHttps
                     && !(isDevelopment && !RequireHttpsMetadata && authorityUri.Scheme == Uri.UriSchemeHttp)))
        {
            errors.Add("Guichet:Authentication:Oidc:Authority doit être une URL HTTPS absolue valide.");
        }

        if (string.IsNullOrWhiteSpace(ClientId))
        {
            errors.Add("Guichet:Authentication:Oidc:ClientId est requis lorsque OIDC est activé.");
        }

        if (!UsePkce)
        {
            errors.Add("Guichet:Authentication:Oidc:UsePkce doit rester activé (Authorization Code + PKCE obligatoire).");
        }

        if (string.IsNullOrWhiteSpace(CallbackPath) || !CallbackPath.StartsWith('/'))
        {
            errors.Add("Guichet:Authentication:Oidc:CallbackPath doit commencer par '/'.");
        }

        if (string.IsNullOrWhiteSpace(SignedOutCallbackPath) || !SignedOutCallbackPath.StartsWith('/'))
        {
            errors.Add("Guichet:Authentication:Oidc:SignedOutCallbackPath doit commencer par '/'.");
        }

        if (!RequireHttpsMetadata && !isDevelopment)
        {
            errors.Add("Guichet:Authentication:Oidc:RequireHttpsMetadata ne peut pas être désactivé hors Development.");
        }

        return errors;
    }
}

public sealed class GuichetAuthenticationOptions
{
    public const string WindowsMode = "Windows";
    public const string OidcMode = "Oidc";
    public const string TestMode = "Test";

    public string Mode { get; set; } = WindowsMode;

    public OidcAuthenticationOptions Oidc { get; set; } = new();

    public bool IsWindows =>
        string.Equals(Mode, WindowsMode, StringComparison.OrdinalIgnoreCase);

    public bool IsOidc =>
        string.Equals(Mode, OidcMode, StringComparison.OrdinalIgnoreCase);

    public bool IsTest =>
        string.Equals(Mode, TestMode, StringComparison.OrdinalIgnoreCase);

    public bool IsOidcEnabled => Oidc.Enabled;

    public IReadOnlyList<string> Validate(bool isDevelopment)
    {
        var errors = new List<string>();

        if (!IsWindows && !IsOidc && !IsTest)
        {
            errors.Add("Guichet:Authentication:Mode doit être Windows, Oidc ou Test.");
            return errors;
        }

        if (IsTest && !isDevelopment)
        {
            errors.Add("Guichet:Authentication:Mode=Test est interdit hors de l'environnement Development.");
        }

        if (IsOidc && !Oidc.Enabled)
        {
            errors.Add(
                "Guichet:Authentication:Mode=Oidc exige Guichet:Authentication:Oidc:Enabled=true (activation explicite requise).");
        }

        errors.AddRange(Oidc.Validate(isDevelopment));

        return errors;
    }
}
