using Guichet.Acces.Application.Security;
using Microsoft.Extensions.Primitives;

namespace Guichet.Acces.Web.Security;

public sealed class ConfigurationUserProfileStore : IUserProfileStore, IDisposable
{
    private readonly IConfiguration _configuration;
    private readonly IDisposable _reloadSubscription;
    private volatile Dictionary<string, UserProfile> _lookup;

    public ConfigurationUserProfileStore(IConfiguration configuration)
    {
        _configuration = configuration;
        _lookup = BuildLookup(configuration);
        _reloadSubscription = ChangeToken.OnChange(
            () => _configuration.GetReloadToken(),
            () => _lookup = BuildLookup(_configuration));
    }

    public Task<UserProfile?> FindAsync(string identity, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(identity))
        {
            return Task.FromResult<UserProfile?>(null);
        }

        var lookup = _lookup;
        if (lookup.TryGetValue(identity, out var profile))
        {
            return Task.FromResult<UserProfile?>(profile);
        }

        var localPart = identity.Contains('\\')
            ? identity[(identity.LastIndexOf('\\') + 1)..]
            : identity;

        profile = lookup.Values.FirstOrDefault(candidate =>
            candidate.Email.Equals(identity, StringComparison.OrdinalIgnoreCase)
            || candidate.Email.Split('@')[0].Equals(localPart, StringComparison.OrdinalIgnoreCase));

        return Task.FromResult(profile);
    }

    public Task<IReadOnlyList<UserProfile>> ListAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<UserProfile> profiles = _lookup.Values
            .DistinctBy(profile => profile.Email, StringComparer.OrdinalIgnoreCase)
            .OrderBy(profile => profile.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return Task.FromResult(profiles);
    }

    public void Dispose() => _reloadSubscription.Dispose();

    private static Dictionary<string, UserProfile> BuildLookup(IConfiguration configuration)
    {
        var options = configuration
            .GetSection("Guichet:Users")
            .Get<Dictionary<string, UserProfileOptions>>() ?? [];

        var lookup = new Dictionary<string, UserProfile>(StringComparer.OrdinalIgnoreCase);

        foreach (var (identity, value) in options)
        {
            if (value is null)
            {
                continue;
            }

            var email = string.IsNullOrWhiteSpace(value.Email) ? identity : value.Email;
            var profile = new UserProfile(
                email,
                string.IsNullOrWhiteSpace(value.DisplayName) ? email : value.DisplayName,
                string.IsNullOrWhiteSpace(value.Initials) ? InitialsFrom(email) : value.Initials,
                new HashSet<string>(value.Roles, StringComparer.OrdinalIgnoreCase),
                new HashSet<string>(value.ManagedGroups, StringComparer.OrdinalIgnoreCase));

            lookup[identity] = profile;
            lookup[email] = profile;
        }

        return lookup;
    }

    private static string InitialsFrom(string email)
    {
        var local = email.Split('@')[0];
        var parts = local.Split(['.', '-', '_'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2
            ? string.Concat(parts.Take(2).Select(part => char.ToUpperInvariant(part[0])))
            : local.Length >= 2 ? local[..2].ToUpperInvariant() : local.ToUpperInvariant();
    }
}

public sealed class UserProfileOptions
{
    public string? Email { get; set; }
    public string DisplayName { get; set; } = "";
    public string Initials { get; set; } = "";
    public List<string> Roles { get; set; } = [];
    public List<string> ManagedGroups { get; set; } = [];
}
