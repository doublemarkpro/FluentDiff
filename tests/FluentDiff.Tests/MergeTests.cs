using FluentDiff.Core;

namespace FluentDiff.Tests;

public static class MergeTests
{
    private static void Check(bool ok, string scenario)
    {
        if (!ok) throw new InvalidOperationException("Merge test failed: " + scenario);
    }

    private static void Expect<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }

    public static Task RunAsync()
    {
        Blocks();
        Boundaries();
        Normalized();
        History();
        Fork();
        Stale();
        Limits();
        Randomized();
        return Task.CompletedTask;
    }

    private static readonly TextOptions Ignore = new(true, true);

    private static void Blocks()
    {
        const string a = "Head \r\n旧一\r\nkeep\r\n旧二\r\nEnd";
        const string b = "Head\n新一\nkeep  \n新二\nEnd\n";
        var comparison = TextComparer.Compare(a, b, Ignore);
        Check(comparison.Hunks.SequenceEqual([1, 3]), "fixture");
        var session = new MergeSession(a, b);
        session.CopyHunk(comparison, 1, true);
        Check(session.Left == "Head \r\n旧一\r\nkeep\r\n新二\nEnd" && session.Right == b, "copy second block");
        session.Undo();
        Check(session.Left == a && !session.LeftDirty && !session.CanUndo, "undo block");
        session.CopyAll(comparison, true);
        Check(session.Left == "Head \r\n新一\nkeep\r\n新二\nEnd" && session.Right == b && !session.CanRedo,
            "copy all keeps ignored context and source block separators");
        session.Undo();
        Check(session.Left == a && !session.CanUndo, "all blocks one action");
        session.CopyAll(comparison, false);
        Check(session.Right == "Head\n旧一\r\nkeep  \n旧二\r\nEnd\n" && !session.LeftDirty && session.RightDirty,
            "reverse direction retains ignored whitespace");
        session.CopyAll(TextComparer.Compare(a, session.Right, Ignore), false);
        session.Undo();
        Check(session.Right == b && !session.CanUndo, "copy zero differences is a no-op");
        var middle = new MergeSession("a\nb\nc\nd", "a\nX\nd");
        middle.CopyHunk(TextComparer.Compare(middle.Left, middle.Right), 0, false);
        Check(middle.Right == middle.Left, "one modified and one removed line in one block");
    }

    private static void Boundaries()
    {
        foreach (var (a, b) in new (string, string)[]
        {
            ("", "hello"), ("", "\n"), ("a", "a\nb"), ("a", "a\r\nb\r\n"),
            ("a", "a\n\n"), ("a\n", "a\nb"), ("a\rb", "a\rb\rc"),
            ("a\r\nb", "a\r\nmore\r\nb"), ("a\n", "first\na\n")
        })
        {
            var session = new MergeSession(a, b);
            var diff = TextComparer.Compare(a, b, Ignore);
            Check(diff.Hunks.Count == 1, "single suffix or prefix");
            session.CopyHunk(diff, 0, true);
            Check(session.Left == b, $"insert with line boundaries {a.Length}/{b.Length}");
            session.Undo();
            session.CopyHunk(diff, 0, false);
            Check(session.Right == a, $"delete with line boundaries {a.Length}/{b.Length}");
        }
        var endings = new MergeSession("one\ntwo\r\n", "one\r\ntwo");
        endings.CopyAll(TextComparer.Compare(endings.Left, endings.Right), true);
        Check(endings.Left == "one\r\ntwo", "explicit newline-only changes");
        var seam = new MergeSession("a\rb\n", "a\n\nb\n");
        seam.CopyAll(TextComparer.Compare(seam.Left, seam.Right, Ignore), true);
        Check(seam.Left.ReplaceLineEndings("\n") == seam.Right, "adjacent CR and LF do not swallow a blank line");
        var lastBlank = new MergeSession("a\n\nz", "a\n  ");
        lastBlank.CopyAll(TextComparer.Compare(lastBlank.Left, lastBlank.Right, Ignore), true);
        Check(lastBlank.Left == "a\n\n", "deleting after a blank line retains the line");
        var whitespace = new MergeSession("A\n\n", "B\r \n");
        whitespace.CopyAll(TextComparer.Compare(whitespace.Left, whitespace.Right, new(true)), true);
        Check(whitespace.Left == "B\r \n", "avoid changing separate CR and LF when only whitespace is ignored");
    }

    private static void Normalized()
    {
        const string mixed = "a\nb\r\nc\nd\rE";
        var session = new MergeSession(mixed, "");
        session.EditNormalized(true, mixed.ReplaceLineEndings("\r"));
        Check(!session.CanUndo && session.Left == mixed, "normalized untouched document");
        session.EditNormalized(true, "a\rnew\rb\rc\rd\rE");
        Check(session.Left == "a\nnew\nb\r\nc\nd\rE", "insertion uses dominant separator, unchanged lines retain theirs");
        session.Undo();
        session.EditNormalized(true, "a\nB\nc\nd\nE\n");
        Check(session.Left == "a\nB\nc\nd\rE\n", "changed line and new final break use dominant separator");
        session.EditNormalized(true, "a\nB\nc\nd\nE");
        Check(session.Left == "a\nB\nc\nd\rE", "removing final break");
        session.EditNormalized(false, "x\ry\r");
        Check(session.Right == "x\r\ny\r\n", "Windows fallback for empty target");
        session.Edit(false, "\r\na\nB\r");
        Check(session.Right == "\r\na\nB\r", "raw edit never normalizes");
        session.EditNormalized(false, "\rX\rB\r");
        Check(session.Right == "\r\nX\r\nB\r", "first existing ending wins ties");
        var log = string.Concat(Enumerable.Repeat("index\r\nvalue\n", 20000));
        var editor = new MergeSession(log, "");
        editor.Edit(false, "undo target");
        editor.Undo();
        string displayed = log.ReplaceLineEndings("\r");
        long initial = GC.GetAllocatedBytesForCurrentThread();
        editor.EditNormalized(true, displayed);
        Check(GC.GetAllocatedBytesForCurrentThread() - initial < 65536 && editor.CanRedo &&
            ReferenceEquals(editor.Left, log), "unchanged editor skips line allocation and keeps redo");
        editor.EditNormalized(true, displayed[..^1]);
        Check(editor.Left == log[..^1] && !editor.CanRedo, "removing the last separator is a real edit");
        session.EditNormalized(false, "");
        Check(session.Right.Length == 0, "clear editor");
    }

    private static void History()
    {
        var s = new MergeSession("A😀", "B");
        s.Undo();
        s.Redo();
        Check(!s.CanUndo && !s.CanRedo && !s.LeftDirty && !s.RightDirty, "new session");
        s.Edit(true, "A😊");
        s.MarkSaved(true);
        s.Edit(false, "B2");
        s.Swap();
        Check(s.LeftDirty && !s.RightDirty && s.Left == "B2" && s.Right == "A😊", "swap follows documents");
        s.Undo();
        Check(!s.LeftDirty && s.Left == "B", "undo follows swap");
        s.Undo();
        Check(s.RightDirty && s.Right == "A😀", "cross saved point and surrogate pair");
        s.Edit(true, "B");
        Check(s.CanRedo, "no-op does not destroy redo");
        s.Swap();
        s.Redo();
        Check(!s.LeftDirty && s.Left == "A😊" && s.CanRedo, "redo to saved point after swap");
        s.Edit(false, "branch");
        Check(!s.CanRedo && s.RightDirty, "branch truncates redo");
        s.Edit(false, "B");
        Check(!s.RightDirty, "manual restoration of saved contents");
    }

    private static void Fork()
    {
        var source = new MergeSession("A", "B");
        source.Edit(true, "A1");
        source.MarkSaved(true);
        source.Edit(false, "B2");
        source.Swap();
        source.Undo();
        var copy = source.Fork();
        copy.Redo();
        copy.MarkSaved(true);
        copy.Swap();
        copy.Undo();
        Check(copy.Right == "B" && copy.RightDirty && !copy.LeftDirty, "worker has independent saved point");
        copy.Undo();
        copy.Edit(true, "worker");
        Check(copy.Left == "worker" && copy.LeftDirty && !copy.CanRedo, "worker branches independently");
        Check(source.Left == "B" && source.Right == "A1" && !source.LeftDirty && !source.RightDirty &&
            source.CanUndo && source.CanRedo, "worker does not change parent");
        source.Redo();
        Check(source.Left == "B2" && source.LeftDirty && copy.Right == "B", "independent document identities");
    }

    private static void Stale()
    {
        var s = new MergeSession("one\nold", "one\nnew");
        var diff = TextComparer.Compare(s.Left, s.Right);
        s.Edit(false, "two\nnew");
        Expect<InvalidOperationException>(() => s.CopyHunk(diff, 0, true));
        Check(s.Left == "one\nold" && !s.LeftDirty, "same-length source changed outside the block");
        s.Undo();
        s.Edit(true, "one\nold!");
        Expect<InvalidOperationException>(() => s.CopyAll(diff, true));
        Check(s.Left == "one\nold!", "target changed");
        s.Undo();
        s.Swap();
        Expect<InvalidOperationException>(() => s.CopyAll(diff, false));
        s.Swap();
        Expect<InvalidOperationException>(() => s.CopyAll(diff with { Hunks = [0] }, false));
        Expect<ArgumentOutOfRangeException>(() => s.CopyHunk(diff, 1, false));
        Check(s.CanRedo && !s.CanUndo && !s.LeftDirty && !s.RightDirty, "failed operation is transactional");
    }

    private static void Limits()
    {
        var s = new MergeSession("0", "");
        for (int i = 1; i <= MergeSession.MaxHistoryEntries + 5; i++) s.Edit(true, i.ToString());
        for (int i = 0; i < MergeSession.MaxHistoryEntries; i++) s.Undo();
        Check(!s.CanUndo && s.Left == "5", "bounded action count");
        Expect<InvalidDataException>(() => s.Edit(true, new string('\n', TextComparer.MaxLines + 1)));
        Check(s.CanRedo && s.Left == "5", "too many lines does not clear redo");
        string a = new('a', 512 * 1024), b = new('b', a.Length);
        var large = new MergeSession(a, "");
        int capacity = (int)(MergeSession.MaxHistoryBytes / (4L * a.Length));
        for (int i = 0; i < capacity + 3; i++) large.Edit(true, i % 2 == 0 ? b : a);
        int actions = 0;
        while (large.CanUndo) { large.Undo(); actions++; }
        Check(actions == capacity, "bounded retained delta bytes");
    }

    private static void Randomized()
    {
        var random = new Random(318);
        string[] parts = ["A", "a ", "  ", "\n", "\r", "\r\n", "😀", "一", "\t", "x"];
        string Sample() => string.Concat(Enumerable.Range(0, random.Next(35)).Select(_ => parts[random.Next(parts.Length)]));
        for (int n = 0; n < 1000; n++)
        {
            string a = Sample(), b = Sample();
            var raw = TextComparer.Compare(a, b);
            var options = new TextOptions((n & 1) != 0, (n & 2) != 0);
            var ignored = TextComparer.Compare(a, b, options);
            foreach (bool toLeft in new[] { true, false })
            {
                var session = new MergeSession(a, b);
                session.CopyAll(raw, toLeft);
                Check(session.Left == session.Right && session.Left == (toLeft ? b : a), $"raw copy {n}");
                session.Undo();
                Check(session.Left == a && session.Right == b, $"copy undo {n}");
                session.CopyAll(ignored, toLeft);
                Check(TextComparer.Compare(session.Left, session.Right, options).TextEqual, $"ignored copy {n}");
            }
            var editor = new MergeSession(a, "");
            editor.EditNormalized(true, a.ReplaceLineEndings("\r"));
            Check(editor.Left == a && !editor.CanUndo, $"round-trip mixed separators {n}");
            editor.EditNormalized(true, b.ReplaceLineEndings("\r"));
            Check(editor.Left.ReplaceLineEndings("\n") == b.ReplaceLineEndings("\n"), $"logical edit {n}");
        }
    }
}
