using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.Selections;

/// <summary>
/// 選取遮罩的縮放：每個目的像素＝它蓋到的那一小塊來源的平均覆蓋度。
/// 從遮罩算而不是從輪廓重畫，羽化過的選取縮放後仍然是柔邊；
/// 也刻意不用雙線性 —— 那會把矩形選取的邊抹開，縮到整數邊界時應該還是俐落的硬邊。
/// </summary>
internal static class MaskResampler
{
    /// <summary>
    /// 把 <paramref name="from"/> 映射到 <paramref name="to"/>（都是 doc 座標），裁到 <paramref name="docBounds"/>。
    /// 遮罩裡 <paramref name="from"/> 以外的部分（柔邊最外圈）也照同一個映射帶著走。
    /// </summary>
    public static SelectionMask Scale(MaskSurface mask, SKRect from, SKRect to, SKRectI docBounds)
    {
        // 全程用 double：幾千像素寬的選取用 float 算，邊界會差到千分之一像素
        double fromX = from.Left, fromY = from.Top, toX = to.Left, toY = to.Top;
        double sx = (to.Right - toX) / (from.Right - fromX), sy = (to.Bottom - toY) / (from.Bottom - fromY);
        var extent = mask.TileExtent;
        var area = new SKRectI(
            (int)Math.Floor(toX + (extent.Left - fromX) * sx),
            (int)Math.Floor(toY + (extent.Top - fromY) * sy),
            (int)Math.Ceiling(toX + (extent.Right - fromX) * sx),
            (int)Math.Ceiling(toY + (extent.Bottom - fromY) * sy));

        return SelectionMask.Build(SKRectI.Intersect(area, docBounds), idx =>
        {
            var cell = idx.ToPixelRect();
            var visible = SKRectI.Intersect(cell, docBounds);
            // 目的像素的邊界落在來源的哪裡；多一個＝最後一個像素的右緣／下緣
            var columns = Enumerable.Range(visible.Left, visible.Width + 1).Select(x => fromX + (x - toX) / sx).ToArray();
            var rows = Enumerable.Range(visible.Top, visible.Height + 1).Select(y => fromY + (y - toY) / sy).ToArray();

            var source = new SKRectI(
                (int)Math.Floor(columns[0]), (int)Math.Floor(rows[0]),
                (int)Math.Ceiling(columns[^1]), (int)Math.Ceiling(rows[^1]));
            if (!mask.TilesIn(source).Any()) return null;
            if (visible == cell && mask.IsSolid(source)) return MaskTile.Solid;

            var alpha = new byte[MaskTile.Size * MaskTile.Size];
            Average(mask, SKRectI.Intersect(source, extent), columns, rows,
                alpha.AsSpan((visible.Top - cell.Top) * MaskTile.Size + (visible.Left - cell.Left)));
            return MaskTile.Compact(alpha);
        });
    }

    /// <summary>兩個方向分開做：每一列來源先算出橫向平均，再依高度佔比累加到目的列。</summary>
    private static void Average(MaskSurface mask, SKRectI source, double[] columns, double[] rows, Span<byte> alpha)
    {
        double unitX = columns[1] - columns[0], unitY = rows[1] - rows[0];
        var width = columns.Length - 1;

        // 有格子的範圍以外都是 0，邊界夾進來就好
        for (var i = 0; i < columns.Length; i++) columns[i] = Math.Clamp(columns[i], source.Left, source.Right) - source.Left;

        var line = new byte[source.Width + 1]; // 多一個 0，讓最右邊的邊界也查得到
        var sums = new int[source.Width + 1];
        var across = new double[width];
        var total = new double[width];
        var loaded = int.MinValue;
        for (var y = 0; y < rows.Length - 1; y++)
        {
            Array.Clear(total);
            double top = Math.Max(rows[y], source.Top), bottom = Math.Min(rows[y + 1], source.Bottom);
            for (var sourceY = (int)Math.Floor(top); sourceY < bottom; sourceY++)
            {
                if (sourceY != loaded) // 放大時同一列來源會連續用很多次
                {
                    loaded = sourceY;
                    ReadRow(mask, source.Left, sourceY, line.AsSpan(0, source.Width));
                    for (var i = 0; i < source.Width; i++) sums[i + 1] = sums[i] + line[i];

                    var previous = SumTo(columns[0]);
                    for (var x = 0; x < width; x++)
                    {
                        var next = SumTo(columns[x + 1]);
                        across[x] = (next - previous) / unitX;
                        previous = next;
                    }
                }
                var weight = (Math.Min(bottom, sourceY + 1) - Math.Max(top, sourceY)) / unitY;
                for (var x = 0; x < width; x++) total[x] += across[x] * weight;
            }
            for (var x = 0; x < width; x++) alpha[y * MaskTile.Size + x] = (byte)(total[x] + 0.5);
        }

        // 這一列從左緣到 u 的覆蓋度總和
        double SumTo(double u)
        {
            var whole = (int)u;
            return sums[whole] + (u - whole) * line[whole];
        }
    }

    private static void ReadRow(MaskSurface mask, int x, int y, Span<byte> row)
    {
        while (!row.IsEmpty)
        {
            var column = x & (MaskTile.Size - 1);
            var part = row[..Math.Min(MaskTile.Size - column, row.Length)];
            if (mask.GetForRead(TileIndex.FromPixel(x, y)) is { } tile)
                tile.Alpha.AsSpan((y & (MaskTile.Size - 1)) * MaskTile.Size + column, part.Length).CopyTo(part);
            else
                part.Clear();
            x += part.Length;
            row = row[part.Length..];
        }
    }
}
