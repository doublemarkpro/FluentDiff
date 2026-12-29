using FluentDiff.Core;
using FluentDiff.Engineering;
using System.Text;
using System.Text.Json;

internal static class AutomationTests
{
    static void Check(bool valid, string reason)
    {
        if (!valid) throw new InvalidOperationException(reason);
    }

    static void Reject(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException) { return; }
        throw new InvalidOperationException("Expected a validation error.");
    }

    static async Task<string> Run(int expected, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Check(Automation.Handles(args), "CLI command did not route to automation.");
        int status = await Automation.RunAsync(args, output, error);
        Check(status == expected, $"CLI expected {expected}, got {status}. {error} {output}");
        Check(expected == 2 || error.ToString().Length == 0, "Successful command wrote a diagnostic.");
        return output.ToString().Trim();
    }

    public static async Task RunAsync()
    {
        Check(!Automation.Handles([]) && !Automation.Handles(["a", "b"]) &&
            !Automation.Handles(["--session", "file"]) && !Automation.Handles(["--difftool", "a", "b"]),
            "Automation captured an interactive command.");
        Check((await Run(0, "--help")).Contains("--batch"), "Missing batch help.");
        Check((await Run(0, "--version")).StartsWith("FluentDiff "), "Missing version.");
        await Run(2, "--compare");
        await Run(2, "--batch");
        await Run(2, "--json");
        var dir = Directory.CreateTempSubdirectory("FluentDiff-automation-");
        try
        {
            string PathIn(string name) => Path.Combine(dir.FullName, name);
            string FileAt(string name, string data)
            {
                string full = PathIn(name);
                File.WriteAllText(full, data);
                return full;
            }

            string a = FileAt("左 1.txt", "Sample = 1  \r\n");
            string b = FileAt("右 2.txt", "sample=2\n");
            string plan = PathIn("任务清单.json");
            string report = PathIn("report.json");
            await Run(0, "--compare", a, a);
            await Run(1, "--compare", a, b, "--mode", "bytes");
            await Run(0, "--compare", a, b, "--ignore-case", "--ignore-whitespace", "--ignore-line-endings",
                "--ignore-pattern", "[0-9]");
            await Run(2, "--compare", a, b, "--mode", "2");
            await Run(2, "--compare", a, b, "--mode", "bytes", "--ignore-case");
            await Run(2, "--compare", a, b, "--mode", "text", "--by-key");
            await Run(2, "--compare", a, b, "--mode", "bytes", "--unknown");
            await Run(2, "--compare", a, b, "--ignore-pattern", "(");
            await Run(2, "--compare", a, b, "--report", "--json");
            await Run(2, "--compare", a, b, "--json", "--json");
            await Run(2, "--compare", a, b, "--report", PathIn("log.txt"));
            Check(!File.Exists(PathIn("log.txt")), "Unsupported report file created.");
            using (var diagnostic = new StringWriter())
            {
                int code = await Automation.RunAsync(["--batch", plan, "--report", PathIn("bad.txt")],
                    TextWriter.Null, diagnostic);
                Check(code == 2 && diagnostic.ToString().Contains("扩展名"), "Validate report before opening the plan.");
            }
            await Run(2, "--compare", a, b, "--report", PathIn("missing/result.csv"));
            Check(!Directory.Exists(PathIn("missing")), "Report created a missing directory.");

            string before = FileAt("before.csv", "id,value\nb,8\na,9");
            string after = FileAt("after.csv", "id,value\na,9\nb,8");
            await Run(1, "--compare", before, after);
            await Run(0, "--compare", before, after, "--by-key");
            var rules = new CompareRules("normalize", IgnoreCase: true, IgnoreWhitespace: true,
                IgnoreLineEndings: true, IgnorePattern: "[0-9]");
            BatchJob[] jobs = [new(a, b, BatchMode.Text, Rules: rules), new(a, b, BatchMode.Bytes),
                new(before, after, BatchMode.Table, true), new(PathIn("missing.txt"), b)];
            BatchFile.Save(plan, jobs);
            Check(BatchFile.Load(plan).SequenceEqual(jobs), "Plan round trip failed.");
            Check(!File.ReadAllText(plan).Contains(dir.Name), "Project-local paths should be portable.");
            Reject(() => BatchFile.Save(plan, jobs));
            Reject(() => BatchFile.Save(PathIn("bad.json"), []));
            Reject(() => BatchFile.Save(PathIn("bad.json"), Enumerable.Repeat(jobs[0], 1001).ToArray()));
            await Run(2, "--batch", plan, "--mode", "auto");
            string json = await Run(2, "--batch", plan, "--report", report, "--json");
            Check(json == File.ReadAllText(report) && !json.Contains(dir.Name), "Inconsistent or unsafe JSON report.");
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            Check(root.GetProperty("version").GetInt32() == 1 && root.GetProperty("total").GetInt32() == 4 &&
                root.GetProperty("equal").GetInt32() == 2 && root.GetProperty("different").GetInt32() == 1 &&
                root.GetProperty("errors").GetInt32() == 1, "Batch totals do not match.");
            var results = root.GetProperty("results");
            Check(results[0].GetProperty("mode").GetString() == "text" &&
                results[1].GetProperty("outcome").GetString() == "different" &&
                results[2].GetProperty("index").GetInt32() == 3 &&
                results[3].GetProperty("outcome").GetString() == "error", "Batch order or outcomes changed.");

            string manual = PathIn("manual.json");
            File.WriteAllText(manual, """
                {"version":1,"jobs":[{"left":"左 1.txt","right":"右 2.txt","rules":{"ignoreCase":true},"mode":"text"}]}
                """, new UTF8Encoding(true));
            Check(BatchFile.Load(manual)[0].Rules?.IgnoreCase == true, "Missing BOM or rule support.");
            await Run(1, "--batch", manual, "--report", PathIn("report.html"));
            Check(File.ReadAllText(PathIn("report.html")).Contains("FluentDiff"), "No HTML result.");
            await Run(2, "--batch", manual, "--report", report);
            Check(File.ReadAllText(report) == json, "Report overwritten.");
            await Run(2, "--batch", manual, "--report", manual);
            Check(BatchFile.Load(manual).Length == 1, "Batch manifest overwritten.");

            foreach (var malformed in new[]
            {
                "[]", "null", "{}", "{", """{"version":2,"jobs":[]}""",
                """{"version":1,"jobs":[null]}""",
                """{"version":1,"jobs":[{"left":"a","right":"b","mode":"text,folders"}]}""",
                """{"version":1,"jobs":[{"left":"a","left":"b","right":"c"}]}""",
                """{"version":1,"jobs":[{"left":"a","right":"b","bykey":true}]}""",
                """{"version":1,"jobs":[{"left":"a","right":"b","rules":{"ignoreCase":false,"ignoreCase":true}}]}""",
                """{"version":1,"jobs":[{"left":"a","right":"b","rules":{"exclude":"../secret"}}]}""",
                """{"version":1,"jobs":[{"left":"a","right":"b","rules":{"include":" ;； ","exclude":"*.o"}}]}""",
                """{"version":1,"jobs":[{"left":"a","right":"b"}],"run":"tool"}"""
            })
            {
                File.WriteAllText(manual, malformed);
                Reject(() => BatchFile.Load(manual));
            }
            var input = FileAt("=command.csv", "id,value");
            string csv = PathIn("summary.csv");
            await Run(0, "--compare", input, input, "--report", csv);
            Check(File.ReadAllText(csv).Contains("'=command.csv"), "Unsafe spreadsheet label.");
            await Run(2, "--compare", input, input, "--report", input);
            Check(File.ReadAllText(input) == "id,value", "Input file overwritten.");

            string folder = Directory.CreateDirectory(PathIn("tree")).FullName;
            FileAt("tree/value.txt", "ok");
            string injected = Path.Combine(folder, "summary.json");
            await Run(2, "--compare", b, b, "--report", PathIn("tree./summary.json"));
            Check(!File.Exists(injected), "An ambiguous parent directory was normalized before validation.");
            await Run(0, "--compare", folder, folder, "--mode", "folders", "--include", "*.txt");
            await Run(2, "--compare", folder, folder, "--include", ";;");
            await Run(2, "--compare", folder, folder, "--include", ";;", "--exclude", "*.bak");
            await Run(2, "--compare", folder, folder, "--include", "*.txt", "--exclude", " ； ");
            using (File.Open(FileAt("tree/held.o", "object"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var filtered = await Run(0, "--compare", folder, folder, "--include", "*.txt", "--json",
                    "--report", PathIn("scope.json"));
                Check(filtered == File.ReadAllText(PathIn("scope.json")), "Filtered report differs from stdout.");
                await Run(2, "--compare", folder, folder, "--include", "*.o");
            }
            await Run(2, "--compare", folder, folder, "--report", injected);
            Reject(() => BatchFile.Save(injected, [new(folder, folder)]));
            Check(!File.Exists(injected), "Output inserted inside input tree.");
            string absent = PathIn("absent.json");
            await Run(2, "--compare", absent, b, "--report", absent);
            Check(!File.Exists(absent), "Missing input became a report.");
            using var stopped = new CancellationTokenSource();
            stopped.Cancel();
            Check(await Automation.RunAsync(["--batch", plan, "--report", PathIn("cancel.json")],
                TextWriter.Null, TextWriter.Null, stopped.Token) == 130 && !File.Exists(PathIn("cancel.json")),
                "Cancellation did not prevent output.");
        }
        finally { dir.Delete(recursive: true); }
    }
}
