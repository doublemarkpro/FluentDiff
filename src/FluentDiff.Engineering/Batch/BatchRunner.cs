using System.Globalization;
using FluentDiff.Core;

namespace FluentDiff.Engineering;

public enum BatchMode { Auto, Bytes, Text, Folders, Table, Archive, Json, Xml }
public enum BatchOutcome { Equal, Different, Error }
public sealed record BatchJob(string Left, string Right, BatchMode Mode = BatchMode.Auto,
    bool ByKey = false, CompareRules? Rules = null);
public sealed record BatchResult(BatchJob Job, BatchMode Mode, BatchOutcome Outcome, long Differences, string Summary);

/// <summary>Read-only comparisons shared by the desktop queue and the command line.</summary>
public static class BatchRunner
{
    public const int MaxJobs = 1000;

    public static string ModeName(BatchMode mode) => mode switch
    {
        BatchMode.Auto => "自动", BatchMode.Bytes => "字节", BatchMode.Text => "文本",
        BatchMode.Folders => "目录", BatchMode.Table => "表格", BatchMode.Archive => "压缩包",
        BatchMode.Json => "JSON", BatchMode.Xml => "XML", _ => "未知"
    };

    public static string OutcomeName(BatchOutcome outcome) => outcome switch
    {
        BatchOutcome.Equal => "相同", BatchOutcome.Different => "不同", _ => "错误"
    };

    public static Task<BatchResult[]> RunAsync(IReadOnlyList<BatchJob> jobs,
        IProgress<BatchResult>? progress = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        if (jobs.Count is < 1 or > MaxJobs)
            throw new ArgumentException($"每批可比较 1 到 {MaxJobs} 对文件或目录。");
        var queue = jobs.ToArray();
        if (queue.Any(job => job == null)) throw new ArgumentException("任务不能为空。");

        // Adapted from FluentGit 2432653 GitRepository.FetchBatchAsync.
        // Preserve every input position, including duplicate pairs with other rules.
        // Run one pair at a time to limit memory. FolderComparer parallelizes file reads.
        return Task.Run(async () =>
        {
            var results = new BatchResult[queue.Length];
            for (int i = 0; i < queue.Length; ++i)
            {
                token.ThrowIfCancellationRequested();
                results[i] = await CompareAsync(queue[i], token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                progress?.Report(results[i]);
            }
            token.ThrowIfCancellationRequested();
            return results;
        }, token);
    }

    internal static PathFilter? CompileFilter(CompareRules? rules)
    {
        if (rules == null) return null;
        var filter = rules.CompileFilter();
        // Keep FluentGit ImportTemplate's separators. A supplied list made
        // entirely of delimiters must never broaden a script to all files.
        static bool EmptyList(string value) => value.Length > 0 &&
            value.All(c => char.IsWhiteSpace(c) || c is ';' or '；');
        if (EmptyList(rules.Include) || EmptyList(rules.Exclude))
            throw new ArgumentException("包含和排除规则须各自提供有效的路径模式，或留空。");
        return filter.IsActive ? filter : null;
    }

    private static BatchMode Detect(string left, string right, bool folders, bool textRules, bool pathRules)
    {
        if (folders) return BatchMode.Folders;
        bool archive = ArchiveComparer.Supports(left) && ArchiveComparer.Supports(right);
        if (archive && pathRules) return BatchMode.Archive;
        if (textRules) return BatchMode.Text;
        if (archive) return BatchMode.Archive;

        static bool Table(string ext) => ext is ".csv" or ".tsv" or ".xlsx" or ".xlsm" or ".xls" or ".xlsb";
        string a = Path.GetExtension(left).ToLowerInvariant(), b = Path.GetExtension(right).ToLowerInvariant();
        if (Table(a) && Table(b)) return BatchMode.Table;
        if (a == ".json" && b == ".json") return BatchMode.Json;
        if (a == ".xml" && b == ".xml") return BatchMode.Xml;
        return BatchMode.Bytes;
    }

    private static async Task<BatchResult> CompareAsync(BatchJob job, CancellationToken token)
    {
        var mode = job.Mode;
        BatchResult Error(string reason) => new(job, mode, BatchOutcome.Error, 0, reason);
        BatchResult Done(long count, string summary) => new(job, mode,
            count == 0 ? BatchOutcome.Equal : BatchOutcome.Different, count, summary);

        try
        {
            if (string.IsNullOrWhiteSpace(job.Left) || string.IsNullOrWhiteSpace(job.Right))
                return Error("请指定左右两侧路径。");
            if (!Enum.IsDefined(mode)) return Error("不支持的比较方式。");
            var left = File.GetAttributes(job.Left);
            var right = File.GetAttributes(job.Right);
            if (((left | right) & FileAttributes.ReparsePoint) != 0)
                return Error("不能比较链接或重解析点。");
            if (((left ^ right) & FileAttributes.Directory) != 0)
                return Error("文件和目录不能配对。");
            bool folders = (left & FileAttributes.Directory) != 0;
            var filter = CompileFilter(job.Rules);
            bool pathRules = filter != null;
            var options = job.Rules?.Apply(new TextOptions()) ?? new TextOptions();
            bool textRules = options != new TextOptions();
            if (mode == BatchMode.Auto)
                mode = Detect(job.Left, job.Right, folders, textRules, pathRules);
            if ((mode == BatchMode.Folders) != folders)
                return Error(folders ? "此比较方式需要两个文件。" : "目录比较需要两个目录。");
            if (job.ByKey && mode != BatchMode.Table)
                return Error("首列对齐仅适用于表格。");
            // Named presets can carry both text and path rules. At least one
            // applicable part must remain when switching to a different mode.
            if ((textRules || pathRules) && !(mode == BatchMode.Text && textRules ||
                mode is BatchMode.Folders or BatchMode.Archive && pathRules))
                return Error("当前比较方式不适用于所选规则。");

            if (mode == BatchMode.Bytes)
            {
                // Reports only need exact totals. A detail tab builds its own index.
                var comparison = LargeComparison.Compare(job.Left, job.Right, token: token, maxRanges: 0);
                return Done(comparison.DifferentBytes, comparison.DifferentBytes == 0
                    ? $"已核验 {comparison.LeftSize:N0} 字节"
                    : $"{comparison.DifferentBytes:N0} 个不同字节，{comparison.RangeCount:N0} 个区间");
            }
            if (mode == BatchMode.Text)
            {
                var text = await TextComparer.CompareFilesAsync(job.Left, job.Right, options, token).ConfigureAwait(false);
                return Done(text.Hunks.Count, text.TextEqual
                    ? text.BytesEqual == true ? "文本与字节相同" : "文本相同，原始字节不同"
                    : $"{text.Hunks.Count:N0} 个差异块" + (text.IsCoarse ? "（粗略对齐）" : ""));
            }

            int count = 0, changes = 0;
            string unit;
            if (mode == BatchMode.Folders)
            {
                var result = await (filter == null
                    ? FolderComparer.CompareAsync(job.Left, job.Right, cancellationToken: token)
                    : FolderComparer.CompareFilteredAsync(job.Left, job.Right, filter, token)).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (result.Cancelled) return Error("未完成目录扫描。");
                foreach (var row in result.Rows)
                {
                    token.ThrowIfCancellationRequested();
                    // Unreadable directories or links can hide matching descendants.
                    if (row.Status is FolderStatus.Error or FolderStatus.Pending or FolderStatus.Skipped)
                        return Error("目录包含读取失败、未核验或跳过的项目。");
                    // File filtering took place before opening the matched pairs.
                    if (row.IsDirectory && filter != null && !filter.Matches(row.RelativePath, true)) continue;
                    count++;
                    if (row.Status is FolderStatus.Different or FolderStatus.LeftOnly or FolderStatus.RightOnly) changes++;
                }
                unit = "个文件或目录";
            }
            else
            {
                var document = mode switch
                {
                    BatchMode.Table => TableComparer.Compare(job.Left, job.Right, job.ByKey, token),
                    BatchMode.Archive => ArchiveComparer.Compare(job.Left, job.Right, token),
                    BatchMode.Json => StructureComparer.Compare(job.Left, job.Right, DocumentKind.Json, token),
                    BatchMode.Xml => StructureComparer.Compare(job.Left, job.Right, DocumentKind.Xml, token),
                    _ => throw new InvalidOperationException()
                };
                foreach (var row in document.Rows)
                {
                    token.ThrowIfCancellationRequested();
                    if (pathRules && !filter!.Matches(row.Path, row.Path.EndsWith('/'))) continue;
                    count++;
                    if (row.Change != DocumentChange.Same) changes++;
                }
                unit = mode switch
                {
                    BatchMode.Archive => "个条目", BatchMode.Table => "个表格项", _ => "个节点"
                };
            }
            if (pathRules && count == 0) return Error("筛选规则未匹配任何项目。");
            string prefix = pathRules ? "筛选后 " : job.ByKey ? "按首列对齐 " : "";
            return Done(changes, $"{prefix}{count:N0} {unit}，{changes:N0} 项差异");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // File and parser exceptions can carry absolute paths, sheet names and
            // source text. Keep machine-readable output and exported reports clean.
            return Error(ex switch
            {
                FileNotFoundException or DirectoryNotFoundException => "找不到文件或目录。",
                UnauthorizedAccessException => "无权访问文件或目录。",
                InvalidDataException when mode == BatchMode.Table && job.ByKey =>
                    "请检查表格格式和大小，第 1 行须为表头，首列键须唯一且非空。",
                InvalidDataException when mode == BatchMode.Text =>
                    "请检查文本编码及大小，大文件可改用字节比较。",
                InvalidDataException => "文件格式无效、不受支持或超出比较限制。",
                IOException => "读取失败，请检查文件是否被占用或已更改。",
                ArgumentException => "请检查路径和比较规则。",
                _ => "比较未完成，请检查文件及比较方式。"
            });
        }
    }

    public static DiffReport Report(IReadOnlyList<BatchResult> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        var snapshot = results.ToArray();
        static string Count(int value) => value.ToString(CultureInfo.InvariantCulture);
        static string Name(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "—";
            try { return ReportExporter.DisplayName(Path.GetFullPath(path)); }
            catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException) { return "—"; }
        }
        var totals = snapshot.CountBy(r => r.Outcome).ToDictionary();
        var summary = new List<KeyValuePair<string, string>> { new("任务数", Count(snapshot.Length)) };
        foreach (var outcome in Enum.GetValues<BatchOutcome>())
            summary.Add(new(OutcomeName(outcome), Count(totals.GetValueOrDefault(outcome))));
        IEnumerable<IReadOnlyList<string>> Rows()
        {
            int index = 0;
            foreach (var row in snapshot)
                yield return [Count(++index), Name(row.Job.Left), Name(row.Job.Right), ModeName(row.Mode),
                    OutcomeName(row.Outcome), row.Outcome == BatchOutcome.Error ? "—" :
                    row.Differences.ToString(CultureInfo.InvariantCulture), row.Summary];
        }
        return new DiffReport("批量比较", "左侧输入", "右侧输入", DateTimeOffset.Now,
            "按任务顺序列出结果。差异数按字节、文本差异块或比较项目统计。仅显示名称和摘要，不附原文。",
            summary, [new("任务结果", ["序号", "左侧", "右侧", "方式", "结果", "差异数", "摘要"], Rows())]);
    }
}
