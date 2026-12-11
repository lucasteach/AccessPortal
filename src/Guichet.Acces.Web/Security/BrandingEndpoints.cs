using Guichet.Acces.Web.Configuration;

namespace Guichet.Acces.Web.Security;

public static class BrandingEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/branding/logo", (HttpContext context, PortalSettingsStore store) =>
            ServeLogo(context, store, isDark: false))
            .RequireAuthorization("GuichetUser");

        app.MapGet("/branding/logo-dark", (HttpContext context, PortalSettingsStore store) =>
            ServeLogo(context, store, isDark: true))
            .RequireAuthorization("GuichetUser");
    }

    private static IResult ServeLogo(HttpContext context, PortalSettingsStore store, bool isDark)
    {
        var logo = store.ResolveLogo(isDark);
        if (logo is null)
        {
            return Results.NotFound();
        }

        context.Response.Headers.CacheControl = "public, max-age=300";
        if (string.Equals(logo.ContentType, "image/svg+xml", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.Headers["Content-Security-Policy"] = "sandbox";
        }

        return Results.Bytes(logo.Bytes, logo.ContentType);
    }
}
