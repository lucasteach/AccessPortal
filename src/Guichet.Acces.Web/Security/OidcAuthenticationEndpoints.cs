using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;

namespace Guichet.Acces.Web.Security;

public static class OidcAuthenticationEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/connexion/oidc", async (HttpContext context, string? returnUrl) =>
        {
            var safeReturnUrl = NormalizeLocalReturnUrl(returnUrl);
            await context.ChallengeAsync(
                OpenIdConnectDefaults.AuthenticationScheme,
                new AuthenticationProperties { RedirectUri = safeReturnUrl });
        }).AllowAnonymous();

        app.MapPost("/deconnexion/oidc", async (HttpContext context) =>
        {
            await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            await context.SignOutAsync(
                OpenIdConnectDefaults.AuthenticationScheme,
                new AuthenticationProperties { RedirectUri = "/" });
        }).RequireAuthorization();
    }

    public static string NormalizeLocalReturnUrl(string? returnUrl)
    {
        if (string.IsNullOrWhiteSpace(returnUrl))
        {
            return "/";
        }

        var trimmed = returnUrl.Trim();
        if (!IsSafeLocalUrl(trimmed))
        {
            return "/";
        }

        // Vérification défensive contre l'encodage URL simple ou multiple (ex. /%2f/evil.com, /%252f/evil.com, /%5cevil.com).
        var decoded = trimmed;
        for (var pass = 0; pass < 3; pass++)
        {
            string next;
            try
            {
                next = Uri.UnescapeDataString(decoded);
            }
            catch (UriFormatException)
            {
                return "/";
            }

            if (string.Equals(next, decoded, StringComparison.Ordinal))
            {
                break;
            }

            decoded = next;
            if (!IsSafeLocalUrl(decoded))
            {
                return "/";
            }
        }

        return trimmed;
    }

    private static bool IsSafeLocalUrl(string candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate) || candidate.Any(char.IsControl))
        {
            return false;
        }

        if (!candidate.StartsWith('/')
            || candidate.StartsWith("//", StringComparison.Ordinal)
            || candidate.StartsWith("/\\", StringComparison.Ordinal))
        {
            return false;
        }

        var pathPart = candidate.Split(['?', '#'], 2)[0];
        return !pathPart.Contains('\\', StringComparison.Ordinal)
               && !pathPart.StartsWith("//", StringComparison.Ordinal);
    }
}
