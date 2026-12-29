using System.Text;
using FluentDiff.Core;

namespace FluentDiff.Tests;

public static class LargeStreamTests
{
    private static void Check(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException("LargeComparison: " + reason);
    }

    private static void Reject<T>(Action operation) where T : Exception
    {
        try { operation(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }

    private sealed class Observer(Action<double> receive) : IProgress<double>
    {
        public void Report(double value) => receive(value);
    }

    public static Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("FluentDiff-stream-");
        try
        {
            string a = Path.Join(root.FullName, "旧 日志.bin");
            string b = Path.Join(root.FullName, "新 日志.bin");
            LargeComparison Pair(byte[] x, byte[] y)
            {
                File.WriteAllBytes(a, x);
                File.WriteAllBytes(b, y);
                return LargeComparison.Compare(a, b);
            }

            var empty = Pair([], []);
            Check(empty is { DifferentBytes: 0, RangeCount: 0, Ranges.Count: 0 }, "empty");
            Check(empty.ReadPage(0, 20) is { Left.Length: 0, Right.Length: 0 }, "empty page");
            var one = Pair([], [1, 2, 3]);
            Check(one.DifferentBytes == 3 && one.Ranges.SequenceEqual([new LargeRange(0, 3)]), "only longer side");
            Check(one.ReadPage(1, 4) is { Offset: 1, Left.Length: 0, Right: [2, 3] }, "missing side has no padding");
            Check(one.ReadPage(3, 4) is { Left.Length: 0, Right.Length: 0 }, "EOF");
            Reject<ArgumentOutOfRangeException>(() => one.ReadPage(-1, 1));
            Reject<ArgumentOutOfRangeException>(() => one.ReadPage(long.MaxValue, 1));
            Reject<ArgumentOutOfRangeException>(() => one.ReadPage(0, LargeComparison.MaxPageBytes + 1));
            Reject<ArgumentOutOfRangeException>(() => one.ReadPage(0, -1));

            const int block = 256 * 1024;
            var x = new byte[block * 4 + 19];
            var y = new byte[x.Length + 23];
            Array.Fill(y, (byte)1, 31, 2);
            Array.Fill(y, (byte)1, block - 1, block + 1);
            Array.Fill(y, (byte)1, x.Length - 5, 5);
            var scan = Pair(x, y);
            Check(scan.LeftSize == x.Length && scan.RightSize == y.Length && scan.DifferentBytes == block + 31 &&
                  scan.RangeCount == 3 && scan.Ranges.SequenceEqual([new(31, 2), new(block - 1, block + 1),
                      new(x.Length - 5, 28)]), "vector/block boundaries, equal block and size tail");
            Check(scan.ReadPage(block - 2, 4) is { Left: [0, 0, 0, 0], Right: [0, 1, 1, 1] }, "page spanning block");
            Check(scan.ReadPage(x.Length - 3, 16) is { Left.Length: 3, Right.Length: 16 }, "uneven final page");
            Check(LargeComparison.Compare(b, a).Ranges.SequenceEqual(scan.Ranges), "swap");
            Check(LargeComparison.Compare(a, a).RangeCount == 0, "identical");
            var limited = LargeComparison.Compare(a, b, maxRanges: 1);
            Check(limited.DifferentBytes == scan.DifferentBytes && limited.RangeCount == scan.RangeCount &&
                  limited.Ranges is [{ Offset: 31, Length: 2 }], "partial index preserves counts");
            Reject<ArgumentOutOfRangeException>(() => LargeComparison.Compare(a, b, maxRanges: -1));
            Reject<ArgumentOutOfRangeException>(() => LargeComparison.Compare(a, b, maxRanges: LargeComparison.MaxRanges + 1));
            var progress = new List<double>();
            LargeComparison.Compare(a, b, new Observer(progress.Add));
            Check(progress.Count > 2 && progress[0] == 0 && progress[^1] == 1 &&
                  progress.SequenceEqual(progress.Order()), "monotonic progress");
            using var cts = new CancellationTokenSource();
            Reject<OperationCanceledException>(() => LargeComparison.Compare(a, b,
                new Observer(v => { if (v > 0 && v < 1) cts.Cancel(); }), cts.Token));
            Reject<OperationCanceledException>(() => scan.ReadPage(0, 1, cts.Token));
            Reject<OperationCanceledException>(() => scan.ReadText(0, token: cts.Token));

            // A replacement can have the same length and modification time.
            string replacement = Path.Join(root.FullName, "new.bin");
            File.WriteAllBytes(replacement, x);
            File.SetLastWriteTimeUtc(replacement, File.GetLastWriteTimeUtc(a));
            File.Move(replacement, a, true);
            if (OperatingSystem.IsWindows()) Reject<IOException>(() => scan.ReadPage(0, 10));
            File.AppendAllText(b, "extra");
            Reject<IOException>(() => scan.ReadText(0));

            for (int i = 0; i < y.Length; ++i) y[i] = (byte)(i & 1);
            scan = Pair(x, y);
            Check(scan.RangeCount == x.Length / 2 + 1 && scan.DifferentBytes == x.Length / 2 + 23 &&
                  scan.Ranges.Count == LargeComparison.MaxRanges &&
                  scan.Ranges[^1] == new LargeRange(2 * LargeComparison.MaxRanges - 1, 1), "bounded alternating index");
            var summary = LargeComparison.Compare(a, b, maxRanges: 0);
            Check(summary.RangeCount == scan.RangeCount && summary.DifferentBytes == scan.DifferentBytes &&
                  summary.Ranges.Count == 0, "batch summary skips the alternating index");

            // Check every possible final short vector against a scalar oracle.
            var random = new Random(872);
            for (int n = 0; n < 32; n++)
            {
                var bytes = new byte[4096 + n];
                random.NextBytes(bytes);
                var expected = new List<LargeRange>();
                int changed = 0;
                for (int i = 0; i < bytes.Length; ++i)
                {
                    bytes[i] &= 1;
                    if (bytes[i] == 0) continue;
                    changed++;
                    if (i == 0 || bytes[i - 1] == 0) expected.Add(new(i, 1));
                    else expected[^1] = expected[^1] with { Length = expected[^1].Length + 1 };
                }
                var result = Pair(new byte[bytes.Length], bytes);
                Check(result.DifferentBytes == changed && result.RangeCount == expected.Count &&
                    result.Ranges.SequenceEqual(expected), $"scalar oracle {n}");
            }

            var utf8 = Encoding.UTF8.GetBytes("A中😀Z");
            var gbk = CodePagesEncodingProvider.Instance.GetEncoding(936)!.GetBytes("A中文Z");
            var text = Pair(utf8, gbk);
            Check(text.ReadText(2, 1) is { Left: "中", Right: "中", LeftEncoding: "UTF-8", RightEncoding: "GBK" },
                "UTF-8 and GBK split characters");
            Check(text.ReadText(6, 1) is { Left: "😀", Right: "" }, "UTF-8 split supplementary character");
            text = Pair([0xff, 0xfe, .. Encoding.Unicode.GetBytes("A😀")],
                [0xfe, 0xff, .. Encoding.BigEndianUnicode.GetBytes("A😀")]);
            Check(text.ReadText(7, 1) is { Left: "😀", Right: "😀" }, "UTF-16 surrogate edges");
            var excerpt = Pair(Encoding.UTF8.GetBytes("中A\r\n2\n3"), Encoding.UTF8.GetBytes("中B\r\n2\n4")).ReadText(2);
            var aligned = TextComparer.Compare(excerpt.Left, excerpt.Right);
            Check(excerpt.FindRow(aligned, 3) == 0 && excerpt.FindRow(aligned, 8) == 2, "multiple offsets on one page");
            Reject<InvalidDataException>(() => Pair([0, 1], [2, 3]).ReadText(0));
            Reject<InvalidDataException>(() => Pair([0xff, 0x41], []).ReadText(0, 2, TextCodec.Utf8));
            Reject<IOException>(() => LargeComparison.Compare(root.FullName, b));
        }
        finally { root.Delete(true); }
        return Task.CompletedTask;
    }
}
