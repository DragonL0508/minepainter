using MinePainter.Core.AI;
using MinePainter.Core.Layers;
using MinePainter.Core.Selections;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using SkiaSharp;

namespace MinePainter.Core.History;

/// <summary>
/// 圖層 → AI 修復畫質：圖片變清楚，畫面上的大小與位置不變。一步 undo。
///
/// 有原始像素的圖層（縮放過的貼圖）修的是原始那份再重新放上去 —— 小圖拉大而糊掉正是這樣才救得回來。
/// 模型多算出來的細節留成新的 <see cref="LayerPixelSource"/>，之後再拉大、輸出大圖都用得到。
/// 只動像素：效果堆疊與文字物件照舊疊在上面。
/// </summary>
public static class ImageRestoreCommand
{
    /// <summary>留下來的原始像素上限（四千畫素寬的輸出綽綽有餘）。再大只是讓專案檔和記憶體變胖。</summary>
    private const int MaxPixels = 16_000_000;

    /// <summary>
    /// 執行（在背景執行緒上跑，只在讀寫圖層時短暫持鎖；失敗或取消圖層原封不動）。回傳 false＝沒有像素可以修。
    /// </summary>
    /// <param name="upscale">平常是 <see cref="RestoreModel.Upscale"/>，測試換成假的。</param>
    /// <param name="selection">只修選取範圍（doc 座標；null＝整層），範圍外完全不動。</param>
    public static bool Run(EditorSession session, RasterLayer layer, Func<float[], CancellationToken, float[]> upscale,
        SelectionMask? selection = null, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        const string label = "AI 修復畫質";
        var doc = session.Document;
        if (selection is { IsEmpty: true }) selection = null;

        // ---- 1. 讀（鎖內）----
        using var hold = LayerPixelSource.HoldPixels();
        LayerPixelSource? sourceBefore;
        SKRectI content, crop; // 圖層座標
        uint[]? pixels = null;
        byte[]? coverage = null;
        lock (doc.SyncRoot)
        {
            if (layer.Document != doc) return false;
            content = crop = layer.Surface.ExactContentBounds();
            if (selection != null)
            {
                var selected = selection.Bounds;
                selected.Offset(-layer.Offset.X, -layer.Offset.Y);
                crop = SKRectI.Intersect(content, selected);
            }
            if (crop.Width <= 0 || crop.Height <= 0) return false;
            if (selection != null)
            {
                var cropDoc = crop;
                cropDoc.Offset(layer.Offset.X, layer.Offset.Y);
                coverage = new byte[crop.Width * crop.Height];
                selection.Mask.CopyTo(cropDoc, coverage);
            }
            sourceBefore = layer.ValidPixelSource;
            if (sourceBefore == null) pixels = BackgroundRemovalCommand.ReadRegion(layer.Surface, content);
        }

        // ---- 2. 修（鎖外）----
        var size = content.Size;
        var region = crop; // 要修的那塊，pixels 的座標
        region.Offset(-content.Left, -content.Top);
        var regionCoverage = coverage;
        if (sourceBefore != null)
        {
            size = sourceBefore.Bounds.Size;
            region = selection == null ? SKRectI.Create(size) : sourceBefore.SourceRegionFor(crop);
            if (region.IsEmpty) return false;
            pixels = sourceBefore.ReadPixels(SKRectI.Create(size));
            if (coverage != null) regionCoverage = sourceBefore.ResampleMaskToSource(coverage, crop, region);
        }
        // 只修一般圖層的一部分：不留放大版，不然沒選到的地方也得跟著換成放大過的
        var scale = sourceBefore == null && selection != null ? 1
            : (long)size.Width * size.Height * 16 <= MaxPixels ? 4
            : (long)size.Width * size.Height * 4 <= MaxPixels ? 2 : 1;
        var restored = TiledRestore.Run(pixels!, size.Width, size.Height, region, scale, upscale, progress, ct);

        LayerPixelSource? sourceAfter = null;
        using var shown = new RasterLayer(); // 新的原始像素放到圖層上的樣子
        if (sourceBefore != null || scale > 1)
        {
            var large = regionCoverage == null ? restored : Blend(Enlarge(pixels!, size, scale), size.Width * scale, region, restored, regionCoverage, scale);
            var image = ToImage(large, size.Width * scale, size.Height * scale);
            var placed = content;
            placed.Offset(layer.Offset.X, layer.Offset.Y);
            sourceAfter = (sourceBefore ?? new LayerPixelSource(image, placed, SKMatrix.Identity, layer.Offset, placed, 0, size, 0))
                .Enlarged(image, scale);
            sourceAfter.RenderInto(shown);
        }

        // ---- 3. 寫回（鎖內）----
        IHistoryEntry? entry;
        lock (doc.SyncRoot)
        {
            if (ct.IsCancellationRequested || layer.Document != doc)
            {
                sourceAfter?.Dispose();
                ct.ThrowIfCancellationRequested();
                return false;
            }
            using var before = layer.Surface.Snapshot();
            var affected = crop;
            if (coverage != null)
            {
                var now = BackgroundRemovalCommand.ReadRegion(layer.Surface, crop);
                var fixedPixels = sourceAfter == null ? restored : BackgroundRemovalCommand.ReadRegion(shown.Surface, crop);
                BackgroundRemovalCommand.WriteRegion(layer.Surface, crop,
                    Blend(now, crop.Width, SKRectI.Create(crop.Size), fixedPixels, coverage, 1));
            }
            else if (sourceAfter != null)
            {
                affected = SKRectI.Union(layer.Surface.ContentBounds, shown.Surface.ContentBounds);
                LayerEffectCommands.ShareRegion(shown.Surface, layer.Surface, affected);
            }
            else BackgroundRemovalCommand.WriteRegion(layer.Surface, crop, restored);

            layer.TakePixelSource();
            if (sourceAfter != null)
            {
                sourceAfter.Revision = layer.Surface.Revision;
                layer.SetPixelSource(sourceAfter);
            }
            entry = TileDeltaEntry.Capture(label, layer, before, affected);
            if (entry != null && (sourceBefore != null || sourceAfter != null))
                entry = new PixelSourceSwapEntry(entry, layer, sourceBefore, sourceAfter);
        }
        if (entry == null) return false;
        session.History.Push(entry); // 離開文件鎖才 Push，理由見 BackgroundRemovalCommand
        layer.InvalidateAll();
        return true;
    }

    /// <summary>
    /// 把 <paramref name="over"/>（<paramref name="region"/> 的 <paramref name="scale"/> 倍大）依覆蓋度換進 <paramref name="under"/>（就地）。
    /// </summary>
    private static uint[] Blend(uint[] under, int stride, SKRectI region, uint[] over, byte[] coverage, int scale)
    {
        var width = region.Width * scale;
        for (var i = 0; i < over.Length; i++)
        {
            int x = i % width, y = i / width;
            var c = coverage[y / scale * region.Width + x / scale];
            if (c == 0) continue;
            ref var p = ref under[(region.Top * scale + y) * stride + region.Left * scale + x];
            if (c == 255) { p = over[i]; continue; }
            var mixed = 0u;
            for (var shift = 0; shift < 32; shift += 8)
                mixed |= ((p >> shift & 255) * (255u - c) + (over[i] >> shift & 255) * c + 127) / 255 << shift;
            p = mixed;
        }
        return under;
    }

    /// <summary>沒選到的部分照一般的方式放大。</summary>
    private static unsafe uint[] Enlarge(uint[] pixels, SKSizeI size, int scale)
    {
        if (scale == 1) return pixels;
        var info = new SKImageInfo(size.Width * scale, size.Height * scale, SKColorType.Bgra8888, SKAlphaType.Premul);
        var result = new uint[info.Width * info.Height];
        using var image = ToImage(pixels, size.Width, size.Height);
        using var paint = new SKPaint { FilterQuality = SKFilterQuality.High };
        fixed (uint* p = result)
        {
            using var surface = SKSurface.Create(info, (IntPtr)p, info.RowBytes) ?? throw new InvalidOperationException("放大影像失敗");
            surface.Canvas.DrawImage(image, SKRect.Create(info.Width, info.Height), paint);
            surface.Canvas.Flush();
        }
        return result;
    }

    private static unsafe SKImage ToImage(uint[] pixels, int width, int height)
    {
        fixed (uint* p = pixels)
            return SKImage.FromPixelCopy(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul), (IntPtr)p, width * 4)
                ?? throw new InvalidOperationException("建立影像失敗");
    }
}
