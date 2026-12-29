using System.Text;
using System.Text.Unicode;

namespace FluentDiff.Core;

// Adapted from FluentGit 2432653, SourceEncodingTools.FileText. Keep its UTF-8
// validation and strict CP936 decoder. Never fall back to replacement characters.
internal sealed record DecodedText(string Content, string EncodingName)
{
    private static readonly Encoding Gbk = CodePagesEncodingProvider.Instance.GetEncoding(936,
        EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!;
    private static readonly Encoding Utf8Strict = new UTF8Encoding(false, true);
    private static readonly Encoding LittleEndian = new UnicodeEncoding(false, false, true);
    private static readonly Encoding BigEndian = new UnicodeEncoding(true, false, true);

    internal TextCodec Codec { get; init; }
    internal int BomLength { get; init; }

    internal static (Encoding Decoder, string Label) Format(TextCodec codec) => codec switch
    {
        TextCodec.Utf8 => (Utf8Strict, "UTF-8"),
        TextCodec.Gbk => (Gbk, "GBK"),
        TextCodec.Utf16LE => (LittleEndian, "UTF-16 LE"),
        TextCodec.Utf16BE => (BigEndian, "UTF-16 BE"),
        _ => throw new ArgumentOutOfRangeException(nameof(codec))
    };

    public static DecodedText Decode(ReadOnlySpan<byte> bytes, TextCodec codec, string side, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (bytes is [0xFF, 0xFE, 0, 0, ..] or [0, 0, 0xFE, 0xFF, ..])
            throw new InvalidDataException($"{side}侧为 UTF-32 文件，暂不支持该编码。");
        int bom = 0;
        if (bytes is [0xEF, 0xBB, 0xBF, ..]) { codec = TextCodec.Utf8; bom = 3; }
        else if (bytes is [0xFF, 0xFE, ..]) { codec = TextCodec.Utf16LE; bom = 2; }
        else if (bytes is [0xFE, 0xFF, ..]) { codec = TextCodec.Utf16BE; bom = 2; }
        else if (codec == TextCodec.Auto) codec = Utf8.IsValid(bytes) ? TextCodec.Utf8 : TextCodec.Gbk;
        var (decoder, label) = Format(codec);
        string text;
        try { text = decoder.GetString(bytes[bom..]); }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException($"{side}侧无法按 {label} 解码。请检查编码或确认文件是否为二进制。", ex);
        }
        // Inspect decoded characters: zero bytes are normal in UTF-16.
        for (int i = 0; i < text.Length; i++)
        {
            if ((i & 65535) == 0) token.ThrowIfCancellationRequested();
            if (text[i] is < '\t' or (>= '\u000E' and < ' '))
                throw new InvalidDataException($"{side}侧含非文本控制字符，可能是二进制文件或未标记的 UTF-16 文本。");
        }
        return new(text, bom == 0 ? label : label + " BOM") { Codec = codec, BomLength = bom };
    }
}
