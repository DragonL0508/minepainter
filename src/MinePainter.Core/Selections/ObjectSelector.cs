using MinePainter.Core.AI;
using MinePainter.Core.Effects;
using MinePainter.Core.History;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.Selections;

/// <summary>
/// 物件選取：使用者用矩形／橢圓／套索圈個大概，這裡在作用中圖層上找出圈內的主體，
/// 回傳貼著主體邊緣的選取。圈外一律當背景（<see cref="GrabCut"/> 需要背景樣本，
/// 所以會多讀圈外一圈像素當參考），圈內是「可能前景」；套索圈得越緊越準。
/// 結果邊緣用原圖引導濾波貼回真實像素邊，內部填實。
/// </summary>
public static class ObjectSelector
{
    /// <summary>
    /// 在 layer 上、以 shape（doc 座標）為初始範圍找主體。找不到（圈內沒有內容或全被判成背景）回 null。
    /// 圈 2400×1800 就要一秒多：在背景執行緒呼叫，而且不要握著 Document.SyncRoot（這裡只在拍像素快照的瞬間取它）。
    /// </summary>
    public static SelectionMask? Select(RasterLayer layer, SelectionMask shape, SKRectI docBounds,
        CancellationToken ct = default)
    {
        if (shape.IsEmpty) return null;
        var bounds = SKRectI.Intersect(shape.Bounds, docBounds);
        if (bounds.Width <= 0 || bounds.Height <= 0) return null;

        // 多讀一圈當背景參考：至少 16px、或範圍的四分之一
        var margin = Math.Max(16, Math.Max(bounds.Width, bounds.Height) / 4);
        var region = SKRectI.Intersect(
            new SKRectI(bounds.Left - margin, bounds.Top - margin, bounds.Right + margin, bounds.Bottom + margin),
            docBounds);
        var w = region.Width; var h = region.Height;

        // 找的是「畫面上看到的」物件：有效果堆疊就讀算好的那份（呼叫端先 RenderLayerNow），
        // 不然套了變形效果的圖層會選到還沒變形的位置（2026-09-17 使用者回報）
        using var frozen = new TileSurface();
        var layerRect = region;
        lock (layer.Document?.SyncRoot ?? layer)
        {
            layerRect.Offset(-layer.Offset.X, -layer.Offset.Y);
            foreach (var idx in TileIndex.CoveringRect(layerRect))
                frozen.RestoreTile(idx, layer.DisplaySurface.GetTileForRead(idx));
        }
        var pixels = BackgroundRemovalCommand.ReadRegion(frozen, layerRect);

        var coverage = LayerEffectRenderer.ReadMask(shape.Mask, region, SKPointI.Empty);
        var trimap = new byte[w * h];
        var anyContent = false;
        for (var i = 0; i < trimap.Length; i++)
        {
            if (coverage[i] < 128 || pixels[i] >> 24 == 0) continue; // 其餘是 GrabCut.Background
            trimap[i] = GrabCut.ProbableForeground;
            anyContent = true;
        }
        if (!anyContent) return null;

        var binary = GrabCut.Run(pixels, w, h, trimap, ct: ct);
        var found = false;
        foreach (var b in binary) if (b != 0) { found = true; break; }
        if (!found) return null;

        // 邊緣貼回原圖、內部填實，再限制在使用者圈的範圍內
        var scale = Math.Max(1, (int)MathF.Ceiling(Math.Max(w, h) / (float)GrabCut.MaxSide));
        var radius = Math.Max(4, 3 * scale);
        var soft = GuidedFilter.Refine(binary, pixels, w, h, radius, ct: ct);
        var mask = BackgroundRemover.SolidifyCore(soft, binary, w, h, radius);
        for (var i = 0; i < mask.Length; i++)
            if (coverage[i] != 255) mask[i] = (byte)(mask[i] * coverage[i] / 255);

        var selection = SelectionMask.Build(region, idx =>
        {
            var cell = idx.ToPixelRect();
            var part = SKRectI.Intersect(cell, region);
            var alpha = new byte[MaskTile.Size * MaskTile.Size];
            for (var y = part.Top; y < part.Bottom; y++)
                mask.AsSpan((y - region.Top) * w + (part.Left - region.Left), part.Width)
                    .CopyTo(alpha.AsSpan((y - cell.Top) * MaskTile.Size + (part.Left - cell.Left)));
            return MaskTile.Compact(alpha);
        });
        return selection.IsEmpty ? null : selection;
    }
}
