namespace Guichet.Acces.Application.Directory;

public enum DirectoryMode
{
    Demo,
    Ldap
}

public sealed class DirectoryOptions
{
    public DirectoryMode Mode { get; set; } = DirectoryMode.Demo;

    public bool WritesEnabled { get; set; }

    public string Server { get; set; } = "";

    public int Port { get; set; } = 636;

    public bool UseSsl { get; set; } = true;

    public string SearchBase { get; set; } = "";

    public string UsersSearchBase { get; set; } = "";

    public string ManagedGroupPrefix { get; set; } = "APP-";

    public string? BindDistinguishedName { get; set; }

    public string? BindPassword { get; set; }

    public string AuthenticationType { get; set; } = "Negotiate";

    public int PageSize { get; set; } = 500;

    public int CacheSeconds { get; set; } = 300;

    public int TimeoutSeconds { get; set; } = 15;

    public IReadOnlyList<string> Validate()
    {
        if (Mode != DirectoryMode.Ldap)
        {
            return [];
        }

        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(Server))
        {
            errors.Add("Guichet:Directory:Server est requis en mode Ldap.");
        }

        if (string.IsNullOrWhiteSpace(SearchBase))
        {
            errors.Add("Guichet:Directory:SearchBase est requis en mode Ldap.");
        }

        if (Port is <= 0 or > 65535)
        {
            errors.Add("Guichet:Directory:Port doit être compris entre 1 et 65535.");
        }

        if (PageSize is < 1 or > 5000)
        {
            errors.Add("Guichet:Directory:PageSize doit être compris entre 1 et 5000.");
        }

        if (TimeoutSeconds is < 1 or > 120)
        {
            errors.Add("Guichet:Directory:TimeoutSeconds doit être compris entre 1 et 120.");
        }

        if (CacheSeconds is < 0 or > 86400)
        {
            errors.Add("Guichet:Directory:CacheSeconds doit être compris entre 0 et 86400.");
        }

        if (UseSsl && Port == 389)
        {
            errors.Add("Le port 389 est incohérent avec UseSsl=true ; utilisez 636 ou désactivez TLS.");
        }

        string[] authenticationTypes = ["Negotiate", "Basic", "Ntlm", "Digest", "External", "Anonymous"];
        if (!authenticationTypes.Contains(AuthenticationType, StringComparer.OrdinalIgnoreCase))
        {
            errors.Add(
                "Guichet:Directory:AuthenticationType doit être Negotiate, Basic, Ntlm, Digest, External ou Anonymous.");
        }

        if (AuthenticationType.Equals("Basic", StringComparison.OrdinalIgnoreCase) && !UseSsl)
        {
            errors.Add("L'authentification Basic exige UseSsl=true.");
        }

        return errors;
    }
}
