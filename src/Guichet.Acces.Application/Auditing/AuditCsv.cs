using System.Globalization;
using System.Text;

namespace Guichet.Acces.Application.Auditing;

public static class AuditCsv
{
    private static readonly string[] FormulaPrefixes = ["=", "+", "-", "@"];

    public static string Build(IReadOnlyList<AuditEntry> entries)
    {
        var csv = new StringBuilder();
        csv.AppendLine(string.Join(';',
            "Horodatage UTC",
            "Acteur",
            "Action",
            "Groupe",
            "DN du groupe",
            "Cible",
            "DN de la cible",
            "Avant",
            "Après",
            "Motif",
            "Résultat",
            "Détail",
            "Empreinte précédente",
            "Empreinte"));

        foreach (var entry in entries)
        {
            csv.AppendLine(string.Join(';',
                Cell(entry.Timestamp.ToUniversalTime().ToString(
                    "yyyy-MM-dd HH:mm:ss 'UTC'",
                    CultureInfo.InvariantCulture)),
                Cell(entry.Actor),
                Cell(entry.Action),
                Cell(entry.GroupName),
                Cell(entry.GroupDistinguishedName),
                Cell(entry.Target),
                Cell(entry.TargetDistinguishedName),
                Cell(entry.Before),
                Cell(entry.After),
                Cell(entry.Reason),
                Cell(entry.Result),
                Cell(entry.Detail),
                Cell(entry.PreviousHash),
                Cell(entry.Hash)));
        }

        return csv.ToString();
    }

    private static string Cell(string? value)
    {
        var text = value ?? "";
        if (StartsFormula(text))
        {
            text = "'" + text;
        }

        return $"\"{text.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }

    private static bool StartsFormula(string text)
    {
        if (text.Length == 0)
        {
            return false;
        }

        if (text[0] is '\t' or '\r' or '\n')
        {
            return true;
        }

        var index = 0;
        while (index < text.Length && char.IsWhiteSpace(text[index]))
        {
            index++;
        }

        return index < text.Length
            && FormulaPrefixes.Any(prefix => text[index] == prefix[0]);
    }
}
