using System.Security.Claims;
using Guichet.Acces.Application.Directory;
using Guichet.Acces.Application.Security;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Web.Security;

public sealed class AuthenticationStateCurrentUserAccessor(
    AuthenticationStateProvider authenticationStateProvider,
    IUserProfileStore profiles,
    IHttpContextAccessor httpContextAccessor,
    IDirectoryGroupReader directoryReader,
    IOptions<DirectoryOptions> directoryOptions) : ICurrentUserAccessor
{
    private static readonly HashSet<string> KnownAppRoles = new(
        [AppRoles.Owner, AppRoles.Approver, AppRoles.Auditor, AppRoles.Requester],
        StringComparer.OrdinalIgnoreCase);

    public async Task<CurrentUserContext?> GetAsync(CancellationToken cancellationToken = default)
    {
        var principal = httpContextAccessor.HttpContext?.User;

        if (principal?.Identity?.IsAuthenticated != true)
        {
            try
            {
                principal = (await authenticationStateProvider.GetAuthenticationStateAsync()).User;
            }
            catch (InvalidOperationException)
            {
                principal = null;
            }
        }

        if (principal?.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        var identity = principal.FindFirst(ClaimTypes.Email)?.Value
                       ?? principal.FindFirst("email")?.Value
                       ?? principal.FindFirst("preferred_username")?.Value
                       ?? principal.FindFirst("upn")?.Value
                       ?? principal.FindFirst(ClaimTypes.Name)?.Value
                       ?? principal.Identity.Name;

        if (string.IsNullOrWhiteSpace(identity))
        {
            return null;
        }

        var profile = await profiles.FindAsync(identity, cancellationToken);
        var roles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (profile is not null)
        {
            roles.UnionWith(profile.Roles);
        }

        foreach (var roleClaim in principal.FindAll(ClaimTypes.Role))
        {
            if (KnownAppRoles.Contains(roleClaim.Value))
            {
                roles.Add(roleClaim.Value);
            }
        }

        if (profile is null && roles.Count == 0)
        {
            return null;
        }

        var managedGroups = profile is not null
            ? new HashSet<string>(profile.ManagedGroups, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (directoryOptions.Value.Mode == DirectoryMode.Ldap)
        {
            var ldapGroups = await directoryReader.GetManagedGroupsAsync(identity, cancellationToken);
            managedGroups.UnionWith(ldapGroups);
        }

        if (profile is not null)
        {
            return new CurrentUserContext(
                profile.Email,
                profile.DisplayName,
                profile.Initials,
                roles,
                managedGroups);
        }

        var email = principal.FindFirst(ClaimTypes.Email)?.Value
                    ?? principal.FindFirst("email")?.Value
                    ?? identity;
        var displayName = DisplayNameFrom(principal, identity);

        return new CurrentUserContext(
            email,
            displayName,
            InitialsFrom(displayName),
            roles,
            managedGroups);
    }

    private static string DisplayNameFrom(ClaimsPrincipal principal, string fallback)
    {
        var givenName = principal.FindFirst(ClaimTypes.GivenName)?.Value
                        ?? principal.FindFirst("given_name")?.Value;
        var surname = principal.FindFirst(ClaimTypes.Surname)?.Value
                      ?? principal.FindFirst("family_name")?.Value;
        if (!string.IsNullOrWhiteSpace(givenName) && !string.IsNullOrWhiteSpace(surname))
        {
            return $"{givenName.Trim()} {surname.Trim()}";
        }

        var nameClaim = principal.FindFirst("name")?.Value;
        if (!string.IsNullOrWhiteSpace(nameClaim))
        {
            return nameClaim.Trim();
        }

        var local = fallback.Contains('\\')
            ? fallback[(fallback.LastIndexOf('\\') + 1)..]
            : fallback.Split('@')[0];

        return string.IsNullOrWhiteSpace(local) ? fallback : local;
    }

    private static string InitialsFrom(string value)
    {
        var local = value.Split('@')[0];
        var parts = local.Split([' ', '.', '-', '_'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2
            ? string.Concat(parts.Take(2).Select(part => char.ToUpperInvariant(part[0])))
            : local.Length >= 2 ? local[..2].ToUpperInvariant() : local.ToUpperInvariant();
    }
}
