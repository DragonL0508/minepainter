using MinePainter.Core.Compositing;
using MinePainter.Core.Layers;
using SkiaSharp;

namespace MinePainter.Core.Tiles;

/// <summary>
/// 把一張遮罩（doc 座標）用單一顏色蓋進圖層像素：筆劃落地、油漆桶、填色／清除、提起選取挖洞都走這裡。
/// 三條捷徑都是為了大圖：遮罩沒碰到的格不取寫入權（取了就整格複製、還被當成「有變」記進 undo）、
/// 整格蓋滿的直接填值或移除不經過 Skia、其餘的格平行混合。
/// </summary>
internal static class MaskPainter
{
    private static readonly SKImageInfo MaskInfo =
        new(MaskTile.Size, MaskTile.Size, SKColorType.Alpha8, SKAlphaType.Premul);

    /// <summary>須在 Document.SyncRoot 內呼叫。</summary>
    /// <param name="mask">null＝<paramref name="clip"/> 整塊都是滿的。</param>
    /// <param name="clip">只動這個範圍（doc 座標）。</param>
    /// <param name="blend">SrcOver＝塗上顏色、DstOut＝照覆蓋度擦掉。</param>
    public static void Paint(RasterLayer layer, MaskSurface? mask, SKRectI clip, SKColor color, SKBlendMode blend)
    {
        var offset = layer.Offset;
        var touched = new HashSet<TileIndex>(); // 圖層的格；一格遮罩最多跨四格
        foreach (var area in mask == null ? [clip] : mask.Tiles.Keys.Select(idx => SKRectI.Intersect(idx.ToPixelRect(), clip)))
        {
            var inLayer = area;
            inLayer.Offset(-offset.X, -offset.Y);
            touched.UnionWith(TileIndex.CoveringRect(inLayer));
        }

        var cells = touched.ToArray();
        CompositeWorkers.Run(cells.Length, i => PaintCell(layer.Surface, offset, mask, clip, color, blend, cells[i]));
    }

    private static unsafe void PaintCell(TileSurface surface, SKPointI offset, MaskSurface? mask, SKRectI clip,
        SKColor color, SKBlendMode blend, TileIndex idx)
    {
        var erasing = blend == SKBlendMode.DstOut;
        if (erasing && surface.GetTileForRead(idx) == null) return; // 本來就沒東西可擦

        var cell = idx.ToPixelRect();
        cell.Offset(offset.X, offset.Y); // 這一格在文件上的位置
        if (color.Alpha == 255 && clip.Contains(cell) && (mask == null || mask.IsSolid(cell)))
        {
            if (erasing) surface.RemoveTile(idx);
            else new Span<uint>((void*)surface.GetTileForOverwrite(idx).Pixels, Tile.Size * Tile.Size).Fill((uint)color);
            return;
        }

        var tile = surface.GetTileForWrite(idx);
        using var target = SKSurface.Create(Tile.Info, tile.Pixels, Tile.RowBytes);
        using var paint = new SKPaint { Color = color, BlendMode = blend };
        var canvas = target.Canvas;
        var clipRect = SKRect.Create(clip.Left, clip.Top, clip.Width, clip.Height);
        canvas.Translate(-cell.Left, -cell.Top);
        canvas.ClipRect(clipRect);
        if (mask == null) canvas.DrawRect(clipRect, paint);
        else
        {
            foreach (var (maskIdx, maskTile) in mask.TilesIn(cell))
            {
                var at = maskIdx.ToPixelRect();
                fixed (byte* alpha = maskTile.Alpha)
                {
                    using var image = SKImage.FromPixels(MaskInfo, (IntPtr)alpha, MaskTile.Size);
                    canvas.DrawImage(image, at.Left, at.Top, paint);
                }
            }
        }
        canvas.Flush();
        if (tile.IsBlank()) surface.RemoveTile(idx); // 擦光的、只碰到空白遮罩的格不留
    }
}
