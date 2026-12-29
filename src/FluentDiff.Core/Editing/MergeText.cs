using System.Text;

namespace FluentDiff.Core;

public sealed partial class MergeSession
{
    /// <summary>Accept text from a control that collapses CRLF, LF and CR into one convention.</summary>
    public void EditNormalized(bool left, string text)
    {
        string current = left ? Left : Right;
        if (current == text) return;
        var comparison = TextComparer.Compare(current, text, new(IgnoreLineEndings: true));
        var rows = comparison.Rows;
        string preferred = DominantEnding(rows);
        var result = new StringBuilder(text.Length);
        foreach (var row in rows)
        {
            if (row.RightNumber == 0) continue;
            result.Append(row.Right);
            // No final separator is itself meaningful, even on a matching line.
            if (row.RightEnding.Length == 0) continue;
            bool preserved = row.Kind == TextChange.Equal && row.LeftEnding.Length != 0;
            Append(result, preserved ? row.LeftEnding : preferred, preserved);
        }
        Edit(left, result.ToString());
    }

    private static string DominantEnding(IReadOnlyList<TextDiffRow> rows)
    {
        int crlf = 0, lf = 0, cr = 0;
        foreach (var row in rows)
            switch (row.LeftEnding)
            {
                case "\r\n": crlf++; break;
                case "\n": lf++; break;
                case "\r": cr++; break;
            }
        // Prefer the first existing separator when multiple styles tie.
        int maximum = Math.Max(crlf, Math.Max(lf, cr));
        if (maximum != 0)
            foreach (var row in rows)
                if (row.LeftEnding switch
                    {
                        "\r\n" => crlf == maximum,
                        "\n" => lf == maximum,
                        "\r" => cr == maximum,
                        _ => false
                    }) return row.LeftEnding;
        return "\r\n";
    }

    // A line ending in CR followed by an empty LF line must not accidentally
    // turn into one CRLF. Extend one separator to retain both logical lines.
    private static void Append(StringBuilder result, ReadOnlySpan<char> part, bool preserveNext)
    {
        if (part.IsEmpty) return;
        if (result.Length != 0 && result[^1] == '\r' && part[0] == '\n')
            result.Append(preserveNext ? '\n' : '\r');
        result.Append(part);
    }
}
