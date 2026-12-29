using FluentDiff.Core;
using FluentDiff.Engineering;

namespace FluentDiff.Tests;

public static class RuleTests
{
    public static async Task RunAsync()
    {
        TextRules();
        Filters();
        Presets();
        InvalidRules();
        Reports();
        await FilesAsync();
    }

    private static void Check(bool ok, string scenario)
    {
        if (!ok) throw new InvalidOperationException("Comparison rules " + scenario);
    }

    private static void Reject(Action run, string contains)
    {
        try { run(); }
        catch (ArgumentException ex) when (ex.Message.Contains(contains)) { return; }
        throw new InvalidOperationException("Expected invalid rule: " + contains);
    }

    private static void TextRules()
    {
        var initial = new TextOptions(true, true, TextCodec.Gbk, TextCodec.Utf16BE);
        var options = new CompareRules("日志测试", IgnoreCase: true, IgnoreWhitespace: true,
            IgnorePattern: @"id=\d+").Apply(initial);
        Check(!options.IgnoreTrailingWhitespace && !options.IgnoreLineEndings &&
            options.LeftEncoding == TextCodec.Gbk && options.RightEncoding == TextCodec.Utf16BE, "encoding retained");
        Check(TextComparer.Compare("x ID=1\tY", "Xid=002y", options).TextEqual, "case-insensitive ignore pattern");
        Check(!TextComparer.Compare("X\n", "x\r\n", options).TextEqual, "line endings independent of whitespace");
        Check(!TextComparer.Compare("x\n", "x", options).TextEqual, "no final newline");
        Check(!TextComparer.Compare("x\ny", "xy", options).TextEqual, "line boundaries retained");
        Check(TextComparer.Compare("\t a\u00a0b\u2003c\u3000", "abc", options).TextEqual, "Unicode horizontal whitespace");
        Check(!TextComparer.Compare("a\u2028b", "ab", options).TextEqual, "vertical whitespace kept");
        Check(!TextComparer.Compare("a b", "ab", initial).TextEqual, "trailing whitespace is independent");
        Check(!TextComparer.Compare("VAL", "val").TextEqual, "default case");
        Check(TextComparer.Compare("AΩ", "aω", new(IgnoreCase: true)).TextEqual, "ordinal case");
        Check(TextComparer.Compare("a // x", "a", new(true, IgnorePattern: "//.*$")).TextEqual,
            "trim follows regex");
        Check(TextComparer.Compare("0 x 1 y2", " x  y", new(IgnorePattern: @"\d+")).TextEqual,
            "all non-overlapping matches removed");
        Check(!TextComparer.Compare("head\nid=5\nend", "head\nend", options).TextEqual, "ignored line remains a line");
        Check(!TextComparer.Compare("a\nb", "b", new(IgnorePattern: "^")).TextEqual, "zero-width match");
        var longText = new string('a', 100_000);
        Check(TextComparer.Compare(longText + "!", longText + "?", new(IgnorePattern: @"(a+)+$")).Hunks.Count == 1,
            "nested quantifier handled without catastrophic backtracking");

        const string left = "a Id=12 b\r\n旧  ID=1 \nTail";
        const string right = "A\tID=700B\r\n新ID=42 \r\ntail";
        var diff = TextComparer.Compare(left, right, options);
        Check(diff.Hunks.SequenceEqual([1]) && diff.Rows[0].Kind == TextChange.Equal &&
            diff.Rows[0].Left == "a Id=12 b" && diff.Rows[0].Right == "A\tID=700B" &&
            diff.Rows[1].LeftOffset == left.IndexOf('旧') && diff.Rows[1].RightOffset == right.IndexOf('新'),
            "raw rows and offsets preserved");
        var merge = new MergeSession(left, right);
        merge.CopyHunk(diff, 0, true);
        Check(merge.Left == "a Id=12 b\r\n新ID=42 \r\nTail" && merge.Right == right,
            "copy actual changed line without transforming source or context");
        merge.Undo();
        Check(merge.Left == left && !merge.LeftDirty, "lossless undo");

        // Copying a CR line next to an empty LF line must preserve both
        // logical breaks without pulling in text hidden by an ignore rule.
        const string blank = "A\n\nZ", masked = "B\rSECRET\nZ";
        var ignore = new TextOptions(IgnorePattern: "SECRET");
        var seam = new MergeSession(blank, masked);
        var comparison = TextComparer.Compare(blank, masked, ignore);
        Check(comparison.Hunks.SequenceEqual([0]) && comparison.Rows[1].Kind == TextChange.Equal,
            "masked adjacent line");
        seam.CopyHunk(comparison, 0, true);
        Check(seam.Left.ReplaceLineEndings("\n") == "B\n\nZ" && seam.Right == masked,
            "masked context never copied");
        seam.Undo();
        seam.Swap();
        seam.CopyAll(TextComparer.Compare(masked, blank, ignore), false);
        Check(seam.Right.ReplaceLineEndings("\n") == "B\n\nZ" && seam.Left == masked,
            "masked context never copied in reverse");
    }

    private static void Filters()
    {
        var empty = new CompareRules().CompileFilter();
        Check(!empty.IsActive && empty.Matches("src/test.h", false) && empty.Matches("path", true), "unfiltered");
        var f = new CompareRules(Include: " *.c ; *.H；docs/**/*.MD \r\n project??.ini\n图 纸.txt ",
            Exclude: @"build/;**\temp\;src/**/skip?.c;*.bak").CompileFilter();
        Check(f.IsActive && f.Matches("main.C", false) && f.Matches(@"A\B\FOO.h", false), "leaf case, separators");
        Check(f.Matches("DOCS/readme.md", false) && f.Matches("docs/zh/CN/help.md", false) &&
            !f.Matches("test/docs/readme.md", false), "recursive gap with root anchor");
        Check(f.Matches("local/图 纸.txt", false) && f.Matches("project20.INI", false) &&
            !f.Matches("project2.ini", false) && !f.Matches("project202.ini", false), "names and question marks");
        Check(!f.Matches("src/Build/a.c", false) && !f.Matches("TEMP/a.c", false) &&
            !f.Matches("src/more/temp/code.h", false), "exclude directory and descendants");
        Check(!f.Matches("src/skip1.c", false) && !f.Matches("src/A/B/skipX.c", false) &&
            f.Matches("src/more/skip12.c", false), "exclusions win");
        Check(!new PathFilter("src/*.c").Matches("src/lib/nested.c", false), "single star never crosses slash");
        Check(new PathFilter("**/api/**/v?/x.h").Matches("vendor/api/old/api/lib/v1/x.h", false),
            "more than one recursive gap");
        var dirs = new PathFilter(exclude: "obj/;out/bin/**;**/generated-?/;.git/");
        Check(!dirs.Matches("Obj/", true) && !dirs.Matches("lib/obj", true) && dirs.Matches("lib/obj", false) &&
            !dirs.Matches("out/bin", true) && !dirs.Matches("out/bin/a/b", false) &&
            dirs.Matches("nested/out/bin/test", false) && !dirs.Matches("lib/generated-a/x", false) &&
            !dirs.Matches(".git/config", false), "directory-only rules");
        var tree = new PathFilter("firmware/components/;./README;my [1].txt");
        Check(tree.Matches("firmware/components", true) && tree.Matches("firmware/components/a/b.c", false) &&
            !tree.Matches("firmware/component/b", false) && tree.Matches("README", false) &&
            !tree.Matches("old/README", false) && tree.Matches("D/my [1].txt", false), "folder include and literal names");
        Check(!new PathFilter("*.h", "*.h").Matches("a.h", false), "explicit exclusion precedence");
    }

    private static void Presets()
    {
        var presets = CompareRules.Presets;
        Check(presets[0] == new CompareRules("精确比较") && presets.Select(r => r.Name).Distinct().Count() == presets.Count,
            "preset names");
        foreach (var rule in presets) rule.CompileFilter();
        var embedded = presets.Single(r => r.Name == "嵌入式源码").CompileFilter();
        Check(embedded.Matches("src/Main.C", false) && !embedded.Matches("Objects/main.c", false) &&
            !embedded.Matches("firmware.bin", false), "embedded source preset");
        var docs = presets.Single(r => r.Name == "文档").CompileFilter();
        Check(docs.Matches("help/topic.md", false) && !docs.Matches("main.c", false), "documents preset");
        var log = presets.Single(r => r.Name == "日志").Apply(new());
        Check(TextComparer.Compare("[2026-11-12 12:20:30.123] ok", "2026-11-15T01:02:03 ok", log).TextEqual,
            "log timestamps");
    }

    private static void InvalidRules()
    {
        Reject(() => new CompareRules(IgnorePattern: "[").CompileFilter(), "正则");
        Reject(() => new CompareRules(IgnorePattern: @"(x)\1").CompileFilter(), "反向引用");
        Reject(() => new CompareRules(IgnorePattern: @"(?<=v=)\d+").CompileFilter(), "前后查找");
        Reject(() => new CompareRules(IgnorePattern: "a{1000000}").CompileFilter(), "正则");
        Reject(() => TextComparer.Compare("", "", new(IgnorePattern: new string('z', 513))), "512");
        Reject(() => TextComparer.Compare("", "", new(IgnorePattern: "a\nb")), "单行");
        foreach (var pattern in new[] { "a//b", "a/../b", "/root", @"C:\Code\*.cs", @"\\host\share", "x\0y", "x|y" })
            Reject(() => new CompareRules(Include: pattern).CompileFilter(), "包含");
        Reject(() => new CompareRules(Exclude: new string('x', 257)).CompileFilter(), "256");
        Reject(() => new CompareRules(Include: string.Join(";", Enumerable.Repeat("*.cs", 129))).CompileFilter(), "128");
        Reject(() => new CompareRules(Exclude: new string('x', 4097)).CompileFilter(), "4096");
    }

    private static void Reports()
    {
        var options = new TextOptions(IgnoreCase: true, IgnoreWhitespace: true, IgnorePattern: "private-label");
        var diff = TextComparer.Compare("private-label VALUE", "value", options);
        var report = ComparisonReports.Text("L", "R", diff, options, null, false);
        Check(report.Description.Contains("忽略横向空白") && report.Description.Contains("忽略大小写") &&
            report.Description.Contains("正则") && !report.Description.Contains("private-label") &&
            !report.Description.Contains("保留行尾空白"), "report enabled rules without pattern contents");
        string initial = ComparisonReports.Text("L", "R", TextComparer.Compare("a", "b"), new(), null, false).Description;
        Check(initial.StartsWith("保留行尾空白，保留换行符。", StringComparison.Ordinal), "existing report wording");
    }

    private static async Task FilesAsync()
    {
        var folder = Directory.CreateTempSubdirectory("FluentDiff-Rules-");
        try
        {
            string a = Path.Join(folder.FullName, "left.txt"), b = Path.Join(folder.FullName, "right.txt");
            File.WriteAllText(a, "VALUE 123\r\n");
            File.WriteAllText(b, "value42\n");
            var result = await TextComparer.CompareFilesAsync(a, b,
                new(IgnoreLineEndings: true, IgnoreCase: true, IgnoreWhitespace: true, IgnorePattern: @"\d+"));
            Check(result.TextEqual && result.BytesEqual == false && result.Rows.Single().LeftEnding == "\r\n" &&
                File.ReadAllText(a) == "VALUE 123\r\n" && File.ReadAllText(b) == "value42\n", "raw byte semantics");
        }
        finally { folder.Delete(true); }
    }
}
