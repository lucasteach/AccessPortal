using System.Security.Claims;
using Guichet.Acces.Application.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace Guichet.Acces.Web.Testing;

public static class TestAuthenticationEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/test/connexion/{persona}", (Delegate)SignInAsync).AllowAnonymous();
        app.MapGet("/test/deconnexion", (Delegate)SignOutAsync).AllowAnonymous();
    }

    private static async Task<IResult> SignInAsync(
        string persona,
        string? returnUrl,
        HttpContext context,
        IUserProfileStore profiles)
    {
        var selected = TestPersonas.Find(persona);
        if (selected is null)
        {
            return Results.NotFound("Utilisateur de démonstration introuvable.");
        }

        var profile = await profiles.FindAsync(selected.Email, context.RequestAborted);
        if (profile is null)
        {
            return Results.NotFound("Profil de démonstration introuvable.");
        }

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, profile.Email),
            new(ClaimTypes.Name, profile.DisplayName),
            new(ClaimTypes.Email, profile.Email)
        };

        claims.AddRange(profile.Roles.Select(role => new Claim(ClaimTypes.Role, role)));

        var identity = new ClaimsIdentity(
            claims,
            CookieAuthenticationDefaults.AuthenticationScheme);

        await context.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(identity));

        var defaultTarget = profile.Roles.Contains(AppRoles.Approver)
                            || profile.Roles.Contains(AppRoles.Owner)
                            || profile.Roles.Contains(AppRoles.Auditor)
            ? "/approbations"
            : "/tableau-de-bord";
        var redirect = IsLocal(returnUrl) ? returnUrl! : defaultTarget;
        return Results.Redirect(redirect);
    }

    private static bool IsLocal(string? returnUrl) =>
        !string.IsNullOrWhiteSpace(returnUrl)
        && returnUrl.StartsWith('/')
        && !returnUrl.StartsWith("//")
        && !returnUrl.StartsWith("/\\");

    private static async Task<IResult> SignOutAsync(HttpContext context)
    {
        await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return Results.Redirect("/connexion");
    }
}
