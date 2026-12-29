using System.Runtime.InteropServices;
using System.Text;
using FluentDiff.Core;
using FluentDiff.Engineering;

namespace FluentDiff.Tests;

public static class ReportTests
{
    private static void Check(bool ok, string scenario)
    {
        if (!ok) throw new InvalidOperationException("Report export failed: " + scenario);
    }

    public static async Task RunAsync()
    {
        var folder = Directory.CreateTempSubdirectory("FluentDiff-reports-");
        try
        {
            Destinations(folder.FullName);
            await FormatsAsync(folder.FullName);
            await FailureAsync(folder.FullName);
            await ComparisonsAsync(folder.FullName);
            var data = new DocumentDiff(DocumentKind.Table, [
                new("设备", "B2", "secret-value", "=SUM(1,2)", DocumentChange.Changed, "secret-header"),
                new("设备", "A4", "ignore-me", "ignore-me", DocumentChange.Same),
                new("设备", "B7", null, "excluded", DocumentChange.RightOnly)]);
            foreach (var include in new[] { false, true })
            {
                var document = ComparisonReports.Document("A", "B", data, data.Rows.Take(2).ToArray(), include);
                string path = Path.Combine(folder.FullName, $"table-{include}.csv");
                await ReportExporter.ExportAsync(document, path, ReportFormat.Csv);
                var body = await File.ReadAllTextAsync(path);
                if (!body.Contains("B2") || body.Contains("A4") || body.Contains("B7") ||
                    body.Contains("secret-value") != include || body.Contains("secret-header") != include ||
                    include && !body.Contains("'=SUM(1,2)"))
                    throw new InvalidDataException("Table report scope, redaction or CSV formula escaping failed.");
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    private static void Destinations(string folder)
    {
        string root = Directory.CreateDirectory(Path.Combine(folder, "Protected folder with long name")).FullName;
        string nested = Directory.CreateDirectory(Path.Combine(root, "Subdirectory")).FullName;
        string sibling = Directory.CreateDirectory(root + "-outside").FullName;
        string file = Path.Combine(folder, "Original source file with long name.html");
        File.WriteAllText(file, "unchanged");
        string[] files = [file];
        string[] roots = [root];
        void Reject(string target)
        {
            try { ReportDestination.Validate(target, files, roots); }
            catch (InvalidDataException e) when (e.Message.Contains('报') || e.Message.Contains('比')) { return; }
            throw new InvalidOperationException($"Unprotected destination: {target}");
        }
        Reject(file);
        Reject(Path.Combine(sibling, "..", Path.GetFileName(file)));
        Reject(Path.Combine(root, "output.csv"));
        Reject(Path.Combine(nested, "output.html"));
        ReportDestination.Validate(Path.Combine(sibling, "output.csv"), files, roots);
        string other = Path.Combine(folder, "other.html");
        ReportDestination.Validate(other, [file, null], [null, root + Path.DirectorySeparatorChar]);
        File.WriteAllText(other, "another");
        ReportDestination.Validate(other, files, roots);

        if (OperatingSystem.IsWindows())
        {
            Reject(file.ToUpperInvariant());
            Reject(file + ":stream.html");
            // Some NTFS volumes disable short-name creation.
            static string Short(string path)
            {
                char[] buffer = new char[32768];
                uint len = GetShortPathNameW(path, buffer, (uint)buffer.Length);
                return len > 0 && len < buffer.Length ? new string(buffer, 0, (int)len) : path;
            }
            Reject(Short(file));
            Reject(Path.Combine(Short(root), "report.html"));
            var alias = Path.Combine(folder, "hardlink.html");
            if (CreateHardLinkW(alias, file, 0)) Reject(alias);
        }

        // Creating a symbolic link requires an explicit privilege on some
        // Windows machines. Exercise the guard wherever links are available.
        var link = Path.Combine(folder, "link");
        try { Directory.CreateSymbolicLink(link, nested); }
        catch (UnauthorizedAccessException) { }
        catch (IOException) when (OperatingSystem.IsWindows()) { }
        if (Directory.Exists(link))
        {
            Reject(Path.Combine(link, "report.html"));
            Directory.Delete(link);
        }
        Check(File.ReadAllText(file) == "unchanged" && File.ReadAllText(other) == "another",
            "destination validation must be read only");
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateHardLinkW(string name, string existing, nint attributes);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint GetShortPathNameW(string path, [Out] char[] buffer, uint length);

    private static DiffReport Example(IEnumerable<IReadOnlyList<string>> rows) =>
        new("旧版</title><script>run()</script>", @"C:\private\甲.c", @"\\private\share\乙.c",
            new DateTimeOffset(2026, 12, 29, 9, 10, 11, TimeSpan.FromHours(8)), "检查 & 核对",
            [new("计数", "3")],
            [
                new("详细 <表>", ["路径", "备注"], rows),
                new("空表", ["字段"], []),
                new("结束", ["值"], [["末尾"]])
            ]);

    private static async Task FormatsAsync(string folder)
    {
        var html = Path.Combine(folder, "示例 报告.html");
        int reads = 0;
        IEnumerable<IReadOnlyList<string>> Rows()
        {
            Check(++reads == 1, "row generator consumed once");
            for (int i = 0; i < 2501; i++) yield return [$"src/头文件{i}.h", "\"<&>"];
        }
        await ReportExporter.ExportAsync(Example(Rows()), html);
        var doc = File.ReadAllText(html);
        Check(!doc.Contains("private") && doc.Contains("甲.c") && doc.Contains("乙.c"), "hide local and UNC prefixes");
        Check(!doc.Contains("<script>") && doc.Contains("&lt;/title&gt;") && doc.Contains("&quot;&lt;&amp;&gt;") &&
            doc.Contains("default-src 'none'") && doc.Contains("@media print"), "safe, standalone HTML");
        Check(doc.Contains("2026-12-29 09:10:11 +08:00") && doc.Contains("共 2501 条记录") &&
            doc.Contains("头文件2500.h") && doc.Contains("空表") && doc.Contains("末尾"), "complete multipage data");

        var csv = Path.Combine(folder, "详细.csv");
        string[] risky = ["=A1", " -1+2", "\t@foo", "\r\n+1", "\uFEFF＝2", " ＋2", "－2", "＠foo"];
        var data = risky.Select<string, IReadOnlyList<string>>(x => [x, "安全"]).Append(["a,\"b\"\r\nc", "说明"]).Append(["+123","-123"]);
        await ReportExporter.ExportAsync(Example(data), csv, ReportFormat.Csv);
        Check(File.ReadAllBytes(csv).AsSpan().StartsWith(Encoding.UTF8.Preamble), "CSV BOM");
        var text = File.ReadAllText(csv);
        Check(risky.All(x => text.Contains("\"'" + x + "\"")), "spreadsheet formula escapes");
        Check(text.Contains("\"+123\",\"-123\""), "numeric MAP deltas");
        Check(text.Contains("\"a,\"\"b\"\"\r\nc\",\"说明\"\r\n") && text.Contains("末尾") &&
            !text.Contains("private"), "CSV quotes, embedded line breaks and all tables");

        await ReportExporter.ExportAsync(Example([["覆盖", "成功"]]), html);
        Check(File.ReadAllText(html).Contains("覆盖") && !File.ReadAllText(html).Contains("头文件2500.h"),
            "replace previous report");
    }

    private static async Task FailureAsync(string folder)
    {
        var target = Path.Combine(folder, "preserve.html");
        File.WriteAllText(target, "保留旧报告");
        try
        {
            await ReportExporter.ExportAsync(Example([["新","1"]]),target,overwrite:false);
            throw new InvalidOperationException("Expected direct save to reject an existing file");
        }
        catch (IOException) { }
        using var cancel = new CancellationTokenSource();
        IEnumerable<IReadOnlyList<string>> Abort()
        {
            yield return ["项目", "1"];
            cancel.Cancel();
            yield return ["项目", "2"];
        }
        try
        {
            await ReportExporter.ExportAsync(Example(Abort()), target, token: cancel.Token);
            throw new InvalidOperationException("Expected cancellation");
        }
        catch (OperationCanceledException) { }
        try
        {
            await ReportExporter.ExportAsync(Example([["一", "二", "三"]]), target);
            throw new InvalidOperationException("Expected invalid row length");
        }
        catch (InvalidDataException) { }
        try
        {
            await ReportExporter.ExportAsync(Example([]), target, ReportFormat.Csv);
            throw new InvalidOperationException("Expected invalid extension");
        }
        catch (ArgumentException) { }
        Check(File.ReadAllText(target) == "保留旧报告" && !Directory.EnumerateFiles(folder, "*.tmp").Any(),
            "no partial replacement or temporary files on failure");
    }

    private static async Task ComparisonsAsync(string folder)
    {
        string output = Path.Combine(folder, "comparison.html");
        async Task<string> Render(DiffReport report)
        {
            await ReportExporter.ExportAsync(report, output);
            return File.ReadAllText(output);
        }

        var row = new FolderRow(0, 0, "Core/main.c", @"C:\private\a", null,
            12, null, null, null, false, FolderStatus.Error, @"无法读取 C:\private\a", FileKind.Project);
        var dir = await Render(ComparisonReports.Folder("旧", "新", [row, row with
            { RelativePath = "signing.key", Kind = FileKind.Sensitive }], true, true));
        Check(dir.Contains("Core/main.c") && !dir.Contains("private") && !dir.Contains("signing.key") &&
            dir.Contains("未完成核验") && dir.Contains("筛选"), "relative paths, sensitive data and partial results");

        var compared = TextComparer.Compare("same\nprivateText\n", "same\nchanged\n");
        var compact = await Render(ComparisonReports.Text("左", "右", compared, new(), null, false));
        var full = await Render(ComparisonReports.Text("左", "右", compared, new(), null, true));
        Check(!compact.Contains("privateText") && compact.Contains("<td>2</td>") &&
            full.Contains("privateText") && full.Contains("changed"), "text details are opt-in");

        var sensitive = ComparisonReports.Text(@"C:\private\.env.prod", "signing.key", compared, new(), null, false);
        var safe = await Render(sensitive);
        Check(sensitive.LeftName == "敏感项" && sensitive.RightName == "敏感项" &&
            !safe.Contains(".env.prod") && !safe.Contains("signing.key") && !safe.Contains("privateText"),
            "sensitive inputs hidden without a directory scan");

        var alternating = new byte[2003];
        for (int i = 0; i < alternating.Length; i += 2) alternating[i] = 1;
        var raw = await BinaryDifference.CompareAsync(alternating, new byte[alternating.Length]);
        var rawReport = ComparisonReports.Bytes("a", "b", raw, false, false, 0, 0);
        Check(rawReport.Tables.Single().Rows.Count() == 1000 && rawReport.Description.Contains("截断") &&
            rawReport.Summary.Any(kv => kv.Key == "差异区间" && kv.Value == "1002"), "explicit range truncation");

        string hex = Path.Combine(folder, "source.hex"), bin = Path.Combine(folder, "image.bin");
        File.WriteAllText(hex, ":020000040800F2\n:020000001122CB\n:00000001FF\n");
        File.WriteAllBytes(bin, [0x11, 0x22]);
        var fw = await FirmwareComparison.ReadAsync(new(hex, FirmwareFormat.IntelHex, 0x10), new(bin, FirmwareFormat.Binary, 0x08000010));
        var image = await Render(ComparisonReports.Bytes("source.hex", "image.bin", fw, true, false, 0x10, 0x08000010));
        Check(image.Contains("记录地址 + 0x00000010") && image.Contains("0x08000010") && image.Contains("映像数据</dt><dd>相同") &&
            image.Contains("原始字节</dt><dd>不同"), "equivalent payloads with different representation");

        const string linker = "Linker script and memory map\n .text.init 0x08000000 0x10 src/file.o\n";
        var before = LinkerMap.Parse("old.map", linker);
        var after = LinkerMap.Parse("new.map", linker.Replace("0x10", "0x18"));
        var map = await Render(ComparisonReports.Maps("a.map", "b.map", before, after, null));
        Check(map.Contains("init") && map.Contains("<td>+8</td>") && map.Contains("缺表") &&
            map.Contains("Flash 用量</td><td>—</td>"), "MAP deltas and unknown totals");
        var modules = ComparisonReports.Maps("a.map", "b.map", before, after, MapGroup.Modules);
        Check(modules.Tables.Select(x => x.Title).SequenceEqual(["内存用量", "模块"]), "single MAP group");
    }
}
