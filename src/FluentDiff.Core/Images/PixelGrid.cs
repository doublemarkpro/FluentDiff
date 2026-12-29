namespace FluentDiff.Core;

// Keep exact counts and bounds in a small grid. No full-resolution mask or
// per-pixel flood-fill queue is needed, even for a 16-megapixel noise image.
internal sealed class PixelGrid
{
    private struct Cell
    {
        internal int X, Y, LastX, LastY, Count;

        internal void Include(int x, int y, int lastX, int lastY, int pixels)
        {
            X = Count == 0 ? x : Math.Min(X, x);
            Y = Count == 0 ? y : Math.Min(Y, y);
            LastX = Math.Max(LastX, lastX);
            LastY = Math.Max(LastY, lastY);
            Count += pixels;
        }

        internal void Merge(in Cell cell) => Include(cell.X, cell.Y, cell.LastX, cell.LastY, cell.Count);
        internal readonly PixelRegion Bounds => new(X, Y, LastX - X + 1, LastY - Y + 1, Count);
    }

    private readonly int shift;
    private int cols, rows;
    private Cell[] cells;

    internal PixelGrid(int width, int height)
    {
        cols = width;
        rows = height;
        while (cols * rows > 65536)
        {
            cols = (cols + 1) / 2;
            rows = (rows + 1) / 2;
            shift++;
        }
        cells = new Cell[cols * rows];
    }

    internal void AddRun(int x, int end, int y)
    {
        int row = (y >> shift) * cols;
        while (x < end)
        {
            int column = x >> shift;
            int next = Math.Min(end, (column + 1) << shift);
            cells[row + column].Include(x, y, next - 1, y, next - x);
            x = next;
        }
    }

    internal IReadOnlyList<PixelRegion> Regions(CancellationToken token)
    {
        while (true)
        {
            if (Components(token) is { } regions)
            {
                regions.Sort((a, b) => a.Y == b.Y ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
                return regions.AsReadOnly();
            }

            // A very fragmented picture is still navigable. Merge 2x2 tiles
            // and retry instead of truncating regions or losing their counts.
            int w = (cols + 1) / 2, h = (rows + 1) / 2;
            var next = new Cell[w * h];
            for (int i = 0; i < cells.Length; i++)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                if (cells[i].Count != 0) next[(i / cols / 2) * w + i % cols / 2].Merge(cells[i]);
            }
            cells = next;
            cols = w;
            rows = h;
        }
    }

    private List<PixelRegion>? Components(CancellationToken token)
    {
        var visited = new bool[cells.Length];
        var queue = new int[cells.Length];
        var regions = new List<PixelRegion>();
        for (int i = 0; i < cells.Length; ++i)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            if (cells[i].Count == 0 || visited[i]) continue;
            if (regions.Count >= PixelComparison.MaxRegions) return null;
            var bounds = new Cell();
            visited[i] = true;
            queue[0] = i;
            int tail = 1;
            for (int head = 0; head < tail; ++head)
            {
                if ((head & 4095) == 0) token.ThrowIfCancellationRequested();
                int id = queue[head], px = id % cols, py = id / cols;
                bounds.Merge(cells[id]);
                for (int y = Math.Max(0, py - 1); y <= Math.Min(rows - 1, py + 1); ++y)
                for (int x = Math.Max(0, px - 1); x <= Math.Min(cols - 1, px + 1); ++x)
                {
                    int other = y * cols + x;
                    if (visited[other] || cells[other].Count == 0) continue;
                    visited[other] = true;
                    queue[tail++] = other;
                }
            }
            regions.Add(bounds.Bounds);
        }
        return regions;
    }
}
