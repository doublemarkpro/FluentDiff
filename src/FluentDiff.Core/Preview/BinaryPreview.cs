namespace FluentDiff.Core;

// The hex rows describe only a bounded prefix. Never infer file equality from
// the absence of visible hunks, even when both previews look identical.
public sealed record BinaryPreview(string Status, IReadOnlyList<TextDiffRow> Rows,
    IReadOnlyList<int> Hunks, bool? BytesEqual)
{
    private const int Limit = 4096;
    private const int RowBytes = 16;

    public static Task<BinaryPreview> ReadAsync(string? left, string? right, CancellationToken token = default)
    {
        if (string.IsNullOrEmpty(left)) left = null;
        if (string.IsNullOrEmpty(right)) right = null;
        if (left is null && right is null) throw new ArgumentException("请至少选择一个文件。");
        return Task.Run(async () =>
        {
            try
            {
                // Keep both read handles through verification and preview so a
                // Windows writer cannot swap a file between these steps.
                using var a = Open(left);
                using var b = Open(right);
                bool same = false;
                string conclusion;
                if (left is null || right is null)
                    conclusion = left is null ? "仅右侧存在" : "仅左侧存在";
                else
                {
                    var result = await FolderComparer.CompareFilesAsync(left, right, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (result.Status is not (FolderStatus.Same or FolderStatus.Different))
                        return new BinaryPreview(result.Detail, [], [], null);
                    same = result.Status == FolderStatus.Same;
                    conclusion = same ? "原始字节相同" : "原始字节不同";
                }

                var x = await PrefixAsync(a, token).ConfigureAwait(false);
                var y = await PrefixAsync(b, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                bool truncated = (a?.Length ?? 0) > Limit || (b?.Length ?? 0) > Limit;
                return Format(x, y, same, conclusion, truncated, token);
            }
            catch (Exception e) when (FileVerification.IsFileError(e))
            {
                token.ThrowIfCancellationRequested();
                return new BinaryPreview($"无法预览，{e.Message}", [], [], null);
            }
        }, token);
    }

    private static FileStream? Open(string? path)
    {
        if (path is null) return null;
        if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new IOException("不支持预览目录或重解析点。");
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous);
    }

    private static async Task<byte[]> PrefixAsync(FileStream? stream, CancellationToken token)
    {
        if (stream is null) return [];
        var data = new byte[(int)Math.Min(stream.Length, Limit)];
        await stream.ReadExactlyAsync(data, token).ConfigureAwait(false);
        return data;
    }

    private static BinaryPreview Format(byte[] left, byte[] right, bool same, string conclusion,
        bool truncated, CancellationToken token)
    {
        int length = Math.Max(left.Length, right.Length);
        var rows = new List<TextDiffRow>((length + RowBytes - 1) / RowBytes);
        var hunks = new List<int>();
        for (int offset = 0; offset < length; offset += RowBytes)
        {
            token.ThrowIfCancellationRequested();
            int number = rows.Count + 1;
            var a = Hex(left, offset);
            var b = Hex(right, offset);
            var kind = a == b ? TextChange.Equal : a.Length == 0 ? TextChange.Added :
                b.Length == 0 ? TextChange.Removed : TextChange.Modified;
            if (kind != TextChange.Equal && (rows.Count == 0 || rows[^1].Kind == TextChange.Equal))
                hunks.Add(rows.Count);
            rows.Add(new(a.Length == 0 ? 0 : number, b.Length == 0 ? 0 : number, a, b,
                offset + RowBytes < left.Length ? "\r\n" : "", offset + RowBytes < right.Length ? "\r\n" : "",
                kind, a.Length == 0 ? -1 : offset, b.Length == 0 ? -1 : offset));
        }

        string range = length == 0 ? "空文件" : truncated ? $"仅预览前 {Limit} B" : $"完整预览，最长 {length} B";
        string note = truncated && !same
            ? hunks.Count == 0 ? "，差异在预览范围外" : "，范围外可能还有差异"
            : "";
        return new($"{conclusion} · {range}{note}", rows, hunks, same);
    }

    // Like FluentGit's BinaryDifference.Hex, with the zero-based byte offset
    // embedded in the text so it is retained when a user copies a row.
    private static string Hex(byte[] bytes, int offset)
    {
        if (offset >= bytes.Length) return "";
        int count = Math.Min(RowBytes, bytes.Length - offset);
        return $"{offset:X8}  {BitConverter.ToString(bytes, offset, count).Replace('-', ' ')}";
    }
}
