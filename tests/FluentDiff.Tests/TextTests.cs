using System.Text;
using FluentDiff.Core;

namespace FluentDiff.Tests;

public static class TextTests
{
    private static void Check(bool ok, string scenario)
    {
        if (!ok) throw new InvalidOperationException("Text comparison failed: " + scenario);
    }

    private static async Task Expect<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }

    public static async Task RunAsync()
    {
        Cases();
        CheckAlignment();
        Tokens();
        LargeInputs();
        await Expect<OperationCanceledException>(() =>
            Task.FromResult(TextComparer.Compare("a", "b", token: new(true))));
        var folder = Directory.CreateTempSubdirectory("FluentDiff-text-");
        try
        {
            await FilesAsync(Path.Combine(folder.FullName, "左 侧.txt"), Path.Combine(folder.FullName, "右 侧.txt"));
        }
        finally { folder.Delete(true); }
    }

    private static void Cases()
    {
        var empty = TextComparer.Compare("", "");
        Check(empty.TextEqual && empty.BytesEqual == null && empty.Rows.Count == 0, "empty clipboard texts");
        var inserted = TextComparer.Compare("", "\n");
        Check(inserted.Rows is [{ Kind: TextChange.Added, LeftNumber: 0, LeftOffset: -1, RightNumber: 1, Right: "" }],
            "empty line is present, missing side is a gap");
        var edit = TextComparer.Compare("start\r\nold\nextra\rkeep\nend", "start\r\nnew\nkeep\nextra\nend");
        Check(edit.Rows.Select(r => r.Kind).SequenceEqual([TextChange.Equal, TextChange.Modified, TextChange.Removed,
            TextChange.Equal, TextChange.Added, TextChange.Equal]) && edit.Hunks.SequenceEqual([1, 4]), "blocks");
        Check(edit.Rows[2] is { LeftNumber: 3, RightNumber: 0, LeftOffset: 11, LeftEnding: "\r" } &&
            edit.Rows[4] is { LeftNumber: 0, RightNumber: 4, Right: "extra" }, "numbers and UTF-16 offsets");
        Check(edit.LeftLineEnding == "混合" && edit.RightLineEnding == "混合", "mixed line endings");
        const string a = " foo \t\r\nbar\n", b = " foo\nbar";
        var spaces = new TextOptions(IgnoreTrailingWhitespace: true);
        var endings = new TextOptions(IgnoreLineEndings: true);
        Check(!TextComparer.Compare(a, b, spaces).TextEqual && !TextComparer.Compare(a, b, endings).TextEqual, "independent rules");
        var normalized = TextComparer.Compare(a, b, new(true, true));
        Check(normalized.TextEqual && normalized.Rows[0].Left == " foo \t" && normalized.Rows[1].RightEnding == "",
            "normalized keys preserve original content");
        Check(!TextComparer.Compare(" foo", "foo", new(true, true)).TextEqual, "keep indentation");
        var original = TextComparer.Compare("Name\nname\n", "NAME\nname\n", new(IgnoreCase: true));
        Check(original.TextEqual && original.Rows[0] is { Left: "Name", Right: "NAME" } &&
            original.Rows[1].Left == "name", "normalized matches must preserve each side's spelling");
        Check(!TextComparer.Compare("foo", "foo\n").TextEqual && TextComparer.Compare("foo", "foo\n", endings).TextEqual,
            "final newline");
        Check(TextComparer.Compare("1\r\n2\r\n", "0\n1\n2\n").Rows[0].Kind == TextChange.Added,
            "align by content across EOL changes");
    }

    private static void CheckAlignment()
    {
        // Compare the edit length to a small independent LCS oracle. Repeated
        // values force tie breaks and exercise snakes split by insertions.
        var random = new Random(203);
        string[] Sample() => Enumerable.Range(0, random.Next(22)).Select(_ => random.Next(5).ToString()).ToArray();
        static string Join(string[] lines) => string.Concat(lines.Select(s => s + "\n"));
        for (int run = 0; run < 600; run++)
        {
            var a = Sample();
            var b = Sample();
            var lengths = new int[a.Length + 1, b.Length + 1];
            for (int i = 1; i <= a.Length; i++)
                for (int j = 1; j <= b.Length; j++)
                    lengths[i, j] = a[i - 1] == b[j - 1] ? lengths[i - 1, j - 1] + 1 :
                        Math.Max(lengths[i - 1, j], lengths[i, j - 1]);
            var comparison = TextComparer.Compare(Join(a), Join(b));
            Check(!comparison.IsCoarse && comparison.Rows.Count(r => r.Kind == TextChange.Equal) == lengths[a.Length, b.Length],
                $"optimal edit length {run}");
            int x = 0, y = 0;
            foreach (var row in comparison.Rows)
            {
                if (row.LeftNumber != 0) Check(row.LeftNumber == ++x && a[x - 1] == row.Left, "left reconstruction");
                if (row.RightNumber != 0) Check(row.RightNumber == ++y && b[y - 1] == row.Right, "right reconstruction");
                Check(row.Kind == TextChange.Equal == (row.Left == row.Right), "content verdict");
            }
            Check(a.Length == x && b.Length == y, "preserve every source line");
        }
    }

    private static void Tokens()
    {
        // FluentGit 2432653, HistoryAcceptance: punctuation, CJK, repeated words and UTF-16 pairs.
        const string a = "old + shared(old, 这里, old, 😀)", b = "new + shared(old, 那里, old, 😊)";
        var marks = DiffTokens.Compare(a, b);
        Check(marks.Removed.Select(s => a.Substring(s.Start, s.Length)).SequenceEqual(["old", "这里", "😀"]) &&
            marks.Added.Select(s => b.Substring(s.Start, s.Length)).SequenceEqual(["new", "那里", "😊"]), "inline changes");
        var prefix = new string('a', 100_000);
        var large = TextComparer.Compare(prefix + "😀", prefix + "😊");
        var spans = DiffTokens.Compare(large.Rows[0].Left, large.Rows[0].Right);
        Check(large.HasLongLines && spans.Removed is [{ Start: 100_000, Length: 2 }] &&
            spans.Added is [{ Start: 100_000, Length: 2 }], "large line fallback keeps surrogate pair");
        string identifier = new string('a', 12_000) + "!", punctuation = new string('.', 4096);
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        var unequal = DiffTokens.Compare(identifier, punctuation);
        Check(GC.GetAllocatedBytesForCurrentThread() - allocated < 2_000_000, "bounded inline token allocations");
        Check(unequal.Removed is [{Start: 0, Length: 12_001}] && unequal.Added is [{Start: 0, Length: 4096}],
            "unbalanced token lengths preserve the changed intervals");
    }

    private static void LargeInputs()
    {
        string repeated = string.Concat(Enumerable.Repeat("code\n", 50_000));
        var large = TextComparer.Compare(repeated + repeated, repeated + "inserted\n" + repeated);
        Check(large.Rows.Count == 100_001 && large.Hunks.SequenceEqual([50_000]) &&
            large.Rows[^1] is { LeftNumber: 100_000, RightNumber: 100_001 }, "hundred thousand lines");
        Check(ReferenceEquals(large.Rows[0].Left, large.Rows[^1].Right), "reuse exact line strings across files");
        var middle = string.Concat(Enumerable.Range(0, 2_000).Select(i => $"unchanged {i}\n"));
        var result = TextComparer.Compare("old\n" + middle + "x\n",
            string.Concat(Enumerable.Repeat("new\n", 2000)) + middle + "y\n");
        Check(result.IsCoarse && result.Rows.Count(r => r.Kind == TextChange.Equal) == 2_000 &&
            result.Hunks.SequenceEqual([0, 4_000]), "bounded fallback retains ordered unique anchors");
        var disjoint = TextComparer.Compare(new string('\n', 2000), string.Concat(Enumerable.Repeat("x\n", 2000)));
        Check(disjoint.IsCoarse && disjoint.Rows.Count == 2000 && !disjoint.TextEqual, "bounded disjoint strings");
    }

    private static async Task FilesAsync(string left, string right)
    {
        Task<TextComparison> Read(TextOptions? rules = null) => TextComparer.CompareFilesAsync(left, right, rules);
        var gbk = CodePagesEncodingProvider.Instance.GetEncoding(936)!;
        var legacy = gbk.GetBytes("设备\r\n");
        var modern = Encoding.UTF8.GetBytes("设备\n");
        await File.WriteAllBytesAsync(left, legacy);
        await File.WriteAllBytesAsync(right, modern);
        var original = await Read();
        Check(original is { BytesEqual: false, TextEqual: false, LeftEncoding: "GBK", RightEncoding: "UTF-8",
            LeftLineEnding: "CRLF", RightLineEnding: "LF" }, "per-side automatic encodings");
        var ignored = await Read(new(IgnoreLineEndings: true));
        Check(ignored is { BytesEqual: false, TextEqual: true }, "bytes independent from presentation rules");
        await Expect<InvalidDataException>(() => Read(new(LeftEncoding: TextCodec.Utf8)));
        Check((await File.ReadAllBytesAsync(left)).SequenceEqual(legacy) &&
            (await File.ReadAllBytesAsync(right)).SequenceEqual(modern), "inputs unchanged");
        foreach (var encoding in new[] { Encoding.Unicode, Encoding.BigEndianUnicode, Encoding.UTF8 })
        {
            await File.WriteAllTextAsync(left, "设备\n", encoding);
            var withBom = await Read();
            Check(withBom is { TextEqual: true, BytesEqual: false } && withBom.LeftEncoding.Contains("BOM"), "strip BOM");
        }
        await File.WriteAllBytesAsync(left, Encoding.BigEndianUnicode.GetBytes("设备\n"));
        Check((await Read(new(LeftEncoding: TextCodec.Utf16BE, RightEncoding: TextCodec.Utf8))).TextEqual,
            "manual UTF-16 without BOM");
        foreach (var invalid in new byte[][] { [0x81], [0, 1, 2, 0], [0xEF, 0xBB, 0xBF, 0xFF],
            [0xFF, 0xFE, 1], [0xFE, 0xFF, 0xD8, 0], [0, 0, 0xFE, 0xFF] })
        {
            await File.WriteAllBytesAsync(left, invalid);
            await Expect<InvalidDataException>(() => Read());
        }
        await File.WriteAllBytesAsync(left, []);
        Check(await TextComparer.CompareFilesAsync(left, null) is { TextEqual: true, BytesEqual: false, RightEncoding: "缺失" },
            "empty versus missing");
        Check(await TextComparer.CompareFilesAsync(null, right) is { TextEqual: false, BytesEqual: false, LeftEncoding: "缺失" },
            "missing left side");
        Check(await TextComparer.CompareFilesAsync(right, right) is { TextEqual: true, BytesEqual: true }, "same file");
        await Expect<OperationCanceledException>(() => TextComparer.CompareFilesAsync(left, right, token: new(true)));
        using (var oversized = File.Create(left)) oversized.SetLength(TextComparer.MaxFileBytes + 1L);
        await Expect<InvalidDataException>(() => Read());
        await Expect<InvalidDataException>(() => Task.FromResult(TextComparer.Compare(new string('\n', TextComparer.MaxLines + 1), "")));
    }
}
