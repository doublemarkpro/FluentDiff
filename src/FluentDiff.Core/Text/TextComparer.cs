namespace FluentDiff.Core;

public enum TextCodec { Auto, Utf8, Gbk, Utf16LE, Utf16BE }
public enum TextChange { Equal, Added, Removed, Modified }

public sealed record TextOptions(
    bool IgnoreTrailingWhitespace = false,
    bool IgnoreLineEndings = false,
    TextCodec LeftEncoding = TextCodec.Auto,
    TextCodec RightEncoding = TextCodec.Auto,
    bool IgnoreCase = false,
    bool IgnoreWhitespace = false,
    string IgnorePattern = "");

// Source line numbers start at 1. An alignment gap has number 0 and offset -1.
public sealed record TextDiffRow(
    int LeftNumber, int RightNumber, string Left, string Right,
    string LeftEnding, string RightEnding, TextChange Kind,
    int LeftOffset, int RightOffset);

public sealed record TextComparison(
    IReadOnlyList<TextDiffRow> Rows, IReadOnlyList<int> Hunks, bool? BytesEqual,
    string LeftEncoding, string RightEncoding, string LeftLineEnding, string RightLineEnding,
    bool IsCoarse, bool HasLongLines)
{
    // A missing file and an empty one have the same text but remain different files.
    public bool TextEqual => Hunks.Count == 0;
}

public static class TextComparer
{
    public const int MaxFileBytes = 32 * 1024 * 1024;
    public const int MaxLines = 500_000;
    public static bool ExceededLineLimit(InvalidDataException error) => error.Data.Contains("FluentDiff.LineLimit");

    static InvalidDataException LineLimit(string side) =>
        new($"{side}侧文本超过 50 万行的预览上限。") { Data = { ["FluentDiff.LineLimit"] = MaxLines } };

    public static TextComparison Compare(string left, string right, TextOptions? options = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        return CompareCore(left, right, "文本", "文本", null, options ?? new(), token);
    }

    public static Task<TextComparison> CompareFilesAsync(string? left, string? right,
        TextOptions? options = null, CancellationToken token = default)
    {
        if (left is null && right is null) throw new ArgumentException("请至少选择一个文件。");
        return Task.Run(async () =>
        {
            var rules = options ?? new();
            // Keep both handles open while reading. FileShare.Read excludes writers and
            // renames on Windows, including when the two paths name the same file.
            byte[] before, after;
            using (var a = Open(left))
            using (var b = Open(right))
            {
                before = await ReadAsync(a, "左", token).ConfigureAwait(false);
                after = await ReadAsync(b, "右", token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            bool same = left != null && right != null && before.AsSpan().SequenceEqual(after);
            var x = left == null ? new DecodedText("", "缺失") : DecodedText.Decode(before, rules.LeftEncoding, "左", token);
            var y = right == null ? new DecodedText("", "缺失") : DecodedText.Decode(after, rules.RightEncoding, "右", token);
            return CompareCore(x.Content, y.Content, x.EncodingName, y.EncodingName, same, rules, token);
        }, token);
    }

    private static FileStream? Open(string? path)
    {
        if (path == null) return null;
        if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new IOException("请选择普通文件。文本预览不跟随链接。");
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    private static async Task<byte[]> ReadAsync(FileStream? file, string side, CancellationToken token)
    {
        if (file == null) return [];
        long length = file.Length;
        if (length > MaxFileBytes) throw new InvalidDataException($"{side}侧文件超过 32 MiB 的文本预览上限。");
        var bytes = new byte[(int)length];
        await file.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        return bytes;
    }

    private static TextComparison CompareCore(string left, string right, string encA, string encB,
        bool? same, TextOptions rules, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (left.Length > MaxFileBytes || right.Length > MaxFileBytes)
            throw new InvalidDataException("单侧文本超过 33,554,432 个 UTF-16 代码单元的预览上限。");
        // Intern full comparison keys once. The inner loop compares integer IDs,
        // independent of line length. Keep the original spelling for display and copy.
        var keys = new TextKeys(rules);
        var a = Split(left, "左", keys, token);
        var b = Split(right, "右", keys, token);
        var alignment = new LineAlignment(a.Lines, b.Lines, keys.Count, rules, token);
        alignment.Run();
        return new(alignment.Rows, alignment.Hunks, same, encA, encB, a.Ending, b.Ending,
            alignment.IsCoarse, a.HasLongLines || b.HasLongLines);
    }

    internal readonly record struct Line(int Id, int Offset, string Text, string Ending);
    private sealed record Document(List<Line> Lines, string Ending, bool HasLongLines);

    private static Document Split(string source, string side, TextKeys keys, CancellationToken token)
    {
        // Dense logs can hit the line cap even when the decoder easily fits.
        // Reject early before allocating hundreds of thousands of strings and keys.
        int capacity = 0;
        if (source.Length > MaxLines)
        {
            // CRLF contributes to both counts. The larger count is a lower
            // bound, even with mixed endings. Reserve the last unterminated line.
            capacity = Math.Max(source.AsSpan().Count('\n'), source.AsSpan().Count('\r'));
            if (source[^1] is not ('\n' or '\r')) capacity++;
            if (capacity > MaxLines) throw LineLimit(side);
        }
        var lines = new List<Line>(capacity);
        string summary = "";
        bool hasLongLines = false;
        for (int start = 0; start < source.Length;)
        {
            if ((lines.Count & 1023) == 0) token.ThrowIfCancellationRequested();
            if (lines.Count == MaxLines) throw LineLimit(side);
            int length = source.AsSpan(start).IndexOfAny('\r', '\n');
            if (length < 0) length = source.Length - start;
            int end = start + length;
            string ending = end == source.Length ? "" : source[end] == '\n' ? "\n" :
                end + 1 < source.Length && source[end + 1] == '\n' ? "\r\n" : "\r";
            if (ending.Length != 0)
            {
                string label = ending switch { "\n" => "LF", "\r" => "CR", _ => "CRLF" };
                summary = summary.Length == 0 || summary == label ? label : "混合";
            }
            int id = keys.Intern(source, start, length, token, out string text);
            if (length > 65536) hasLongLines = true;
            lines.Add(new(id, start, text, ending));
            start = end + ending.Length;
        }
        return new(lines, summary.Length == 0 ? "无" : summary, hasLongLines);
    }
}
