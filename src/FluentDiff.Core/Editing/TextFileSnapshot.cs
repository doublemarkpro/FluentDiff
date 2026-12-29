using System.Buffers;
using System.Text;
using IOPath = System.IO.Path;

namespace FluentDiff.Core;

// Ported from FluentGit 2432653, GitRepository.ConflictText.cs. Replaces Git
// index checks with file identity, exact bytes, and a retained original.
public sealed class TextFileSnapshot
{
    private static readonly SemaphoreSlim CommitGate = new(1, 1);
    private readonly byte[] _original;
    private readonly DecodedText _decoded;
    private readonly TextFileIdentity _identity;

    public string Path { get; }
    public string Content => _decoded.Content;
    public string EncodingName => _decoded.EncodingName;
    public string? BackupPath { get; }
    public bool IsReadOnly => _identity.Attributes.HasFlag(FileAttributes.ReadOnly);
    public bool HasMultipleLinks => _identity.Links != 1;

    private TextFileSnapshot(string path, byte[] original, DecodedText decoded, TextFileIdentity identity, string? backup)
    {
        Path = path;
        _original = original;
        _decoded = decoded;
        _identity = identity;
        BackupPath = backup;
    }

    public bool BytesEqual(TextFileSnapshot other) => _original.AsSpan().SequenceEqual(other._original);
    public Task VerifyCurrentAsync(CancellationToken token = default) => WithCurrentAsync(Path, null, token);

    // Keep the reviewed file and its parent chain in place throughout git add.
    internal Task WithCurrentAsync(string path, Func<Task>? action, CancellationToken token) => Task.Run(async () =>
    {
        // Check the exact spelling that the consumer will open. Case-only
        // aliases can point to different files in a case-sensitive directory.
        var full = CheckPath(path);
        using var dirs = new SyncIO.DirectoryLocks();
        dirs.Require(IOPath.GetDirectoryName(full)!);
        using var input = SyncIO.OpenSnapshot(full);
        if (TextFileIdentity.Read(input.SafeFileHandle) != _identity ||
            !await MatchesAsync(input, _original, token).ConfigureAwait(false)) throw Changed();
        token.ThrowIfCancellationRequested();
        if (action != null) await action().ConfigureAwait(false);
    }, token);
    public bool SameFile(TextFileSnapshot other) => _identity.SameObject(other._identity) ||
        Path.Equals(other.Path, StringComparison.OrdinalIgnoreCase);

    public static Task<TextFileSnapshot> LoadAsync(string path, TextCodec codec = TextCodec.Auto,
        CancellationToken token = default) => Task.Run(async () =>
    {
        string full = CheckPath(path);
        using var input = SyncIO.OpenSnapshot(full);
        var identity = TextFileIdentity.Read(input.SafeFileHandle);
        if (identity.Length > TextComparer.MaxFileBytes) throw TooLarge();
        var original = new byte[(int)identity.Length];
        await input.ReadExactlyAsync(original, token).ConfigureAwait(false);
        if (identity != TextFileIdentity.Read(input.SafeFileHandle)) throw Changed();
        var decoded = DecodedText.Decode(original, codec, "目标", token);
        // Legacy code pages can admit non-canonical byte sequences. Editing
        // another line must not silently transcode an untouched line.
        if (decoded.Codec == TextCodec.Gbk &&
            !Encode(decoded.Content, decoded.Codec, []).AsSpan().SequenceEqual(original))
            throw new InvalidDataException("原文件不能按 GBK 无损回写，请重新选择编码。");
        token.ThrowIfCancellationRequested();
        return new TextFileSnapshot(full, original, decoded, identity, null);
    }, token);

    public Task<TextFileSnapshot> SaveAsync(string text, CancellationToken token = default) =>
        Task.Run(() => WriteAsync(Path, text, this, token), token);

    public static Task<TextFileSnapshot> CreateAsync(string path, string text, CancellationToken token = default) =>
        Task.Run(() => WriteAsync(CheckPath(path), text, null, token), token);

    private static async Task<TextFileSnapshot> WriteAsync(string path, string text, TextFileSnapshot? expected,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(text);
        expected?._identity.RequireWritable();
        var codec = expected?._decoded.Codec ?? TextCodec.Utf8;
        int bom = expected?._decoded.BomLength ?? 0;
        var bytes = Encode(text, codec, expected == null ? [] : expected._original.AsSpan(0, bom));
        var decoded = DecodedText.Decode(bytes, codec, "目标", token);
        if (decoded.Codec != codec || decoded.BomLength != bom || decoded.Content != text)
            throw new InvalidDataException("文本无法按原编码和 BOM 无损写入，请检查首字符或选择其他文件。");

        // Serialize commits across tabs, including two aliases of the same file.
        string directory = IOPath.GetDirectoryName(path)!;
        string temp = IOPath.Combine(directory, $".fluentdiff-{Guid.NewGuid():N}.tmp");
        FileStream? draft = null;
        bool committed = false;
        using var dirs = new SyncIO.DirectoryLocks();
        await CommitGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // Pin ancestors through publication, verification and draft cleanup.
            dirs.Require(directory);
            if (expected == null && IOPath.Exists(path)) throw new IOException("目标已存在，请使用新文件名。");
            bool same = expected != null && bytes.AsSpan().SequenceEqual(expected._original);
            if (!same)
            {
                bool encrypted = expected?._identity.Attributes.HasFlag(FileAttributes.Encrypted) == true;
                // Keep the draft exclusively open throughout the potentially
                // long verification. Only close it immediately before rename.
                draft = TextFileIdentity.CreateDraft(temp, encrypted);
                await draft.WriteAsync(bytes, token).ConfigureAwait(false);
                draft.Flush(flushToDisk: true);
            }

            string? backup = null;
            if (expected == null)
            {
                token.ThrowIfCancellationRequested();
                draft!.Dispose();
                File.Move(temp, path, overwrite: false);
            }
            else
            {
                using var current = SyncIO.OpenSnapshot(path, allowRename: true);
                var before = TextFileIdentity.Read(current.SafeFileHandle);
                before.RequireWritable();
                if (before != expected._identity || !await MatchesAsync(current, expected._original, token).ConfigureAwait(false))
                    throw Changed();
                // Re-open the name after the potentially long comparison. The
                // read handles deny writers, but must allow ReplaceFile to rename.
                using var final = SyncIO.OpenSnapshot(path, allowRename: true);
                if (TextFileIdentity.Read(final.SafeFileHandle) != before) throw Changed();
                token.ThrowIfCancellationRequested();
                if (same) return expected;
                string name = IOPath.GetFileName(path);
                if (name.Length > 190) name = "FluentDiff";
                backup = IOPath.Combine(directory, $"{name}.{DateTime.UtcNow:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}.bak");
                draft!.Dispose();
                try { File.Replace(temp, path, backup, ignoreMetadataErrors: false); }
                catch (IOException e) when (File.Exists(backup))
                {
                    throw new IOException($"替换未完成。请检查原路径与备份文件 {backup}", e);
                }
            }
            committed = true;
            // The commit point has passed. A late cancellation must not turn
            // a completed write into an apparent cancellation or a second save.
            try
            {
                if (backup != null)
                {
                    using var original = SyncIO.OpenSnapshot(backup);
                    if (!TextFileIdentity.Read(original.SafeFileHandle).SameObject(expected!._identity))
                        throw Changed();
                }
                using var saved = SyncIO.OpenSnapshot(path);
                var after = TextFileIdentity.Read(saved.SafeFileHandle);
                if (!await MatchesAsync(saved, bytes, CancellationToken.None).ConfigureAwait(false)) throw Changed();
                return new TextFileSnapshot(path, bytes, decoded, after, backup);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                string note = backup == null ? "" : $" 备份位于 {backup}";
                throw new IOException($"写入已完成，但复核失败，请重新加载。{note}", e);
            }
        }
        finally
        {
            try
            {
                if (draft != null && !committed)
                {
                    draft.Dispose();
                    File.Delete(temp);
                }
            }
            finally { CommitGate.Release(); }
        }
    }

    private static byte[] Encode(string text, TextCodec codec, ReadOnlySpan<byte> bom)
    {
        var (encoding, label) = DecodedText.Format(codec);
        try
        {
            if (text.Length > TextComparer.MaxFileBytes) throw TooLarge();
            int count = encoding.GetByteCount(text);
            if (count > TextComparer.MaxFileBytes - bom.Length) throw TooLarge();
            var bytes = new byte[count + bom.Length];
            bom.CopyTo(bytes);
            encoding.GetBytes(text.AsSpan(), bytes.AsSpan(bom.Length));
            return bytes;
        }
        catch (EncoderFallbackException e)
        {
            throw new InvalidDataException($"编辑结果含 {label} 无法保存的字符，原文件未改动。", e);
        }
    }

    private static async Task<bool> MatchesAsync(FileStream input, byte[] bytes, CancellationToken token)
    {
        if (input.Length != bytes.Length) return false;
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            for (int index = 0; index < bytes.Length;)
            {
                token.ThrowIfCancellationRequested();
                int n = Math.Min(bytes.Length - index, buffer.Length);
                await input.ReadExactlyAsync(buffer.AsMemory(0, n), token).ConfigureAwait(false);
                if (!buffer.AsSpan(0, n).SequenceEqual(bytes.AsSpan(index, n))) return false;
                index += n;
            }
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    private static string CheckPath(string path)
    {
        SyncIO.ValidatePathSpelling(path);
        string full = IOPath.GetFullPath(path);
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new IOException("请指定普通文件，不能使用设备、备用数据流或含歧义的路径。");
        foreach (var part in full[IOPath.GetPathRoot(full)!.Length..].TrimStart('\\').Split('\\'))
            SyncIO.CheckName(part);
        for (var parent = Directory.GetParent(full); parent != null; parent = parent.Parent)
            if (File.GetAttributes(parent.FullName).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("文件所在路径包含链接或重解析点，无法安全写入。");
        return full;
    }

    private static IOException Changed() => new("文件已在外部修改或替换，请重新加载后再编辑。");
    private static InvalidDataException TooLarge() => new("单个文件的编辑上限为 32 MiB。");
}
