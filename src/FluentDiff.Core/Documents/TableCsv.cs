namespace FluentDiff.Core;

public static partial class TableComparer
{
    private static Book ReadDelimited(FileStream stream, string side, bool tsv, CancellationToken token)
    {
        byte[] bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        // Reuse the FluentGit-derived strict UTF-8 / GBK / BOM decoder.
        var decoded = DecodedText.Decode(bytes, TextCodec.Auto, side, token);
        string text = decoded.Content;
        int i = 0;
        char separator;
        if (text.Length >= 6 && text.StartsWith("sep=", StringComparison.OrdinalIgnoreCase) &&
            text[4] is '\t' or ',' or ';' or '|' && text[5] is '\r' or '\n')
        {
            separator = text[4];
            i = 5;
            ConsumeNewline();
        }
        else separator = tsv ? '\t' : DetectDelimiter(text, token);

        string kind = separator == '\t' ? "TSV" : "CSV";
        var result = new Book(false) { Format = $"{kind} {decoded.EncodingName}" };
        var sheet = new Sheet("数据表");
        result.Sheets.Add(sheet);
        int row = 1;
        while (i < text.Length)
        {
            token.ThrowIfCancellationRequested();
            int col = 1;
            while (true)
            {
                // Quoted fields may include the separator and multiple physical lines.
                bool quoted = i < text.Length && text[i] == '"';
                if (quoted) i++;
                int start = i;
                while (i < text.Length)
                {
                    if (i - start > MaxCellChars * 2) throw Error("单元格太长");
                    char ch = text[i];
                    if (ch == '"')
                    {
                        if (!quoted) throw Error("未加引号的字段含双引号");
                        if (i + 1 >= text.Length || text[i + 1] != '"') break;
                        i += 2;
                    }
                    else if (!quoted && (ch == separator || ch is '\r' or '\n')) break;
                    else i++;
                }
                string field = text[start..i];
                if (quoted)
                {
                    if (i == text.Length) throw Error("字段的双引号未闭合");
                    i++;
                    field = field.Replace("\"\"", "\"", StringComparison.Ordinal);
                }
                result.Add(sheet, row, col++, new Cell(field));
                if (i == text.Length) break;
                if (text[i] is '\r' or '\n')
                {
                    ConsumeNewline();
                    break;
                }
                if (text[i++] != separator) throw Error("结束引号后有多余字符");
            }
            row++;
        }
        return result;

        void ConsumeNewline()
        {
            if (text[i++] == '\r' && i < text.Length && text[i] == '\n') i++;
        }

        InvalidDataException Error(string reason) => new($"{kind} 第 {row} 条记录{reason}。");
    }

    private static char DetectDelimiter(string text, CancellationToken token)
    {
        // Header or first logical record only. A comma inside a quoted label
        // does not outweigh a semicolon or tab outside quotes.
        bool quoted = false;
        int comma = 0, semi = 0, tab = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if ((i & 65535) == 0) token.ThrowIfCancellationRequested();
            char ch = text[i];
            if (ch == '"') quoted = !quoted;
            if (quoted) continue;
            if (ch is '\r' or '\n') break;
            if (ch == ',') comma++;
            if (ch == ';') semi++;
            if (ch == '\t') tab++;
        }
        return tab > Math.Max(comma, semi) ? '\t' : semi > comma ? ';' : ',';
    }
}
