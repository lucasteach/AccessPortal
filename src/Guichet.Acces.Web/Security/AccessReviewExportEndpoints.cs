using System.Text;
using Guichet.Acces.Application.Entra;

namespace Guichet.Acces.Web.Security;

public static class AccessReviewExportEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/revues-acces/{reviewId}/export.csv", ExportAsync)
            .RequireAuthorization("GuichetGovernance")
            .RequireRateLimiting("export");
    }

    private static async Task<IResult> ExportAsync(
        string reviewId,
        EntraGovernanceService entra,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        if (!entra.IsEnabled)
        {
            return Results.NotFound("Le module Entra ID est désactivé.");
        }

        var (review, csv) = await entra.ExportReviewEvidenceCsvAsync(reviewId, cancellationToken);
        if (review is null)
        {
            return Results.NotFound("Revue d'accès introuvable.");
        }

        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv)).ToArray();
        var fileName = $"revue-acces-{review.Id}-{clock.GetUtcNow():yyyyMMdd-HHmmss}.csv";
        return Results.File(bytes, "text/csv; charset=utf-8", fileName);
    }
}
