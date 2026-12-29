// Adapted from FluentGit 2432653, src/FluentGit.Core/BinaryDifference.cs for standalone comparison.
namespace FluentDiff.Engineering;

// Always compare bytes on disk. In particular, a .hex file includes its address and checksum records.
public sealed class BinaryDifference : IByteComparison
{
    public const int MaxBytes = 32 * 1024 * 1024;
    public const int RowBytes = 16;
    private readonly byte[] before, after;
    // Raw files are dense images starting at zero. Reuse the same compressed
    // range index, including coalescing intervals that cross 16-byte rows.
    private readonly FirmwareComparison comparison;
    public FirmwareImage Left => comparison.Left;
    public FirmwareImage Right => comparison.Right;
    public bool RawEqual => comparison.RawEqual;
    public uint FirstAddress => comparison.FirstAddress;
    public uint LastAddress => comparison.LastAddress;
    public byte? ByteAt(uint address, bool right = false) => comparison.ByteAt(address, right);
    public int RangeCount => comparison.RangeCount;
    public FirmwareRange RangeAt(int index) => comparison.RangeAt(index);
    public IEnumerable<FirmwareRange> EnumerateRanges() => comparison.EnumerateRanges();
    public int FindRange(uint address) => comparison.FindRange(address);
    public int LeftLength => before.Length;
    public int RightLength => after.Length;
    public int Rows => (Math.Max(LeftLength, RightLength) + RowBytes - 1) / RowBytes;
    public int ChangedBytes => comparison.ChangedBytes;
    public int FirstChange { get; } = -1;
    public int LastChange { get; } = -1;

    private BinaryDifference(byte[] left, byte[] right, CancellationToken token)
    {
        before = left; after = right;
        comparison = new FirmwareComparison(FirmwareImage.Binary(left), FirmwareImage.Binary(right),
            left.AsSpan().SequenceEqual(right), token);
        if (RangeCount > 0)
        {
            FirstChange = (int)RangeAt(0).Start;
            LastChange = (int)RangeAt(RangeCount - 1).Last;
        }
    }

    public bool Differs(int row)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(row);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(row, Rows);
        int start = row * RowBytes;
        ReadOnlySpan<byte> Part(byte[] file) => start >= file.Length ? [] :
            file.AsSpan(start, Math.Min(RowBytes, file.Length - start));
        return !Part(before).SequenceEqual(Part(after));
    }

    public int Move(int row, bool forward)
    {
        int next = row + (forward ? 1 : -1);
        if (next < 0 || next >= Rows) return row;
        uint address = (uint)(next * RowBytes + (forward ? 0 : RowBytes - 1));
        int index = FindRange(address);
        if (forward)
            return index == RangeCount ? row : Math.Max(next, (int)RangeAt(index).Start / RowBytes);
        if (index < RangeCount && RangeAt(index).Start <= address) return next;
        return index == 0 ? row : (int)RangeAt(index - 1).Last / RowBytes;
    }

    public string Hex(int row, bool right)
    {
        var file = right ? after : before;
        var offset = checked(row * RowBytes);
        if (offset >= file.Length) return "";
        return BitConverter.ToString(file, offset, Math.Min(RowBytes, file.Length - offset)).Replace('-', ' ');
    }

    public string Mask(int row)
    {
        var result = new char[RowBytes * 3 - 1];
        Array.Fill(result, ' ');
        for (int i = 0; i < RowBytes; i++)
        {
            var offset = checked(row * RowBytes + i);
            if ((offset >= before.Length && offset >= after.Length) ||
                (offset < before.Length && offset < after.Length && before[offset] == after[offset])) continue;
            result[i * 3] = result[i * 3 + 1] = '^';
        }
        return new(result);
    }

    public static Task<BinaryDifference> CompareAsync(byte[] left, byte[] right, CancellationToken token = default) =>
        Task.Run(() =>
        {
            if (left.Length > MaxBytes || right.Length > MaxBytes) throw new IOException(FirmwareFiles.SizeMessage);
            return new BinaryDifference((byte[])left.Clone(), (byte[])right.Clone(), token);
        }, token);

    public static Task<BinaryDifference> ReadAsync(string left, string right, CancellationToken token = default) =>
        Task.Run(async () =>
        {
            var pair = await FirmwareFiles.ReadPairAsync(left, right, true, token).ConfigureAwait(false);
            return new BinaryDifference(pair.Left, pair.Right, token);
        }, token);
}
