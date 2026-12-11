using Guichet.Acces.Domain.AccessRequests;

namespace Guichet.Acces.Application.Itsm;

public sealed class ItsmOptions
{
    public bool Enabled { get; set; }

    public ItsmProvider Provider { get; set; } = ItsmProvider.None;

    public string? BaseUrl { get; set; }

    public string? Username { get; set; }

    public string? ApiToken { get; set; }

    public int TimeoutSeconds { get; set; } = 10;

    public bool RequireRequesterMatch { get; set; } = true;

    public bool RequireTicketForHighRisk { get; set; }

    public List<string> RequiredTicketScopePatterns { get; set; } = [];

    public List<string> AllowedOpenStates { get; set; } =
    [
        "New",
        "Open",
        "In Progress",
        "Assess",
        "Authorize",
        "Scheduled",
        "Implement",
        "Approved",
        "Waiting for support",
        "Waiting for approval",
        "Work in Progress",
        "1",
        "2",
        "-5",
        "-4",
        "-3",
        "-2",
        "-1"
    ];

    public bool RequiresTicket(string scope, RequestRisk risk)
    {
        if (!Enabled)
        {
            return false;
        }

        if (RequireTicketForHighRisk && risk == RequestRisk.High)
        {
            return true;
        }

        foreach (var raw in RequiredTicketScopePatterns)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var pattern = raw.Trim();
            if (pattern == "*")
            {
                return true;
            }

            if (pattern.EndsWith('*')
                && scope.StartsWith(pattern[..^1], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (scope.Equals(pattern, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public bool IsStateAllowed(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            return false;
        }

        return AllowedOpenStates.Any(allowed =>
            allowed.Equals(status.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public IReadOnlyList<string> Validate()
    {
        if (!Enabled)
        {
            return [];
        }

        var errors = new List<string>();

        if (Provider == ItsmProvider.None)
        {
            errors.Add("Guichet:Itsm:Provider doit être ServiceNow ou JiraServiceManagement lorsque ITSM est activé.");
        }

        if (string.IsNullOrWhiteSpace(BaseUrl)
            || !Uri.TryCreate(BaseUrl.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps)
        {
            errors.Add("Guichet:Itsm:BaseUrl doit être une URL HTTPS absolue valide lorsque ITSM est activé.");
        }

        if (string.IsNullOrWhiteSpace(ApiToken))
        {
            errors.Add("Guichet:Itsm:ApiToken est requis lorsque ITSM est activé.");
        }

        if (TimeoutSeconds is < 1 or > 120)
        {
            errors.Add("Guichet:Itsm:TimeoutSeconds doit être compris entre 1 et 120.");
        }

        return errors;
    }
}
