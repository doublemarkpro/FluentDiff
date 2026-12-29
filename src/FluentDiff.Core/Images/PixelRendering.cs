namespace FluentDiff.Core;

public sealed partial class PixelComparison
{
    public PixelFrame MakeDifference(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var output = new byte[Width * Height * 4];
        var a = Left.Bgra;
        var b = Right.Bgra;
        for (int y = 0; y < Height; y++)
        {
            token.ThrowIfCancellationRequested();
            int w1 = y < Left.Height ? Left.Width : 0, w2 = y < Right.Height ? Right.Width : 0;
            int common = Math.Min(w1, w2), end = Math.Max(w1, w2);
            int i = y * w1 * 4, j = y * w2 * 4, p = y * Width * 4;
            for (int x = 0; x < end; x++, i += 4, j += 4, p += 4)
            {
                if ((x & 16383) == 0) token.ThrowIfCancellationRequested();
                if (x >= common)
                {
                    // Cyan for a pixel present in one image only.
                    output[p] = 239;
                    output[p + 1] = 202;
                    output[p + 2] = 54;
                }
                else if (Difference(a, i, b, j) > Tolerance)
                {
                    output[p] = 56;
                    output[p + 1] = 96;
                    output[p + 2] = 255;
                }
                else
                {
                    // Low-contrast context uses the average visible luminance.
                    // Swapping the two inputs must not change the difference image.
                    int value = (Luma(a, i) + Luma(b, j)) / (2 * 255 * 256 * 5);
                    output[p] = (byte)(40 + value);
                    output[p + 1] = (byte)(27 + value);
                    output[p + 2] = (byte)(17 + value);
                }
                output[p + 3] = 255;
            }
        }
        token.ThrowIfCancellationRequested();
        return new(Width, Height, output);

        static int Luma(byte[] data, int i) =>
            (19 * data[i] + 183 * data[i + 1] + 54 * data[i + 2]) * data[i + 3];
    }

    // Interpolate premultiplied color, then return straight BGRA. For example,
    // transparent red over opaque blue must not introduce a purple fringe.
    public PixelFrame Blend(int rightPercent, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(rightPercent);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(rightPercent, 100);
        var output = new byte[Width * Height * 4];
        if (rightPercent is 0 or 100)
        {
            // Preserve the selected original exactly, including hidden color.
            var side = rightPercent == 0 ? Left : Right;
            for (int y = 0; y < side.Height; y++)
            {
                token.ThrowIfCancellationRequested();
                Buffer.BlockCopy(side.Bgra, y * side.Width * 4, output, y * Width * 4, side.Width * 4);
            }
            token.ThrowIfCancellationRequested();
            return new(Width, Height, output);
        }

        var a = Left.Bgra;
        var b = Right.Bgra;
        int leftPercent = 100 - rightPercent;
        for (int y = 0; y < Height; y++)
        {
            token.ThrowIfCancellationRequested();
            int w1 = y < Left.Height ? Left.Width : 0, w2 = y < Right.Height ? Right.Width : 0;
            int end = Math.Max(w1, w2);
            int i = y * w1 * 4, j = y * w2 * 4, p = y * Width * 4;
            for (int x = 0; x < end; x++, i += 4, j += 4, p += 4)
            {
                if ((x & 16383) == 0) token.ThrowIfCancellationRequested();
                int alphaA = x < w1 ? a[i + 3] * leftPercent : 0;
                int alphaB = x < w2 ? b[j + 3] * rightPercent : 0;
                int weight = alphaA + alphaB;
                int alpha = (weight + 50) / 100;
                if (alpha == 0) continue;
                output[p + 3] = (byte)alpha;
                if (alphaA == 0 || alphaB == 0)
                {
                    var src = alphaA > 0 ? a : b;
                    int offset = alphaA > 0 ? i : j;
                    output[p] = src[offset];
                    output[p + 1] = src[offset + 1];
                    output[p + 2] = src[offset + 2];
                }
                else if (weight == 25500)
                {
                    for (int c = 0; c < 3; c++)
                        output[p + c] = (byte)((a[i + c] * leftPercent + b[j + c] * rightPercent + 50) / 100);
                }
                else
                {
                    for (int c = 0; c < 3; c++)
                        output[p + c] = (byte)((a[i + c] * alphaA + b[j + c] * alphaB + weight / 2) / weight);
                }
            }
        }
        token.ThrowIfCancellationRequested();
        return new(Width, Height, output);
    }
}
