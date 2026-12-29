using System.Globalization;
using System.Text;

namespace FluentDiff.Core;

// Supply display labels, relative paths and summary data. This layer never
// opens a source file. Rows are enumerated once on a background thread.
public sealed record DiffReport(
    string Title, string LeftName, string RightName, DateTimeOffset CreatedAt, string Description,
    IReadOnlyList<KeyValuePair<string, string>> Summary, IReadOnlyList<ReportTable> Tables);

public sealed record ReportTable(
    string Title, IReadOnlyList<string> Columns, IEnumerable<IReadOnlyList<string>> Rows);

public enum ReportFormat { Html, Csv }

public static partial class ReportExporter
{
    // Based on FluentGit 2432653 ActivityReport.SaveAsync. Stage alongside
    // the destination so a cancelled export cannot replace the last report.
    public static Task ExportAsync(DiffReport report, string destination, ReportFormat format = ReportFormat.Html,
        CancellationToken token = default, bool overwrite = true)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        string extension = Path.GetExtension(destination).ToLowerInvariant();
        if (format switch
            {
                ReportFormat.Html => extension is not (".html" or ".htm"),
                ReportFormat.Csv => extension != ".csv",
                _ => true
            })
            throw new ArgumentException("请选择与报告格式匹配的文件扩展名。", nameof(destination));

        string path = Path.GetFullPath(destination);
        string temp = Path.Combine(Path.GetDirectoryName(path)!, $".fluentdiff-{Guid.NewGuid():N}.tmp");
        var snapshot = report with { LeftName = DisplayName(report.LeftName), RightName = DisplayName(report.RightName) };
        return Task.Run(async () =>
        {
            bool staged = false;
            try
            {
                token.ThrowIfCancellationRequested();
                foreach (var table in snapshot.Tables)
                    if (table.Columns.Count == 0)
                        throw new InvalidDataException("报告表格需要至少一列。");

                await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    staged = true;
                    var encoding = new UTF8Encoding(format == ReportFormat.Csv, throwOnInvalidBytes: true);
                    await using var output = new StreamWriter(stream, encoding, 16384, leaveOpen: true) { NewLine = "\r\n" };
                    if (format == ReportFormat.Csv)
                        await WriteCsvAsync(output, snapshot, token).ConfigureAwait(false);
                    else
                        await WriteHtmlAsync(output, snapshot, token).ConfigureAwait(false);
                    await output.FlushAsync(token).ConfigureAwait(false);
                }
                token.ThrowIfCancellationRequested();
                File.Move(temp, path, overwrite);
                staged = false;
            }
            finally
            {
                if (staged) File.Delete(temp);
            }
        }, token);
    }

    // Safe for a suggested filename as well as a report heading. Use the
    // scanner's sensitivity rules even for files opened outside folder mode.
    public static string DisplayName(string name)
    {
        var path = name.AsSpan().Trim();
        string logical = name.Trim().Replace('\\', '/').TrimEnd('/');
        if (new ProjectClassifier().Classify(logical) == FileKind.Sensitive || logical == ".ssh" ||
            logical.EndsWith("/.ssh", StringComparison.OrdinalIgnoreCase)) return "敏感项";
        // Accept Windows paths even when the Core library is called on another OS.
        bool drive = path.Length > 1 && char.IsAsciiLetter(path[0]) && path[1] == ':';
        if (!drive && !path.StartsWith('/') && !path.StartsWith('\\')) return name;
        if (drive) path = path[2..];
        path = path.TrimEnd("/\\");
        return path.IsEmpty ? "根目录" : path[(path.LastIndexOfAny('/', '\\') + 1)..].ToString();
    }

    private static string Timestamp(DiffReport report) =>
        report.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);

    private static IEnumerable<IReadOnlyList<string>> CheckedRows(ReportTable table, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        long number = 0;
        foreach (var row in table.Rows)
        {
            token.ThrowIfCancellationRequested();
            number++;
            if (row.Count != table.Columns.Count)
                throw new InvalidDataException($"“{table.Title}”第 {number} 行的单元格数量与列数不符。");
            yield return row;
            token.ThrowIfCancellationRequested();
        }
    }

    private static async Task WriteCsvAsync(StreamWriter output, DiffReport report, CancellationToken token)
    {
        // Keep a constant column count even when the report has heterogeneous
        // tables. Use separate section titles rather than dropping metadata.
        int width = Math.Max(2, report.Tables.Select(t => t.Columns.Count).DefaultIfEmpty().Max());
        var line = new StringBuilder();
        Task WriteRow(IReadOnlyList<string> cells)
        {
            token.ThrowIfCancellationRequested();
            line.Clear();
            for (int i = 0; i < width; ++i)
            {
                if (i > 0) line.Append(',');
                if (i < cells.Count) CsvCell(line, cells[i]);
            }
            return output.WriteLineAsync(line, token);
        }

        await WriteRow(["报告", report.Title]).ConfigureAwait(false);
        await WriteRow(["生成时间", Timestamp(report)]).ConfigureAwait(false);
        await WriteRow(["左侧", report.LeftName]).ConfigureAwait(false);
        await WriteRow(["右侧", report.RightName]).ConfigureAwait(false);
        await WriteRow(["说明", report.Description]).ConfigureAwait(false);
        foreach (var (key, value) in report.Summary)
            await WriteRow([key, value]).ConfigureAwait(false);
        foreach (var table in report.Tables)
        {
            await WriteRow([]).ConfigureAwait(false);
            await WriteRow(["表格", table.Title]).ConfigureAwait(false);
            await WriteRow(table.Columns).ConfigureAwait(false);
            foreach (var row in CheckedRows(table, token))
                await WriteRow(row).ConfigureAwait(false);
        }
    }

    // Adapted from FluentGit's ActivityReport.Csv. Quoting alone doesn't
    // prevent formula interpretation. Honor full-width signs, hidden prefixes
    // and Excel importers that discard leading whitespace or a byte-order mark.
    private static void CsvCell(StringBuilder line, string value)
    {
        line.Append('"');
        int start = 0;
        while (start < value.Length && (char.IsWhiteSpace(value[start]) || char.IsControl(value[start]) ||
               char.GetUnicodeCategory(value[start]) == UnicodeCategory.Format))
            start++;
        // Preserve numeric MAP deltas for spreadsheet arithmetic. Only an
        // unpadded sign followed exclusively by ASCII digits is exempt.
        bool signedInteger=value.Length is >=2 and <=20 && value[0] is '+' or '-' &&
            !value.AsSpan(1).ContainsAnyExceptInRange('0','9');
        if (!signedInteger && start < value.Length && "=+-@＝＋－＠".Contains(value[start]))
            line.Append('\'');
        line.Append(value.Replace("\"", "\"\""));
        line.Append('"');
    }
}
