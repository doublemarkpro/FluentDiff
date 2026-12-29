using System.Globalization;
using FluentDiff.Core;

namespace FluentDiff.Engineering;

public static class ComparisonReports
{
    private const int MaxRanges = 1000;
    private static string Number(long? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "—";
    private static string Hex(uint? address) => address.HasValue ? $"0x{address:X8}" : "—";
    private static string Delta(long value) => value.ToString("+0;-0;0", CultureInfo.InvariantCulture);
    private static string Equal(bool? same) => same switch { true => "相同", false => "不同", _ => "不适用" };

    private static DiffReport Create(string title, string left, string right, string description,
        IReadOnlyList<KeyValuePair<string, string>> summary, IReadOnlyList<ReportTable> tables) =>
        new(title, ReportExporter.DisplayName(left), ReportExporter.DisplayName(right), DateTimeOffset.Now,
            description, summary, tables);

    public static DiffReport Document(string left, string right, DocumentDiff data,
        IReadOnlyList<DocumentRow> visible, bool includeValues)
    {
        var title = data.Kind switch
        {
            DocumentKind.Archive => "压缩包比较", DocumentKind.Table => "表格比较",
            DocumentKind.Json => "JSON 结构比较", _ => "XML 结构比较"
        };
        var counts = visible.CountBy(x => x.Change).ToDictionary();
        var summary = new List<KeyValuePair<string, string>> { new("当前列表", Number(visible.Count)) };
        foreach (var change in Enum.GetValues<DocumentChange>())
            summary.Add(new(change.Caption(), Number(counts.GetValueOrDefault(change))));
        var columns = new List<string> { "分组", "路径或单元格", "结果" };
        if (includeValues) columns.AddRange(["左侧", "右侧", "说明"]);
        IEnumerable<IReadOnlyList<string>> Details()
        {
            foreach (var item in visible)
            {
                if (item.Change == DocumentChange.Same) continue;
                yield return includeValues
                    ? [item.Group, item.Path, item.Change.Caption(), item.Left ?? "—", item.Right ?? "—", item.Detail]
                    : [item.Group, item.Path, item.Change.Caption()];
            }
        }
        return Create(title, left, right, data.Note + "。仅列出当前筛选范围内的差异。" +
            (includeValues ? "含两侧值及说明。" : "未附两侧值。"), summary, [new("差异明细", columns, Details())]);
    }

    public static DiffReport Folder(string left, string right, IReadOnlyList<FolderRow> rows, bool partial, bool filtered)
    {
        static string Status(FolderStatus status) => status switch
        {
            FolderStatus.Same => "相同", FolderStatus.Different => "不同",
            FolderStatus.LeftOnly => "仅左", FolderStatus.RightOnly => "仅右",
            FolderStatus.Error => "异常", FolderStatus.Skipped => "跳过",
            FolderStatus.Directory => "目录", _ => "待核验"
        };
        // Never forward absolute paths or exception messages, even on errors.
        var entries = rows.Where(r => r.Kind != FileKind.Sensitive).ToArray();
        var totals = entries.CountBy(r => r.Status).ToDictionary();
        var summary = new List<KeyValuePair<string, string>>
        {
            new("导出项目", Number(entries.Length)),
            new("文件", Number(entries.Count(r => !r.IsDirectory)))
        };
        foreach (var status in new[] { FolderStatus.Different, FolderStatus.LeftOnly, FolderStatus.RightOnly,
            FolderStatus.Same, FolderStatus.Pending, FolderStatus.Skipped, FolderStatus.Error })
            summary.Add(new(Status(status), Number(totals.GetValueOrDefault(status))));
        if (rows.Count > entries.Length) summary.Add(new("已排除敏感项", Number(rows.Count - entries.Length)));
        var scope = filtered ? "仅包含筛选结果。" : "包含当前比较结果。";
        if (partial || entries.Any(r => r.Status is FolderStatus.Pending or FolderStatus.Error or FolderStatus.Skipped))
            scope += "部分项目未完成核验，不能据此判定整个目录相同。";
        scope += "文件按原始字节核验。仅列出相对路径和统计，不包含文件内容及敏感项。";
        IEnumerable<IReadOnlyList<string>> Details()
        {
            foreach (var r in entries)
                yield return [r.RelativePath, r.IsDirectory ? "目录" : "文件", Status(r.Status),
                    Number(r.LeftSize), Number(r.RightSize)];
        }
        return Create("目录比较", left, right, scope, summary,
            [new("项目明细", ["相对路径", "类型", "比较结果", "左侧大小 (B)", "右侧大小 (B)"], Details())]);
    }

    public static DiffReport Text(string left, string right, TextComparison result, TextOptions options,
        string? binaryPreview, bool includeContent)
    {
        bool binary = !string.IsNullOrWhiteSpace(binaryPreview);
        var counts = result.Rows.CountBy(r => r.Kind).ToDictionary();
        var summary = new List<KeyValuePair<string, string>>
        {
            new("原始字节", Equal(result.BytesEqual)),
            new("差异块", Number(result.Hunks.Count)),
            new("修改行", Number(counts.GetValueOrDefault(TextChange.Modified))),
            new("仅左行", Number(counts.GetValueOrDefault(TextChange.Removed))),
            new("仅右行", Number(counts.GetValueOrDefault(TextChange.Added)))
        };
        string description;
        if (binary)
            description = result.BytesEqual is null ? "无法核验原始字节，未导出系统错误详情。" :
                binaryPreview! + "。差异块和行数仅统计预览范围，每行最多 16 字节。";
        else
        {
            summary.Insert(0, new("按当前规则", Equal(result.TextEqual)));
            summary.Add(new("左侧编码与换行", $"{result.LeftEncoding} · {result.LeftLineEnding}"));
            summary.Add(new("右侧编码与换行", $"{result.RightEncoding} · {result.RightLineEnding}"));
            description = (options.IgnoreWhitespace ? "忽略横向空白" :
                options.IgnoreTrailingWhitespace ? "忽略行尾空白" : "保留行尾空白") +
                (options.IgnoreLineEndings ? "，忽略换行符。" : "，保留换行符。");
            if (options.IgnoreCase) description += "忽略大小写。";
            // The expression itself may contain private identifiers or text.
            if (!string.IsNullOrEmpty(options.IgnorePattern)) description += "按正则忽略匹配片段。";
            if (result.IsCoarse) description += "部分区间使用粗略对齐。";
        }
        description += includeContent ? "已附上差异行原文。" : "未附上原文。";

        IEnumerable<IReadOnlyList<string>> Hunks()
        {
            static string Span(int first, int last) => first == 0 ? "—" :
                first == last ? Number(first) : $"{first}–{last}";
            foreach (var start in result.Hunks)
            {
                int l1 = 0, l2 = 0, r1 = 0, r2 = 0, end = start;
                while (end < result.Rows.Count && result.Rows[end].Kind != TextChange.Equal)
                {
                    var row = result.Rows[end++];
                    if (row.LeftNumber != 0) { if (l1 == 0) l1 = row.LeftNumber; l2 = row.LeftNumber; }
                    if (row.RightNumber != 0) { if (r1 == 0) r1 = row.RightNumber; r2 = row.RightNumber; }
                }
                yield return [Span(l1, l2), Span(r1, r2), Number(end - start)];
            }
        }
        IEnumerable<IReadOnlyList<string>> Changes()
        {
            static string Ending(string value) => value switch { "\n" => "LF", "\r" => "CR", "\r\n" => "CRLF", _ => "无" };
            foreach (var r in result.Rows)
            {
                if (r.Kind == TextChange.Equal) continue;
                yield return [r.LeftNumber == 0 ? "—" : Number(r.LeftNumber), r.Left, r.LeftNumber == 0 ? "—" : Ending(r.LeftEnding),
                    r.RightNumber == 0 ? "—" : Number(r.RightNumber), r.Right, r.RightNumber == 0 ? "—" : Ending(r.RightEnding)];
            }
        }
        var tables = new List<ReportTable> { new("差异块", ["左侧行号", "右侧行号", "对齐行数"], Hunks()) };
        if (includeContent)
            tables.Add(new("差异行", ["左行号", "左侧内容", "左换行", "右行号", "右侧内容", "右换行"], Changes()));
        return Create(binary ? "十六进制预览" : "文本比较", left, right, description, summary, tables);
    }

    public static DiffReport Bytes(string left, string right, IByteComparison result, bool firmware,
        bool rawEqual, uint leftBase, uint rightBase)
    {
        string unit = firmware ? "地址" : "偏移";
        string description = firmware
            ? "按映像地址比较。未映射的地址与值为 FF 的字节不同。入口地址单列，不计入差异字节。"
            : "按文件偏移比较原始字节。";
        description += "区间起止均包含在内，不附原始数据。";
        if (result.RangeCount > MaxRanges)
            description += $"明细已截断，仅列出前 {MaxRanges} 个区间。统计覆盖全部 {result.RangeCount} 个区间。";
        var summary = new List<KeyValuePair<string, string>>
        {
            new("原始字节", Equal(rawEqual)),
            new("差异字节", Number(result.ChangedBytes)),
            new("差异区间", Number(result.RangeCount))
        };
        if (firmware) summary.Insert(1, new("映像数据", Equal(result.ChangedBytes == 0)));
        static string Format(FirmwareImage image) => image.Format == FirmwareFormat.IntelHex ? "Intel HEX" : "BIN";
        static string Base(FirmwareImage image, uint value) => image.Format == FirmwareFormat.IntelHex ? "记录地址 + " + Hex(value) : Hex(value);
        var a = result.Left;
        var b = result.Right;
        var tables = new List<ReportTable>();
        if (firmware)
        {
            tables.Add(new("映像信息", ["来源", "格式", "映像大小 (B)", "基址或偏移", "首地址", "末地址", "入口地址"],
                [
                    ["左侧", Format(a), Number(a.Length), Base(a, leftBase), Hex(a.FirstAddress), Hex(a.LastAddress), Hex(a.EntryPoint)],
                    ["右侧", Format(b), Number(b.Length), Base(b, rightBase), Hex(b.FirstAddress), Hex(b.LastAddress), Hex(b.EntryPoint)]
                ]));
        }
        else
        {
            summary.Add(new("左侧大小 (B)", Number(a.Length)));
            summary.Add(new("右侧大小 (B)", Number(b.Length)));
        }
        IEnumerable<IReadOnlyList<string>> Ranges()
        {
            for (int index = 0; index < Math.Min(result.RangeCount, MaxRanges); index++)
            {
                var range = result.RangeAt(index);
                yield return [Number(index + 1), Hex(range.Start), Hex(range.Last), Number(range.Length)];
            }
        }
        tables.Add(new("差异区间", ["编号", "起始" + unit, "结束" + unit, "长度 (B)"], Ranges()));
        return Create(firmware ? "固件映像比较" : "原始字节比较", left, right, description, summary, tables);
    }

    public static DiffReport Maps(string left, string right, LinkerMap before, LinkerMap after, MapGroup? group)
    {
        static string Name(MapGroup g) => g switch
        {
            MapGroup.Functions => "函数", MapGroup.Modules => "模块", MapGroup.Sections => "段",
            MapGroup.Variables => "变量", _ => throw new ArgumentOutOfRangeException(nameof(g))
        };
        static string[] Memory(string name, long? a, long? b) =>
            [name, Number(a), Number(b), a.HasValue && b.HasValue ? Delta(b.Value - a.Value) : "—"];
        var tables = new List<ReportTable>
        {
            new("内存用量", ["项目", "左侧 (B)", "右侧 (B)", "变化 (B)"],
                [
                    Memory("Flash 用量", before.Totals?.Flash, after.Totals?.Flash),
                    Memory("RAM 用量", before.Totals?.Ram, after.Totals?.Ram),
                    Memory("Flash 容量", before.FlashCapacity, after.FlashCapacity),
                    Memory("RAM 容量", before.RamCapacity, after.RamCapacity),
                    Memory("栈大小", before.StackBytes, after.StackBytes),
                    Memory("最大连续 RAM 空间", before.LargestRamGap, after.LargestRamGap)
                ])
        };
        IEnumerable<IReadOnlyList<string>> Details(MapGroup g)
        {
            foreach (var row in after.Compare(before, g))
                yield return [row.Name, Number(row.Before), Number(row.After), Delta(row.Change)];
        }
        var summary = new List<KeyValuePair<string, string>>
        {
            new("左侧格式", before.Format), new("右侧格式", after.Format),
            new("导出范围", group is null ? "全部分组" : Name(group.Value))
        };
        MapGroup[] groups = group is null ? Enum.GetValues<MapGroup>() : [group.Value];
        foreach (var g in groups)
        {
            bool hasLeft = before.Items(g).Count > 0, hasRight = after.Items(g).Count > 0;
            if (!hasLeft || !hasRight)
            {
                string side = !hasLeft && !hasRight ? "两侧" : !hasLeft ? "左侧" : "右侧";
                summary.Add(new(Name(g) + "表", side + "缺表，无法比较"));
                continue;
            }
            tables.Add(new(Name(g), ["名称", "左侧 (B)", "右侧 (B)", "变化 (B)"], Details(g)));
        }
        const string description = "变化量按右侧减左侧计算。内存用量为链接结果估计值。破折号表示数据不可用或该项不存在，缺少整张表时不推断增删。";
        return Create("MAP 内存比较", left, right, description, summary, tables);
    }
}
