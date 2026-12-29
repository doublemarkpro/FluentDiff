using System.Numerics;

namespace FluentDiff.Engineering;

/// <summary>Aligned rows containing mapped data, or only rows containing changed bytes.</summary>
public sealed class ByteRows
{
    // One 64-bit mask per occupied group of rows. Unmapped gaps, even across
    // the entire 32-bit address space, have no entries. Alternating differences
    // cost at most one bit per row within each group.
    private readonly record struct Page(uint FirstRow, int Index, ulong Mask);
    private readonly List<Page> pages = [];
    private readonly uint width;
    public int Count { get; }

    public ByteRows(IByteComparison comparison, int width, bool onlyChanges, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(comparison);
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(width, 256);
        token.ThrowIfCancellationRequested();
        this.width = (uint)width;
        int count = 0;
        uint page = 0;
        ulong mask = 0;
        void Flush()
        {
            if (mask == 0) return;
            pages.Add(new(page, count, mask));
            count = checked(count + BitOperations.PopCount(mask));
            mask = 0;
        }
        void Include(uint start, uint last)
        {
            uint firstRow = start / this.width, lastRow = last / this.width;
            for (uint block = firstRow & ~63u; ; block += 64)
            {
                if (block != page)
                {
                    Flush();
                    if ((pages.Count & 4095) == 0) token.ThrowIfCancellationRequested();
                    page = block;
                }
                ulong bits = firstRow > block ? ulong.MaxValue << (int)(firstRow - block) : ulong.MaxValue;
                if (lastRow - block < 64)
                {
                    mask |= bits & (ulong.MaxValue >> (63 - (int)(lastRow - block)));
                    break;
                }
                mask |= bits;
            }
        }

        if (onlyChanges)
        {
            int i = 0;
            foreach (var range in comparison.EnumerateRanges())
            {
                if ((i++ & 4095) == 0) token.ThrowIfCancellationRequested();
                Include(range.Start, range.Last);
            }
        }
        else
        {
            var left = comparison.Left.Blocks;
            var right = comparison.Right.Blocks;
            int i = 0, j = 0;
            long end = 0;
            while (i < left.Count || j < right.Count)
            {
                if (((i + j) & 4095) == 0) token.ThrowIfCancellationRequested();
                var block = j == right.Count || (i < left.Count && left[i].Start <= right[j].Start)
                    ? left[i++] : right[j++];
                if (block.End <= end) continue;
                Include((uint)Math.Max(block.Start, end), (uint)(block.End - 1));
                end = block.End;
            }
        }
        Flush();
        Count = count;
        token.ThrowIfCancellationRequested();
    }

    public uint AddressAt(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Count);
        int lo = 0, hi = pages.Count;
        while (lo + 1 < hi)
        {
            int mid = (lo + hi) / 2;
            if (pages[mid].Index <= index) lo = mid;
            else hi = mid;
        }
        var page = pages[lo];
        ulong mask = page.Mask;
        for (int n = index - page.Index; n > 0; n--) mask &= mask - 1;
        return (page.FirstRow + (uint)BitOperations.TrailingZeroCount(mask)) * width;
    }

    /// <summary>The row containing address, the next visible row, or Count at the end.</summary>
    public int FindRow(uint address)
    {
        uint row = address / width, first = row & ~63u;
        int lo = 0, hi = pages.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (pages[mid].FirstRow < first) lo = mid + 1;
            else hi = mid;
        }
        if (lo == pages.Count) return Count;
        var page = pages[lo];
        if (page.FirstRow != first) return page.Index;
        ulong earlier = (1UL << (int)(row - first)) - 1;
        return page.Index + BitOperations.PopCount(page.Mask & earlier);
    }
}
