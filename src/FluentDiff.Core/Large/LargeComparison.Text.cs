using System.Buffers.Binary;
using System.Text;

namespace FluentDiff.Core;

public sealed partial class LargeComparison
{
    // This is a local text excerpt, not line alignment. The offset is the same
    // byte address as the hex page. Include whole characters crossing an edge.
    public LargeTextPage ReadText(long offset, int count = 4096, TextCodec codec = TextCodec.Auto,
        CancellationToken token = default) => ReadChecked(offset, count, token, (left, right) =>
        {
            if (!Enum.IsDefined(codec)) throw new ArgumentOutOfRangeException(nameof(codec));
            var a = Excerpt(left, offset, count, codec, "左", token);
            var b = Excerpt(right, offset, count, codec, "右", token);
            return new LargeTextPage(offset, a.Text, b.Text, a.Encoding, b.Encoding)
            {
                LeftOrigin = a.Origin, RightOrigin = b.Origin
            };
        });

    private static (string Text, string Encoding, (long, TextCodec) Origin) Excerpt(FileStream file, long offset, int count, TextCodec codec,
        string side, CancellationToken token)
    {
        if (count == 0 || offset >= file.Length) return ("", "—", default);
        // Same BOM precedence as DecodedText / FluentGit SourceEncodingTools.
        var header = Slice(file, 0, 4, token);
        int bom = 0;
        if (header is [0xff, 0xfe, 0, 0] or [0, 0, 0xfe, 0xff])
            throw new InvalidDataException($"{side}侧为 UTF-32 文件，请使用十六进制查看。");
        if (header is [0xef, 0xbb, 0xbf, ..]) { codec = TextCodec.Utf8; bom = 3; }
        else if (header is [0xff, 0xfe, ..]) { codec = TextCodec.Utf16LE; bom = 2; }
        else if (header is [0xfe, 0xff, ..]) { codec = TextCodec.Utf16BE; bom = 2; }

        long start = Math.Max(bom, offset);
        long end = offset + Math.Min((long)count, file.Length - offset);
        if (end <= start) return ("", DecodedText.Format(codec).Label, default);
        // Never scan back to the start of a multi-GiB line. GBK may require
        // looking back to find an unambiguous character boundary.
        long origin = Math.Max(bom, start - (codec is TextCodec.Auto or TextCodec.Gbk ? 4096 : 4));
        var data = Slice(file, origin, (int)(end - origin) + 4, token);
        int first = (int)(start - origin);
        int last = (int)(end - origin);
        if (codec == TextCodec.Auto)
        {
            try { return Decode(TextCodec.Utf8); }
            catch (DecoderFallbackException) { codec = TextCodec.Gbk; }
        }
        try { return Decode(codec); }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException($"{side}侧当前片段无法按 {DecodedText.Format(codec).Label} 解码，请使用十六进制查看。", ex);
        }

        (string Text, string Encoding, (long, TextCodec) Origin) Decode(TextCodec format)
        {
            int lo = first, hi = last;
            if (format == TextCodec.Utf8)
            {
                while (lo > 0 && first - lo < 3 && (data[lo] & 0xc0) == 0x80) lo--;
                while (hi < data.Length && hi - last < 3 && (data[hi] & 0xc0) == 0x80) hi++;
            }
            else if (format == TextCodec.Gbk)
            {
                int p = first;
                while (p != 0 && data[p - 1] is >= 0x81 and <= 0xfe) p--;
                if (p == 0 && origin > bom)
                    throw new InvalidDataException($"{side}侧无法确定 GBK 字符边界，请使用十六进制查看。");
                if (((first - p) & 1) != 0) lo--;
                for (p = lo; p < last; p++)
                {
                    if (data[p] is not (>= 0x81 and <= 0xfe)) continue;
                    if (++p == last && p < data.Length) hi++;
                }
            }
            else
            {
                if ((start & 1) != 0) lo--;
                if ((end & 1) != 0 && hi < data.Length) hi++;
                if (lo >= 2 && lo + 2 <= data.Length && char.IsLowSurrogate(Character(lo))) lo -= 2;
                if (hi >= 2 && hi + 2 <= data.Length && char.IsHighSurrogate(Character(hi - 2))) hi += 2;
                char Character(int i) => (char)(format == TextCodec.Utf16LE
                    ? BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(i))
                    : BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(i)));
            }
            token.ThrowIfCancellationRequested();
            var (decoder, label) = DecodedText.Format(format);
            string text = decoder.GetString(data, lo, hi - lo);
            foreach (char c in text)
                if (c is < '\t' or (>= '\u000e' and < ' '))
                    throw new InvalidDataException($"{side}侧当前片段含非文本控制字符，请使用十六进制查看。");
            return (text, label, (origin + lo, format));
        }
    }
}
