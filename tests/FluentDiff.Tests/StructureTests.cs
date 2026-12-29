using System.Text;
using FluentDiff.Core;

namespace FluentDiff.Tests;

public static class StructureTests
{
    private static void Check(bool ok, string test)
    {
        if (!ok) throw new InvalidOperationException("Structured comparison: " + test);
    }

    private static void Reject(Action run, string message)
    {
        try { run(); }
        catch (InvalidDataException ex) when (ex.Message.Contains(message, StringComparison.Ordinal)) { return; }
        throw new InvalidOperationException("Expected rejection containing " + message);
    }

    public static Task RunAsync()
    {
        var dir = Directory.CreateTempSubdirectory("FluentDiff-structure-");
        try
        {
            string left = Path.Join(dir.FullName, "左 输入"), right = Path.Join(dir.FullName, "右 输入");
            IReadOnlyList<DocumentRow> Diff(string x, string y, DocumentKind kind = DocumentKind.Json)
            {
                File.WriteAllText(left, x, new UTF8Encoding(true));
                File.WriteAllText(right, y, new UTF8Encoding(false));
                var result = StructureComparer.Compare(left, right, kind);
                Check(result.Kind == kind && result.Rows.Count != 0, "kind and rows");
                Check(result.Rows.Select(r => r.Path).Distinct().Count() == result.Rows.Count, "unique paths");
                return result.Rows;
            }

            var json = Diff("""
                { "控制器": {"启用": true, "频率": 1.000e+3}, "a.b": 0,
                  "a": { "b": -0 }, "": [], "v": {}, "s":"\u677f", "path[0]": null }
                """, """
                {"a.b":0,"":[], "s":"板", "控制器":{"频率":1000,"启用":true},
                "a":{"b":0}, "v":{}, "path[0]":null}
                """);
            Check(json.All(r => r.Change == DocumentChange.Same), "object order, BOM, escapes, numbers");
            Check(json.Single(r => r.Path == "$.控制器.频率") is { Left: "1.000e+3", Right: "1000" },
                "original numeric spelling retained");
            Check(json.Any(r => r.Path == "$.a.b") && json.Any(r => r.Path == "$[\"a.b\"]") &&
                json.Any(r => r.Path == "$[\"\"]") && json.Any(r => r.Path == "$[\"path[0]\"]"), "path escaping");

            json = Diff("""
                {"x":[1,2,"1",null],"v":{},"left":null,"m":true,"big":9007199254740992}
                """, """
                {"x":[2,1,1,"null"],"v":[],"right":null,"m":"true","big":9007199254740993}
                """);
            Check(json.Count(r => r.Change == DocumentChange.Changed) == 7, "array order, primitive types, precise integer");
            Check(json.Single(r => r.Path == "$.x[2]") is { Left: "\"1\"", Right: "1" }, "unambiguous typed values");
            Check(json.Single(r => r.Path == "$.left") is { Change: DocumentChange.LeftOnly, Left: "null", Right: null } &&
                json.Single(r => r.Path == "$.right") is { Change: DocumentChange.RightOnly, Left: null, Right: "null" },
                "null versus missing");
            Check(Diff("1e-600", "10e-601").Single().Change == DocumentChange.Same, "tiny decimal equality");
            Check(Diff("1e600", "2e600").Single().Change == DocumentChange.Changed, "huge decimal distinction");
            Check(Diff("\"\\t\\n\"", "\"\\\\t\\\\n\"").Single().Change == DocumentChange.Changed, "escaped controls");

            const DocumentKind xml = DocumentKind.Xml;
            var nodes = Diff("""
                <r xmlns:t="urn:device">
                  <!-- description -->
                  <t:name a="1" b="2">板<![CDATA[&]]>灯</t:name>
                  <item/><item>0</item>
                </r>
                """, """
                <?xml version="1.0"?><r xmlns:v="urn:device"><v:name b="2" a="1">板&amp;灯</v:name><item></item><item>0</item></r>
                """, xml);
            Check(nodes.All(r => r.Change == DocumentChange.Same) &&
                nodes.Single(r => r.Path == "/r/{urn:device}name[1]").Left == "\"板&灯\"", "namespaces, CDATA, indentation, attribute order");
            nodes = Diff("<r><x/><x c='a'>01</x><y/></r>", "<r><z/><x/><x c='b'>1</x><y/></r>", xml);
            Check(nodes.Count(r => r.Change != DocumentChange.Same) == 3 &&
                nodes.Single(r => r.Path == "/r/x[2]/@c").Change == DocumentChange.Changed &&
                nodes.Single(r => r.Path == "/r/x[2]").Change == DocumentChange.Changed,
                "repeated sibling, attribute, insertion, literal text");
            nodes = Diff("<r><a/><b/></r>", "<r><b/><a/></r>", xml);
            Check(nodes.Single(r => r.Change != DocumentChange.Same).Path == "/r/order()", "child order");
            nodes = Diff("<r>前<a/>后</r>", "<r>前<a/>尾</r>", xml);
            Check(nodes.Single(r => r.Change != DocumentChange.Same).Path == "/r/text()[2]", "mixed content");
            nodes = Diff("<r xml:space='preserve'> <a/></r>", "<r xml:space='preserve'><a/></r>", xml);
            Check(nodes.Any(r => r.Change == DocumentChange.LeftOnly && r.Left == "\" \""), "xml:space");
            nodes = Diff("<r xmlns='urn:a'/>", "<r xmlns='urn:b'/>", xml);
            Check(nodes.Count == 2 && nodes.All(r => r.Change != DocumentChange.Same), "namespace URI changed");
            File.WriteAllText(left, "<?xml version='1.0' encoding='utf-16'?><值>电压</值>", Encoding.Unicode);
            File.WriteAllText(right, "<值>电压</值>");
            Check(StructureComparer.Compare(left, right, xml).Rows.Single().Change == DocumentChange.Same, "XML encoding");
            Check(StructureComparer.Compare(left, left, xml).Rows.Single().Change == DocumentChange.Same, "same XML input");
            if (OperatingSystem.IsWindows())
            {
                File.WriteAllText(left, "<unclosed>");
                // With the right side busy we must reject the pair before parsing the malformed left side.
                using var writer = File.Open(right, FileMode.Open, FileAccess.Write, FileShare.Read);
                try
                {
                    StructureComparer.Compare(left, right, xml);
                    throw new InvalidOperationException("Accepted a busy input");
                }
                catch (IOException) { }
            }

            Reject(() => Diff("{}", """{"a":0,"\u0061":1}"""), "重复键");
            Reject(() => Diff("{}","{\n  \"x\": ]}"), "右侧 JSON 第 2 行");
            Reject(() => Diff("\"\\uD800\"", "null"), "Unicode");
            Reject(() => Diff("1e9999999999", "1"), "指数");
            Reject(() => Diff("{\"" + new string('x', 4097) + "\":1}", "{}"), "4096");
            Reject(() => Diff(new string('[', 65) + new string(']', 65), "[]"), "嵌套");
            Reject(() => Diff("[" + string.Join(',', Enumerable.Repeat("0", 100_000)) + "]", "[]"), "100,000");
            Reject(() => Diff("<!DOCTYPE r [<!ENTITY a SYSTEM 'file:///never'>]><r>&a;</r>", "<r/>", xml), "DTD");
            Reject(() => Diff("<r/>", "<x/><y/>", xml), "右侧 XML");
            Reject(() => Diff(string.Concat(Enumerable.Repeat("<r>", 65)) +
                string.Concat(Enumerable.Repeat("</r>", 65)), "<r/>", xml), "嵌套");
            using (var file = File.Create(left)) file.SetLength(8 * 1024 * 1024 + 1);
            Reject(() => StructureComparer.Compare(left, right, xml), "8 MiB");
            try { StructureComparer.Compare(left, right, xml, new CancellationToken(true)); }
            catch (OperationCanceledException) { return Task.CompletedTask; }
            throw new InvalidOperationException("Cancellation not honored");
        }
        finally { dir.Delete(true); }
    }
}
