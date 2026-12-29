// Adapted from FluentGit 2432653, src/FluentGit.Core/FirmwareComparison.cs for standalone comparison.
using System.Buffers.Binary;

namespace FluentDiff.Engineering;

public readonly record struct FirmwareRange(uint Start, int Length)
{
    public uint Last => Start + (uint)(Length - 1);
}

public sealed class FirmwareComparison : IByteComparison
{
    public FirmwareImage Left { get; }
    public FirmwareImage Right { get; }
    public bool RawEqual { get; }
    public int ChangedBytes { get; private set; }
    public int RangeCount { get; private set; }
    public uint FirstAddress => Left.FirstAddress is uint first ? Math.Min(first, Right.FirstAddress ?? first) :
        Right.FirstAddress ?? 0;
    public uint LastAddress => Math.Max(Left.LastAddress ?? 0, Right.LastAddress ?? 0);
    public byte? ByteAt(uint address, bool right = false) => (right ? Right : Left).ByteAt(address);

    // Alternating bytes can produce 16 million ranges. Encode gaps and sizes
    // with an absolute address every 128 entries for bounded random access.
    private const int Group = 128;
    private readonly List<int> offsets = [];
    private readonly byte[] ranges;
    internal FirmwareComparison(FirmwareImage left, FirmwareImage right, bool rawEqual, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Left = left;
        Right = right;
        RawEqual = rawEqual;
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes);
        long start = -1, end = 0, previous = 0;
        void Flush()
        {
            if (start < 0) return;
            if (RangeCount % Group == 0)
            {
                offsets.Add((int)bytes.Length);
                writer.Write((uint)start);
            }
            else writer.Write7BitEncodedInt(unchecked((int)(start - previous)));
            writer.Write7BitEncodedInt((int)(end - start));
            previous = end;
            RangeCount++;
        }
        void Change(long address, int count)
        {
            if (start < 0 || address != end)
            {
                Flush();
                start = address;
            }
            end = address + count;
            ChangedBytes += count;
        }

        int li = 0, ri = 0;
        long cursor = FirstAddress;
        while (li < left.Blocks.Count || ri < right.Blocks.Count)
        {
            token.ThrowIfCancellationRequested();
            var a = li < left.Blocks.Count ? left.Blocks[li] : new FirmwareImage.Block(long.MaxValue, 0, 0);
            var b = ri < right.Blocks.Count ? right.Blocks[ri] : new FirmwareImage.Block(long.MaxValue, 0, 0);
            cursor = Math.Max(cursor, Math.Min(a.Start, b.Start));
            bool hasA = a.Start <= cursor, hasB = b.Start <= cursor;
            long next = Math.Min(hasA ? a.End : a.Start, hasB ? b.End : b.Start);
            int length = checked((int)(next - cursor));
            if (!hasA || !hasB) Change(cursor, length);
            else
            {
                var before = left.Bytes(a, cursor, length);
                var after = right.Bytes(b, cursor, length);
                for (int j = 0; j < length; j++)
                {
                    if ((j & 65535) == 0) token.ThrowIfCancellationRequested();
                    if (before[j] != after[j]) Change(cursor + j, 1);
                }
            }
            if (a.End == next) li++;
            if (b.End == next) ri++;
            cursor = next;
        }
        token.ThrowIfCancellationRequested();
        Flush();
        ranges = bytes.GetBuffer();
    }

    // The index is private and written exclusively by BinaryWriter above.
    // Avoid allocating a stream and reader for each UI navigation request.
    private uint Next(ref int offset)
    {
        uint value = 0;
        for (int shift = 0; ; shift += 7)
        {
            byte b = ranges[offset++];
            value |= (uint)(b & 127) << shift;
            if (b < 128) return value;
        }
    }

    private uint GroupAddress(int group) => BinaryPrimitives.ReadUInt32LittleEndian(ranges.AsSpan(offsets[group]));

    public IEnumerable<FirmwareRange> EnumerateRanges()
    {
        for (int group = 0; group < offsets.Count; group++)
        {
            int pos = offsets[group] + sizeof(uint);
            uint address = GroupAddress(group);
            int count = Math.Min(Group, RangeCount - group * Group);
            for (int i = 0; i < count; i++)
            {
                uint length = Next(ref pos);
                yield return new(address, (int)length);
                if (i + 1 < count) address += length + Next(ref pos);
            }
        }
    }

    public FirmwareRange RangeAt(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, RangeCount);
        int group = index / Group, pos = offsets[group] + sizeof(uint);
        uint address = GroupAddress(group);
        uint length = Next(ref pos);
        for (int i = 0; i < index % Group; i++)
        {
            address += length + Next(ref pos);
            length = Next(ref pos);
        }
        return new(address, (int)length);
    }

    // The first range containing or following the address. RangeCount means past the last.
    public int FindRange(uint address)
    {
        if (RangeCount == 0) return 0;
        int lo = 0, hi = offsets.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (GroupAddress(mid) <= address) lo = mid + 1;
            else hi = mid;
        }
        if (lo == 0) return 0;
        int group = lo - 1, pos = offsets[group] + sizeof(uint);
        uint start = GroupAddress(group);
        int limit = Math.Min(RangeCount, lo * Group);
        for (int i = group * Group; i < limit; i++)
        {
            uint length = Next(ref pos);
            if (start + (length - 1) >= address) return i;
            if (i + 1 < limit) start += length + Next(ref pos);
        }
        return limit;
    }

    public static Task<FirmwareComparison> ReadAsync(FirmwareInput left, FirmwareInput right, CancellationToken token = default)
        => Task.Run(async () =>
        {
            if (!Path.IsPathFullyQualified(left.Path) || !Path.IsPathFullyQualified(right.Path))
                throw new InvalidDataException("请先选择两个文件。");
            var pair = await FirmwareFiles.ReadPairAsync(left.Path, right.Path, false, token).ConfigureAwait(false);
            // HEX decoding compacts payload into the input buffer. Compare the
            // original records before parsing either side.
            bool rawEqual = pair.Left.AsSpan().SequenceEqual(pair.Right);
            FirmwareImage Decode(FirmwareInput input, byte[] buffer, string side)
            {
                try { return FirmwareImage.Decode(input, buffer, token); }
                catch (InvalidDataException ex)
                {
                    throw new InvalidDataException($"{side}侧 {Path.GetFileName(input.Path)}　{ex.Message}", ex);
                }
            }
            var first = Decode(left, pair.Left, "左");
            var second = Decode(right, pair.Right, "右");
            return new FirmwareComparison(first, second, rawEqual, token);
        }, token);
}
