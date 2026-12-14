using System.Globalization;
using System.Text;
using Guichet.Acces.Application.Auditing;

namespace Guichet.Acces.Web.Security;

public static class AuditExportEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/audit/export.csv", ExportAsync)
            .RequireAuthorization("GuichetAuditor")
            .RequireRateLimiting("export");
    }

    private static async Task<IResult> ExportAsync(
        HttpContext context,
        IAuditLog audit,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var query = context.Request.Query;
        var filter = new AuditFilter(
            Actor: query["acteur"],
            GroupName: query["groupe"],
            From: ParseDay(query["du"], endOfDay: false),
            ToExclusive: ParseDay(query["au"], endOfDay: true),
            Result: query["resultat"],
            Action: query["action"]);

        var entries = await audit.QueryAsync(filter, 0, cancellationToken);
        var csv = AuditCsv.Build(entries);
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv)).ToArray();
        var fileName = $"journal-audit-{clock.GetUtcNow():yyyyMMdd-HHmmss}.csv";

        return Results.File(bytes, "text/csv; charset=utf-8", fileName);
    }

    private static DateTimeOffset? ParseDay(string? value, bool endOfDay)
    {
        if (!DateOnly.TryParseExact(
                value,
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var day))
        {
            return null;
        }

        var date = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        return new DateTimeOffset(endOfDay ? date.AddDays(1) : date);
    }
}
