using System.IO.Enumeration;

namespace FluentDiff.Core;

// Adapted from FluentGit 2432653 ImportTemplate.Rules / Match. This filter
// only consumes logical relative paths. No filesystem enumeration or writes.
public sealed class PathFilter
{
    private readonly Pattern[] _include, _exclude;
    public bool IsActive => _include.Length != 0 || _exclude.Length != 0;

    public PathFilter(string include = "", string exclude = "")
    {
        _include = Parse(include, "包含");
        _exclude = Parse(exclude, "排除");
    }

    private sealed record Pattern(string[] Parts, bool Directory, bool NameOnly);

    private static Pattern[] Parse(string value, string field)
    {
        if (value == null || value.Length > 4096)
            throw new ArgumentException($"{field}规则最多 4096 个字符。");
        var items = value.Split([';', '；', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (items.Length > 128) throw new ArgumentException($"{field}规则最多 128 项，请用分号或换行分隔。");
        var result = new List<Pattern>(items.Length);
        foreach (var item in items.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (item.Length > 256) throw new ArgumentException($"{field}规则的每一项最多 256 个字符。");
            var path = item.Replace('\\', '/');
            bool root = path.StartsWith("./", StringComparison.Ordinal);
            if (root) path = path[2..];
            bool directory = path.EndsWith('/');
            if (directory) path = path[..^1];
            bool nameOnly = !root && !path.Contains('/');
            if (path.EndsWith("/**", StringComparison.Ordinal))
            {
                directory = true;
                path = path[..^3];
            }
            var parts = path.Split('/');
            if (parts.Any(p => p is "" or "." or ".." || p.Any(char.IsControl) || p.IndexOfAny([':', '"', '<', '>', '|']) >= 0))
                throw new ArgumentException($"{field}规则请使用文件名或相对路径，不能包含绝对路径、上级目录或空路径段。");
            result.Add(new(parts, directory, nameOnly));
        }
        return result.ToArray();
    }

    /// <summary>Exclusions win. Call once per row, then restore ancestors of matching descendants in the tree view.</summary>
    public bool Matches(string relativePath, bool isDirectory)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        if (!IsActive) return true;
        string path = relativePath.Replace('\\', '/').TrimEnd('/');
        int start = path.LastIndexOf('/') + 1;
        string[]? parts = null;
        bool Any(Pattern[] patterns)
        {
            foreach (var pattern in patterns)
            {
                if (pattern.NameOnly && !pattern.Directory)
                {
                    if (Segment(pattern.Parts[0], path.AsSpan(start))) return true;
                    continue;
                }
                if (pattern.NameOnly)
                {
                    // "obj/" matches any directory with that name, and all
                    // of its descendants, but not a regular file named obj.
                    foreach (var part in path.AsSpan().Split('/'))
                    {
                        if (!isDirectory && part.End.Value == path.Length) break;
                        if (Segment(pattern.Parts[0], path.AsSpan(part))) return true;
                    }
                    continue;
                }
                parts ??= path.Split('/');
                int count = parts.Length - (pattern.Directory && !isDirectory ? 1 : 0);
                if (count > 0 && MatchPath(pattern, parts, count)) return true;
            }
            return false;
        }
        return !Any(_exclude) && (_include.Length == 0 || Any(_include));
    }

    private static bool Segment(string pattern, ReadOnlySpan<char> name) =>
        FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase: true);

    // '*' and '?' stay within a segment. Only an entire '**' segment spans
    // zero or more directories. A retry advances the most recent gap by one
    // directory, without recursive backtracking over all possible splits.
    private static bool MatchPath(Pattern rule, string[] path, int count)
    {
        var parts = rule.Parts;
        int i = 0, p = 0, gap = -1, resume = 0;
        while (i < count)
        {
            if (p < parts.Length && parts[p] == "**")
            {
                gap = p++;
                resume = i;
            }
            else if (p < parts.Length && Segment(parts[p], path[i]))
            {
                p++;
                i++;
            }
            else if (gap >= 0)
            {
                i = ++resume;
                p = gap + 1;
            }
            else return false;
            if (rule.Directory && p == parts.Length) return true;
        }
        while (p < parts.Length && parts[p] == "**") p++;
        return p == parts.Length;
    }
}
