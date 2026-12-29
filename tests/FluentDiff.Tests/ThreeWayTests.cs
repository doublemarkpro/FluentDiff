using FluentDiff.Core;
using System.Text;

namespace FluentDiff.Tests;

public static class ThreeWayTests
{
    public static Task RunAsync()
    {
        Independent();
        Conflicts();
        Choices();
        Endings();
        Budgets();
        Projections();
        return Task.CompletedTask;
    }

    private static void Check(bool ok, string scenario)
    {
        if (!ok) throw new InvalidOperationException("Three-way " + scenario);
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException("Three-way expected " + typeof(T).Name);
    }

    private static ThreeWayMerge Automatic(string basis, string local, string remote, string expected)
    {
        var m = ThreeWayMerge.Compare(basis, local, remote);
        Check(m.Unresolved == 0 && m.Result() == expected, $"auto merge {basis} / {local} / {remote}");
        return m;
    }

    private static void Independent()
    {
        var empty = Automatic("", "", "", "");
        Check(empty.Blocks.Single().Kind == ThreeKind.Equal, "empty");
        var adjacent = Automatic("a\nb\nc\nd", "a\nB\nc\nd", "a\nb\nC\nd", "a\nB\nC\nd");
        Check(adjacent.Blocks.Select(b => b.Kind).SequenceEqual([ThreeKind.Equal, ThreeKind.Local, ThreeKind.Remote,
            ThreeKind.Equal]), "adjacent changes");
        var shared = Automatic("a\nb\nc", "A\nB\nc", "a\nB\nC", "A\nB\nC");
        Check(shared.Blocks[1].Kind == ThreeKind.Both, "identical overlap");
        Automatic("a\nb\nc\n", "a\nc\n", "a\nb\nC\n", "a\nC\n");
        Automatic("a\nb\nc\n", "a\nx\nb\nc\n", "a\nB\nc\n", "a\nx\nB\nc\n");
        Automatic("a\nb\nc\n", "a\nX\nc\n", "a\nb\ny\nc\n", "a\nX\ny\nc\n");
        Automatic("a\nb\nc", "a\nc", "a\nb\nx\nc", "a\nx\nc");
        var offsets = Automatic("a\nb\nc\nd", "x\na\nb\nc\nd", "a\nb\nd", "x\na\nb\nd");
        Check(offsets.Blocks[0] == new ThreeBlock(0, ThreeKind.Local, "", "x\n", "", 1, 1, 1),
            "line number of insertion");
        Check(offsets.Blocks[2] == new ThreeBlock(2, ThreeKind.Remote, "c\n", "c\n", "", 3, 4, 3),
            "line number of deletion");
        Check(Automatic("a\n", "a\nx\n", "a\nx\n", "a\nx\n").Blocks[^1].Kind == ThreeKind.Both,
            "same gap insert only once");
        Check(Automatic("same\n", "", "", "").Blocks.Single().Kind == ThreeKind.Both, "same deletion");
        Automatic("k\nz\nk\n", "L\nz\nk\n", "k\nz\nR\n", "L\nz\nR\n");
    }

    private static void Conflicts()
    {
        var m = ThreeWayMerge.Compare("head\nold\nend", "head\n本地\nend", "head\n传入\nend");
        Check(m.Unresolved == 1 && m.Blocks[1].Kind == ThreeKind.Conflict, "overlap");
        Check(m.Preview(1) == "<<<<<<< LOCAL\n本地\n||||||| BASE\nold\n=======\n传入\n>>>>>>> REMOTE\n",
            "diff3 preview");
        Reject<InvalidOperationException>(() => m.Result());
        var insert = ThreeWayMerge.Compare("a\nb", "a\none\nb", "a\ntwo\nb");
        Check(insert.Unresolved == 1 && insert.Blocks[1].Base == "", "different insertions");
        insert.Choose(1, ThreeChoice.Base);
        Check(insert.Result() == "a\nb", "reject insertions");
        var deleted = ThreeWayMerge.Compare("a\nb\nc", "a\nc", "a\nB\nc");
        Check(deleted.Unresolved == 1 && deleted.Blocks[1].Local == "", "delete versus edit");
        deleted.Choose(1, ThreeChoice.Local);
        Check(deleted.Result() == "a\nc", "keep deletion");
        var interior = ThreeWayMerge.Compare("a\nb\nc\nd", "a\nd", "a\nb\nX\nc\nd");
        Check(interior.Unresolved == 1 && interior.Blocks[1].Remote == "b\nX\nc\n", "insert inside deletion");
        var chained = ThreeWayMerge.Compare("0\n1\n2\n3\n4\n5\n6", "0\nL\n6", "0\nA\n2\nB\n4\nC\n6");
        Check(chained.Unresolved == 1 && chained.Blocks[1].Remote == "A\n2\nB\n4\nC\n", "overlap closure");
        var markers = "<<<<<<< literal\n=======\n>>>>>>> literal\n";
        Automatic(markers, markers, markers, markers);
    }

    private static void Choices()
    {
        var m = ThreeWayMerge.Compare("a\nx\nb", "L\nx\nY", "R\nx\nZ");
        Check(m.Unresolved == 2 && !m.CanUndo && !m.CanRedo && m.Choice(0) == ThreeChoice.Auto, "initial state");
        m.Choose(0, ThreeChoice.LocalThenRemote);
        m.Choose(2, ThreeChoice.RemoteThenLocal);
        Check(m.Result() == "L\nR\nx\nZ\nY", "both orders with missing final newline");
        m.Undo();
        Check(m.Unresolved == 1 && m.CanRedo && m.Choice(2) == ThreeChoice.Auto, "undo");
        m.Redo();
        Check(m.Unresolved == 0 && !m.CanRedo, "redo");
        m.Choose(0, ThreeChoice.Manual, "自定义");
        m.Choose(2, ThreeChoice.Manual, "");
        Check(m.Result() == "自定义\nx\n", "join manual without EOL and delete last block");
        m.Undo();
        m.Choose(2, ThreeChoice.Remote);
        Check(!m.CanRedo && m.Result() == "自定义\nx\nZ", "new history after undo");
        m.Choose(0, ThreeChoice.Auto);
        Check(m.Unresolved == 1, "reopen");
        m.Choose(0, ThreeChoice.Base);
        Check(m.Result() == "a\nx\nZ", "base resolution");
        Reject<ArgumentOutOfRangeException>(() => m.Choose(-1, ThreeChoice.Auto));
        Reject<ArgumentOutOfRangeException>(() => m.Choice(m.Blocks.Count));
        Reject<ArgumentOutOfRangeException>(() => m.Preview(-1));
        Reject<ArgumentOutOfRangeException>(() => m.Choose(1, (ThreeChoice)99));
        Reject<ArgumentNullException>(() => m.Choose(1, ThreeChoice.Manual));
        for (int i = 0; i < 230; i++) m.Choose(0, ThreeChoice.Manual, i.ToString());
        int undo = 0;
        while (m.CanUndo) { m.Undo(); undo++; }
        Check(undo == MergeSession.MaxHistoryEntries, "bounded history");
    }

    private static void Endings()
    {
        var m = Automatic("a\nb\nc\n", "a\r\nB\r\nc\r\n", "a\nb\nC\n", "a\r\nB\r\nC\r\n");
        Check(m.PreferredEnding == "\r\n" && m.Blocks[^1].Remote == "C\n", "local style, original slices");
        Automatic("a\nb\nc\n", "a\r\nb\r\nc\r\n", "a\nb\nc\n", "a\r\nb\r\nc\r\n");
        Automatic("a\nb\nc\n", "a\rb\rc\r", "a\nB\nc\n", "a\rB\rc\r");
        Automatic("a\nb\nc", "a\r\nb\nc", "a\nb\nC", "a\r\nb\nC");
        Automatic("a\nb", "a\nb", "a\nb\n", "a\nb\n");
        Automatic("a\nb\n", "a\nb\n", "a\nb", "a\nb");
        Automatic("a", "A", "a\nb", "A\nb");
        Automatic("a\nb", "A\nb", "a", "A");
        Automatic("a\nb", "a", "A\nb", "A");
        Automatic("a\n\nz", "a\n\nz", "a\n\n", "a\n\n");
        Automatic("", "", "空\n😀", "空\n😀");
        Automatic("a\n", "a\r\n", "a\nb\u2028c\n", "a\r\nb\u2028c\r\n");
        var trailing = ThreeWayMerge.Compare("a", "a ", "a\t");
        Check(trailing.Unresolved == 1, "trailing whitespace is significant");
    }

    private static void Budgets()
    {
        Reject<OperationCanceledException>(() => ThreeWayMerge.Compare("a", "b", "c", new(true)));
        Reject<InvalidDataException>(() => ThreeWayMerge.Compare("", new string('\n', TextComparer.MaxLines + 1), ""));
        var all = string.Concat(Enumerable.Repeat("base\n", 1600));
        var l = string.Concat(Enumerable.Repeat("local\n", 1600));
        var r = string.Concat(Enumerable.Repeat("remote\n", 1600));
        var m = ThreeWayMerge.Compare(all, l, r);
        Check(m.IsCoarse && m.Unresolved == 1, "budget fallback retains ambiguous overlap");
        m.Choose(0, ThreeChoice.Remote);
        Check(m.Result() == r, "no coarse truncation");
        string longLine = new('n', 95_000);
        Automatic("header\nx", "HEADER\nx", "header\n" + longLine, "HEADER\n" + longLine);
    }

    private static void Projections()
    {
        var random = new Random(2306);
        string[] values = ["", "a", "b", "😀", " "], ends = ["\r\n", "\n", "\r"];
        string RandomText()
        {
            var text = new StringBuilder();
            int n = random.Next(11);
            for (int i = 0; i < n; i++)
            {
                text.Append(values[random.Next(values.Length)]);
                if (i + 1 < n || random.Next(2) != 0) text.Append(ends[random.Next(ends.Length)]);
            }
            return text.ToString();
        }
        for (int i = 0; i < 400; i++)
        {
            string a = RandomText(), l = RandomText(), r = RandomText();
            var m = ThreeWayMerge.Compare(a, l, r);
            Check(string.Concat(m.Blocks.Select(b => b.Base)) == a && string.Concat(m.Blocks.Select(b => b.Local)) == l &&
                string.Concat(m.Blocks.Select(b => b.Remote)) == r, "lossless projection");
            foreach (var (choice, original) in new[] { (ThreeChoice.Base, a), (ThreeChoice.Local, l), (ThreeChoice.Remote, r) })
            {
                for (int j = 0; j < m.Blocks.Count; ++j) m.Choose(j, choice);
                Check(m.Result().ReplaceLineEndings("\n") == original.ReplaceLineEndings("\n"), "force one side");
            }
            Automatic(a, l, a, l);
            Automatic(a, r, r, r);
            Check(ThreeWayMerge.Compare(a, a, r).Result().ReplaceLineEndings("\n") == r.ReplaceLineEndings("\n"),
                "remote-only edit");
        }
    }
}
