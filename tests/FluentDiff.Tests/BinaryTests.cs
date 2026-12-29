using FluentDiff.Core;

namespace FluentDiff.Tests;

public static class BinaryTests
{
    private static void Check(bool ok, string scenario)
    {
        if (!ok) throw new InvalidOperationException("Binary preview failed: " + scenario);
    }

    public static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("FluentDiff-binary-");
        try
        {
            string left = Path.Combine(root.FullName, "旧 固件.bin");
            string right = Path.Combine(root.FullName, "新 固件.bin");
            File.WriteAllBytes(left, []);
            File.WriteAllBytes(right, []);
            var empty = await BinaryPreview.ReadAsync(left, right);
            Check(empty.BytesEqual == true && empty.Rows.Count == 0 && empty.Hunks.Count == 0, "empty files");
            var missing = await BinaryPreview.ReadAsync(null, right);
            Check(missing.BytesEqual == false && missing.Rows.Count == 0, "empty file versus missing file");

            var x = new byte[54];
            var y = new byte[52];
            x[16] = 0xAF;
            x[48] = 2;
            File.WriteAllBytes(left, x);
            File.WriteAllBytes(right, y);
            var diff = await BinaryPreview.ReadAsync(left, right);
            Check(diff.BytesEqual == false && diff.Rows.Count == 4 && diff.Hunks.SequenceEqual([1, 3]),
                "two distinct change blocks");
            Check(diff.Rows[1] is { LeftNumber: 2, RightNumber: 2, LeftOffset: 16, RightOffset: 16,
                Kind: TextChange.Modified } && diff.Rows[1].Left.StartsWith("00000010  AF "), "offset and row number");
            Check(diff.Rows[3] is { Left: "00000030  02 00 00 00 00 00", Right: "00000030  00 00 00 00",
                LeftEnding: "", RightEnding: "" }, "partial final line");

            var oneSide = await BinaryPreview.ReadAsync(left, "");
            Check(oneSide.Hunks.SequenceEqual([0]) && oneSide.BytesEqual == false &&
                oneSide.Rows.All(r => r is { RightNumber: 0, RightOffset: -1, Right: "", Kind: TextChange.Removed }),
                "only left side");
            oneSide = await BinaryPreview.ReadAsync(null, right);
            Check(oneSide.Hunks.SequenceEqual([0]) && oneSide.BytesEqual == false &&
                oneSide.Rows.All(r => r is { LeftNumber: 0, LeftOffset: -1, Left: "", Kind: TextChange.Added }),
                "only right side");

            // A change at offset 4096 is just beyond the preview. Both files
            // have the same length and modification time to rule out shortcuts.
            var bytes = new byte[4097];
            File.WriteAllBytes(left, bytes);
            File.WriteAllBytes(right, bytes);
            var equal = await BinaryPreview.ReadAsync(left, right);
            Check(equal.BytesEqual == true && equal.Rows.Count == 256 && equal.Hunks.Count == 0 &&
                equal.Rows[^1].Left.StartsWith("00000FF0  "), "bounded preview of identical files");
            bytes[4096] = 1;
            File.WriteAllBytes(right, bytes);
            File.SetLastWriteTimeUtc(right, File.GetLastWriteTimeUtc(left));
            var tail = await BinaryPreview.ReadAsync(left, right);
            Check(tail.BytesEqual == false && tail.Hunks.Count == 0 && tail.Status.Contains("范围外"),
                "different bytes beyond preview");
            bytes[4095] = 2;
            File.WriteAllBytes(right, bytes);
            var edge = await BinaryPreview.ReadAsync(left, right);
            Check(edge.BytesEqual == false && edge.Hunks.SequenceEqual([255]) && edge.Rows[^1].Right.EndsWith(" 02"),
                "last visible byte");
            Check(bytes.SequenceEqual(File.ReadAllBytes(right)) && File.ReadAllBytes(left).All(b => b == 0),
                "source files unchanged");

            var unreadable = await BinaryPreview.ReadAsync(Path.Combine(root.FullName, "absent.bin"), right);
            Check(unreadable.BytesEqual is null && unreadable.Rows.Count == 0 && unreadable.Status.Length > 0,
                "missing path reported as read failure");
            try { await BinaryPreview.ReadAsync(left, right, new CancellationToken(true)); }
            catch (OperationCanceledException) { return; }
            throw new InvalidOperationException("Binary preview did not honor cancellation");
        }
        finally { root.Delete(recursive: true); }
    }
}
