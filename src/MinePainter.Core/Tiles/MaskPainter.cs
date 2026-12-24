using MinePainter.Core.Compositing;
using MinePainter.Core.Layers;
using SkiaSharp;

namespace MinePainter.Core.Tiles;

/// <summary>
/// 把一張遮罩（doc 座標）用單一顏色蓋進圖層像素：筆劃落地、油漆桶、填色／清除、提起選取挖洞都走這裡；
/// 被選取範圍裁切的形狀與鋼筆路徑走 <see cref="Draw"/>。
/// 三條捷徑都是為了大圖：遮罩沒碰到的格不取寫入權（取了就整格複製、還被當成「有變」記進 undo）、
/// 整格蓋滿的不經過 Skia（直接移除，或全部指向同一個填好的 tile）、其餘的格平行混合。
/// </summary>
internal static class MaskPainter
{
    /// <summary>須在 Document.SyncRoot 內呼叫。</summary>
    /// <param name="mask">null＝<paramref name="clip"/> 整塊都是滿的。</param>
    /// <param name="clip">只動這個範圍（doc 座標）。</param>
    /// <param name="blend">SrcOver＝塗上顏色、DstOut＝照覆蓋度擦掉。</param>
    public static void Paint(RasterLayer layer, MaskSurface? mask, SKRectI clip, SKColor color, SKBlendMode blend) =>
        Paint(layer.Surface, layer.Offset, mask, clip, color, blend);

    /// <summary>
    /// 同上，直接給要蓋的表面與它在文件裡的位移（圖層的效果快取也是一張表面）。
    /// <paramref name="level"/>：這張表面縮小了 2^level 倍（效果的代理）。
    /// </summary>
    public static void Paint(TileSurface surface, SKPointI offset, MaskSurface? mask, SKRectI clip, SKColor color,
        SKBlendMode blend, int level = 0)
    {
        var touched = new HashSet<TileIndex>(); // 表面的格；一格遮罩最多跨四格
        foreach (var area in mask == null ? [clip] : mask.Tiles.Keys.Select(idx => SKRectI.Intersect(idx.ToPixelRect(), clip)))
        {
            var inLayer = area;
            inLayer.Offset(-offset.X, -offset.Y);
            touched.UnionWith(TileIndex.CoveringRect(TileMip.Shrink(inLayer, level)));
        }

        // 同 TileSurface.Fill：整張倒滿只寫一格 256 KB，不是每格各填一份、總共 144 MB。擦掉的話就是沒有 tile
        Tile? solid = null;
        if (blend != SKBlendMode.DstOut && color.Alpha == 255)
        {
            solid = Tile.Rent(TilePool.Shared, zeroed: false);
            unsafe { new Span<uint>((void*)solid.Pixels, Tile.Size * Tile.Size).Fill((uint)color); }
        }

        var cells = touched.ToArray();
        CompositeWorkers.Run(cells.Length, i => PaintCell(surface, offset, mask, clip, color, blend, level, solid, cells[i]));
        solid?.Release(); // 各格各握一份，這裡放掉自己那份
    }

    /// <summary>
    /// 把向量內容畫進圖層像素，照選取的覆蓋度淡出 —— 羽化過的選取裡畫的形狀，邊也是柔的。
    /// 須在 Document.SyncRoot 內呼叫；<paramref name="draw"/> 會在好幾條執行緒上同時跑，不准再取它。
    /// </summary>
    /// <param name="selection">null＝沒有選取，不裁。</param>
    /// <param name="area">內容的範圍（doc 座標），決定會動到哪些格。</param>
    /// <param name="clip">不畫到這個範圍外（畫布）。</param>
    /// <param name="draw">在 doc 座標系裡畫一次完整的內容。</param>
    public static void Draw(RasterLayer layer, MaskSurface? selection, SKRectI area, SKRectI clip, Action<SKCanvas> draw)
    {
        var offset = layer.Offset;
        area.Offset(-offset.X, -offset.Y);
        var cells = TileIndex.CoveringRect(area).ToArray();
        CompositeWorkers.Run(cells.Length, i => DrawCell(layer.Surface, offset, selection, clip, draw, cells[i]));
    }

    private static void DrawCell(TileSurface surface, SKPointI offset, MaskSurface? selection, SKRectI clip,
        Action<SKCanvas> draw, TileIndex idx)
    {
        var cell = idx.ToPixelRect();
        cell.Offset(offset.X, offset.Y);
        if (selection != null && !selection.TilesIn(cell).Any()) return; // 整格都在選取外

        // 先在空白的一格上畫一次。斜線、空心框的外接矩形裡大半的格什麼都沒畫到，
        // 取了寫入權就整格複製、還被當成「有變」記進 undo
        var ink = Tile.Rent(TilePool.Shared);
        try
        {
            DrawOnto(ink);
            if (ink.IsBlank()) return;
            // 底下沒東西、或整格被蓋住：剛畫好的就是結果，不必抄一份舊的來混
            if (surface.GetTileForRead(idx) == null || IsOpaque(ink)) surface.RestoreTile(idx, ink);
            else DrawOnto(surface.GetTileForWrite(idx));
        }
        finally
        {
            ink.Release();
        }

        void DrawOnto(Tile tile)
        {
            using var target = SKSurface.Create(Tile.Info, tile.Pixels, Tile.RowBytes);
            var canvas = target.Canvas;
            canvas.Translate(-cell.Left, -cell.Top);
            canvas.ClipRect(clip);
            if (selection == null || selection.IsSolid(cell)) draw(canvas);
            else
            {
                // 先鋪覆蓋度，內容再以 SrcIn 疊上去；反過來拿遮罩去擦（DstIn），沒有遮罩格的地方擦不到
                using var coverage = new SKPaint();
                using var within = new SKPaint { BlendMode = SKBlendMode.SrcIn };
                canvas.SaveLayer();
                DrawMask(canvas, selection, cell, coverage);
                canvas.SaveLayer(within);
                draw(canvas);
                canvas.Restore();
                canvas.Restore();
            }
            canvas.Flush();
        }
    }

    private static unsafe bool IsOpaque(Tile tile) =>
        !new ReadOnlySpan<uint>((void*)tile.Pixels, Tile.Size * Tile.Size).ContainsAnyExceptInRange(0xFF000000u, uint.MaxValue);

    /// <summary>用 <paramref name="paint"/> 的顏色畫出遮罩蓋到這一格的部分。</summary>
    private static unsafe void DrawMask(SKCanvas canvas, MaskSurface mask, SKRectI cell, SKPaint paint)
    {
        foreach (var (idx, tile) in mask.TilesIn(cell))
        {
            var at = idx.ToPixelRect();
            fixed (byte* alpha = tile.Alpha)
            {
                using var image = SKImage.FromPixels(MaskTile.Info, (IntPtr)alpha, MaskTile.Size);
                canvas.DrawImage(image, at.Left, at.Top, paint);
            }
        }
    }

    private static void PaintCell(TileSurface surface, SKPointI offset, MaskSurface? mask, SKRectI clip,
        SKColor color, SKBlendMode blend, int level, Tile? solid, TileIndex idx)
    {
        if (blend == SKBlendMode.DstOut && surface.GetTileForRead(idx) == null) return; // 本來就沒東西可擦

        var cell = TileMip.Grow(idx.ToPixelRect(), level);
        cell.Offset(offset.X, offset.Y); // 這一格在文件上的位置
        if (color.Alpha == 255 && clip.Contains(cell) && (mask == null || mask.IsSolid(cell)))
        {
            surface.RestoreTile(idx, solid);
            return;
        }

        var tile = surface.GetTileForWrite(idx);
        var part = SKRectI.Intersect(cell, clip);
        if (level == 0 && color.Alpha == 255 && (mask == null || mask.IsSolid(part)))
        {
            // 框選、畫布邊緣切到的格：要動的那一塊整塊都是滿的，直接填值就好
            part.Offset(-cell.Left, -cell.Top);
            using var pixels = tile.AsPixmap();
            pixels.Erase(blend == SKBlendMode.DstOut ? SKColors.Transparent : color, part);
            if (tile.IsBlank()) surface.RemoveTile(idx);
            return;
        }

        using var target = SKSurface.Create(Tile.Info, tile.Pixels, Tile.RowBytes);
        using var paint = new SKPaint
        {
            Color = color,
            BlendMode = blend,
            FilterQuality = level == 0 ? SKFilterQuality.None : SKFilterQuality.Medium,
        };
        var canvas = target.Canvas;
        var clipRect = SKRect.Create(clip.Left, clip.Top, clip.Width, clip.Height);
        canvas.Scale(1f / (1 << level));
        canvas.Translate(-cell.Left, -cell.Top);
        canvas.ClipRect(clipRect);
        if (mask == null) canvas.DrawRect(clipRect, paint);
        else DrawMask(canvas, mask, cell, paint);
        canvas.Flush();
        if (tile.IsBlank()) surface.RemoveTile(idx); // 擦光的、只碰到空白遮罩的格不留
    }
}
