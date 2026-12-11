using System.Globalization;
using System.Text;

namespace Guichet.Acces.Application.Compliance;

/// <summary>
/// Générateur PDF 1.4 autonome sans dépendance native externe (compatible Linux, macOS et Windows).
/// </summary>
public static class MinimalPdfBuilder
{
    private const int LinesPerPage = 44;

    public static byte[] Build(string title, IReadOnlyList<string> lines)
    {
        var allLines = new List<string> { title, new string('-', Math.Min(78, Math.Max(20, title.Length))) };
        foreach (var raw in lines)
        {
            foreach (var wrapped in WrapLine(raw ?? string.Empty, 86))
            {
                allLines.Add(wrapped);
            }
        }

        var pages = new List<List<string>>();
        for (var i = 0; i < allLines.Count; i += LinesPerPage)
        {
            pages.Add(allLines.Skip(i).Take(LinesPerPage).ToList());
        }

        if (pages.Count == 0)
        {
            pages.Add([title]);
        }

        using var ms = new MemoryStream();
        var encoding = Encoding.Latin1;
        var offsets = new List<long> { 0 };

        void WriteAscii(string text)
        {
            var bytes = encoding.GetBytes(text);
            ms.Write(bytes, 0, bytes.Length);
        }

        void BeginObject(int objectNumber)
        {
            offsets.Add(ms.Position);
            WriteAscii($"{objectNumber} 0 obj\n");
        }

        WriteAscii("%PDF-1.4\n%\xE2\xE3\xCF\xD3\n");

        // 1: Catalog, 2: Pages, 3: Font (Helvetica), puis paires (Page, Content) pour chaque page.
        var pageObjectNumbers = new List<int>(pages.Count);
        for (var p = 0; p < pages.Count; p++)
        {
            pageObjectNumbers.Add(4 + (p * 2));
        }

        BeginObject(1);
        WriteAscii("<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");

        BeginObject(2);
        var kids = string.Join(" ", pageObjectNumbers.Select(n => $"{n} 0 R"));
        WriteAscii($"<< /Type /Pages /Kids [{kids}] /Count {pages.Count} >>\nendobj\n");

        BeginObject(3);
        WriteAscii("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>\nendobj\n");

        for (var p = 0; p < pages.Count; p++)
        {
            var pageObj = 4 + (p * 2);
            var contentObj = pageObj + 1;

            BeginObject(pageObj);
            WriteAscii(
                $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] "
                + $"/Resources << /Font << /F1 3 0 R >> >> /Contents {contentObj} 0 R >>\nendobj\n");

            var streamBuilder = new StringBuilder();
            streamBuilder.Append("BT\n/F1 10 Tf\n14 TL\n45 750 Td\n");
            var pageLines = pages[p];
            for (var lineIdx = 0; lineIdx < pageLines.Count; lineIdx++)
            {
                var escaped = EscapePdfText(pageLines[lineIdx]);
                if (lineIdx == 0)
                {
                    streamBuilder.Append($"({escaped}) Tj\n");
                }
                else
                {
                    streamBuilder.Append($"T* ({escaped}) Tj\n");
                }
            }

            streamBuilder.Append($"T* (Page {p + 1}/{pages.Count}) Tj\nET\n");
            var streamBytes = encoding.GetBytes(streamBuilder.ToString());

            BeginObject(contentObj);
            WriteAscii($"<< /Length {streamBytes.Length} >>\nstream\n");
            ms.Write(streamBytes, 0, streamBytes.Length);
            WriteAscii("endstream\nendobj\n");
        }

        var xrefPosition = ms.Position;
        WriteAscii($"xref\n0 {offsets.Count}\n");
        WriteAscii("0000000000 65535 f \n");
        for (var i = 1; i < offsets.Count; i++)
        {
            WriteAscii(string.Format(CultureInfo.InvariantCulture, "{0:D10} 00000 n \n", offsets[i]));
        }

        WriteAscii(
            $"trailer\n<< /Size {offsets.Count} /Root 1 0 R >>\nstartxref\n{xrefPosition}\n%%EOF\n");

        return ms.ToArray();
    }

    private static IEnumerable<string> WrapLine(string line, int maxWidth)
    {
        if (line.Length <= maxWidth)
        {
            yield return line;
            yield break;
        }

        var cursor = 0;
        while (cursor < line.Length)
        {
            var len = Math.Min(maxWidth, line.Length - cursor);
            yield return line.Substring(cursor, len);
            cursor += len;
        }
    }

    private static string EscapePdfText(string input)
    {
        var sb = new StringBuilder(input.Length + 8);
        foreach (var ch in input)
        {
            var safe = ch <= 0xFF ? ch : '?';
            switch (safe)
            {
                case '\\':
                    sb.Append("\\\\");
                    break;
                case '(':
                    sb.Append("\\(");
                    break;
                case ')':
                    sb.Append("\\)");
                    break;
                case '\r':
                case '\n':
                    sb.Append(' ');
                    break;
                default:
                    sb.Append(safe);
                    break;
            }
        }

        return sb.ToString();
    }
}
