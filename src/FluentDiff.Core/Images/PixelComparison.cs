using System.Runtime.CompilerServices;

namespace FluentDiff.Core;

/// <summary>Tightly packed BGRA8, straight alpha. The supplied array must remain unchanged during use.</summary>
public sealed record PixelFrame(int Width, int Height, byte[] Bgra);

/// <summary>Zero-based bounding rectangle. ChangedPixels counts differences, not the rectangle area.</summary>
public readonly record struct PixelRegion(int X, int Y, int Width, int Height, int ChangedPixels);

public sealed partial class PixelComparison
{
    public const int MaxPixels = 16 * 1024 * 1024;
    public const int MaxRegions = 512;
    public PixelFrame Left { get; }
    public PixelFrame Right { get; }
    public int Width { get; }
    public int Height { get; }
    public int ChangedPixels { get; }
    public int TotalPixels { get; }
    public int SizeDifferencePixels { get; }
    public int MaxDifference { get; }
    public int Tolerance { get; }
    public IReadOnlyList<PixelRegion> Regions { get; }

    public static PixelComparison Compare(PixelFrame left, PixelFrame right, int tolerance = 0,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(tolerance);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(tolerance, 255);
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        if (left.Width <= 0 || left.Height <= 0 || right.Width <= 0 || right.Height <= 0)
            throw new InvalidDataException("图片宽度和高度必须大于零。");
        if ((long)Math.Max(left.Width, right.Width) * Math.Max(left.Height, right.Height) > MaxPixels)
            throw new InvalidDataException("两图左上对齐后的画布超过 16,777,216 像素。");
        if (left.Bgra?.Length != left.Width * left.Height * 4 || right.Bgra?.Length != right.Width * right.Height * 4)
            throw new InvalidDataException("像素数据长度与图片尺寸不匹配，需要每像素 4 字节的 BGRA 数据。");
        return new(left, right, tolerance, token);
    }

    // Compare the four straight channels. Ignore hidden color only if both
    // pixels are fully transparent. A missing pixel is handled separately.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Difference(byte[] a, int i, byte[] b, int j)
    {
        // Each delta is in [-255,255]. This keeps the inner loop branchless
        // without the Int32.MinValue overflow case of Math.Abs(int).
        static int Magnitude(int d) => Math.Max(d, -d);
        int alphaA = a[i + 3], alphaB = b[j + 3];
        if ((alphaA | alphaB) == 0) return 0;
        return Math.Max(Math.Max(Magnitude(a[i] - b[j]), Magnitude(a[i + 1] - b[j + 1])),
            Math.Max(Magnitude(a[i + 2] - b[j + 2]), Magnitude(alphaA - alphaB)));
    }

    private PixelComparison(PixelFrame left, PixelFrame right, int tolerance, CancellationToken token)
    {
        Left = left;
        Right = right;
        Tolerance = tolerance;
        Width = Math.Max(left.Width, right.Width);
        Height = Math.Max(left.Height, right.Height);
        int overlap = Math.Min(left.Width, right.Width) * Math.Min(left.Height, right.Height);
        TotalPixels = left.Width * left.Height + right.Width * right.Height - overlap;
        SizeDifferencePixels = TotalPixels - overlap;
        // Identical files can share one decoded frame. Pixel geometry must
        // match too: the same bytes can describe different row layouts.
        if (SizeDifferencePixels == 0 && ReferenceEquals(left.Bgra, right.Bgra))
        {
            Regions = [];
            return;
        }
        int maximum = SizeDifferencePixels > 0 ? 255 : 0;
        int changed = SizeDifferencePixels;
        var grid = new PixelGrid(Width, Height);
        for (int y = 0; y < Height; ++y)
        {
            token.ThrowIfCancellationRequested();
            int w1 = y < left.Height ? left.Width : 0, w2 = y < right.Height ? right.Width : 0;
            int common = Math.Min(w1, w2), run = -1;
            int i = y * w1 * 4, j = y * w2 * 4;
            for (int x = 0; x < common; ++x, i += 4, j += 4)
            {
                if ((x & 16383) == 0) token.ThrowIfCancellationRequested();
                int delta = Difference(left.Bgra, i, right.Bgra, j);
                maximum = Math.Max(maximum, delta);
                if (delta > tolerance)
                {
                    if (run < 0) run = x;
                }
                else if (run >= 0)
                {
                    grid.AddRun(run, x, y);
                    changed += x - run;
                    run = -1;
                }
            }
            // Append any single-sided tail to the last changed span. Its
            // pixels are already included in SizeDifferencePixels.
            if (run >= 0) changed += common - run;
            if (run >= 0 || w1 != w2) grid.AddRun(run < 0 ? common : run, Math.Max(w1, w2), y);
        }
        MaxDifference = maximum;
        ChangedPixels = changed;
        Regions = changed == 0 ? [] : grid.Regions(token);
        token.ThrowIfCancellationRequested();
    }
}
