using System.Globalization;
using System.Text;

namespace Guichet.Acces.Application.Imports;

public sealed record CsvRecord(int Line, IReadOnlyList<string> Fields);

public sealed record CsvDocument(
    char Delimiter,
    IReadOnlyList<string> Header,
    IReadOnlyList<CsvRecord> Records);

public sealed record CsvParseResult(CsvDocument? Document, string? Error)
{
    public static CsvParseResult Success(CsvDocument document) => new(document, null);

    public static CsvParseResult Failure(string error) => new(null, error);
}

public static class BulkImportCsv
{
    private static readonly string[] ActionColumns = ["action", "operation"];
    private static readonly string[] GroupColumns = ["groupe", "group"];
    private static readonly string[] MemberColumns = ["membre", "member", "compte", "identite"];
    private static readonly string[] ReasonColumns = ["motif", "reason", "justification"];

    public static CsvParseResult Parse(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return CsvParseResult.Failure("Le fichier CSV est vide.");
        }

        var normalized = content.TrimStart('\uFEFF');
        var delimiter = DetectDelimiter(normalized);
        var (records, unclosedQuote) = ReadRecords(normalized, delimiter);

        if (unclosedQuote)
        {
            return CsvParseResult.Failure("Le fichier CSV contient un guillemet non fermé.");
        }

        var nonEmpty = records
            .Where(record => record.Fields.Any(field => !string.IsNullOrWhiteSpace(field)))
            .ToArray();

        if (nonEmpty.Length == 0)
        {
            return CsvParseResult.Failure("Le fichier CSV ne contient aucune ligne.");
        }

        var header = nonEmpty[0].Fields.Select(NormalizeHeader).ToArray();
        var actionIndex = FindColumn(header, ActionColumns);
        var groupIndex = FindColumn(header, GroupColumns);
        var memberIndex = FindColumn(header, MemberColumns);
        var reasonIndex = FindColumn(header, ReasonColumns);

        if (actionIndex < 0 || groupIndex < 0 || memberIndex < 0 || reasonIndex < 0)
        {
            return CsvParseResult.Failure(
                "En-tête invalide. Colonnes requises : action, groupe, membre, motif.");
        }

        var document = new CsvDocument(
            delimiter,
            header,
            nonEmpty.Skip(1).ToArray());

        return CsvParseResult.Success(document);
    }

    public static BulkImportAction? ParseAction(string value) =>
        NormalizeHeader(value) switch
        {
            "ajouter" or "ajout" or "add" or "+" or "a" => BulkImportAction.Add,
            "retirer" or "retrait" or "remove" or "delete" or "-" or "r" => BulkImportAction.Remove,
            _ => null
        };

    private static char DetectDelimiter(string content)
    {
        var firstLine = content.Split('\n', 2)[0];
        var semicolons = firstLine.Count(character => character == ';');
        var commas = firstLine.Count(character => character == ',');
        return semicolons > commas ? ';' : ',';
    }

    private static (IReadOnlyList<CsvRecord> Records, bool UnclosedQuote) ReadRecords(
        string content,
        char delimiter)
    {
        var records = new List<CsvRecord>();
        var fields = new List<string>();
        var field = new StringBuilder();
        var line = 1;
        var recordLine = 1;
        var inQuotes = false;

        for (var index = 0; index < content.Length; index++)
        {
            var character = content[index];

            if (inQuotes)
            {
                if (character == '"')
                {
                    if (index + 1 < content.Length && content[index + 1] == '"')
                    {
                        field.Append('"');
                        index++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    if (character == '\n')
                    {
                        line++;
                    }

                    field.Append(character);
                }

                continue;
            }

            if (character == '"' && field.Length == 0)
            {
                inQuotes = true;
            }
            else if (character == delimiter)
            {
                fields.Add(field.ToString());
                field.Clear();
            }
            else if (character == '\n')
            {
                fields.Add(field.ToString());
                field.Clear();
                records.Add(new CsvRecord(recordLine, fields.ToArray()));
                fields.Clear();
                line++;
                recordLine = line;
            }
            else if (character != '\r')
            {
                field.Append(character);
            }
        }

        if (field.Length > 0 || fields.Count > 0)
        {
            fields.Add(field.ToString());
            records.Add(new CsvRecord(recordLine, fields.ToArray()));
        }

        return (records, inQuotes);
    }

    private static int FindColumn(IReadOnlyList<string> header, params string[] names)
    {
        for (var index = 0; index < header.Count; index++)
        {
            if (names.Contains(header[index], StringComparer.Ordinal))
            {
                return index;
            }
        }

        return -1;
    }

    private static string NormalizeHeader(string value)
    {
        var decomposed = value.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);

        foreach (var character in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
            {
                builder.Append(character);
            }
        }

        return builder.ToString().Normalize(NormalizationForm.FormC);
    }
}
