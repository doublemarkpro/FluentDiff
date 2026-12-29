// Adapted from FluentGit 2432653, src/FluentGit.Core/DiffTokens.cs.
using System.Text.RegularExpressions;

namespace FluentDiff.Core;

public readonly record struct DiffSpan(int Start, int Length);
public sealed record InlineChanges(IReadOnlyList<DiffSpan> Removed, IReadOnlyList<DiffSpan> Added);

public static partial class DiffTokens
{
    [GeneratedRegex(@"[\p{L}\p{M}\p{N}_]+|\s+|[\uD800-\uDBFF][\uDC00-\uDFFF]|.")]
    private static partial Regex Words();

    public static InlineChanges Compare(string before, string after)
    {
        if (before == after) return new([], []);
        if (before.Length > 65536 || after.Length > 65536)
        {
            // A generated/minified line can contain millions of tokens. Bound allocations to the changed interval.
            var prefix = before.AsSpan().CommonPrefixLength(after);
            if (prefix > 0 && char.IsHighSurrogate(before[prefix - 1])) prefix--;
            int endA = before.Length, endB = after.Length;
            while (endA > prefix && endB > prefix && before[endA - 1] == after[endB - 1]) { endA--; endB--; }
            if (endA < before.Length && char.IsLowSurrogate(before[endA])) { endA++; endB++; }
            return new(endA > prefix ? [new(prefix, endA - prefix)] : [], endB > prefix ? [new(prefix, endB - prefix)] : []);
        }
        // Match.Value materializes a substring on every comparison. Comparing a
        // long identifier against thousands of tokens would do so in each LCS cell.
        var left = Tokens(before);
        var right = Tokens(after);
        bool Equal(int x, int y)
        {
            var l = left[x];
            var r = right[y];
            return l.Length == r.Length && before.AsSpan(l.Start, l.Length).SequenceEqual(after.AsSpan(r.Start, r.Length));
        }
        int start = 0, a = left.Count, b = right.Count;
        while (start < a && start < b && Equal(start, start)) start++;
        while (a > start && b > start && Equal(a - 1, b - 1)) { a--; b--; }
        var oldChanged = new bool[a - start];
        var newChanged = new bool[b - start];
        Array.Fill(oldChanged, true);
        Array.Fill(newChanged, true);
        // Keep the cost bounded for minified files. Common prefix/suffix tokens remain accurate in that case.
        if ((long)oldChanged.Length * newChanged.Length is > 0 and <= 65536)
        {
            var lengths = new int[oldChanged.Length + 1, newChanged.Length + 1];
            for (var i = oldChanged.Length - 1; i >= 0; i--)
                for (var j = newChanged.Length - 1; j >= 0; j--)
                    lengths[i, j] = Equal(start + i, start + j) ? 1 + lengths[i + 1, j + 1] :
                        Math.Max(lengths[i + 1, j], lengths[i, j + 1]);
            int x = 0, y = 0;
            while (x < oldChanged.Length && y < newChanged.Length)
            {
                if (Equal(start + x, start + y)) { oldChanged[x++] = false; newChanged[y++] = false; }
                else if (lengths[x + 1, y] >= lengths[x, y + 1]) x++;
                else y++;
            }
        }
        return new(Ranges(left, start, oldChanged), Ranges(right, start, newChanged));
    }

    private static List<DiffSpan> Tokens(string text)
    {
        var tokens = new List<DiffSpan>();
        foreach (var match in Words().EnumerateMatches(text)) tokens.Add(new(match.Index, match.Length));
        return tokens;
    }

    private static IReadOnlyList<DiffSpan> Ranges(List<DiffSpan> tokens, int start, bool[] changed)
    {
        var ranges = new List<DiffSpan>();
        for (var i = 0; i < changed.Length; i++)
        {
            if (!changed[i]) continue;
            var from = tokens[start + i].Start;
            while (i + 1 < changed.Length && changed[i + 1]) i++;
            var last = tokens[start + i];
            ranges.Add(new(from, last.Start + last.Length - from));
        }
        return ranges;
    }
}
