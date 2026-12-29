using System.IO.Compression;
using FluentDiff.Core;
using FluentDiff.Engineering;

namespace FluentDiff.Tests;

public static class BatchTests
{
    private sealed class Observer(Action<BatchResult> action) : IProgress<BatchResult>
    {
        public void Report(BatchResult value) => action(value);
    }

    private static void Check(bool condition, string reason)
    {
        if (!condition) throw new Exception("Batch: " + reason);
    }

    public static async Task RunAsync()
    {
        var temp = Directory.CreateTempSubdirectory("FluentDiff-Batch-");
        try
        {
            string FileName(string name) => Path.Join(temp.FullName, name);
            string Input(string name, string value)
            {
                string path = FileName(name);
                File.WriteAllText(path, value);
                return path;
            }
            var a = Input("左 测试.txt", "Foo  \r\n");
            var b = Input("右 测试.txt", "foo\n");
            var rules = new CompareRules(IgnoreCase: true, IgnoreLineEndings: true, IgnoreTrailingWhitespace: true);
            BatchJob bytes = new(a, b);
            BatchJob[] mixed = [
                bytes,
                new(a, b, Rules: rules),
                new(a, FileName("not-here")),
                new(Input("a.json", """{"a": 1, "b": 2}"""), Input("b.json", """{"b":2, "a":1}""")),
                new(Input("invalid.json", "{"), a, BatchMode.Json),
                new(Input("a.xml", "<a x='1'/>"), Input("b.xml", "<a x='2'/>")),
                new(Input("a.csv", "id,c\nA,1\nB,2"), Input("b.tsv", "id\tc\nB\t2\nA\t1"), ByKey: true),
                new(a, b, BatchMode.Text), bytes
            ];
            var observed = new List<BatchResult>();
            var results = await BatchRunner.RunAsync(mixed, new Observer(observed.Add));
            Check(results.Length == mixed.Length && observed.SequenceEqual(results) &&
                results.Select(r => r.Job).SequenceEqual(mixed), "progress, duplicate pairs and order");
            Check(results[0] is { Mode: BatchMode.Bytes, Differences: 5, Outcome: BatchOutcome.Different } &&
                results[0] == results[^1], "exact bytes, longer tail");
            Check(results[1] is { Mode: BatchMode.Text, Outcome: BatchOutcome.Equal } &&
                results[7] is { Mode: BatchMode.Text, Differences: 1 }, "text rules apply per job");
            Check(results[2].Outcome == BatchOutcome.Error && results[4].Outcome == BatchOutcome.Error &&
                results.All(r => !r.Summary.Contains(temp.Name)), "private, isolated errors");
            Check(results[3] is { Mode: BatchMode.Json, Outcome: BatchOutcome.Equal } &&
                results[5] is { Mode: BatchMode.Xml, Outcome: BatchOutcome.Different, Differences: 1 } &&
                results[6] is { Mode: BatchMode.Table, Outcome: BatchOutcome.Equal }, "automatic data modes");

            var first = temp.CreateSubdirectory("tree-A");
            var second = temp.CreateSubdirectory("tree-B");
            string source = Input(Path.Join("tree-A", "main.c"), "x");
            Input(Path.Join("tree-B", "main.c"), "x");
            Input(Path.Join("tree-B", "main.o"), "y");
            first.CreateSubdirectory("empty");
            var trees = new BatchJob(first.FullName, second.FullName);
            var filtered = trees with { Rules = CompareRules.Presets[2] };
            ZipFile.CreateFromDirectory(first.FullName, FileName("left.zip"));
            ZipFile.CreateFromDirectory(second.FullName, FileName("right.zip"));
            var archives = new BatchJob(FileName("left.zip"), FileName("right.zip"));
            var noHits = new CompareRules(Include: "*.unmatched");
            var data = await BatchRunner.RunAsync([trees, filtered, archives, archives with { Rules = filtered.Rules },
                trees with { Rules = noHits }, archives with { Rules = noHits }]);
            Check(data[0] is { Mode: BatchMode.Folders, Differences: 2 } &&
                data[1] is { Mode: BatchMode.Folders, Outcome: BatchOutcome.Equal } &&
                data[2] is { Mode: BatchMode.Archive, Differences: 2 } &&
                data[3] is { Mode: BatchMode.Archive, Outcome: BatchOutcome.Equal }, "folder and archive filters");
            Check(data[4].Outcome == BatchOutcome.Error && data[5].Outcome == BatchOutcome.Error, "empty filter scope");
            first.CreateSubdirectory("src");
            second.CreateSubdirectory("src");
            Input(Path.Join("tree-A", "src", "driver.c"), "before");
            Input(Path.Join("tree-B", "src", "driver.c"), "after");
            var obj = Input(Path.Join("tree-A", "main.o"), "x");
            using (File.Open(obj, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var scoped = await BatchRunner.RunAsync([filtered, trees, trees with { Rules = noHits }]);
                Check(scoped[0] is { Outcome: BatchOutcome.Different, Differences: 1 } &&
                    scoped[1].Outcome == BatchOutcome.Error && scoped[2].Outcome == BatchOutcome.Error,
                    "skip locked excluded files, keep nonmatching ancestors and fail an empty scope");
            }
            using (File.Open(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var locked = await BatchRunner.RunAsync([filtered, new(source, source), new(a, a)]);
                Check(locked[0].Outcome == BatchOutcome.Error && locked[1].Outcome == BatchOutcome.Error &&
                    locked[2].Outcome == BatchOutcome.Equal, "locked inputs are never considered equal");
            }

            var invalid = await BatchRunner.RunAsync([new(a, first.FullName), new(a, b, BatchMode.Folders),
                new(a, b, ByKey: true), new(a, b, BatchMode.Bytes, Rules: rules), new(a, b, (BatchMode)99),
                new(a, b, BatchMode.Text, Rules: new(IgnorePattern: "[")), new("", ""), trees with { Rules = rules }]);
            Check(invalid.All(r => r.Outcome == BatchOutcome.Error), "invalid inputs and conflicting flags");
            foreach (int size in new[] { 0, BatchRunner.MaxJobs + 1 })
            {
                try { await BatchRunner.RunAsync(Enumerable.Repeat(bytes, size).ToArray()); }
                catch (ArgumentException) { continue; }
                throw new Exception("Invalid queue size accepted");
            }

            using var stop = new CancellationTokenSource();
            int completed = 0;
            try
            {
                await BatchRunner.RunAsync(mixed, new Observer(_ => { completed++; stop.Cancel(); }), stop.Token);
                throw new Exception("Batch cancellation ignored");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            Check(completed == 1, "cancel before dispatching the next job");
            using var last = new CancellationTokenSource();
            try
            {
                await BatchRunner.RunAsync([bytes], new Observer(_ => last.Cancel()), last.Token);
                throw new Exception("Final progress cancellation ignored");
            }
            catch (OperationCanceledException) when (last.IsCancellationRequested) { }

            string secret = Input("private.pem", "do-not-export");
            var report = BatchRunner.Report([.. results, .. await BatchRunner.RunAsync([new(secret, secret)])]);
            foreach (var format in new[] { ReportFormat.Csv, ReportFormat.Html })
            {
                string path = FileName(format == ReportFormat.Csv ? "out.csv" : "out.html");
                await ReportExporter.ExportAsync(report, path, format);
                string body = await File.ReadAllTextAsync(path);
                Check(!body.Contains(temp.Name) && !body.Contains("do-not-export") && !body.Contains("private.pem")
                    && body.Contains("a.json") && body.Contains("b.tsv"), "sanitized report " + format);
            }
            Check(File.ReadAllText(a) == "Foo  \r\n", "batch must not rewrite inputs");
        }
        finally { temp.Delete(true); }
    }
}
