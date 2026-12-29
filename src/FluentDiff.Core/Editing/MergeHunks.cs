using System.Text;

namespace FluentDiff.Core;

public sealed partial class MergeSession
{
    public void CopyHunk(TextComparison comparison, int hunk, bool toLeft)
    {
        ArgumentNullException.ThrowIfNull(comparison);
        ArgumentOutOfRangeException.ThrowIfNegative(hunk);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(hunk, comparison.Hunks.Count);
        Copy(comparison, hunk, hunk + 1, toLeft);
    }

    public void CopyAll(TextComparison comparison, bool toLeft)
    {
        ArgumentNullException.ThrowIfNull(comparison);
        Copy(comparison, 0, comparison.Hunks.Count, toLeft);
    }

    // Adapted from FluentGit 2432653, ChangesConflict.Preview: splice untouched
    // spans with selected resolutions. Use the two original UTF-16 offsets
    // instead of parsing conflict markers or round-tripping a Git patch.
    private void Copy(TextComparison comparison, int first, int limit, bool toLeft)
    {
        ValidateSnapshot(comparison);
        if (first == limit) return;
        string target = toLeft ? Left : Right;
        string source = toLeft ? Right : Left;
        var rows = comparison.Rows;
        var result = new StringBuilder(target.Length);
        int cursor = 0;
        for (int i = first; i < limit; i++)
        {
            int start = comparison.Hunks[i], end = start + 1;
            while (end < rows.Count && rows[end].Kind != TextChange.Equal) end++;
            // Anchors are present on both sides even for a pure insert or delete.
            var before = start == 0 ? null : rows[start - 1];
            var after = end == rows.Count ? null : rows[end];
            int from = before == null ? 0 : AfterLine(before, !toLeft);
            int stop = after == null ? source.Length : Offset(after, !toLeft);
            int prefix = before == null ? 0 : AfterLine(before, toLeft);

            // Ignoring end-of-line differences may align an unterminated last
            // line with a terminated one. Carry its separator with the suffix
            // being inserted or removed. Never erase a real empty line.
            if (before != null && after == null)
            {
                string join = Ending(before, !toLeft);
                string old = Ending(before, toLeft);
                if (from < stop && old.Length == 0) from -= join.Length;
                else if (from == stop && join.Length == 0 && Content(before, toLeft).Length != 0)
                    prefix -= old.Length;
            }

            Append(result, target.AsSpan(cursor, prefix - cursor), false);
            Append(result, source.AsSpan(from, stop - from), true);
            cursor = after == null ? target.Length : Offset(after, toLeft);
            // With trailing whitespace ignored, a blank LF line may align
            // with a space-only LF line. After a copied CR, retain that source
            // separator whitespace to avoid collapsing two line endings into
            // one CRLF or introducing an unrequested CRLF change. A regex
            // can align an empty line with arbitrary content. Never import
            // that ignored content into untouched context.
            if (after != null && result.Length > 0 && result[^1] == '\r' &&
                target[cursor] == '\n' && Ending(after, !toLeft) == "\n" &&
                string.IsNullOrWhiteSpace(Content(after, !toLeft)))
                result.Append(Content(after, !toLeft));
        }
        Append(result, target.AsSpan(cursor), false);
        Edit(toLeft, result.ToString());
    }

    private static string Content(TextDiffRow r, bool left) => left ? r.Left : r.Right;
    private static string Ending(TextDiffRow r, bool left) => left ? r.LeftEnding : r.RightEnding;
    private static int Offset(TextDiffRow r, bool left) => left ? r.LeftOffset : r.RightOffset;
    private static int AfterLine(TextDiffRow r, bool left) =>
        Offset(r, left) + Content(r, left).Length + Ending(r, left).Length;

    // The result might come from an earlier async comparison. Check every
    // source span, including ignored context and endings, before applying it.
    private void ValidateSnapshot(TextComparison comparison)
    {
        static InvalidOperationException Stale() => new("比较结果与当前文本不匹配，请重新比较后再复制。");
        static void Check(string text, TextDiffRow row, bool left, ref int position, ref int number)
        {
            int sourceNumber = left ? row.LeftNumber : row.RightNumber;
            int sourceOffset = Offset(row, left);
            string value = Content(row, left), ending = Ending(row, left);
            if (sourceNumber == 0)
            {
                if (sourceOffset != -1 || value.Length != 0 || ending.Length != 0) throw Stale();
                return;
            }
            if (sourceNumber != ++number || sourceOffset != position || (value.Length == 0 && ending.Length == 0) ||
                !text.AsSpan(position).StartsWith(value.AsSpan()) ||
                !text.AsSpan(position + value.Length).StartsWith(ending.AsSpan())) throw Stale();
            position += value.Length + ending.Length;
        }

        int a = 0, b = 0, n = 0, m = 0, hunk = 0;
        bool inside = false;
        for (int i = 0; i < comparison.Rows.Count; i++)
        {
            var row = comparison.Rows[i];
            Check(Left, row, true, ref a, ref n);
            Check(Right, row, false, ref b, ref m);
            if (row.Kind switch
                {
                    TextChange.Added => row.LeftNumber != 0 || row.RightNumber == 0,
                    TextChange.Removed => row.LeftNumber == 0 || row.RightNumber != 0,
                    TextChange.Equal or TextChange.Modified => row.LeftNumber == 0 || row.RightNumber == 0,
                    _ => true
                }) throw Stale();
            bool changed = row.Kind != TextChange.Equal;
            if (changed && !inside && (hunk >= comparison.Hunks.Count || comparison.Hunks[hunk++] != i))
                throw Stale();
            inside = changed;
        }
        if (a != Left.Length || b != Right.Length || hunk != comparison.Hunks.Count) throw Stale();
    }
}
