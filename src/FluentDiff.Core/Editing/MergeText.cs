using System.Text;

namespace FluentDiff.Core;

public sealed partial class MergeSession
{
    /// <summary>Accept text from a control that collapses CRLF, LF and CR into one convention.</summary>
    public void EditNormalized(bool left, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        string current = left ? Left : Right;
        if (current == text || text.Length <= TextComparer.MaxFileBytes && SameEditorText(current, text)) return;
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

    // Opening and closing the editor often changes every CRLF to CR. Avoid a
    // full diff and a replacement document when no logical content changed.
    private static bool SameEditorText(ReadOnlySpan<char> current, ReadOnlySpan<char> edited)
    {
        while (!current.IsEmpty && !edited.IsEmpty)
        {
            int end = current.IndexOfAny('\r', '\n');
            if (end < 0) return current.SequenceEqual(edited);
            if (edited.Length <= end || edited[end] is not ('\r' or '\n') ||
                !current[..end].SequenceEqual(edited[..end])) return false;
            current = current[(end + (current[end..].StartsWith("\r\n") ? 2 : 1))..];
            edited = edited[(end + (edited[end..].StartsWith("\r\n") ? 2 : 1))..];
        }
        return current.IsEmpty && edited.IsEmpty;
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
