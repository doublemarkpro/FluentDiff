// Based on FirmwareCompareAcceptance and ProfessionalAcceptance from FluentGit 2432653.
using FluentDiff.Engineering;

namespace FluentDiff.Tests;

public static class FirmwareTests
{
    private static void Check(bool ok, string scenario)
    {
        if (!ok) throw new InvalidOperationException("Firmware comparison failed: " + scenario);
    }

    private static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }

    public static async Task RunAsync()
    {
        var temp = Directory.CreateTempSubdirectory("FluentDiff-Firmware-");
        try
        {
            await RawAsync();
            await FirmwareCompareAsync(temp.FullName);
        }
        finally { temp.Delete(recursive: true); }
    }

    private static async Task RawAsync()
    {
        var right = Enumerable.Range(0, 33).Select(i => (byte)(i == 2 ? 255 : 0)).ToArray();
        var hex = await BinaryDifference.CompareAsync(new byte[32], right);
        right[2] = 0;
        Check(hex.ChangedBytes == 2 && hex.FirstChange == 2 && hex.LastChange == 32 && hex.Move(0, true) == 2 &&
            hex.Move(2, false) == 0 && hex.Hex(0, true).StartsWith("00 00 FF") && hex.Mask(2).StartsWith("^^"),
            "raw comparison identifies changed and appended bytes and skips unchanged rows");
        Check(hex is { RawEqual: false, RangeCount: 2, Rows: 3 } && hex.RangeAt(0) == new FirmwareRange(2, 1) &&
            hex.RangeAt(1) == new FirmwareRange(32, 1) && hex.ByteAt(2, true) == 255 && hex.ByteAt(32) == null &&
            !hex.Differs(1) && hex.Differs(2) && hex.FindRange(3) == 1 && hex.FindRange(33) == 2,
            "raw offsets, bounds, immutable snapshot and interval navigation");
        var changed = new ByteRows(hex, 16, true);
        Check(changed.Count == 2 && changed.AddressAt(0) == 0 && changed.AddressAt(1) == 32 &&
            changed.FindRow(15) == 0 && changed.FindRow(16) == 1 && changed.FindRow(48) == 2, "aligned changed rows");
        var empty = await BinaryDifference.CompareAsync([], []);
        Check(empty is { RawEqual: true, RangeCount: 0, Rows: 0, FirstAddress: 0, LastAddress: 0 } &&
            new ByteRows(empty, 16, false).FindRow(0) == 0, "empty inputs");
        await ExpectAsync<ArgumentOutOfRangeException>(() => Task.FromResult(empty.RangeAt(0)));
        await ExpectAsync<ArgumentOutOfRangeException>(() => Task.FromResult(changed.AddressAt(changed.Count)));
        await ExpectAsync<ArgumentOutOfRangeException>(() => Task.FromResult(new ByteRows(hex, 0, true)));
        await ExpectAsync<OperationCanceledException>(() => Task.FromResult(new ByteRows(hex, 8, false, new(true))));
        await ExpectAsync<OperationCanceledException>(() => BinaryDifference.CompareAsync([], [], new(true)));

        var run = await BinaryDifference.CompareAsync([], new byte[20000]);
        Check(run is { RangeCount: 1, ChangedBytes: 20000 } && run.RangeAt(0) == new FirmwareRange(0, 20000) &&
            run.Move(10, true) == 11 && run.Move(13, false) == 12 && run.FindRange(19999) == 0,
            "long change spans rows and variable-width integer boundaries");
        foreach (var only in new[] { false, true })
        {
            var rows = new ByteRows(run, 8, only);
            Check(rows.Count == 2500 && rows.AddressAt(2499) == 19992 && rows.FindRow(512) == 64 &&
                rows.FindRow(20000) == 2500, "dense page boundaries");
        }
    }

    private static async Task FirmwareCompareAsync(string scratch)
    {
        string folder = Directory.CreateDirectory(Path.Combine(scratch, "firmware comparison")).FullName;
        string left = Path.Combine(folder, "before.HEX"), right = Path.Combine(folder, "after.bin");
        static string Line(ushort address, byte type, params byte[] data)
        {
            byte[] row = [(byte)data.Length, (byte)(address >> 8), (byte)address, type, .. data];
            return ":" + Convert.ToHexString(row) + unchecked((byte)-row.Sum(b => (int)b)).ToString("X2");
        }

        const string end = ":00000001FF";
        string high = Line(0, 4, 0x08, 0);
        File.WriteAllText(left, "\uFEFF" + string.Join("\r\n", high,
            Line(0x22, 0, 0xFF, 3), Line(0x20, 0, 1, 2), Line(0, 5, 8, 0, 0, 0x20), end));
        File.WriteAllBytes(right, [1, 2, 255, 3]);
        const uint origin = 0x08000020;
        var result = await FirmwareComparison.ReadAsync(new(left), new(right, Offset: origin));
        Check(result.RangeCount == 0 && result.Left.Format == FirmwareFormat.IntelHex && result.Left.Length == 4 &&
            result.Left.FirstAddress == origin && result.Left.EntryPoint == origin && result.Left.ByteAt(origin + 2) == 255,
            "Intel HEX linear address and unordered records match BIN at selected base");
        string packed = Path.Combine(folder, "同一映像.ihx");
        File.WriteAllText(packed, string.Join("\n", high, Line(0x20, 0, 1, 2, 0xFF, 3), Line(0, 5, 8, 0, 0, 0x20), end));
        var equivalent = await FirmwareComparison.ReadAsync(new(left), new(packed));
        Check(!equivalent.RawEqual && equivalent.ChangedBytes == 0 && equivalent.RangeCount == 0 &&
            equivalent.Right.EntryPoint == origin && new ByteRows(equivalent, 8, true).Count == 0 &&
            new ByteRows(equivalent, 16, false).AddressAt(0) == origin,
            "different line endings, BOM, record order and grouping preserve the same image");
        Check(!(await BinaryDifference.ReadAsync(left, packed)).RawEqual, "raw mode compares physical HEX records");
        var sameBytes = await FirmwareComparison.ReadAsync(new(packed), new(packed, Offset: 4));
        Check(sameBytes.RawEqual && sameBytes.ChangedBytes == 8 && sameBytes.RangeAt(0) == new FirmwareRange(origin, 8) &&
            sameBytes.Right.EntryPoint == origin + 4, "identical records relocated into distinct address ranges");
        var raw = await FirmwareComparison.ReadAsync(new(left, FirmwareFormat.Binary), new(right));
        Check(raw.ChangedBytes > 0 && raw.Left.Length == new FileInfo(left).Length, "override Intel HEX to raw byte mode");
        File.WriteAllLines(left, [Line(0, 2, 0x10, 0x00), Line(0x20, 0, 1, 2), Line(0x22, 0, 0xFF, 3),
            Line(0, 3, 0x10, 0, 0, 0x20), end]);
        var segmented = await FirmwareComparison.ReadAsync(new(left, Offset: 0x10), new(right, Offset: 0x10030));
        Check(segmented.ChangedBytes == 0 && segmented.Left.EntryPoint == 0x10030, "Intel HEX segment and start records with relocation");

        File.WriteAllLines(left, [Line(0, 0, 0), Line(0, 4, 0xFF, 0xFF), Line(0xFFFF, 0, 0xFF), end]);
        File.WriteAllBytes(right, []);
        var sparse = await FirmwareComparison.ReadAsync(new(left), new(right));
        Check(sparse.RangeCount == 2 && sparse.ChangedBytes == 2 && sparse.RangeAt(1).Last == uint.MaxValue &&
            sparse.Left.ByteAt(1) == null && sparse.Left.ByteAt(uint.MaxValue) == 0xFF && sparse.FindRange(0x80000000) == 1 &&
            sparse.FindRange(uint.MaxValue) == 1 && sparse.ByteAt(uint.MaxValue, true) == null,
            "sparse 4 GiB address span keeps holes distinct from zero and FF");
        foreach (var only in new[] { false, true })
        {
            var rows = new ByteRows(sparse, 16, only);
            Check(rows.Count == 2 && rows.AddressAt(0) == 0 && rows.AddressAt(1) == 0xFFFF_FFF0 &&
                rows.FindRow(0x8000_0000) == 1 && rows.FindRow(uint.MaxValue) == 1, "skip 4 GiB hole");
            var bytes = new ByteRows(sparse, 1, only);
            Check(bytes.Count == 2 && bytes.AddressAt(1) == uint.MaxValue, "last aligned byte does not wrap");
        }
        await ExpectAsync<InvalidDataException>(() => FirmwareComparison.ReadAsync(new(left, Offset: 1), new(right)));
        File.WriteAllLines(left, [Line(0, 0, 1), Line(2, 0, 2), end]);
        File.WriteAllBytes(right, [1, 255, 2]);
        var hole = await FirmwareComparison.ReadAsync(new(left), new(right));
        Check(hole.ChangedBytes == 1 && hole.ByteAt(1) == null && hole.ByteAt(1, true) == 255 &&
            hole.RangeAt(0) == new FirmwareRange(1, 1), "an address hole is distinct from programmed FF");
        var invalid = new[]
        {
            "", ":00000001FE", ":0200010000FF", ":01xx", Line(0, 0, 1), end + "\n" + end,
            Line(0, 0, 1, 2) + "\n" + Line(1, 0, 3) + "\n" + end,
            Line(1, 0, 0xFF) + "\n" + Line(0, 0, 1, 0xFF) + "\n" + end,
            Line(0, 5, 1, 2, 3, 4) + "\n" + Line(0, 3, 1, 2, 3, 4) + "\n" + end,
            Line(0, 6, 0x12, 0x34) + "\n" + end, Line(1, 4, 1, 0) + "\n" + end,
            Line(0, 4, 255, 255) + "\n" + Line(65535, 0, 1, 2) + "\n" + end
        };
        foreach (var text in invalid)
        {
            File.WriteAllText(left, text);
            await ExpectAsync<InvalidDataException>(() => FirmwareComparison.ReadAsync(new(left), new(right)));
        }
        Check(FirmwareInput.ParseAddress("0x08000020") == origin, "malformed, overlapping, overflowing, bad checksum and missing EOF images rejected");
        await ExpectAsync<InvalidDataException>(() => Task.Run(() => FirmwareInput.ParseAddress("0x100000000")));
        await ExpectAsync<InvalidDataException>(() => Task.Run(() => FirmwareInput.ParseAddress("-1")));
        var binary = new FirmwareInput(left, FirmwareFormat.Binary, 0x2000);
        File.WriteAllBytes(left, [1, 2, 3, 4, 5, 6]);
        File.WriteAllBytes(right, [5, 4, 5, 6, 9]);
        var shifted = await FirmwareComparison.ReadAsync(binary, new(right, Offset: 0x2002));
        Check(shifted.ChangedBytes == 4 && shifted.RangeAt(0) == new FirmwareRange(0x2000, 3) &&
            shifted.RangeAt(1) == new FirmwareRange(0x2006, 1) && shifted.FindRange(0x2007) == 2,
            "unequal BIN offsets coalesce missing and modified bytes, retain trailing difference");
        await ExpectAsync<InvalidDataException>(() => FirmwareComparison.ReadAsync(binary with { Offset = uint.MaxValue }, new(right)));
        const int length = 1024 * 1024;
        var alternating = new byte[length];
        for (int i = 0; i < length; i += 2) alternating[i] = 1;
        File.WriteAllBytes(left, alternating);
        File.WriteAllBytes(right, new byte[length]);
        var many = await FirmwareComparison.ReadAsync(binary, new(right, Offset: 0x2000));
        Check(many.RangeCount == length / 2 && many.RangeAt(256).Start == 0x2200 &&
            many.RangeAt(many.RangeCount - 1).Last == 0x2000 + length - 2 && many.FindRange(0x21FF) == 256,
            "random access across half a million difference intervals");
        var allRows = new ByteRows(many, 16, true);
        Check(allRows.Count == length / 16 && allRows.AddressAt(64) == 0x2400 && allRows.FindRow(0x23FF) == 63,
            "many differences in one row count once");
        Check(many.FindRange(0x20FF) == 128 && many.FindRange(0x2100) == 128 &&
            many.FindRange(0x2101) == 129 && many.FindRange(0x1FFF) == 0, "indexed group boundaries");
        var byteRows = new ByteRows(many, 1, true);
        Check(byteRows.Count == length / 2 && byteRows.AddressAt(127) == 0x20FE &&
            byteRows.FindRow(0x20FF) == 128, "half a million non-contiguous rows");
        var random = new Random(27);
        byte?[] BuildSparse(string path)
        {
            byte?[] bytes = new byte?[4096];
            var lines = new List<string>();
            for (int i = 0; i < bytes.Length;)
            {
                int count = Math.Min(random.Next(1, 25), bytes.Length - i);
                byte[] values = new byte[count];
                for (int j = 0; j < values.Length; j++) bytes[i + j] = values[j] = (byte)random.Next(4);
                lines.Add(Line((ushort)i, 0, values));
                i += count + random.Next(5);
            }
            random.Shuffle(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(lines));
            File.WriteAllLines(path, lines.Append(end));
            return bytes;
        }
        var a = BuildSparse(left);
        var b = BuildSparse(right);
        var mixed = await FirmwareComparison.ReadAsync(new(left), new(right, FirmwareFormat.IntelHex));
        var differences = Enumerable.Range(0, a.Length).Where(i => a[i] != b[i]);
        var addresses = Enumerable.Range(0, mixed.RangeCount).Select(mixed.RangeAt)
            .SelectMany(r => Enumerable.Range((int)r.Start, r.Length));
        Check(differences.SequenceEqual(addresses), "unordered sparse HEX ranges agree with independent per-byte comparison");
        Check(mixed.EnumerateRanges().SequenceEqual(Enumerable.Range(0, mixed.RangeCount).Select(mixed.RangeAt)),
            "bulk range iteration matches random access");
        foreach (var width in new[] { 1, 8, 16, 23, 256 })
        foreach (var only in new[] { false, true })
        {
            var rows = new ByteRows(mixed, width, only);
            var expected = Enumerable.Range(0, a.Length)
                .Where(i => only ? a[i] != b[i] : a[i] != null || b[i] != null)
                .Select(i => (uint)(i / width * width)).Distinct().ToArray();
            Check(expected.SequenceEqual(Enumerable.Range(0, rows.Count).Select(rows.AddressAt)),
                $"sparse row union at width {width}");
            int cursor = 0;
            for (int i = 0; i <= a.Length + width; i++)
            {
                while (cursor < expected.Length && expected[cursor] + width <= i) cursor++;
                Check(rows.FindRow((uint)i) == cursor, "seek into row, gap or trailing space");
            }
        }
        using (var stream = File.OpenWrite(left)) stream.SetLength(BinaryDifference.MaxBytes + 1);
        await ExpectAsync<InvalidDataException>(() => FirmwareComparison.ReadAsync(binary, new(right)));
        await ExpectAsync<IOException>(() => BinaryDifference.ReadAsync(left, right));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await ExpectAsync<OperationCanceledException>(() => FirmwareComparison.ReadAsync(binary, new(right), cts.Token));
    }
}
