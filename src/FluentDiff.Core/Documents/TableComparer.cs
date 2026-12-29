using System.Xml;

namespace FluentDiff.Core;

// Read both files directly, with no Excel installation, COM automation or cells evaluated.
public static partial class TableComparer
{
    private const int MaxRows = 1_048_576, MaxColumns = 16_384;
    private const int MaxCells = 100_000, MaxCellChars = 32_767, MaxText = 8 * 1024 * 1024;
    private const string TextType = "文本", FormulaType = "公式";
    private sealed record Cell(string Value, string Type = TextType);

    private sealed class Sheet(string name)
    {
        public string Name { get; set; } = name;
        public Dictionary<int, Dictionary<int, Cell>> Rows { get; } = [];
    }

    private sealed class Book(bool workbook)
    {
        public bool Workbook { get; } = workbook;
        public List<Sheet> Sheets { get; } = [];
        public string Format { get; set; } = "Excel";
        private int count, chars;

        // Charge the expanded text as well as the physical cells. One shared
        // string in a small workbook may be referenced many thousands of times.
        public void Add(Sheet sheet, int row, int col, Cell cell)
        {
            if (++count > MaxCells || cell.Value.Length > MaxCellChars ||
                (chars += cell.Value.Length) > MaxText)
                throw new InvalidDataException("每侧最多 10 万个单元格、8,388,608 个字符，每格最多 32767 个字符。");
            if (row is < 1 or > MaxRows || col is < 1 or > MaxColumns)
                throw new InvalidDataException("单元格地址超出 A1 到 XFD1048576 的范围。");
            if (!sheet.Rows.TryGetValue(row, out var values)) sheet.Rows[row] = values = [];
            if (!values.TryAdd(col, cell)) throw new InvalidDataException("工作表含重复的单元格地址。");
        }
    }

    public static DocumentDiff Compare(string left, string right, bool byKey, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var a = Open(left);
        using var b = Open(right);
        var before = Read(a, "左", token);
        var after = Read(b, "右", token);
        bool mixed = before.Workbook != after.Workbook;
        if (mixed)
        {
            var book = before.Workbook ? before : after;
            var text = before.Workbook ? after : before;
            text.Sheets[0].Name = book.Sheets[0].Name;
        }

        var rows = new List<DocumentRow>();
        var first = before.Sheets.ToDictionary(s => s.Name, StringComparer.Ordinal);
        var second = after.Sheets.ToDictionary(s => s.Name, StringComparer.Ordinal);
        foreach (var group in first.Keys.Union(second.Keys, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var l = first.GetValueOrDefault(group);
            var r = second.GetValueOrDefault(group);
            if ((l?.Rows.Count ?? 0) + (r?.Rows.Count ?? 0) == 0)
            {
                rows.Add(new(group, "工作表", l == null ? null : "空表", r == null ? null : "空表",
                    l == null ? DocumentChange.RightOnly : r == null ? DocumentChange.LeftOnly : DocumentChange.Same));
                continue;
            }

            if (byKey)
            {
                var oldKeys = Index(l, "左", token);
                var newKeys = Index(r, "右", token);
                CompareRow(1, 1, null);
                foreach (string key in oldKeys.Keys.Union(newKeys.Keys, StringComparer.Ordinal))
                    CompareRow(oldKeys.GetValueOrDefault(key), newKeys.GetValueOrDefault(key), key);
            }
            else
            {
                IEnumerable<int> leftRows = l == null ? [] : l.Rows.Keys;
                IEnumerable<int> rightRows = r == null ? [] : r.Rows.Keys;
                foreach (int n in leftRows.Union(rightRows).Order()) CompareRow(n, n, null);
            }

            void CompareRow(int oldRow, int newRow, string? key)
            {
                token.ThrowIfCancellationRequested();
                var x = l?.Rows.GetValueOrDefault(oldRow);
                var y = r?.Rows.GetValueOrDefault(newRow);
                IEnumerable<int> oldCols = x == null ? [] : x.Keys;
                IEnumerable<int> newCols = y == null ? [] : y.Keys;
                foreach (int col in oldCols.Union(newCols).Order())
                {
                    var leftCell = x?.GetValueOrDefault(col);
                    var rightCell = y?.GetValueOrDefault(col);
                    var change = leftCell == null ? DocumentChange.RightOnly :
                        rightCell == null ? DocumentChange.LeftOnly :
                        leftCell == rightCell || mixed && leftCell.Value == rightCell.Value
                            ? DocumentChange.Same : DocumentChange.Changed;
                    string column = Column(col);
                    string path = key == null ? column + oldRow : $"{key} · {column}";
                    string detail = key == null ? "" :
                        $"{(leftCell == null ? "—" : column + oldRow)} ↔ {(rightCell == null ? "—" : column + newRow)}";
                    if (oldRow > 1 || newRow > 1)
                    {
                        string? header = l?.Rows.GetValueOrDefault(1)?.GetValueOrDefault(col)?.Value ??
                            r?.Rows.GetValueOrDefault(1)?.GetValueOrDefault(col)?.Value;
                        if (!string.IsNullOrEmpty(header))
                        {
                            int length = header.Length > 48 && char.IsHighSurrogate(header[47]) ? 47 : 48;
                            detail = Join(detail, header.Length > length ? header[..length] + "…" : header);
                        }
                    }
                    var type = (leftCell ?? rightCell)!.Type;
                    if (leftCell != null && rightCell != null && leftCell.Type != rightCell.Type)
                        detail = Join(detail, $"{leftCell.Type} ↔ {rightCell.Type}");
                    else if (type != TextType)
                        detail = Join(detail, type);
                    rows.Add(new(group, path, leftCell?.Value, rightCell?.Value, change, detail));
                }
            }
        }

        var format = before.Format == after.Format ? before.Format : $"{before.Format} ↔ {after.Format}";
        string note = byKey ? "第 1 行为表头，按首列键匹配数据行" : "按单元格地址匹配";
        if (mixed) note += "，文本表与首张工作表按值匹配";
        if (before.Workbook || after.Workbook) note += "。比较原始值与公式，不计算公式或比较样式";
        return new(DocumentKind.Table, rows, $"{format} · {note}");
    }

    private static string Join(string text, string value) => text.Length == 0 ? value : text + " · " + value;

    private static Dictionary<string, int> Index(Sheet? sheet, string side, CancellationToken token)
    {
        var keys = new Dictionary<string, int>(StringComparer.Ordinal);
        if (sheet == null || sheet.Rows.Count == 0) return keys;
        if (!sheet.Rows.ContainsKey(1))
            throw new InvalidDataException($"{side}侧「{sheet.Name}」缺少第 1 行表头，请按单元格地址比较。");
        foreach (int row in sheet.Rows.Keys.Order())
        {
            token.ThrowIfCancellationRequested();
            if (row == 1) continue;
            string? key = sheet.Rows[row].GetValueOrDefault(1)?.Value;
            if (string.IsNullOrWhiteSpace(key) || key.Length > 128 || key.Any(char.IsControl))
                throw new InvalidDataException($"{side}侧「{sheet.Name}」A{row} 需要 1 到 128 个字符的非空单行键。");
            if (!keys.TryAdd(key, row))
                throw new InvalidDataException($"{side}侧「{sheet.Name}」A{keys[key]} 与 A{row} 的键重复，请按单元格地址比较。");
        }
        return keys;
    }

    private static string Column(int number)
    {
        Span<char> letters = stackalloc char[3];
        int p = letters.Length;
        while (number > 0)
        {
            letters[--p] = (char)('A' + (number - 1) % 26);
            number = (number - 1) / 26;
        }
        return new string(letters[p..]);
    }

    private static FileStream Open(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new IOException("表格比较只读取普通文件，不跟随链接。");
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    private static Book Read(FileStream stream, string side, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (stream.Length > 32 * 1024 * 1024) throw new InvalidDataException($"{side}侧表格超过 32 MiB。");
        try
        {
            return Path.GetExtension(stream.Name).ToLowerInvariant() switch
            {
                ".csv" => ReadDelimited(stream, side, false, token),
                ".tsv" => ReadDelimited(stream, side, true, token),
                ".xlsx" or ".xlsm" => ReadWorkbook(stream, token),
                ".xls" or ".xlsb" => throw new InvalidDataException("暂不支持二进制 Excel 格式。请用 Excel 另存为 XLSX 或 CSV 后比较。"),
                _ => throw new InvalidDataException("请将表格另存为 XLSX、XLSM、CSV 或 TSV。")
            };
        }
        catch (XmlException ex) { throw new InvalidDataException($"{side}侧 Excel XML 无效，位置 {ex.LineNumber} 行 {ex.LinePosition} 列。", ex); }
        catch (InvalidDataException ex) { throw new InvalidDataException($"{side}侧表格读取失败。{ex.Message}", ex); }
    }
}
