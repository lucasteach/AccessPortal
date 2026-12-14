using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;

namespace Guichet.Acces.Web.Security;

public sealed class GuichetAuthorizationResultHandler : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler _default = new();

    public async Task HandleAsync(
        RequestDelegate next,
        HttpContext context,
        AuthorizationPolicy policy,
        PolicyAuthorizationResult authorizeResult)
    {
        if (authorizeResult.Forbidden && context.User.Identity?.IsAuthenticated == true)
        {
            if (IsExportEndpoint(context.Request.Path))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            context.Response.Redirect("/acces-refuse");
            return;
        }

        await _default.HandleAsync(next, context, policy, authorizeResult);
    }

    private static bool IsExportEndpoint(PathString path)
    {
        var value = path.Value;
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        return value.Equals("/audit/export.csv", StringComparison.OrdinalIgnoreCase)
            || value.Equals("/compliance/dossier.zip", StringComparison.OrdinalIgnoreCase)
            || (value.StartsWith("/revues-acces/", StringComparison.OrdinalIgnoreCase)
                && value.EndsWith("/export.csv", StringComparison.OrdinalIgnoreCase));
    }
}
