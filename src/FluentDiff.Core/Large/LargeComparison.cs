using System.Buffers;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Microsoft.Win32.SafeHandles;

namespace FluentDiff.Core;

public sealed record LargeRange(long Offset, long Length);
public sealed record LargePage(long Offset, byte[] Left, byte[] Right);
public sealed record LargeTextPage(long Offset, string Left, string Right, string LeftEncoding, string RightEncoding)
{
    internal (long Start, TextCodec Codec) LeftOrigin { get; init; }
    internal (long Start, TextCodec Codec) RightOrigin { get; init; }

    // Aligned rows may contain gaps. Track each side from its actual first
    // character, which may precede the requested page or follow a BOM.
    public int FindRow(TextComparison diff, long address)
    {
        long a = LeftOrigin.Start, b = RightOrigin.Start;
        var left = Left.Length == 0 ? null : DecodedText.Format(LeftOrigin.Codec).Decoder;
        var right = Right.Length == 0 ? null : DecodedText.Format(RightOrigin.Codec).Decoder;
        for (int i = 0; i < diff.Rows.Count; i++)
        {
            var r = diff.Rows[i];
            long startA = a, startB = b;
            if (left != null && r.LeftNumber != 0) a += left.GetByteCount(r.Left) + left.GetByteCount(r.LeftEnding);
            if (right != null && r.RightNumber != 0) b += right.GetByteCount(r.Right) + right.GetByteCount(r.RightEnding);
            if ((address >= startA && address < a) || (address >= startB && address < b)) return i;
        }
        return 0;
    }
}

// Based on FluentGit 2432653 BinaryDifference and EngineeringCatalog.FileDigestAsync.
// Use one sequential pass, keep no input buffers or open handles in the result.
// Two immediately adjacent changes, including a longer file's tail, form one range.
public sealed partial class LargeComparison
{
    public const int MaxRanges = 100_000;
    public const int MaxPageBytes = 1024 * 1024;
    private const int Block = 256 * 1024;
    private readonly string _left, _right;
    private readonly Stamp _before, _after;

    public long LeftSize => _before.File.Length;
    public long RightSize => _after.File.Length;
    public long DifferentBytes { get; }
    public long RangeCount { get; }
    public IReadOnlyList<LargeRange> Ranges { get; }

    private LargeComparison(string left, string right, Stamp before, Stamp after, Counter count)
    {
        _left = left;
        _right = right;
        _before = before;
        _after = after;
        DifferentBytes = count.Different;
        RangeCount = count.Total;
        Ranges = count.Ranges.AsReadOnly();
    }

    // Set maxRanges to zero for summary-only comparisons. Both counts remain exact.
    public static LargeComparison Compare(string left, string right, IProgress<double>? progress = null,
        CancellationToken token = default, int maxRanges = MaxRanges)
    {
        token.ThrowIfCancellationRequested();
        if (maxRanges is < 0 or > MaxRanges) throw new ArgumentOutOfRangeException(nameof(maxRanges));
        left = Path.GetFullPath(left);
        right = Path.GetFullPath(right);
        using var a = Open(left, FileOptions.SequentialScan);
        using var b = Open(right, FileOptions.SequentialScan);
        var before = Stamp.Read(a.SafeFileHandle);
        var after = Stamp.Read(b.SafeFileHandle);
        long common = Math.Min(before.File.Length, after.File.Length);
        long size = Math.Max(before.File.Length, after.File.Length);
        var count = new Counter(maxRanges);
        progress?.Report(0);
        token.ThrowIfCancellationRequested();
        if (common > 0)
        {
            long last = Stopwatch.GetTimestamp();
            double fraction = 0;
            var x = ArrayPool<byte>.Shared.Rent(Block);
            var y = ArrayPool<byte>.Shared.Rent(Block);
            try
            {
                for (long offset = 0; offset < common;)
                {
                    token.ThrowIfCancellationRequested();
                    int n = (int)Math.Min(Block, common - offset);
                    a.ReadExactly(x.AsSpan(0, n));
                    b.ReadExactly(y.AsSpan(0, n));
                    count.Add(x.AsSpan(0, n), y.AsSpan(0, n), offset);
                    offset += n;
                    if (progress == null || offset == common) continue;
                    double part = (double)offset / common;
                    if (part - fraction < .01 && Stopwatch.GetElapsedTime(last).TotalMilliseconds < 100) continue;
                    progress.Report(part);
                    last = Stopwatch.GetTimestamp();
                    fraction = part;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(x, clearArray: true);
                ArrayPool<byte>.Shared.Return(y, clearArray: true);
            }
        }
        token.ThrowIfCancellationRequested();
        // Missing bytes always differ. Reading the longer file beyond the common
        // prefix would do unnecessary I/O even for an entire multi-GiB tail.
        count.Finish(common, size);
        before.Check(a);
        after.Check(b);
        progress?.Report(1);
        token.ThrowIfCancellationRequested();
        return new(left, right, before, after, count);
    }

    private sealed class Counter(int maxRanges)
    {
        internal readonly List<LargeRange> Ranges = [];
        internal long Different, Total;
        private uint _open;
        private long _start;

        internal void Add(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, long offset)
        {
            if (a.SequenceEqual(b))
            {
                if (_open != 0) { Close(offset); _open = 0; }
                return;
            }
            int i = 0;
            if (Vector256.IsHardwareAccelerated)
            {
                for (; i <= a.Length - 32; i += 32)
                {
                    var x = Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(a), (nuint)i);
                    var y = Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(b), (nuint)i);
                    uint difference = ~Vector256.Equals(x, y).ExtractMostSignificantBits();
                    if (difference != 0 || _open != 0) Count(difference, 32, offset + i);
                }
            }
            // Last partial vector, or the portable implementation without AVX2.
            while (i < a.Length)
            {
                int bytes = Math.Min(32, a.Length - i);
                uint mask = 0;
                for (int j = 0; j < bytes; j++)
                    if (a[i + j] != b[i + j]) mask |= 1u << j;
                Count(mask, bytes, offset + i);
                i += bytes;
            }
        }

        // Each bit marks a changed byte. Compare it with the preceding bit
        // (carried across vector and file block boundaries) to find run edges.
        private void Count(uint mask, int bytes, long offset)
        {
            uint edges = (mask ^ ((mask << 1) | _open)) & (uint.MaxValue >> (32 - bytes));
            _open = mask >> (bytes - 1);
            Different += BitOperations.PopCount(mask);
            Total += BitOperations.PopCount(edges & mask);
            // Once the index is full, both totals remain exact without allocating
            // or iterating individual ranges, even on alternating byte changes.
            while (edges != 0 && Ranges.Count < maxRanges)
            {
                int i = BitOperations.TrailingZeroCount(edges);
                if ((mask & (1u << i)) != 0) _start = offset + i;
                else Close(offset + i);
                edges &= edges - 1;
            }
        }

        private void Close(long end)
        {
            if (Ranges.Count < maxRanges) Ranges.Add(new LargeRange(_start, end - _start));
        }

        internal void Finish(long common, long size)
        {
            if (common < size)
            {
                Different += size - common;
                if (_open == 0) { Total++; _start = common; }
            }
            if (_open != 0 || common < size) Close(size);
        }
    }

    public LargePage ReadPage(long offset, int count, CancellationToken token = default) =>
        ReadChecked(offset, count, token, (a, b) => new LargePage(offset,
            Slice(a, offset, count, token), Slice(b, offset, count, token)));

    private static byte[] Slice(FileStream stream, long offset, int count, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (count == 0 || offset >= stream.Length) return [];
        var result = new byte[(int)Math.Min(count, stream.Length - offset)];
        stream.Position = offset;
        stream.ReadExactly(result);
        return result;
    }

    private T ReadChecked<T>(long offset, int count, CancellationToken token, Func<FileStream, FileStream, T> read)
    {
        token.ThrowIfCancellationRequested();
        if (offset < 0 || offset > Math.Max(LeftSize, RightSize)) throw new ArgumentOutOfRangeException(nameof(offset));
        if (count < 0 || count > MaxPageBytes) throw new ArgumentOutOfRangeException(nameof(count));
        using var a = Open(_left, FileOptions.RandomAccess);
        using var b = Open(_right, FileOptions.RandomAccess);
        _before.Check(a);
        _after.Check(b);
        var result = read(a, b);
        token.ThrowIfCancellationRequested();
        _before.Check(a);
        _after.Check(b);
        return result;
    }

    private static FileStream Open(string path, FileOptions options)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new IOException("大文件比较只支持普通文件，不能读取目录、设备或链接。");
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, options);
    }

    // NTFS ChangeTime also catches same-length writes followed by a reset of
    // LastWriteTime. Reuse the text editor's handle-based identity on Windows.
    private readonly record struct Stamp(TextFileIdentity File, long Changed)
    {
        internal static Stamp Read(SafeFileHandle handle)
        {
            if (!OperatingSystem.IsWindows())
                return new(new(0, 0, System.IO.File.GetCreationTimeUtc(handle).Ticks,
                    System.IO.File.GetLastWriteTimeUtc(handle).Ticks, RandomAccess.GetLength(handle),
                    0, System.IO.File.GetAttributes(handle)), 0);
            var id = TextFileIdentity.Read(handle);
            return new(id, GetFileInformationByHandleEx(handle, 0, out var info, Marshal.SizeOf<BasicInfo>()) ? info.Changed : 0);
        }

        internal void Check(FileStream stream)
        {
            if (Read(stream.SafeFileHandle) != this)
                throw new IOException("大文件已修改或替换，请重新比较后再查看。");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo
    {
        internal long Creation, Access, Write, Changed;
        internal uint Attributes;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out BasicInfo info, int size);
}
