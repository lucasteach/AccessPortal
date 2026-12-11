using Guichet.Acces.Application.Compliance;
using Guichet.Acces.Application.Security;
using Guichet.Acces.Web.Configuration;

namespace Guichet.Acces.Web.Security;

public static class EvidenceExportEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/compliance/dossier.zip", async (
            DateTimeOffset? from,
            DateTimeOffset? to,
            string? campaignId,
            string? requestId,
            string? lang,
            EvidenceDossierService dossiers,
            ICurrentUserAccessor currentUserAccessor,
            PortalSettingsStore portalSettings,
            TimeProvider clock,
            CancellationToken cancellationToken) =>
        {
            var user = await currentUserAccessor.GetAsync(cancellationToken);
            if (user is null)
            {
                return Results.Unauthorized();
            }

            var now = clock.GetUtcNow();
            var start = from ?? now.AddDays(-90);
            var end = to ?? now;

            var package = await dossiers.GenerateAsync(
                new EvidenceDossierRequest(
                    start,
                    end,
                    campaignId,
                    requestId,
                    portalSettings.Current.OrganizationName,
                    lang ?? portalSettings.Current.DefaultLanguage),
                user.Email,
                cancellationToken);

            var zipBytes = package.BuildZipArchive();
            return Results.File(
                zipBytes,
                "application/zip",
                $"{package.DossierId.ToLowerInvariant()}.zip");
        })
        .RequireAuthorization("GuichetAuditor")
        .RequireRateLimiting("export");
    }
}
