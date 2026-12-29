using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentDiff.Core;

namespace FluentDiff.Engineering;

// Adapted from FluentGit 2432653 CustomActionTransfer.Export / Parse and
// BuildMatrixStore.TargetsAsync. A plan carries data only, never commands,
// credentials, output paths, or actions to execute on import.
public static class BatchFile
{
    const int Limit = 4 * 1024 * 1024;
    sealed record Plan(int Version, Entry[] Jobs);
    sealed record Entry(string Left, string Right, string Mode = "auto", bool ByKey = false,
        CompareRules? Rules = null);

    static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        MaxDepth = 8,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault
    };

    internal static BatchMode ParseMode(string text)
    {
        foreach (var mode in Enum.GetValues<BatchMode>())
            if (mode.ToString().Equals(text, StringComparison.OrdinalIgnoreCase)) return mode;
        throw new ArgumentException("未知的比较模式。请查看 --help。");
    }

    internal static string Resolve(string path, string root)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 32767 || path.Any(char.IsControl) ||
            Path.IsPathRooted(path) && !Path.IsPathFullyQualified(path))
            throw new ArgumentException("请填写完整路径或相对路径。");
        SyncIO.ValidatePathSpelling(path);
        string full = Path.GetFullPath(path, root);
        if (full.Length > 32767 || full.StartsWith(@"\\.\") || full.StartsWith(@"\\?\") ||
            full.AsSpan(Path.GetPathRoot(full)!.Length).Contains(':'))
            throw new ArgumentException("不支持设备路径、数据流或超长路径。");
        return full;
    }

    static void CheckCount(int count)
    {
        if (count is < 1 or > BatchRunner.MaxJobs)
            throw new InvalidDataException($"批量清单需要 1 到 {BatchRunner.MaxJobs} 项比较。");
    }

    static BatchJob Validate(BatchJob job, string root)
    {
        if (job == null || !Enum.IsDefined(job.Mode))
            throw new InvalidDataException("比较项为空或模式无效。");
        BatchRunner.CompileFilter(job.Rules);
        return job with { Left = Resolve(job.Left, root), Right = Resolve(job.Right, root) };
    }

    public static BatchJob[] Load(string path)
    {
        string file = Resolve(path, Environment.CurrentDirectory);
        string root = Path.GetDirectoryName(file)!;
        if ((File.GetAttributes(file) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("请打开普通的 JSON 清单文件。");
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > Limit) throw new InvalidDataException("批量清单超过 4 MiB。");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        var data = bytes.AsMemory(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0);
        try
        {
            using var parsed = JsonDocument.Parse(data, new JsonDocumentOptions
                { MaxDepth = Options.MaxDepth, AllowDuplicateProperties = false });
            var plan = parsed.RootElement;
            if (plan.ValueKind != JsonValueKind.Object || !plan.TryGetProperty("version", out var version) ||
                version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int v) || v != 1 ||
                !plan.TryGetProperty("jobs", out var jobs) || jobs.ValueKind != JsonValueKind.Array ||
                plan.EnumerateObject().Count() != 2)
                throw new InvalidDataException("批量清单需要 version 为 1 的对象和 jobs 数组。");

            CheckCount(jobs.GetArrayLength());
            var result = new BatchJob[jobs.GetArrayLength()];
            int i = 0;
            foreach (var item in jobs.EnumerateArray())
            {
                try
                {
                    var entry = item.Deserialize<Entry>(Options) ?? throw new InvalidDataException("比较项为空。");
                    result[i] = Validate(new(entry.Left, entry.Right, ParseMode(entry.Mode), entry.ByKey, entry.Rules), root);
                }
                catch (Exception ex) when (ex is InvalidDataException or ArgumentException or JsonException)
                {
                    var reason = ex is JsonException ? "请检查字段名称和类型。" : ex.Message;
                    throw new InvalidDataException($"清单第 {i + 1} 项无效。{reason}", ex);
                }
                i++;
            }
            return result;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("无法解析批量清单，请检查 JSON 格式、UTF-8 编码和重复字段。", ex);
        }
    }

    public static void Save(string path, IReadOnlyList<BatchJob> jobs)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        CheckCount(jobs.Count);
        string file = Resolve(path, Environment.CurrentDirectory);
        if (!file.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请使用扩展名为 .json 的新文件。");
        var normalized = jobs.Select(job => Validate(job, Environment.CurrentDirectory)).ToArray();
        ValidateOutput(file, normalized);
        string Portable(string input)
        {
            string relative = Path.GetRelativePath(Path.GetDirectoryName(file)!, input).Replace('\\', '/');
            return relative == ".." || relative.StartsWith("../", StringComparison.Ordinal) ||
                Path.IsPathRooted(relative) ? input : relative;
        }
        var entries = normalized.Select(j => new Entry(Portable(j.Left), Portable(j.Right),
            j.Mode.ToString().ToLowerInvariant(), j.ByKey, j.Rules)).ToArray();
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new Plan(1, entries), Options);
        if (bytes.Length > Limit) throw new InvalidDataException("批量清单超过 4 MiB，请减少比较项。");
        WriteNew(file, bytes, default);
    }

    internal static void ValidateOutput(string file, IEnumerable<BatchJob> jobs)
    {
        var files = new List<string>();
        var folders = new List<string>();
        foreach (string source in jobs.SelectMany(j => new[] { j.Left, j.Right }).Distinct(StringComparer.Ordinal))
            (Directory.Exists(source) ? folders : files).Add(source);
        ReportDestination.Validate(file, files, folders);
        if (File.Exists(file)) throw new IOException("输出文件已存在，请使用新的文件名。");
    }

    internal static void WriteNew(string path, byte[] bytes, CancellationToken token)
    {
        var temp = Path.Combine(Path.GetDirectoryName(path)!, $".fluentdiff-{Guid.NewGuid():N}.tmp");
        bool staged = false;
        try
        {
            token.ThrowIfCancellationRequested();
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                staged = true;
                stream.Write(bytes);
                stream.Flush(true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: false);
            staged = false;
        }
        finally { if (staged) File.Delete(temp); }
    }
}
