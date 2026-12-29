using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Xml;

namespace FluentDiff.Core;

public static class StructureComparer
{
    private const int MaxBytes = 8 * 1024 * 1024, MaxDepth = 64, MaxNodes = 100_000, MaxPath = 4096;

    public static DocumentDiff Compare(string left, string right, DocumentKind kind, CancellationToken token = default)
    {
        var (group, note) = kind switch
        {
            DocumentKind.Json => ("JSON", "对象按键、数组按下标比较，保留值类型"),
            DocumentKind.Xml => ("XML", "按命名空间与元素顺序比较，忽略属性顺序、缩进、注释和处理指令"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        using var a = new Snapshot(token);
        using var b = new Snapshot(token);
        // As in TextComparer, obtain both read handles before reading either
        // document so a writer cannot replace a file between the two snapshots.
        token.ThrowIfCancellationRequested();
        using (var first = Open(left, "左侧 " + group))
        using (var second = Open(right, "右侧 " + group))
        {
            a.Load(first, kind, "左侧 " + group);
            b.Load(second, kind, "右侧 " + group);
        }

        var rows = new List<DocumentRow>();
        foreach (var (path, x) in a.Nodes)
        {
            token.ThrowIfCancellationRequested();
            if (!b.Nodes.TryGetValue(path, out var y))
            {
                rows.Add(new(group, path, x.Display, null, DocumentChange.LeftOnly, x.Type));
                continue;
            }

            // The presence of children is represented by the children themselves.
            // A matching nonempty container must not imply all its descendants agree.
            if (x.Type == y.Type && x.Container && y.Container)
            {
                if (x.Children != null && y.Children != null)
                    CompareOrder(path, x.Children, y.Children, rows);
                continue;
            }
            var type = x.Type == y.Type ? x.Type : $"{x.Type} → {y.Type}";
            var change = x.SameValue(y) ? DocumentChange.Same : DocumentChange.Changed;
            rows.Add(new(group, path, x.Display, y.Display, change, type));
        }
        foreach (var (path, y) in b.Nodes)
        {
            token.ThrowIfCancellationRequested();
            if (!a.Nodes.ContainsKey(path))
                rows.Add(new(group, path, null, y.Display, DocumentChange.RightOnly, y.Type));
        }
        return new(kind, rows, note);
    }

    private static FileStream Open(string path, string side)
    {
        if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new IOException($"{side} 需要普通文件，不能使用链接或目录。");
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
    }

    // Match repeated XML names by occurrence. Inserting a new kind of sibling
    // should not reclassify all the following siblings as moves.
    private static void CompareOrder(string path, List<string> a, List<string> b, List<DocumentRow> rows)
    {
        if (a.Count < 2 || b.Count < 2 || a.SequenceEqual(b)) return;
        var shared = new HashSet<string>(a, StringComparer.Ordinal);
        shared.IntersectWith(b);
        int index = 0;
        foreach (var (x, y) in a.Where(shared.Contains).Zip(b.Where(shared.Contains)))
        {
            index++;
            if (x == y) continue;
            rows.Add(new("XML", path + "/order()", x, y, DocumentChange.Changed, $"共有子节点顺序 · 第 {index} 项起"));
            break;
        }
    }

    private sealed record Node(string Type, string Display, bool Container = false,
        JsonElement Number = default, List<string>? Children = null)
    {
        // JsonElement compares decimal significands and exponents without loss
        // of precision from converting an integer or decimal literal to double.
        public bool SameValue(Node other) => Type == other.Type && (Display == other.Display ||
            Number.ValueKind == JsonValueKind.Number && JsonElement.DeepEquals(Number, other.Number));
    }

    private sealed class Snapshot(CancellationToken token) : IDisposable
    {
        private JsonDocument? _document;
        private int _remaining = 16 * 1024 * 1024;
        public Dictionary<string, Node> Nodes { get; } = new(StringComparer.Ordinal);
        public void Dispose() => _document?.Dispose();

        public void Load(FileStream file, DocumentKind kind, string side)
        {
            token.ThrowIfCancellationRequested();
            if (file.Length > MaxBytes) throw new InvalidDataException($"{side} 超过 8 MiB 的结构化比较上限。");
            try
            {
                if (kind == DocumentKind.Json) ReadJson(file);
                else ReadXml(file);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"{side} 第 {ex.LineNumber + 1} 行，第 {ex.BytePositionInLine + 1} 字节附近格式无效。请检查语法、重复键或嵌套深度（最多 {MaxDepth} 层）。", ex);
            }
            catch (XmlException ex)
            {
                string position = ex.LineNumber > 0 ? $"第 {ex.LineNumber} 行，第 {ex.LinePosition} 列" : "";
                throw new InvalidDataException($"{side} {position}解析失败。请检查标签、属性和编码，不支持 DTD 或外部实体。", ex);
            }
            catch (InvalidDataException ex) { throw new InvalidDataException($"{side} {ex.Message}", ex); }
        }

        private static string Quote(string value) =>
            "\"" + JsonEncodedText.Encode(value, JavaScriptEncoder.UnsafeRelaxedJsonEscaping) + "\"";

        private static void CheckPath(string path)
        {
            if (path.Length > MaxPath) throw new InvalidDataException($"节点路径超过 {MaxPath} 个字符。");
        }

        private void Add(string path, Node value)
        {
            token.ThrowIfCancellationRequested();
            CheckPath(path);
            // A short source can repeat a long prefix or namespace across many nodes.
            _remaining -= path.Length + value.Display.Length;
            if (_remaining < 0 || Nodes.Count >= MaxNodes)
                throw new InvalidDataException("超过 100,000 个节点或路径与值的总长度超过 16,777,216 个字符。");
            if (!Nodes.TryAdd(path, value)) throw new InvalidDataException("存在重复键，无法按路径唯一配对。");
        }

        private void ReadJson(FileStream file)
        {
            // Adapted from FluentGit 2432653 CustomActionTransfer.Parse. Strip
            // only the leading UTF-8 BOM and keep the source for numeric spelling.
            var bytes = new byte[(int)file.Length];
            file.ReadExactly(bytes);
            var data = bytes.AsMemory(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0);
            _document = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = MaxDepth });
            try { VisitJson(_document.RootElement, "$"); }
            catch (InvalidOperationException ex)
            {
                throw new InvalidDataException("字符串或键名包含无效的 UTF-8 字节或 Unicode 转义。", ex);
            }
        }

        private void VisitJson(JsonElement value, string path)
        {
            token.ThrowIfCancellationRequested();
            switch (value.ValueKind)
            {
                case JsonValueKind.Object:
                    bool populated = value.GetPropertyCount() != 0;
                    Add(path, new("对象", populated ? "{…}" : "{}", populated));
                    foreach (var property in value.EnumerateObject())
                    {
                        var name = property.Name;
                        CheckPath(name);
                        bool simple = name.Length > 0 && !char.IsDigit(name[0]) &&
                            name.All(c => char.IsLetterOrDigit(c) || c == '_');
                        var part = simple ? "." + name : "[" + Quote(name) + "]";
                        VisitJson(property.Value, path + part);
                    }
                    break;
                case JsonValueKind.Array:
                    bool hasItems = value.GetArrayLength() != 0;
                    Add(path, new("数组", hasItems ? "[…]" : "[]", hasItems));
                    int index = 0;
                    foreach (var item in value.EnumerateArray()) VisitJson(item, $"{path}[{index++}]");
                    break;
                case JsonValueKind.String: Add(path, new("字符串", Quote(value.GetString()!))); break;
                case JsonValueKind.Number:
                    string number = value.GetRawText();
                    // DeepEquals uses a signed 32-bit decimal exponent and may
                    // adjust it by the number of digits in the literal.
                    int e = number.AsSpan().IndexOfAny('e', 'E');
                    if (e >= 0 && (!int.TryParse(number.AsSpan(e + 1), NumberStyles.AllowLeadingSign,
                        CultureInfo.InvariantCulture, out int power) || power is < -1_000_000_000 or > 1_000_000_000))
                        throw new InvalidDataException("数字的指数绝对值超过 1,000,000,000。");
                    Add(path, new("数字", number, Number: value));
                    break;
                case JsonValueKind.Null: Add(path, new("空值", "null")); break;
                default: Add(path, new("布尔值", value.GetBoolean() ? "true" : "false")); break;
            }
        }

        private void ReadXml(FileStream file)
        {
            // FluentGit 2432653 PublishedRelease.LatestFromFeedAsync reader
            // policy. Stream elements here to enforce depth before building a tree.
            using var reader = XmlReader.Create(file, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxBytes,
                IgnoreComments = true, IgnoreProcessingInstructions = true
            });
            while (reader.Read())
                if (reader.NodeType == XmlNodeType.Element) VisitXml(reader, "/" + Name(reader));
        }

        private static string Name(XmlReader reader)
        {
            CheckPath(reader.LocalName);
            string ns = reader.NamespaceURI;
            if (ns.Length == 0) return reader.LocalName;
            CheckPath(ns);
            // Escape the namespace delimiters so a URI cannot alias a nested path.
            ns = ns.Replace("%", "%25").Replace("{", "%7B").Replace("}", "%7D");
            return "{" + ns + "}" + reader.LocalName;
        }

        private void VisitXml(XmlReader reader, string path)
        {
            token.ThrowIfCancellationRequested();
            if (reader.Depth >= MaxDepth) throw new InvalidDataException($"元素嵌套超过 {MaxDepth} 层。");
            CheckPath(path);
            while (reader.MoveToNextAttribute())
            {
                if (reader.NamespaceURI != "http://www.w3.org/2000/xmlns/")
                    Add(path + "/@" + Name(reader), new("属性", Quote(reader.Value)));
            }
            reader.MoveToElement();
            if (reader.IsEmptyElement)
            {
                Add(path, new("元素", "\"\""));
                return;
            }

            var text = new StringBuilder();
            bool significant = false;
            Dictionary<string, int>? counts = null;
            List<string>? children = null;
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                if (reader.NodeType == XmlNodeType.EndElement) break;
                if (reader.NodeType == XmlNodeType.Element)
                {
                    FlushText();
                    VisitXml(reader, ChildPath(Name(reader)));
                }
                else if (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or
                    XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace)
                {
                    text.Append(reader.Value);
                    significant |= reader.NodeType != XmlNodeType.Whitespace;
                }
            }
            if (children == null) Add(path, new("元素", Quote(text.ToString())));
            else
            {
                FlushText();
                Add(path, new("元素", "<…>", true, Children: children));
            }

            string ChildPath(string name)
            {
                counts ??= new(StringComparer.Ordinal);
                children ??= [];
                var count = counts[name] = counts.GetValueOrDefault(name) + 1;
                var segment = $"{name}[{count}]";
                children.Add(segment);
                return path + "/" + segment;
            }

            void FlushText()
            {
                // Adjacent CDATA and text are one value. Keep xml:space and
                // mixed content, skip indentation between child elements.
                if (significant) Add(ChildPath("text()"), new("文本", Quote(text.ToString())));
                text.Clear();
                significant = false;
            }
        }
    }
}
