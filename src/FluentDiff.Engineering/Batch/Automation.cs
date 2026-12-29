using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using FluentDiff.Core;

namespace FluentDiff.Engineering;

public static class Automation
{
    const string Help = """
        FluentDiff · 命令行比较

        FluentDiff.Cli.exe --compare <左路径> <右路径> [--mode <模式>] [比较选项] [输出选项]
        FluentDiff.Cli.exe --batch <清单.json> [输出选项]
        FluentDiff.Cli.exe --help    或    FluentDiff.Cli.exe --version

        模式    auto（默认） bytes  text  folders  table  archive  json  xml
        表格    --by-key    首行为表头，按首列唯一值匹配
        文本    --ignore-case    --ignore-whitespace    --ignore-trailing-whitespace
                --ignore-line-endings    --ignore-pattern <正则>
        路径    --include <模式>    --exclude <模式>    用分号分隔，适用于目录和压缩包
        输出    --json    输出 JSON 到标准输出
                --report <新文件.html|.csv|.json>    保存摘要，不覆盖现有文件

        示例    FluentDiff.Cli.exe --compare old.csv new.csv --by-key --json
                FluentDiff.Cli.exe --batch review.json --report summary.html

        清单示例    {"version":1,"jobs":[{"left":"old.csv","right":"new.csv","mode":"table","byKey":true}]}
        清单内相对路径从清单所在目录解析。命令行路径从当前工作目录解析。
        退出码    0 全部相同    1 存在差异    2 参数、比较或导出错误    130 已取消
        """;

    public static bool Handles(string[] args) => args.Length > 0 &&
        args[0].ToLowerInvariant() is "--compare" or "--batch" or "--help" or "-h" or "/?" or "--version"
            or "--mode" or "--by-key" or "--report" or "--json" or "--ignore-case" or "--ignore-whitespace"
            or "--ignore-trailing-whitespace" or "--ignore-line-endings" or "--ignore-pattern" or "--include" or "--exclude";

    sealed record Request(BatchJob[] Jobs, string? Report, bool Json);
    static Request Parse(string[] args)
    {
        var command = args.FirstOrDefault()?.ToLowerInvariant();
        if (command is not ("--compare" or "--batch"))
            throw new ArgumentException("请使用 --compare 或 --batch。运行 --help 查看用法。");
        bool batch = command == "--batch";
        string root = Environment.CurrentDirectory;
        int i = 1;
        string Next(string label)
        {
            if (i >= args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"缺少{label}。运行 --help 查看用法。");
            return args[i++];
        }

        string first = BatchFile.Resolve(Next(batch ? "清单路径" : "左侧路径"), root);
        string? right = batch ? null : BatchFile.Resolve(Next("右侧路径"), root);
        string? report = null;
        BatchMode mode = BatchMode.Auto;
        bool byKey = false, json = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        while (i < args.Length)
        {
            string name = args[i++].ToLowerInvariant();
            if (!seen.Add(name)) throw new ArgumentException("命令行选项重复。");
            if (name == "--json") json = true;
            else if (name == "--report") report = BatchFile.Resolve(Next("报告路径"), root);
            else if (batch) throw new ArgumentException("批量模式仅接受 --json 和 --report。请在比较清单中配置各项规则。");
            else if (name == "--mode") mode = BatchFile.ParseMode(Next("比较模式"));
            else if (name == "--by-key") byKey = true;
            else if (name is "--ignore-pattern" or "--include" or "--exclude")
                values.Add(name, Next(name == "--ignore-pattern" ? "正则表达式" : "路径模式"));
            else if (name is not ("--ignore-case" or "--ignore-whitespace" or "--ignore-trailing-whitespace" or "--ignore-line-endings"))
                throw new ArgumentException("未知选项。运行 --help 查看用法。");
        }
        // Reject unusable destinations before opening a plan or scanning large
        // inputs. Revalidate at export and still commit without overwriting.
        if (report != null)
        {
            ReportExtension(report);
            if (Path.Exists(report)) throw new IOException("输出文件已存在，请使用新的文件名。");
            if (!Directory.Exists(Path.GetDirectoryName(report)))
                throw new IOException("请选择现有且可访问的报告目录。");
        }
        if (batch) return new(BatchFile.Load(first), report, json);

        bool text = seen.Any(name => name.StartsWith("--ignore-", StringComparison.Ordinal));
        bool filter = seen.Contains("--include") || seen.Contains("--exclude");
        if (mode == BatchMode.Auto && text) mode = BatchMode.Text;
        if (mode == BatchMode.Auto && byKey) mode = BatchMode.Table;
        if (text && mode != BatchMode.Text || byKey && mode != BatchMode.Table ||
            filter && mode is not (BatchMode.Auto or BatchMode.Folders or BatchMode.Archive))
            throw new ArgumentException("比较模式与所选选项不匹配。运行 --help 查看用法。");
        CompareRules? rules = text || filter ? new("命令行",
            seen.Contains("--ignore-trailing-whitespace"), seen.Contains("--ignore-line-endings"),
            seen.Contains("--ignore-case"), seen.Contains("--ignore-whitespace"),
            values.GetValueOrDefault("--ignore-pattern", ""), values.GetValueOrDefault("--include", ""),
            values.GetValueOrDefault("--exclude", "")) : null;
        BatchRunner.CompileFilter(rules);
        return new([new(first, right!, mode, byKey, rules)], report, json);
    }

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error,
        CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if (args.Length == 1)
            {
                switch (args[0].ToLowerInvariant())
                {
                    case "--help" or "-h" or "/?": output.WriteLine(Help); return 0;
                    case "--version":
                        output.WriteLine("FluentDiff " + typeof(Automation).Assembly.GetName().Version!.ToString(3));
                        return 0;
                }
            }
            var request = Parse(args);
            var results = await BatchRunner.RunAsync(request.Jobs, token: token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            byte[]? json = request.Json ? JsonBytes(results) : null;
            if (request.Report != null)
                await WriteReportAsync(request.Report, results, json, token).ConfigureAwait(false);

            if (json != null) output.WriteLine(Encoding.UTF8.GetString(json));
            else
            {
                foreach (var entry in Rows(results))
                    output.WriteLine($"[{entry.Index}] {entry.Outcome}  {entry.Mode}  {entry.Left} ↔ {entry.Right}  {entry.Summary}");
                output.WriteLine($"共 {results.Length} 项　相同 {results.Count(x => x.Outcome == BatchOutcome.Equal)}" +
                    $"　不同 {results.Count(x => x.Outcome == BatchOutcome.Different)}　错误 {results.Count(x => x.Outcome == BatchOutcome.Error)}");
            }
            return results.Any(r => r.Outcome == BatchOutcome.Error) ? 2 :
                results.Any(r => r.Outcome == BatchOutcome.Different) ? 1 : 0;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            error.WriteLine("比较已取消。");
            return 130;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            error.WriteLine("FluentDiff · " + ex.Message);
            return 2;
        }
    }

    static readonly JsonSerializerOptions OutputJson = new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All), PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    static IEnumerable<Row> Rows(IReadOnlyList<BatchResult> results) =>
        results.Select((r, index) => new Row(index + 1, ReportExporter.DisplayName(Path.GetFullPath(r.Job.Left)),
            ReportExporter.DisplayName(Path.GetFullPath(r.Job.Right)), r.Mode.ToString().ToLowerInvariant(),
            r.Outcome.ToString().ToLowerInvariant(), r.Differences, r.Summary));

    sealed record Row(int Index, string Left, string Right, string Mode, string Outcome, long Differences, string Summary);

    static byte[] JsonBytes(IReadOnlyList<BatchResult> results) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        version = 1, total = results.Count,
        equal = results.Count(r => r.Outcome == BatchOutcome.Equal),
        different = results.Count(r => r.Outcome == BatchOutcome.Different),
        errors = results.Count(r => r.Outcome == BatchOutcome.Error),
        results = Rows(results)
    }, OutputJson);

    static string ReportExtension(string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        return extension is ".html" or ".htm" or ".csv" or ".json" ? extension :
            throw new ArgumentException("报告扩展名应为 .html、.csv 或 .json。");
    }

    public static Task SaveReportAsync(string path, IReadOnlyList<BatchResult> results,
        CancellationToken token = default) => WriteReportAsync(path, results.ToArray(), null, token);

    static Task WriteReportAsync(string path, BatchResult[] snapshot, byte[]? json, CancellationToken token)
    {
        return Task.Run(async () =>
        {
            if (snapshot.Length is < 1 or > BatchRunner.MaxJobs)
                throw new InvalidDataException("请先完成批量比较。");
            var file = BatchFile.Resolve(path, Environment.CurrentDirectory);
            var extension = ReportExtension(file);
            BatchFile.ValidateOutput(file, snapshot.Select(r => r.Job));
            token.ThrowIfCancellationRequested();
            if (extension == ".json")
            {
                BatchFile.WriteNew(file, json ?? JsonBytes(snapshot), token);
                return;
            }
            var format = extension == ".csv" ? ReportFormat.Csv : ReportFormat.Html;
            await ReportExporter.ExportAsync(BatchRunner.Report(snapshot), file, format, token,
                overwrite: false).ConfigureAwait(false);
        }, token);
    }
}
