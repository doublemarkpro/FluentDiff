using FluentDiff.Core;

namespace FluentDiff.Tests;

public static class PixelTests
{
    private static void Check(bool ok, string scenario)
    {
        if (!ok) throw new InvalidOperationException("Pixel comparison failed: " + scenario);
    }

    private static void Expect<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }

    public static async Task RunAsync()
    {
        Colors();
        Dimensions();
        Blend();
        Regions();
        Randomized();
        Viewport();
        Validation();
        await ReportAsync();
    }

    private static PixelFrame Empty(int width, int height) => new(width, height, new byte[width * height * 4]);
    private static ReadOnlySpan<byte> Pixel(PixelFrame frame, int x, int y) =>
        frame.Bgra.AsSpan(4 * (frame.Width * y + x), 4);

    private static void Colors()
    {
        PixelFrame a = new(4, 1, [0, 127, 255, 0, 10, 22, 15, 255, 1, 3, 4, 20, 0, 0, 0, 255]);
        PixelFrame b = new(4, 1, [255, 0, 0, 0, 12, 32, 10, 255, 1, 3, 4, 31, 0, 0, 0, 255]);
        var strict = PixelComparison.Compare(a, b);
        Check(strict is { ChangedPixels: 2, MaxDifference: 11, SizeDifferencePixels: 0, TotalPixels: 4 },
            "ignore doubly transparent RGB, include alpha-only changes");
        var soft = PixelComparison.Compare(a, b, 10);
        Check(soft.Regions is [{ X: 2, Y: 0, Width: 1, Height: 1, ChangedPixels: 1 }], "strictly greater than threshold");
        Check(PixelComparison.Compare(a, b, 11) is { ChangedPixels: 0, Regions.Count: 0, MaxDifference: 11 },
            "report maximum even below threshold");
        var diff = soft.MakeDifference();
        Check(Pixel(diff, 2, 0).SequenceEqual((ReadOnlySpan<byte>)[56, 96, 255, 255]), "alpha change is orange");
        Check(Pixel(diff, 0, 0).SequenceEqual(Pixel(diff, 3, 0)), "hidden RGB never leaks to luminance");
        Check(Pixel(diff, 1, 0)[0] < 100 && Pixel(diff, 1, 0)[0] > Pixel(diff, 1, 0)[2], "dim blue context");
        Check(diff.Bgra.SequenceEqual(PixelComparison.Compare(b, a, 10).MakeDifference().Bgra), "symmetric map");
    }

    private static void Dimensions()
    {
        PixelFrame horizontal = new(3, 1, [1, 2, 3, 255, 4, 5, 6, 255, 0, 0, 0, 0]);
        PixelFrame vertical = new(1, 3, [1, 2, 3, 255, 7, 8, 9, 255, 0, 0, 0, 0]);
        var comparison = PixelComparison.Compare(horizontal, vertical, 255);
        Check(comparison is { Width: 3, Height: 3, TotalPixels: 5, ChangedPixels: 4, SizeDifferencePixels: 4, MaxDifference: 255 },
            "canvas union, not rectangular area, including single-sided transparent pixels");
        var map = comparison.MakeDifference();
        Check(Pixel(map, 2, 0).SequenceEqual((ReadOnlySpan<byte>)[239, 202, 54, 255]) &&
            Pixel(map, 0, 2).SequenceEqual(Pixel(map, 2, 0)) && Pixel(map, 1, 1)[3] == 0,
            "one-sided cyan and missing on both sides transparent");
        var blend = comparison.Blend(50);
        Check(Pixel(blend, 1, 0).SequenceEqual((ReadOnlySpan<byte>)[4, 5, 6, 128]) &&
            Pixel(blend, 0, 1).SequenceEqual((ReadOnlySpan<byte>)[7, 8, 9, 128]) && Pixel(blend, 1, 1)[3] == 0,
            "fade single-sided pixels from the top left");
        Check(Pixel(comparison.Blend(0), 1, 0)[3] == 255 && Pixel(comparison.Blend(100), 1, 0)[3] == 0,
            "pad endpoints to canvas");
    }

    private static void Blend()
    {
        PixelFrame left = new(3, 1, [0, 0, 255, 0, 0, 0, 255, 255, 0, 0, 255, 85]);
        PixelFrame right = new(3, 1, [255, 0, 0, 255, 255, 0, 0, 255, 255, 0, 0, 170]);
        var original = left.Bgra.ToArray();
        var comparison = PixelComparison.Compare(left, right);
        var mix = comparison.Blend(50);
        Check(Pixel(mix, 0, 0).SequenceEqual((ReadOnlySpan<byte>)[255, 0, 0, 128]), "no hidden red halo");
        Check(Pixel(mix, 1, 0).SequenceEqual((ReadOnlySpan<byte>)[128, 0, 128, 255]), "opaque midpoint");
        Check(Pixel(mix, 2, 0).SequenceEqual((ReadOnlySpan<byte>)[170, 0, 85, 128]), "premultiplied interpolation");
        Check(comparison.Blend(25).Bgra.SequenceEqual(PixelComparison.Compare(right, left).Blend(75).Bgra), "swap symmetry");
        var endpoint = comparison.Blend(0);
        Check(endpoint.Bgra.SequenceEqual(original) && comparison.Blend(100).Bgra.SequenceEqual(right.Bgra), "exact endpoints");
        endpoint.Bgra[0] = 123;
        Check(left.Bgra.SequenceEqual(original), "render outputs never alias sources");
    }

    private static void Regions()
    {
        var left = Empty(32, 12);
        var right = Empty(32, 12);
        foreach (var (x, y) in new[] { (17, 7), (30, 0), (16, 6), (1, 0), (1, 1) })
            right.Bgra[4 * (right.Width * y + x) + 3] = 255;
        Check(PixelComparison.Compare(left, right).Regions.SequenceEqual([
            new PixelRegion(1, 0, 1, 2, 2), new PixelRegion(30, 0, 1, 1, 1), new PixelRegion(16, 6, 2, 2, 2)]),
            "ordered region bounds and diagonal connectivity");

        var noise = Empty(255, 253);
        int expected = 0;
        for (int y = 0; y < noise.Height; y += 2)
        for (int x = 0; x < noise.Width; x += 2)
        {
            noise.Bgra[(y * noise.Width + x) * 4 + 3] = 255;
            expected++;
        }
        var many = PixelComparison.Compare(Empty(noise.Width, noise.Height), noise);
        Check(many.Regions.Count is > 0 and <= PixelComparison.MaxRegions &&
            many.Regions.Sum(r => r.ChangedPixels) == expected && many.ChangedPixels == expected,
            "coarsen fragmented regions without truncating counts");
        var large = Empty(1920, 1080);
        large.Bgra[3] = 255;
        large.Bgra[^1] = 255;
        var corners = PixelComparison.Compare(Empty(1920, 1080), large);
        Check(corners.Regions is [{ X: 0, Y: 0, Width: 1, Height: 1 }, { X: 1919, Y: 1079, Width: 1, Height: 1 }],
            "full-resolution bounds inside grid cells");
    }

    private static void Randomized()
    {
        var random = new Random(937);
        PixelFrame Sample()
        {
            var frame = Empty(random.Next(1, 41), random.Next(1, 49));
            random.NextBytes(frame.Bgra);
            return frame;
        }
        for (int round = 0; round < 100; round++)
        {
            var a = Sample();
            var b = Sample();
            int threshold = random.Next(256);
            var result = PixelComparison.Compare(a, b, threshold);
            int total = 0, changed = 0, extra = 0, max = 0;
            for (int y = 0; y < result.Height; y++)
            for (int x = 0; x < result.Width; x++)
            {
                bool first = x < a.Width && y < a.Height, second = x < b.Width && y < b.Height;
                if (!first && !second) continue;
                total++;
                if (first != second) { changed++; extra++; max = 255; continue; }
                var l = Pixel(a, x, y);
                var r = Pixel(b, x, y);
                if (l[3] == 0 && r[3] == 0) continue;
                int delta = 0;
                for (int j = 0; j < 4; j++) delta = Math.Max(delta, Math.Abs(l[j] - r[j]));
                max = Math.Max(max, delta);
                if (delta > threshold) changed++;
            }
            Check(total == result.TotalPixels && changed == result.ChangedPixels && max == result.MaxDifference &&
                extra == result.SizeDifferencePixels && result.Regions.Sum(region => region.ChangedPixels) == changed,
                $"per-pixel oracle at round {round}");
        }
    }

    private static void Viewport()
    {
        PixelFrame row = new(3, 1, [5, 6, 7, 255, 0, 0, 255, 0, 0, 0, 255, 128]);
        var native = new PixelViewport(8, 4, 2, 3, 1);
        var tile = native.Draw(row, false, false)!.Value;
        Check(tile is { X: 2, Y: 3, Width: 3, Height: 1 } &&
            tile.Pixels is [5, 6, 7, 255, 237, 237, 237, 255, 118, 118, 246, 255],
            "native source pixels, padding, checker and straight-alpha composition");
        Check(native.Draw(row, true, true)!.Value.Pixels[4] == 54, "hidden color cannot highlight a transparent pixel");
        Check(new PixelViewport(1, 1, -10, 0, 1).Draw(Empty(12, 1), true, false)!.Value.Pixels[0] == 64,
            "checker anchored while panning");

        PixelFrame cells = new(3, 2, [
            1, 0, 0, 255, 2, 0, 0, 255, 3, 0, 0, 255,
            4, 0, 0, 255, 5, 0, 0, 255, 6, 0, 0, 255]);
        var magnified = new PixelViewport(3, 2, -1, -2, 2).Draw(cells, false, false)!.Value;
        Check(magnified is { X: 0, Y: 0, Width: 3, Height: 2 } &&
            magnified.Pixels.Where((_, i) => i % 4 == 0).SequenceEqual(new byte[] { 4, 5, 5, 4, 5, 5 }),
            "magnification with negative origin and viewport crop");
        var last = new PixelViewport(4, 4, -95, -63, 32).Draw(cells, false, false)!.Value;
        Check(last is { Width: 1, Height: 1, Pixels: [6, 0, 0, 255] }, "last magnified pixel remains visible");
        Check(new PixelViewport(3, 2, -3, 0, 1).Draw(cells, false, false) == null &&
            new PixelViewport(3, 2, 0, -2, 1).Draw(cells, false, false) == null &&
            new PixelViewport(3, 2, int.MaxValue, 0, 1).Draw(cells, false, false) == null &&
            new PixelViewport(0, 2, 0, 0, 1).Draw(cells, false, false) == null,
            "empty or completely offscreen viewport");
        var one = new PixelViewport(1, 1, 0, 0, .1);
        Check(one.Draw(cells, false, false)!.Value.Pixels is [4, 0, 0, 255], "box average rounds a half channel up");
        var changed = Empty(10, 10);
        changed.Bgra[^1] = 255;
        var map = PixelComparison.Compare(Empty(10, 10), changed).MakeDifference();
        for (int p = 1; p < 100; p++)
        {
            var reduced = new PixelViewport(10, 10, 0, 0, p / 100d).Draw(map, false, true)!.Value;
            Check(reduced.Pixels.AsSpan()[^4..].SequenceEqual((ReadOnlySpan<byte>)[56, 96, 255, 255]),
                $"single change on last row and column visible at {p}%");
        }
        var size = PixelComparison.Compare(Empty(10, 10), Empty(9, 10)).MakeDifference();
        Check(one.Draw(size, true, true)!.Value.Pixels is [239, 202, 54, 255], "single-side color survives reduction");
        Expect<ArgumentOutOfRangeException>(() => (native with { Zoom = double.NaN }).Draw(row, false, false));
        Expect<OperationCanceledException>(() => native.Draw(row, false, false, new(true)));
    }

    private static void Validation()
    {
        var frame = Empty(1, 1);
        var same = PixelComparison.Compare(frame, frame);
        Check(same is { ChangedPixels: 0, MaxDifference: 0, Regions.Count: 0 }, "identical");
        Expect<InvalidDataException>(() => PixelComparison.Compare(frame, new(0, 0, [])));
        Expect<InvalidDataException>(() => PixelComparison.Compare(frame, new(2, 1, [1])));
        Expect<InvalidDataException>(() => PixelComparison.Compare(new(int.MaxValue, int.MaxValue, []), frame));
        Expect<InvalidDataException>(() => PixelComparison.Compare(Empty(4097, 1), Empty(1, 4097)));
        Expect<ArgumentOutOfRangeException>(() => PixelComparison.Compare(frame, frame, -1));
        Expect<ArgumentOutOfRangeException>(() => PixelComparison.Compare(frame, frame, 256));
        Expect<ArgumentOutOfRangeException>(() => same.Blend(101));
        Expect<OperationCanceledException>(() => PixelComparison.Compare(frame, frame, token: new(true)));
        Expect<OperationCanceledException>(() => same.MakeDifference(new(true)));
        Expect<OperationCanceledException>(() => same.Blend(50, new(true)));
    }

    private static async Task ReportAsync()
    {
        var folder = Directory.CreateTempSubdirectory("FluentDiff-pixels-");
        try
        {
            var result = PixelComparison.Compare(Empty(3, 1), Empty(1, 2));
            var report = result.CreateReport(@"D:\private\a.png", @"\\share\private\b.png", false);
            Check(report.LeftName == "a.png" && report.RightName == "b.png" && report.Tables.Count == 1 &&
                report.Tables[0].Rows.Sum(row => int.Parse(row[^1])) == 3, "report counts without source paths");
            var html = Path.Combine(folder.FullName, "image.html");
            await ReportExporter.ExportAsync(report, html);
            var doc = await File.ReadAllTextAsync(html);
            Check(doc.Contains("75%") && !doc.Contains("private") && !doc.Contains("<img") && !doc.Contains("data:image"),
                "metadata-only report");
            var csv = Path.Combine(folder.FullName, "image.csv");
            await ReportExporter.ExportAsync(report, csv, ReportFormat.Csv);
            Check((await File.ReadAllTextAsync(csv)).Contains("差异区域"), "CSV region table");
        }
        finally { folder.Delete(recursive: true); }
    }
}
