namespace FluentDiff.Core;

public sealed partial class ThreeWayMerge
{
    // Compact line starts let us discard each TextComparison before computing
    // the next one. Original slices are never reconstructed from display rows.
    private sealed class Source(string text, List<int> offsets, string? ending)
    {
        public readonly string Text = text;
        public readonly string? Ending = ending;
        public int Count => offsets.Count - 1;
        public string Slice(int start, int end) => Text[offsets[start]..offsets[end]];

        public static Source Read(string text, CancellationToken token)
        {
            if (text.Length > TextComparer.MaxFileBytes)
                throw new InvalidDataException("三方比较的单份文本超过 33,554,432 个 UTF-16 代码单元。");
            var starts = new List<int> { 0 };
            int[] counts = [0, 0, 0], first = [int.MaxValue, int.MaxValue, int.MaxValue];
            for (int pos = 0; pos < text.Length;)
            {
                if ((starts.Count & 1023) == 0) token.ThrowIfCancellationRequested();
                if (starts.Count > TextComparer.MaxLines)
                    throw new InvalidDataException("三方比较的单份文本超过 50 万行。");
                int n = text.AsSpan(pos).IndexOfAny('\r', '\n');
                if (n < 0) pos = text.Length;
                else
                {
                    pos += n;
                    int style = text[pos] == '\n' ? 0 : pos + 1 < text.Length && text[pos + 1] == '\n' ? 1 : 2;
                    if (counts[style]++ == 0) first[style] = pos;
                    pos += style == 1 ? 2 : 1;
                }
                starts.Add(pos);
            }
            int best = 0;
            for (int i = 1; i < 3; i++)
                if (counts[i] > counts[best] || counts[i] == counts[best] && first[i] < first[best]) best = i;
            return new Source(text, starts, counts[best] == 0 ? null : best switch { 0 => "\n", 1 => "\r\n", _ => "\r" });
        }

        private ReadOnlySpan<char> Line(int index)
        {
            int start = offsets[index];
            return Text.AsSpan(start, offsets[index + 1] - start);
        }

        public bool Same(int start, int count, Source other, int otherStart, int otherCount, CancellationToken token)
        {
            if (count != otherCount) return false;
            for (int i = 0; i < count; i++)
            {
                if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
                var a = Line(start + i);
                var b = other.Line(otherStart + i);
                if (!a.TrimEnd("\r\n").SequenceEqual(b.TrimEnd("\r\n"))) return false;
                if (start + i == Count - 1 && otherStart + i == other.Count - 1 && Terminated(a) != Terminated(b))
                    return false;
            }
            return true;
        }
    }

    // Half-open base intervals. A zero-width interval denotes an insertion
    // between two lines. Its order relative to an adjacent change is known.
    private readonly record struct Edit(int Start, int End, int Count);

    private static List<Edit> Changes(Source basis, Source side, CancellationToken token, ref bool coarse)
    {
        // Git often provides LF blobs beside CRLF working-tree inputs. The
        // existing line map can identify that case without another full diff.
        if (ReferenceEquals(basis, side) || basis.Same(0, basis.Count, side, 0, side.Count, token)) return [];
        var diff = TextComparer.Compare(basis.Text, side.Text, new(IgnoreLineEndings: true), token);
        coarse |= diff.IsCoarse;
        var edits = new List<Edit>(diff.Hunks.Count);
        int line = 0, start = -1, replacement = 0;
        void Flush()
        {
            if (start < 0) return;
            edits.Add(new(start, line, replacement));
            start = -1;
            replacement = 0;
        }
        for (int i = 0; i < diff.Rows.Count; i++)
        {
            if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
            var row = diff.Rows[i];
            // Preserve a final-newline-only edit. When an append or deletion
            // moves EOF, the separator belongs to that edit, not the neighbour.
            bool finalBreakChanged = i == diff.Rows.Count - 1 &&
                (row.LeftEnding.Length == 0) != (row.RightEnding.Length == 0);
            if (row.Kind == TextChange.Equal && !finalBreakChanged) Flush();
            else
            {
                if (start < 0) start = line;
                if (row.RightNumber != 0) replacement++;
            }
            if (row.LeftNumber != 0) line++;
        }
        Flush();
        return edits;
    }

    public static ThreeWayMerge Compare(string basis, string local, string remote, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(basis);
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(remote);
        token.ThrowIfCancellationRequested();
        var ancestor = Source.Read(basis, token);
        var ours = local == basis ? ancestor : Source.Read(local, token);
        var theirs = remote == basis ? ancestor : remote == local ? ours : Source.Read(remote, token);
        bool coarse = false;
        var a = Changes(ancestor, ours, token, ref coarse);
        var b = ReferenceEquals(ours, theirs) ? a : Changes(ancestor, theirs, token, ref coarse);
        var blocks = Align(ancestor, ours, theirs, a, b, token, ref coarse);
        token.ThrowIfCancellationRequested();
        return new(blocks, ours.Ending ?? ancestor.Ending ?? theirs.Ending ?? "\r\n", coarse);
    }

    private static List<ThreeBlock> Align(Source basis, Source local, Source remote, List<Edit> a, List<Edit> b,
        CancellationToken token, ref bool coarse)
    {
        var blocks = new List<ThreeBlock>();
        int ai = 0, bi = 0, x = 0, y = 0, z = 0;
        int fromX = 0, fromY = 0, fromZ = 0;
        ThreeKind? pending = null;
        void Flush()
        {
            if (pending is not { } kind) return;
            blocks.Add(new(blocks.Count, kind, basis.Slice(fromX, x), local.Slice(fromY, y),
                remote.Slice(fromZ, z), fromX + 1, fromY + 1, fromZ + 1));
            (fromX, fromY, fromZ) = (x, y, z);
            pending = null;
        }
        void Add(ThreeKind kind, int n, int l, int r)
        {
            if (kind != pending) Flush();
            pending = kind;
            x += n;
            y += l;
            z += r;
        }
        ThreeKind Classify(int n, int l, int r)
        {
            bool sameL = basis.Same(x, n, local, y, l, token);
            bool sameR = basis.Same(x, n, remote, z, r, token);
            if (sameL) return sameR ? ThreeKind.Equal : ThreeKind.Remote;
            if (sameR) return ThreeKind.Local;
            return local.Same(y, l, remote, z, r, token) ? ThreeKind.Both : ThreeKind.Conflict;
        }

        while (ai < a.Count || bi < b.Count)
        {
            token.ThrowIfCancellationRequested();
            int start = Math.Min(ai < a.Count ? a[ai].Start : int.MaxValue, bi < b.Count ? b[bi].Start : int.MaxValue);
            int gap = start - x;
            if (gap > 0) Add(ThreeKind.Equal, gap, gap, gap);
            // Insertions on opposite sides at the same gap compete. At the
            // start or end of a replacement they remain separate edits.
            bool addA = ai < a.Count && a[ai].End == start;
            bool addB = bi < b.Count && b[bi].End == start;
            if (addA || addB)
            {
                int l = addA ? a[ai++].Count : 0;
                int r = addB ? b[bi++].Count : 0;
                Add(Classify(0, l, r), 0, l, r);
                continue;
            }

            // Transitive overlap matters: one large edit may contain several
            // disjoint edits on the opposite side, including interior inserts.
            int limit = start + 1, da = 0, db = 0;
            bool balanced = true;
            int oldA = ai, oldB = bi;
            while (ai < a.Count && a[ai].Start < limit || bi < b.Count && b[bi].Start < limit)
            {
                if (((ai + bi) & 1023) == 0) token.ThrowIfCancellationRequested();
                bool takeA = ai < a.Count && a[ai].Start < limit;
                var edit = takeA ? a[ai++] : b[bi++];
                limit = Math.Max(limit, edit.End);
                int delta = edit.Count - (edit.End - edit.Start);
                balanced &= delta == 0;
                if (takeA) da += delta;
                else db += delta;
            }
            int size = limit - start;
            if (oldB == bi) Add(ThreeKind.Local, size, size + da, size);
            else if (oldA == ai) Add(ThreeKind.Remote, size, size, size + db);
            else if (balanced && !coarse)
            {
                // E.g. both edited the first line identically, then only the
                // remote edited its neighbour. A hunk-level conflict loses that.
                for (int i = 0; i < size; i++) Add(Classify(1, 1, 1), 1, 1, 1);
            }
            else Add(Classify(size, size + da, size + db), size, size + da, size + db);
        }
        int tail = basis.Count - x;
        if (tail != local.Count - y || tail != remote.Count - z)
            throw new InvalidDataException("三方对齐不完整，未生成合并结果。");
        if (tail > 0 || pending == null) Add(ThreeKind.Equal, tail, tail, tail);
        Flush();
        return blocks;
    }
}
