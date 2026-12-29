using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace FluentDiff.Core;

// Adapted from FluentGit 2432653 GitRepository.Engineering.ExportSourceZipAsync
// (relative paths), SimpleSnapshots.ReviewSnapshotFileAsync (bounded preview)
// and EngineeringCatalog.FileDigestAsync. Members stay in memory, never on disk.
public static class ArchiveComparer
{
    private const int MiB = 1024 * 1024;
    private const int MaxEntries = 50_000;
    private const int MaxPreview = 2 * MiB;
    private const int MaxInput = 512 * MiB;
    private const int MaxExpanded = 1024 * MiB;

    private enum Format { Unknown, Zip, Tar, GzipTar }
    private static Format GetFormat(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".zip" or ".jar" or ".apk" => Format.Zip,
        ".tar" => Format.Tar,
        ".tgz" => Format.GzipTar,
        ".gz" when path.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) => Format.GzipTar,
        _ => Format.Unknown
    };

    public static bool Supports(string path) => !string.IsNullOrEmpty(path) && GetFormat(path) != Format.Unknown;

    private sealed record Member(long Size, string? Hash)
    {
        public bool Directory => Hash == null;
        public string Label => Directory ? "空目录" : $"{Size:N0} B  ·  {Hash![..8]}";
    }

    public static DocumentDiff Compare(string left, string right, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var first = Open(left);
        using var second = Open(right);
        var a = new Catalog("左", null, token).Read(first).Entries;
        var b = new Catalog("右", null, token).Read(second).Entries;
        var rows = new List<DocumentRow>(Math.Max(a.Count, b.Count));
        foreach (var path in a.Keys.Union(b.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var x = a.GetValueOrDefault(path);
            var y = b.GetValueOrDefault(path);
            var change = x == null ? DocumentChange.RightOnly : y == null ? DocumentChange.LeftOnly :
                x == y ? DocumentChange.Same : DocumentChange.Changed;
            string detail = change switch
            {
                DocumentChange.LeftOnly => "仅左侧",
                DocumentChange.RightOnly => "仅右侧",
                DocumentChange.Same => x!.Directory ? "空目录相同" : "内容相同",
                _ when x!.Directory != y!.Directory => "文件与目录类型不同",
                _ when x.Size != y.Size => "长度不同",
                _ => "长度相同，内容不同"
            };
            int slash = path.IndexOf('/');
            bool folder = x?.Directory == true || y?.Directory == true;
            rows.Add(new(slash < 0 ? "/" : path[..slash], folder ? path + "/" : path, x?.Label, y?.Label, change, detail));
        }
        return new(DocumentKind.Archive, rows, "按路径和解压内容的 SHA-256 比较，区分大小写，忽略时间和压缩方式。");
    }

    public static (string Left, string Right) ReadText(string left, string right, string entry,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrEmpty(entry);
        using var first = Open(left);
        using var second = Open(right);
        return (new Catalog("左", entry, token).Read(first).Preview!,
            new Catalog("右", entry, token).Read(second).Preview!);
    }

    private static FileStream Open(string path)
    {
        if (!Supports(path)) throw new InvalidDataException("请选择 ZIP、JAR、APK、TAR、TAR.GZ 或 TGZ 压缩包。");
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("请选择普通压缩文件，比较时不跟随链接。");
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    // ZipArchive materializes its central directory before Entries.Count is
    // available. Bound both the record count and the bytes used for metadata.
    internal static void CheckZipDirectory(FileStream file, int maxEntries = MaxEntries)
    {
        const int header = 22, zip64 = 56 + 20;
        var tail = new byte[Math.Min(file.Length, zip64 + header + ushort.MaxValue)];
        file.Position = file.Length - tail.Length;
        file.ReadExactly(tail);
        int pos = tail.AsSpan().LastIndexOf("PK\u0005\u0006"u8);
        if (pos < 0 || tail.Length - pos < header)
            throw new InvalidDataException("找不到 ZIP 目录，请检查文件是否完整。");
        var end = tail.AsSpan(pos);
        long count = BinaryPrimitives.ReadUInt16LittleEndian(end[10..]);
        long size = BinaryPrimitives.ReadUInt32LittleEndian(end[12..]);
        long offset = BinaryPrimitives.ReadUInt32LittleEndian(end[16..]);
        long directoryEnd = file.Length - end.Length;
        if (BinaryPrimitives.ReadUInt16LittleEndian(end[8..]) != count ||
            BinaryPrimitives.ReadUInt32LittleEndian(end[4..]) != 0)
            throw new InvalidDataException("不支持分卷 ZIP 文件。");

        // Some workbook writers always emit the ZIP64 end record and locator,
        // even for tiny workbooks. Check both representations before opening.
        if (offset + size != directoryEnd || count == ushort.MaxValue)
        {
            if (pos < zip64) throw new InvalidDataException("ZIP 目录位置无效。");
            var wide = tail.AsSpan(pos - zip64, zip64);
            directoryEnd -= zip64;
            long wideCount = BinaryPrimitives.ReadInt64LittleEndian(wide[32..]);
            long wideSize = BinaryPrimitives.ReadInt64LittleEndian(wide[40..]);
            long wideOffset = BinaryPrimitives.ReadInt64LittleEndian(wide[48..]);
            if (!wide.StartsWith("PK\u0006\u0006"u8) || !wide[56..].StartsWith("PK\u0006\u0007"u8) ||
                BinaryPrimitives.ReadInt64LittleEndian(wide[4..]) != 44 ||
                BinaryPrimitives.ReadInt64LittleEndian(wide[16..]) != 0 ||
                BinaryPrimitives.ReadInt64LittleEndian(wide[24..]) != wideCount ||
                BinaryPrimitives.ReadInt32LittleEndian(wide[60..]) != 0 ||
                BinaryPrimitives.ReadInt64LittleEndian(wide[64..]) != directoryEnd ||
                BinaryPrimitives.ReadInt32LittleEndian(wide[72..]) != 1 ||
                (count != ushort.MaxValue && count != wideCount) || (size != uint.MaxValue && size != wideSize) ||
                (offset != uint.MaxValue && offset != wideOffset) || wideCount < 0 || wideSize < 0 || wideOffset < 0)
                throw new InvalidDataException("ZIP64 目录信息不一致。");
            (count, size, offset) = (wideCount, wideSize, wideOffset);
        }
        if (count > maxEntries || size > 16 * MiB)
            throw new InvalidDataException($"ZIP 条目不能超过 {maxEntries:N0} 项，目录信息不能超过 16 MiB。");
        if (offset != directoryEnd - size || header + BinaryPrimitives.ReadUInt16LittleEndian(end[20..]) != end.Length)
            throw new InvalidDataException("ZIP 目录位置无效或文件不完整。");
        file.Position = 0;
    }

    private sealed class Catalog(string side, string? target, CancellationToken token)
    {
        public readonly Dictionary<string, Member> Entries = new(StringComparer.Ordinal);
        public string? Preview { get; private set; }
        private readonly byte[] _buffer = new byte[64 * 1024];
        private int _count, _pathChars;
        private long _expanded;

        public Catalog Read(FileStream file)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (file.Length > MaxInput) throw new InvalidDataException("单个压缩包不能超过 512 MiB。");
                switch (GetFormat(file.Name))
                {
                    case Format.Zip: ReadZip(file); break;
                    case Format.Tar: ReadTar(file); break;
                    case Format.GzipTar:
                        using (var gzip = new GZipStream(file, CompressionMode.Decompress, leaveOpen: true))
                            ReadTar(gzip);
                        break;
                }
                RemoveNonemptyFolders();
                if (target != null && Preview == null)
                    throw new InvalidDataException("未找到对应文件，或该项为目录。请重新比较。");
                return this;
            }
            catch (InvalidDataException ex)
            {
                throw new InvalidDataException($"{side}侧压缩包无法读取。{ex.Message}", ex);
            }
            catch (Exception ex) when (ex is EndOfStreamException or ArgumentException or OverflowException or FormatException)
            {
                throw new InvalidDataException($"{side}侧压缩包格式错误或数据不完整。", ex);
            }
        }

        private static ZipArchive OpenZip(FileStream file)
        {
            CheckZipDirectory(file);
            var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true,
                entryNameEncoding: new UTF8Encoding(false, true));
            try
            {
                _ = zip.Entries;
                return zip;
            }
            catch (DecoderFallbackException)
            {
                // Older Windows ZIP writers used CP936 without a UTF-8 flag.
                // Reopen with the same strict GBK fallback as DecodedText.
                zip.Dispose();
                file.Position = 0;
                return new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true,
                    entryNameEncoding: DecodedText.Format(TextCodec.Gbk).Decoder);
            }
            catch { zip.Dispose(); throw; }
        }

        private void ReadZip(FileStream file)
        {
            using var zip = OpenZip(file);
            long packed = 0;
            foreach (var entry in zip.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (entry.IsEncrypted) throw new InvalidDataException("暂不支持加密条目。");
                int type = (entry.ExternalAttributes >> 16) & 0xF000;
                if (type is not (0 or 0x4000 or 0x8000) ||
                    (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("压缩包中包含链接或特殊文件。");
                bool folder = type == 0x4000 || (entry.ExternalAttributes & (int)FileAttributes.Directory) != 0 ||
                    entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\');
                if (entry.CompressedLength > MaxInput - packed)
                    throw new InvalidDataException("条目压缩数据总量超过 512 MiB。");
                packed += entry.CompressedLength;
                string? name = Register(entry.FullName, folder, entry.Length);
                if (name == null) continue;
                using var input = entry.Open();
                ReadContent(input, name, entry.Length);
            }
        }

        private void ReadTar(Stream source)
        {
            using var stream = new TarInput(source, token);
            using var tar = new TarReader(stream, leaveOpen: true);
            while (tar.GetNextEntry(copyData: false) is { } entry)
            {
                token.ThrowIfCancellationRequested();
                if (entry.EntryType == TarEntryType.GlobalExtendedAttributes) continue;
                if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.Directory))
                    throw new InvalidDataException("TAR 中包含链接或特殊文件。");
                string? name = Register(entry.Name, entry.EntryType == TarEntryType.Directory, entry.Length);
                if (name != null) ReadContent(entry.DataStream ?? Stream.Null, name, entry.Length);
            }
            // Consume padding and the gzip checksum without accepting a second
            // hidden archive concatenated after the TAR end marker.
            int count;
            while ((count = stream.Read(_buffer)) > 0)
                if (_buffer.AsSpan(0, count).ContainsAnyExcept((byte)0))
                    throw new InvalidDataException("TAR 结束标志后含有额外数据。");
            if (stream.BytesRead < 512 || stream.BytesRead % 512 != 0)
                throw new InvalidDataException("TAR 文件不完整。");
        }

        private string? Register(string raw, bool folder, long length)
        {
            if (++_count > MaxEntries) throw new InvalidDataException("压缩包条目不能超过 50,000 项。");
            if (length is < 0 or > 256 * MiB || (_expanded += length) > MaxExpanded)
                throw new InvalidDataException("解压后单个文件不能超过 256 MiB，合计不能超过 1 GiB。");
            if (raw.Length > 1024 || (_pathChars += raw.Length) > 4 * MiB)
                throw new InvalidDataException("压缩包内路径过长或总长度超出限制。");
            if (folder && length != 0) throw new InvalidDataException("目录条目包含异常数据。");
            string name = raw.Replace('\\', '/');
            if (folder && name is "." or "./") return null;
            if (name.StartsWith("./", StringComparison.Ordinal)) name = name[2..];
            if (folder && name.EndsWith('/')) name = name[..^1];
            var parts = name.Split('/');
            if (parts.Length > 64 || parts.Any(s => s is "" or "." or "..") ||
                name.Any(c => char.IsControl(c) || c is ':' or '\uFFFD' or >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069'))
                throw new InvalidDataException("条目路径无效。请使用相对路径和 UTF-8 文件名。");
            if (!Entries.TryAdd(name, new(length, folder ? null : "")))
                throw new InvalidDataException($"存在重复路径「{name}」。");
            return !folder && (target == null || target == name) ? name : null;
        }

        // Two writers may encode an identical directory tree with or without
        // parent directory records. Only empty folders have independent meaning.
        private void RemoveNonemptyFolders()
        {
            var lookup = Entries.GetAlternateLookup<ReadOnlySpan<char>>();
            foreach (var path in Entries.Keys)
            {
                token.ThrowIfCancellationRequested();
                for (int i = path.IndexOf('/'); i >= 0; i = path.IndexOf('/', i + 1))
                {
                    var prefix = path.AsSpan(0, i);
                    if (!lookup.TryGetValue(prefix, out var parent)) continue;
                    if (!parent.Directory) throw new InvalidDataException("同一路径同时表示文件和目录。");
                    lookup.Remove(prefix);
                }
            }
        }

        private void ReadContent(Stream input, string path, long size)
        {
            if (target != null)
            {
                if (size > MaxPreview) throw new InvalidDataException("文本预览仅支持不超过 2 MiB 的文件。");
                var bytes = new byte[size];
                input.ReadExactly(bytes);
                RequireEnd(input);
                Preview = DecodedText.Decode(bytes, TextCodec.Auto, side, token).Content;
                return;
            }

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long remaining = size;
            while (remaining > 0)
            {
                token.ThrowIfCancellationRequested();
                int count = (int)Math.Min(remaining, _buffer.Length);
                input.ReadExactly(_buffer, 0, count);
                hash.AppendData(_buffer, 0, count);
                remaining -= count;
            }
            RequireEnd(input);
            Entries[path] = new(size, Convert.ToHexStringLower(hash.GetHashAndReset()));
        }

        // Read to EOF for .NET's ZIP CRC check and to catch length mismatches.
        private static void RequireEnd(Stream input)
        {
            if (input.ReadByte() != -1) throw new InvalidDataException("条目数据超过标记长度。");
        }
    }

    // TarReader skips non-previewed members, extension records and padding.
    // Charge *all* uncompressed bytes against a budget, including those skips.
    private sealed class TarInput(Stream source, CancellationToken token) : Stream
    {
        public long BytesRead { get; private set; }
        public override int Read(Span<byte> buffer)
        {
            token.ThrowIfCancellationRequested();
            int n = source.Read(buffer);
            if ((BytesRead += n) > MaxExpanded + 128 * MiB)
                throw new InvalidDataException("TAR 解压数据总量超过限制。");
            return n;
        }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
