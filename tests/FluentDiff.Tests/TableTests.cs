using System.IO.Compression;
using System.Text;
using FluentDiff.Core;

namespace FluentDiff.Tests;

public static class TableTests
{
    public static Task RunAsync()
    {
        var dir = Directory.CreateTempSubdirectory("FluentDiff-Table-");
        try
        {
            var csv = Path.Join(dir.FullName, "left.csv");
            var tsv = Path.Join(dir.FullName, "right.tsv");
            var left = Path.Join(dir.FullName, "原始.xlsx");
            var right = Path.Join(dir.FullName, "修改.xlsm");

            Delimited(csv, tsv);
            Workbooks(left, right, csv);
            InvalidInput(left, right);
            return Task.CompletedTask;
        }
        finally { dir.Delete(recursive: true); }
    }

    private static void Check(bool value, string scenario)
    {
        if (!value) throw new InvalidOperationException("Table comparison: " + scenario);
    }

    private static void Reject(Action action, string message)
    {
        try { action(); }
        catch (InvalidDataException ex) when (ex.Message.Contains(message, StringComparison.Ordinal)) { return; }
        throw new InvalidOperationException("Expected a table error containing " + message);
    }

    private static void Delimited(string left, string right)
    {
        const string raw = "序号,说明,备注\r\n01,\"引号\"\"与\r\n换行\",x\r\n02,\"a,b\",\r\n";
        File.WriteAllText(left, raw, Encoding.UTF8);
        File.WriteAllText(right, "序号\t说明\t备注\n02\ta,b\t\n01\t\"引号\"\"与\r\n换行\"\tx\n", Encoding.Unicode);
        var byAddress = TableComparer.Compare(left, right, false);
        Check(byAddress.Kind == DocumentKind.Table && byAddress.Rows.Count == 9 &&
            byAddress.Rows.Count(r => r.Change == DocumentChange.Changed) == 6, "multiline, tab, quoted comma");
        var text = byAddress.Rows.Single(r => r.Path == "B2");
        Check(text.Left == "引号\"与\r\n换行" && text.Right == "a,b" && text.Detail == "说明", "quoted literal");
        var keyed = TableComparer.Compare(left, right, true);
        Check(keyed.Rows.All(r => r.Change == DocumentChange.Same) &&
            keyed.Rows.Any(r => r.Path.Contains("01") && r.Detail.Contains("B2 ↔ B3")), "key order with cell locations");
        Check(File.ReadAllText(left) == raw, "read only");

        File.WriteAllText(left, "编号;值\n1;中文\n2;foo\n3;end\n", CodePagesEncodingProvider.Instance.GetEncoding(936)!);
        File.WriteAllText(right, "sep=|\r\n编号|值\r\n2|bar\r\n4|new\r\n1|中文", Encoding.BigEndianUnicode);
        var delta = TableComparer.Compare(left, right, true);
        Check(delta.Rows.Count(r => r.Change == DocumentChange.LeftOnly) == 2 &&
            delta.Rows.Count(r => r.Change == DocumentChange.RightOnly) == 2 &&
            delta.Rows.Single(r => r.Change == DocumentChange.Changed).Right == "bar", "GBK, UTF16BE, delimiter, keyed add/remove");

        File.WriteAllText(left, "a,b\nx,");
        File.WriteAllText(right, "a\tb\nx\n");
        var missing = TableComparer.Compare(left, right, false).Rows.Single(r => r.Change != DocumentChange.Same);
        Check(missing.Path == "B2" && missing.Left == "" && missing.Right == null, "empty versus missing field");
        File.WriteAllText(left, "id,n\nx,1\nx,2");
        Reject(() => TableComparer.Compare(left, right, true), "键重复");
        File.WriteAllText(left, "id,n\n,1");
        Reject(() => TableComparer.Compare(left, right, true), "非空");
        File.WriteAllText(left, "a,\"unclosed");
        Reject(() => TableComparer.Compare(left, right, false), "未闭合");
        File.WriteAllText(left, "a,\"text\"x");
        Reject(() => TableComparer.Compare(left, right, false), "多余字符");
        File.WriteAllText(left, new string('x', 32768));
        Reject(() => TableComparer.Compare(left, right, false), "32767");
        File.WriteAllText(left, new string(',', 16384));
        Reject(() => TableComparer.Compare(left, right, false), "XFD1048576");
        File.WriteAllText(left, "");
        File.WriteAllText(right, "");
        Check(TableComparer.Compare(left, right, true).Rows.Single().Change == DocumentChange.Same, "empty tables");
        using var source = new CancellationTokenSource();
        source.Cancel();
        try { TableComparer.Compare(left, right, false, source.Token); }
        catch (OperationCanceledException) { return; }
        throw new InvalidOperationException("Table cancellation was ignored");
    }

    private static void Workbooks(string left, string right, string csv)
    {
        const string data = """
            <row r="1">
              <c r="A1" t="s"><v>0</v></c><c t="inlineStr"><is><t>值</t></is></c>
              <c r="AA1" t="inlineStr"><is><t>公式</t></is></c>
            </row>
            <row r="2">
              <c r="A2" t="inlineStr"><is><t xml:space="preserve"> 01 </t></is></c>
              <c r="B2"><v>12</v></c>
              <c r="AA2"><f>B2+1</f><v>13</v></c>
              <c r="AB2" t="inlineStr"><is><t>_x005F_x000A_</t></is></c>
              <c r="AC2" t="b"><v>1</v></c>
            </row>
            <row r="6"><c r="A6" t="str"><v>key2</v></c>
              <c r="AA6"><f t="shared" si="3" ref="AA6:AA7">B6</f><v>0</v></c>
            </row>
            <row><c t="str"><v>key3</v></c><c r="AA7"><f t="shared" si="3"/></c></row>
            """;
        Workbook(left, data, extraSheet: "旧表");
        Workbook(right, data.Replace("13</v>", "19</v>"), extraSheet: "新表");
        var same = TableComparer.Compare(left, right, true).Rows;
        Check(same.All(r => r.Group != "配置" || r.Change == DocumentChange.Same), "cached formula values ignored");
        Check(same.Single(r => r.Group == "旧表").Change == DocumentChange.LeftOnly &&
            same.Single(r => r.Group == "新表").Change == DocumentChange.RightOnly, "unpaired empty sheets");
        Check(same.Any(r => r.Path == "A1" && r.Left == "序号") && same.Any(r => r.Left == " 01 ") &&
            same.Any(r => r.Left == "_x000A_") && same.Any(r => r.Left == "TRUE"), "rich strings, literals, booleans");
        Check(same.Any(r => r.Detail.Contains("共享公式 · AA6") && r.Left == "=B6"), "shared formula");
        Workbook(right, data.Replace("B2+1", "B2+2").Replace(@"r=""B2""", @"r=""B2"" t=""str"""));
        var changed = TableComparer.Compare(left, right, false).Rows;
        Check(changed.Single(r => r.Path == "AA2").Right == "=B2+2" &&
            changed.Count(r => r.Change == DocumentChange.Changed) == 2 &&
            changed.Single(r => r.Path == "B2").Detail.Contains("数值 ↔ 文本"), "type and formula changes");

        File.WriteAllText(csv, "序号,值\n2,3\n1,2");
        Workbook(left, """
            <row><c t="s"><v>0</v></c><c t="str"><v>值</v></c></row>
            <row><c><v>1</v></c><c><v>2</v></c></row>
            <row><c><v>2</v></c><c><v>3</v></c></row>
            """);
        Check(TableComparer.Compare(csv, left, true).Rows.All(r => r.Change == DocumentChange.Same),
            "CSV aligns with first Excel tab");
        Workbook(right, "");
        Check(TableComparer.Compare(left, right, true).Rows.All(r => r.Change == DocumentChange.LeftOnly), "empty peer");
        Workbook(left, """<row r="1048576"><c r="XFD1048576"><v>1</v></c></row>""");
        Check(TableComparer.Compare(left, right, false).Rows.Single().Path == "XFD1048576", "sparse max address");
    }

    private static void InvalidInput(string left, string right)
    {
        Workbook(right, "");
        Workbook(left, """<row><c t="s"><v>3</v></c></row>""");
        Reject(() => TableComparer.Compare(left, right, false), "共享字符串索引无效");
        Workbook(left, """<row><c r="A1"/><c r="A1"/></row>""");
        Reject(() => TableComparer.Compare(left, right, false), "重复");
        Workbook(left, """<row><c t="inlineStr"/><c t="str"><v>_xD83D__xDCBE_</v></c></row>""");
        var escaped = TableComparer.Compare(left, right, false).Rows;
        Check(escaped[0].Left == "" && escaped[1].Left == "💾", "empty inline string and Unicode escape pair");
        Workbook(left, """<row><c t="str"><v>_xD83D_</v></c></row>""");
        Reject(() => TableComparer.Compare(left, right, false), "Unicode");
        Workbook(left, "", target: "https://invalid.example/sheet.xml");
        Reject(() => TableComparer.Compare(left, right, false), "外部");
        Workbook(left, "", prefix: "<!DOCTYPE worksheet [<!ENTITY test 'data'>]>");
        Reject(() => TableComparer.Compare(left, right, false), "XML 无效");
        File.WriteAllText(left, "not Excel");
        Reject(() => TableComparer.Compare(left, right, false), "ZIP");
        string binary = Path.ChangeExtension(left, ".xls");
        File.WriteAllText(binary, "");
        Reject(() => TableComparer.Compare(binary, right, false), "另存为");
    }

    private static void Workbook(string path, string data, string? extraSheet = null,
        string target = "/xl/worksheets/sheet9.xml", string prefix = "")
    {
        const string ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        const string rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        using var stream = File.Create(path);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
        void Part(string name, string xml)
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
            writer.Write(xml);
        }
        string extra = extraSheet == null ? "" : $"""<sheet name="{extraSheet}" sheetId="2" r:id="second"/>""";
        Part("xl/workbook.xml", $"""
            <workbook xmlns="{ns}" xmlns:r="{rel}">
              <sheets><sheet name="配置" sheetId="1" r:id="primary"/>{extra}</sheets>
            </workbook>
            """);
        Part("xl/_rels/workbook.xml.rels", $"""
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="second" Type="{rel}/worksheet" Target="worksheets/empty.xml"/>
              <Relationship Id="primary" Type="{rel}/worksheet" Target="{target}"/>
              <Relationship Id="strings" Type="{rel}/sharedStrings" Target="strings.xml"/>
            </Relationships>
            """);
        Part("xl/strings.xml", $"""
            <sst xmlns="{ns}"><si><r><t>序</t></r><r><t>号</t></r><rPh><t>ignored phonetic</t></rPh></si></sst>
            """);
        Part("xl/worksheets/sheet9.xml", $"""{prefix}<worksheet xmlns="{ns}"><sheetData>{data}</sheetData></worksheet>""");
        Part("xl/worksheets/empty.xml", $"""<worksheet xmlns="{ns}"><sheetData/></worksheet>""");
        Part("xl/vbaProject.bin", "Ignored");
    }
}
