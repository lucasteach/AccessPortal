using System.Security.Claims;
using Guichet.Acces.Application.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Web.Security;

public sealed class ProfileRoleClaimsTransformation(
    IUserProfileStore profiles,
    IOptionsMonitor<RoleGroupOptions> roleGroups,
    IOptions<GuichetAuthenticationOptions>? authOptions = null) : IClaimsTransformation
{
    public async Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
    {
        if (principal.Identity?.IsAuthenticated != true)
        {
            return principal;
        }

        var rolesToAdd = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var identity = principal.FindFirst(ClaimTypes.Email)?.Value
                       ?? principal.FindFirst("email")?.Value
                       ?? principal.FindFirst("preferred_username")?.Value
                       ?? principal.FindFirst("upn")?.Value
                       ?? principal.FindFirst(ClaimTypes.Name)?.Value
                       ?? principal.Identity.Name;

        if (!string.IsNullOrWhiteSpace(identity))
        {
            var profile = await profiles.FindAsync(identity);
            if (profile is not null)
            {
                rolesToAdd.UnionWith(profile.Roles);
            }
        }

        var oidc = authOptions?.Value.Oidc;
        var extraGroupClaim = string.IsNullOrWhiteSpace(oidc?.GroupClaimType) ? "groups" : oidc.GroupClaimType.Trim();
        var extraRoleClaim = string.IsNullOrWhiteSpace(oidc?.RoleClaimType) ? "roles" : oidc.RoleClaimType.Trim();

        foreach (var (role, groups) in roleGroups.CurrentValue.Mappings())
        {
            if (groups.Any(group =>
                    !string.IsNullOrWhiteSpace(group)
                    && IsMemberOfGroup(principal, group.Trim(), extraGroupClaim, extraRoleClaim)))
            {
                rolesToAdd.Add(role);
            }
        }

        // Prise en charge directe des rôles applicatifs OIDC / Entra ID (ex. claim "roles" = "Proprietaire").
        foreach (var claim in principal.Claims)
        {
            if (string.Equals(claim.Type, extraRoleClaim, StringComparison.OrdinalIgnoreCase)
                || string.Equals(claim.Type, "roles", StringComparison.OrdinalIgnoreCase))
            {
                var matched = MatchKnownRole(claim.Value);
                if (matched is not null)
                {
                    rolesToAdd.Add(matched);
                }
            }
        }

        if (rolesToAdd.Count == 0)
        {
            return principal;
        }

        var claims = principal.Claims.ToList();
        var added = false;

        foreach (var role in rolesToAdd)
        {
            if (!claims.Any(claim =>
                    claim.Type == ClaimTypes.Role
                    && string.Equals(claim.Value, role, StringComparison.OrdinalIgnoreCase)))
            {
                claims.Add(new Claim(ClaimTypes.Role, role));
                added = true;
            }
        }

        if (!added)
        {
            return principal;
        }

        var nameClaimType = (principal.Identity as ClaimsIdentity)?.NameClaimType ?? ClaimTypes.Name;
        var transformed = new ClaimsIdentity(
            claims,
            principal.Identity.AuthenticationType,
            nameClaimType,
            ClaimTypes.Role);

        return new ClaimsPrincipal(transformed);
    }

    private static bool IsMemberOfGroup(
        ClaimsPrincipal principal,
        string group,
        string groupClaimType,
        string roleClaimType)
    {
        if (principal.IsInRole(group))
        {
            return true;
        }

        foreach (var claim in principal.Claims)
        {
            if ((claim.Type is ClaimTypes.Role or ClaimTypes.GroupSid or "groups" or "roles"
                 || string.Equals(claim.Type, groupClaimType, StringComparison.OrdinalIgnoreCase)
                 || string.Equals(claim.Type, roleClaimType, StringComparison.OrdinalIgnoreCase))
                && string.Equals(claim.Value, group, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string? MatchKnownRole(string value)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return null;
        }

        if (trimmed.Equals(AppRoles.Requester, StringComparison.OrdinalIgnoreCase))
        {
            return AppRoles.Requester;
        }

        if (trimmed.Equals(AppRoles.Approver, StringComparison.OrdinalIgnoreCase))
        {
            return AppRoles.Approver;
        }

        if (trimmed.Equals(AppRoles.Owner, StringComparison.OrdinalIgnoreCase))
        {
            return AppRoles.Owner;
        }

        if (trimmed.Equals(AppRoles.Auditor, StringComparison.OrdinalIgnoreCase))
        {
            return AppRoles.Auditor;
        }

        return null;
    }
}
