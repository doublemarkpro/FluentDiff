using System.Globalization;

namespace FluentDiff.Core;

public sealed partial class PixelComparison
{
    public DiffReport CreateReport(string left, string right, bool rawEqual)
    {
        static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
        static string Size(PixelFrame frame) => $"{frame.Width} × {frame.Height}";
        var percentage = (100d * ChangedPixels / TotalPixels).ToString("0.######", CultureInfo.InvariantCulture) + "%";
        // Materialize only the bounded list of regions. Exporting later does
        // not keep either of the full pixel buffers alive.
        IReadOnlyList<string>[] rows = new IReadOnlyList<string>[Regions.Count];
        for (int i = 0; i < Regions.Count; i++)
        {
            var r = Regions[i];
            rows[i] = [Number(i + 1), Number(r.X), Number(r.Y), Number(r.Width), Number(r.Height), Number(r.ChangedPixels)];
        }
        return new("图片比较", ReportExporter.DisplayName(left), ReportExporter.DisplayName(right), DateTimeOffset.Now,
            "按原图尺寸左上对齐，坐标从 0 开始。两侧均完全透明时忽略 RGB，否则任一 BGRA 通道差值大于容差即计为差异。" +
            "仅一侧存在的像素始终计为差异，差值记为 255。两侧均不存在的位置不计入总数。" +
            "相邻网格合并为区域，区域内只统计实际变化的像素。报告不包含图片。",
            [
                new("原始字节", rawEqual ? "相同" : "不同"),
                new("按当前容差", ChangedPixels == 0 ? "一致" : "不同"),
                new("左侧尺寸", Size(Left)), new("右侧尺寸", Size(Right)),
                new("容差", Number(Tolerance)), new("最大差值", Number(MaxDifference)),
                new("比较像素", Number(TotalPixels)), new("差异像素", Number(ChangedPixels)),
                new("其中仅单侧存在", Number(SizeDifferencePixels)), new("差异占比", percentage),
                new("差异区域", Number(Regions.Count))
            ],
            [new("差异区域", ["序号", "左上角 X", "左上角 Y", "宽度", "高度", "差异像素"], rows)]);
    }
}
