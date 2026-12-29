using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace FluentDiff.Core;

// A single interning table and match budget cover both inputs. LineAlignment
// only sees these IDs. TextDiffRow still points at the full original line.
internal sealed class TextKeys(TextOptions options)
{
    private readonly Dictionary<string, int> _ids = new(options.IgnoreCase
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly Regex? _ignore = Compile(options.IgnorePattern, options.IgnoreCase);
    private int _matchesRemaining = 4_000_000;
    private long _ticksRemaining = 5 * Stopwatch.Frequency;
    internal int Count => _ids.Count;

    // As in FluentGit 2432653 BuildMatrixStore.PrivateArgument, use a
    // culture-independent, non-backtracking engine. Do not retry unsafe syntax
    // with an unbounded engine or include the user's expression in an error.
    internal static Regex? Compile(string pattern, bool ignoreCase)
    {
        if (pattern == "") return null;
        if (pattern == null || pattern.Length > 512 || pattern.IndexOfAny(['\0', '\r', '\n']) >= 0)
            throw new ArgumentException("忽略正则须为单行，最多 512 个字符。");
        var flags = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;
        if (ignoreCase) flags |= RegexOptions.IgnoreCase;
        try { return new Regex(pattern, flags, TimeSpan.FromMilliseconds(200)); }
        catch (RegexParseException ex)
        {
            throw new ArgumentException($"忽略正则在第 {Math.Max(1, ex.Offset)} 个字符附近有误，请检查括号、转义及重复次数。");
        }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException or OverflowException)
        {
            throw new ArgumentException("忽略正则过于复杂或含不支持的语法。请减少重复次数，移除前后查找和反向引用。");
        }
    }

    public int Intern(string source, int start, int length, CancellationToken token, out string line)
    {
        // Reuse the stored spelling for identical source lines, including across
        // files. A normalized match alone must never replace the original text.
        if (_ignore == null && !options.IgnoreTrailingWhitespace && !options.IgnoreWhitespace && !options.IgnoreCase)
        {
            if (_ids.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(source.AsSpan(start, length),
                    out string? existing, out int known))
            {
                line = existing;
                return known;
            }
            line = source.Substring(start, length);
            int next = _ids.Count + 1;
            _ids.Add(line, next);
            return next;
        }
        line = source.Substring(start, length);
        string key = _ignore == null ? line : RemoveMatches(line, token);
        if (options.IgnoreTrailingWhitespace) key = key.TrimEnd();
        if (options.IgnoreWhitespace) key = RemoveHorizontal(key, token);
        if (!_ids.TryGetValue(key, out int id)) _ids.Add(key, id = _ids.Count + 1);
        return id;
    }

    private string RemoveMatches(string line, CancellationToken token)
    {
        // The engine timeout protects a single search, not millions of
        // individually short searches. Charge regex work across both documents.
        var start = Stopwatch.GetTimestamp();
        static ArgumentException TooSlow() => new("忽略正则匹配超时，请简化表达式后重试。");
        StringBuilder? output = null;
        int copied = 0;
        try
        {
            foreach (var match in _ignore!.EnumerateMatches(line))
            {
                if (--_matchesRemaining < 0)
                    throw new ArgumentException("忽略正则匹配次数超过 400 万次，请缩小匹配范围。");
                if ((_matchesRemaining & 15) == 0)
                {
                    token.ThrowIfCancellationRequested();
                    if (Stopwatch.GetTimestamp() - start > _ticksRemaining) throw TooSlow();
                }
                if (match.Length == 0) continue;
                output ??= new StringBuilder();
                output.Append(line.AsSpan(copied, match.Index - copied));
                copied = match.Index + match.Length;
            }
        }
        catch (RegexMatchTimeoutException)
        {
            token.ThrowIfCancellationRequested();
            throw TooSlow();
        }
        _ticksRemaining -= Stopwatch.GetTimestamp() - start;
        if (_ticksRemaining < 0) throw TooSlow();
        return output == null ? line : output.Append(line.AsSpan(copied)).ToString();
    }

    private static string RemoveHorizontal(string text, CancellationToken token)
    {
        // TAB and the Unicode space separators (including NBSP and U+3000).
        // Vertical separators and the absence of a final newline are distinct.
        static bool Space(char c) => c is ' ' or '\t' ||
            c >= '\u00a0' && char.GetUnicodeCategory(c) == UnicodeCategory.SpaceSeparator;
        int count = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if ((i & 65535) == 0) token.ThrowIfCancellationRequested();
            if (Space(text[i])) count++;
        }
        if (count == 0) return text;
        return string.Create(text.Length - count, text, static (result, source) =>
        {
            int j = 0;
            foreach (char c in source)
                if (!Space(c)) result[j++] = c;
        });
    }
}
