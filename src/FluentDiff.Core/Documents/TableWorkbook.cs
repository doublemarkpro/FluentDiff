using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace FluentDiff.Core;

public static partial class TableComparer
{
    // Inverse of FluentGit 2432653 ActivityWorkbook.WritePackage, Table.Row
    // and Clean. Resolve sheet names through relationship IDs instead of
    // assuming that tab order, sheetId and the numbered part names match.
    private static Book ReadWorkbook(FileStream stream, CancellationToken token)
    {
        ArchiveComparer.CheckZipDirectory(stream, 4096);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        return new WorkbookReader(token).Read(zip);
    }

    private sealed class WorkbookReader(CancellationToken token)
    {
        private const string Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        private const string Strict = "http://purl.oclc.org/ooxml/spreadsheetml/main";
        private const string Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        private const string RelStrict = "http://purl.oclc.org/ooxml/officeDocument/relationships";
        private const string Package = "http://schemas.openxmlformats.org/package/2006/relationships";
        private const int MiB = 1 << 20;
        private readonly Book book = new(true);
        private readonly Dictionary<string, ZipArchiveEntry> parts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string?> links = new(StringComparer.Ordinal);
        private readonly HashSet<string> read = new(StringComparer.Ordinal);
        private readonly List<string> shared = [];
        private readonly Dictionary<string, Cell> formulas = [];
        private string? sharedPath;
        private long remaining = 64 * MiB;

        public Book Read(ZipArchive zip)
        {
            if (zip.Entries.Count > 4096) throw new InvalidDataException("Excel 包内的部件超过 4096 个。");
            foreach (var part in zip.Entries)
                if (!parts.TryAdd(part.FullName, part)) throw new InvalidDataException("Excel 包含重复部件。");

            Parse("xl/_rels/workbook.xml.rels", "Relationships", Relationships, 2 * MiB);
            if (sharedPath != null || parts.ContainsKey("xl/sharedStrings.xml"))
                Parse(sharedPath ?? "xl/sharedStrings.xml", "sst", SharedStrings);
            Parse("xl/workbook.xml", "workbook", Workbook, 2 * MiB);
            if (book.Sheets.Count == 0) throw new InvalidDataException("Excel 文件没有可比较的工作表。");
            return book;
        }

        private void Parse(string path, string root, Action<XmlReader> action, int limit = 64 * MiB)
        {
            token.ThrowIfCancellationRequested();
            if (!parts.TryGetValue(path, out var part) || !read.Add(path))
                throw new InvalidDataException("工作簿缺少部件或重复引用工作表。");
            if (part.Length < 1 || part.Length > limit || (remaining -= part.Length) < 0)
                throw new InvalidDataException("Excel XML 为空或过大，解析的部件合计不能超过 64 MiB。");
            using var input = part.Open();
            using var xml = XmlReader.Create(input, new XmlReaderSettings
            {
                XmlResolver = null, DtdProcessing = DtdProcessing.Prohibit,
                MaxCharactersInDocument = part.Length, IgnoreComments = true, IgnoreProcessingInstructions = true
            });
            if (!Next(xml) || xml.LocalName != root ||
                (root == "Relationships" ? xml.NamespaceURI != Package : xml.NamespaceURI is not (Main or Strict)))
                throw new InvalidDataException("工作簿 XML 的根元素或命名空间不正确。");
            action(xml);
        }

        private bool Next(XmlReader xml)
        {
            while (xml.Read())
            {
                token.ThrowIfCancellationRequested();
                if (xml.Depth > 48 || xml.AttributeCount > 128 || xml.Name.Length > 256)
                    throw new InvalidDataException("工作簿 XML 嵌套过深或过于复杂。");
                if (xml.NodeType == XmlNodeType.Element) return true;
            }
            return false;
        }

        private static string Attribute(XmlReader xml, string field, int max = 256)
        {
            if (xml.GetAttribute(field) is not { Length: > 0 } value || value.Length > max)
                throw new InvalidDataException($"工作簿的 {field} 属性缺失或过长。");
            return value;
        }

        private void Relationships(XmlReader xml)
        {
            while (Next(xml))
            {
                if (xml.Depth != 1 || xml.NamespaceURI != Package || xml.LocalName != "Relationship") continue;
                string id = Attribute(xml, "Id");
                string type = Attribute(xml, "Type");
                if (type is Rel + "/chartsheet" or RelStrict + "/chartsheet")
                {
                    if (!links.TryAdd(id, null)) throw new InvalidDataException("工作簿的关系 ID 重复。");
                    continue;
                }
                bool strings = type is Rel + "/sharedStrings" or RelStrict + "/sharedStrings";
                if (!strings && type is not (Rel + "/worksheet" or RelStrict + "/worksheet")) continue;

                string target = Attribute(xml, "Target", 1024);
                // Targets are only dictionary keys in the open ZIP. Neither
                // external resources nor paths on the local disk are opened.
                if (xml.GetAttribute("TargetMode") is not (null or "Internal") ||
                    target.Contains("//", StringComparison.Ordinal) || target.Contains('\\') ||
                    target.Contains(':') || target.Split('/').Contains(".."))
                    throw new InvalidDataException("工作表或共享字符串引用了外部或无效路径。");
                string path = target.StartsWith('/') ? target[1..] : "xl/" + target;
                if (strings)
                {
                    if (sharedPath != null) throw new InvalidDataException("工作簿有多个共享字符串部件。");
                    sharedPath = path;
                }
                else if (!links.TryAdd(id, path)) throw new InvalidDataException("工作簿的关系 ID 重复。");
            }
        }

        private void Workbook(XmlReader xml)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (Next(xml))
            {
                if (xml.Depth != 1 || xml.LocalName != "sheets" || xml.NamespaceURI is not (Main or Strict)) continue;
                using var sheets = xml.ReadSubtree();
                while (Next(sheets))
                {
                    if (sheets.Depth != 1 || sheets.LocalName != "sheet" || sheets.NamespaceURI is not (Main or Strict)) continue;
                    string name = Unescape(Attribute(sheets, "name", 256));
                    var id = sheets.GetAttribute("id", Rel) ?? sheets.GetAttribute("id", RelStrict);
                    if (id == null || !links.TryGetValue(id, out var path))
                        throw new InvalidDataException("工作表缺少有效的关系。");
                    if (path == null) continue; // chart tab, no cell grid
                    if (!names.Add(name)) throw new InvalidDataException("工作表名重复。");
                    if (names.Count > 256) throw new InvalidDataException("工作簿超过 256 张工作表。");
                    var sheet = new Sheet(name);
                    book.Sheets.Add(sheet);
                    formulas.Clear();
                    Parse(path, "worksheet", reader => Worksheet(reader, sheet));
                }
            }
        }

        private void SharedStrings(XmlReader xml)
        {
            int length = 0;
            while (Next(xml))
            {
                if (xml.Depth != 1 || xml.LocalName != "si" || xml.NamespaceURI is not (Main or Strict)) continue;
                if (shared.Count >= MaxCells) throw new InvalidDataException("工作簿的共享字符串超过 10 万项。");
                var value = RichText(xml);
                if ((length += value.Length) > MaxText)
                    throw new InvalidDataException("工作簿的共享字符串合计超过 8,388,608 个字符。");
                shared.Add(value);
            }
        }

        private string RichText(XmlReader container)
        {
            using var xml = container.ReadSubtree();
            bool run = false;
            var text = new StringBuilder();
            while (Next(xml))
            {
                if (xml.NamespaceURI is not (Main or Strict)) continue;
                if (xml.Depth == 1) run = xml.LocalName == "r";
                if (xml.LocalName != "t" || !(xml.Depth == 1 || run && xml.Depth == 2)) continue;
                text.Append(Unescape(Value(xml)));
                if (text.Length > MaxCellChars) throw new InvalidDataException("工作簿的单元格文本过长。");
            }
            return text.ToString();
        }

        private void Worksheet(XmlReader xml, Sheet sheet)
        {
            bool found = false;
            while (Next(xml))
            {
                if (xml.Depth != 1 || xml.LocalName != "sheetData" || xml.NamespaceURI is not (Main or Strict)) continue;
                if (found) throw new InvalidDataException("工作表内有重复的数据区域。");
                found = true;
                using var data = xml.ReadSubtree();
                int row = 0;
                while (Next(data))
                {
                    if (data.Depth != 1 || data.LocalName != "row" || data.NamespaceURI is not (Main or Strict)) continue;
                    int number = data.GetAttribute("r") is { } value ? Number(value) : row + 1;
                    if (number <= row || number > MaxRows) throw new InvalidDataException("工作表行号无效或顺序有误。");
                    row = number;
                    using var cells = data.ReadSubtree();
                    int col = 0;
                    while (Next(cells))
                    {
                        if (cells.Depth != 1 || cells.LocalName != "c" || cells.NamespaceURI is not (Main or Strict)) continue;
                        string? address = cells.GetAttribute("r");
                        int index = address == null ? col + 1 : ColumnOf(address, row);
                        if (index <= col || index > MaxColumns)
                            throw new InvalidDataException("工作表列号无效、重复或顺序有误。");
                        col = index;
                        var cell = ReadCell(cells, address ?? Column(col) + row);
                        if (cell != null) book.Add(sheet, row, col, cell);
                    }
                }
            }
            if (!found) throw new InvalidDataException("工作表缺少 sheetData。");
        }

        private static int Number(ReadOnlySpan<char> value)
        {
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n))
                throw new InvalidDataException("工作表行号或索引无效。");
            return n;
        }

        private static int ColumnOf(string address, int row)
        {
            int col = 0, i = 0;
            while (i < address.Length && i < 3 && address[i] is >= 'A' and <= 'Z')
                col = col * 26 + address[i++] - 'A' + 1;
            if (col == 0 || Number(address.AsSpan(i)) != row)
                throw new InvalidDataException("工作表单元格地址无效。");
            return col;
        }

        private Cell? ReadCell(XmlReader cell, string address)
        {
            var type = cell.GetAttribute("t") ?? "n";
            string? value = null;
            Cell? formula = null;
            using var xml = cell.ReadSubtree();
            while (Next(xml))
            {
                if (xml.Depth != 1 || xml.NamespaceURI is not (Main or Strict)) continue;
                switch (xml.LocalName)
                {
                    case "f" when formula == null: formula = Formula(xml, address); break;
                    case "v" when value == null: value = Value(xml); break;
                    case "is" when value == null && type == "inlineStr": value = RichText(xml); break;
                    case "f" or "v" or "is": throw new InvalidDataException($"单元格 {address} 的内容格式无效。");
                }
            }

            if (formula != null) return formula; // cached <v> may be stale
            if (type == "inlineStr") return new Cell(value ?? ""); // explicit empty string in openpyxl
            if (value == null || value.Length == 0 && type == "n") return null; // style-only blank
            if (type == "s")
            {
                int index = Number(value);
                if (index >= shared.Count) throw new InvalidDataException($"单元格 {address} 的共享字符串索引无效。");
                return new Cell(shared[index]);
            }
            return type switch
            {
                "str" => new Cell(Unescape(value)),
                "n" => new Cell(value, "数值"),
                "b" when value is "1" or "true" => new Cell("TRUE", "布尔"),
                "b" when value is "0" or "false" => new Cell("FALSE", "布尔"),
                "e" => new Cell(value, "错误"),
                "d" => new Cell(value, "日期"),
                _ => throw new InvalidDataException($"单元格 {address} 的类型或值无效。")
            };
        }

        private Cell Formula(XmlReader xml, string address)
        {
            string? type = xml.GetAttribute("t");
            string? id = type == "shared" ? Attribute(xml, "si") : null;
            string? range = type == "array" ? Attribute(xml, "ref", 32) : null;
            string body = Value(xml);
            if (body.Length == 0 && id != null && formulas.TryGetValue(id, out var inherited))
                return inherited;
            if (body.Length == 0 || type is not (null or "normal" or "array" or "shared"))
                throw new InvalidDataException($"单元格 {address} 的公式类型暂不支持或缺少公式正文。");
            var formula = new Cell("=" + body, range == null ? FormulaType : "数组公式 · " + range);
            if (id != null && !formulas.TryAdd(id, formula with { Type = "共享公式 · " + address }))
                throw new InvalidDataException("共享公式的定义重复。");
            return formula;
        }

        private static string Value(XmlReader xml)
        {
            if (xml.IsEmptyElement) return "";
            string value = xml.ReadString();
            if (value.Length > MaxCellChars * 7 || xml.NodeType != XmlNodeType.EndElement)
                throw new InvalidDataException("工作簿的单元格文本过长或格式无效。");
            return value;
        }

        // Decode one pass only. ActivityWorkbook protects a literal "_x000A_"
        // as "_x005F_x000A_", which must not become a newline after decoding.
        private static string Unescape(string value)
        {
            StringBuilder? decoded = null;
            for (int i = 0; i < value.Length; i++)
            {
                if (value[i] == '_' && i + 6 < value.Length && value[i + 1] == 'x' && value[i + 6] == '_' &&
                    ushort.TryParse(value.AsSpan(i + 2, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ushort code))
                {
                    (decoded ??= new StringBuilder(value[..i])).Append((char)code);
                    i += 6;
                }
                else decoded?.Append(value[i]);
            }
            if (decoded == null) return value;
            string result = decoded.ToString();
            for (int i = 0; i < result.Length; i++)
            {
                if (char.IsSurrogatePair(result, i)) i++;
                else if (!XmlConvert.IsXmlChar(result[i]))
                    throw new InvalidDataException("工作簿含无效的 Unicode 转义或不支持的控制字符。");
            }
            return result;
        }
    }
}
