using Line = FluentDiff.Core.TextComparer.Line;

namespace FluentDiff.Core;

internal sealed class LineAlignment(List<Line> left, List<Line> right, int keyCount, TextOptions rules, CancellationToken token)
{
    private const int MaxDistance = 1536;
    // Charge both frontier cells and traversed equal lines. Limit applies to all
    // segments combined, including retries around unique anchors.
    private int _remaining = 4_000_000;
    public List<TextDiffRow> Rows { get; } = new(Math.Max(left.Count, right.Count));
    public List<int> Hunks { get; } = [];
    public bool IsCoarse { get; private set; }

    public void Run()
    {
        Segment(0, left.Count, 0, right.Count, true);
        token.ThrowIfCancellationRequested();
    }

    private void Emit(int x, int y)
    {
        if ((Rows.Count & 1023) == 0) token.ThrowIfCancellationRequested();
        var a = x < 0 ? default : left[x];
        var b = y < 0 ? default : right[y];
        // Newlines affect the verdict, never alignment. A CRLF conversion should
        // not hide the position of an inserted line or displace the entire file.
        var kind = x < 0 ? TextChange.Added : y < 0 ? TextChange.Removed :
            a.Id == b.Id && (rules.IgnoreLineEndings || a.Ending == b.Ending) ? TextChange.Equal : TextChange.Modified;
        if (kind != TextChange.Equal && (Rows.Count == 0 || Rows[^1].Kind == TextChange.Equal))
            Hunks.Add(Rows.Count);
        Rows.Add(new(x + 1, y + 1, a.Text ?? "", b.Text ?? "", a.Ending ?? "", b.Ending ?? "", kind,
            x < 0 ? -1 : a.Offset, y < 0 ? -1 : b.Offset));
    }

    private void Pair(int x, int endX, int y, int endY)
    {
        while (x < endX || y < endY) Emit(x < endX ? x++ : -1, y < endY ? y++ : -1);
    }

    private void Segment(int x, int endX, int y, int endY, bool allowAnchors)
    {
        while (x < endX && y < endY && left[x].Id == right[y].Id) Emit(x++, y++);
        int originalEnd = endX;
        while (x < endX && y < endY && left[endX - 1].Id == right[endY - 1].Id)
        {
            if ((endX & 1023) == 0) token.ThrowIfCancellationRequested();
            endX--;
            endY--;
        }
        if (x == endX || y == endY) Pair(x, endX, y, endY);
        else
        {
            var matches = Myers(x, endX - x, y, endY - y);
            bool retryGaps = matches == null && allowAnchors;
            if (retryGaps) matches = UniqueAnchors(x, endX, y, endY);
            if (matches == null)
            {
                IsCoarse = true;
                Pair(x, endX, y, endY);
            }
            else
            {
                void Gap(int toX, int toY)
                {
                    if (retryGaps) Segment(x, toX, y, toY, false);
                    else Pair(x, toX, y, toY);
                }
                foreach (var (i, j) in matches)
                {
                    if (x != i || y != j) Gap(i, j);
                    Emit(i, j);
                    x = i + 1;
                    y = j + 1;
                }
                Gap(endX, endY);
            }
        }
        while (endX < originalEnd) Emit(endX++, endY++);
    }

    // Store only reachable diagonals at each edit distance. In layer d, slot i
    // represents diagonal k = 2*i - d. Trace storage is capped at about 4.6 MiB.
    private List<(int X, int Y)>? Myers(int x0, int n, int y0, int m)
    {
        if (_remaining <= 0 || Math.Abs(n - m) > MaxDistance) return null;
        int limit = Math.Min(n + m, MaxDistance);
        var trace = new int[limit + 1][];
        static bool Insert(int[] previous, int i) =>
            i == 0 || (i < previous.Length && previous[i - 1] < previous[i]);

        for (int d = 0; d <= limit; d++)
        {
            token.ThrowIfCancellationRequested();
            if ((_remaining -= d + 1) < 0) return null;
            var next = trace[d] = new int[d + 1];
            var previous = d == 0 ? Array.Empty<int>() : trace[d - 1];
            for (int i = 0; i <= d; i++)
            {
                int x = d == 0 ? 0 : Insert(previous, i) ? previous[i] : previous[i - 1] + 1;
                int y = x - (2 * i - d);
                while (x < n && y < m && left[x0 + x].Id == right[y0 + y].Id)
                {
                    if (--_remaining < 0) return null;
                    if ((_remaining & 4095) == 0) token.ThrowIfCancellationRequested();
                    x++;
                    y++;
                }
                next[i] = x;
                if (x >= n && y >= m) return Backtrack(d);
            }
        }
        return null;

        List<(int, int)> Backtrack(int distance)
        {
            var result = new List<(int, int)>((n + m - distance) / 2);
            int x = n, y = m;
            for (int d = distance; d > 0; d--)
            {
                int i = (x - y + d) / 2;
                var previous = trace[d - 1];
                int prevI = Insert(previous, i) ? i : i - 1;
                int prevX = previous[prevI], prevY = prevX - (2 * prevI - (d - 1));
                while (x > prevX && y > prevY)
                {
                    if ((result.Count & 4095) == 0) token.ThrowIfCancellationRequested();
                    result.Add((x0 + --x, y0 + --y));
                }
                x = prevX;
                y = prevY;
            }
            // The common prefix was emitted before Myers was called.
            result.Reverse();
            return result;
        }
    }

    // Patience fallback. Pick the longest ordered chain of lines occurring
    // exactly once on both sides. Only the gaps still need alignment.
    private List<(int X, int Y)>? UniqueAnchors(int x, int endX, int y, int endY)
    {
        int[] Positions(List<Line> lines, int start, int end)
        {
            var indices = new int[keyCount + 1];
            for (int i = start; i < end; i++)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                ref var entry = ref indices[lines[i].Id];
                entry = entry == 0 ? i + 1 : -1;
            }
            return indices;
        }
        var a = Positions(left, x, endX);
        var b = Positions(right, y, endY);
        var tails = new int[Math.Min(endX - x, endY - y)];
        var predecessor = new int[endY - y];
        int count = 0;
        for (int i = x; i < endX; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            int id = left[i].Id;
            if (a[id] <= 0 || b[id] <= 0) continue;
            int j = b[id] - 1;
            // Every right index is unique, so BinarySearch returns ~insertionPoint.
            int index = ~Array.BinarySearch(tails, 0, count, j);
            predecessor[j - y] = index == 0 ? -1 : tails[index - 1];
            tails[index] = j;
            if (index == count) count++;
        }
        if (count == 0) return null;
        var anchors = new List<(int, int)>(count);
        for (int j = tails[count - 1]; j >= 0; j = predecessor[j - y])
        {
            if ((anchors.Count & 4095) == 0) token.ThrowIfCancellationRequested();
            anchors.Add((a[right[j].Id] - 1, j));
        }
        anchors.Reverse();
        return anchors;
    }
}
