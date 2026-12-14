using System.Globalization;
using System.Text;

namespace Guichet.Acces.Application.Entra;

public static class AccessReviewCsv
{
    public static string Build(
        AccessReviewSummary review,
        IReadOnlyList<AccessReviewDecisionItem> decisions)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Revue;Périmètre;Échéance UTC;Identité;Nom affiché;Accès;Décision;Justification;Décideur;Date décision UTC");

        foreach (var item in decisions)
        {
            var fields = new[]
            {
                review.DisplayName,
                review.ScopeName,
                review.DueAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                item.PrincipalUpn,
                item.PrincipalDisplayName,
                item.AccessName,
                DecisionLabel(item.Decision),
                item.Justification ?? "",
                item.DecidedBy ?? "",
                item.DecidedAt?.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? ""
            };

            sb.AppendLine(string.Join(';', fields.Select(Escape)));
        }

        return sb.ToString();
    }

    public static string DecisionLabel(AccessReviewDecisionKind decision) => decision switch
    {
        AccessReviewDecisionKind.Approved => "Certifié",
        AccessReviewDecisionKind.Denied => "Révoqué",
        _ => "En attente"
    };

    private static string Escape(string value)
    {
        var sanitized = NeutralizeFormula(value);
        if (sanitized.Contains(';') || sanitized.Contains('"') || sanitized.Contains('\n') || sanitized.Contains('\r'))
        {
            return $"\"{sanitized.Replace("\"", "\"\"")}\"";
        }

        return sanitized;
    }

    private static string NeutralizeFormula(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        if (value[0] is '\t' or '\r' or '\n')
        {
            return "'" + value;
        }

        var index = 0;
        while (index < value.Length && char.IsWhiteSpace(value[index]))
        {
            index++;
        }

        return index < value.Length && value[index] is '=' or '+' or '-' or '@'
            ? "'" + value
            : value;
    }
}
