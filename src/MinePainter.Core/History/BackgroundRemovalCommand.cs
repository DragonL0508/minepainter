using MinePainter.Core.AI;
using MinePainter.Core.Effects;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using SkiaSharp;

namespace MinePainter.Core.History;

/// <summary>
/// 圖層 → AI 去背：把圖層先平面化（效果堆疊烙印、文字物件柵格化）成純像素，
/// 算前景遮罩、去掉邊緣混到的背景色（<see cref="Cutout"/>）寫回去。整個是一步 undo。
///
/// 只看內容外接框；有選取範圍時看選取的外接框（再看一次整張補漏）、範圍外清掉。
///
/// 快速模式（圖層帶著比畫布大的原始高清來源）：遮罩在來源解析度上算、直接乘到原圖，再縮回代理畫布。
/// 反過來（代理的遮罩放大套到原圖）輸出大圖時邊緣會糊（使用者 2026-09-06 回報）。
/// </summary>
public static class BackgroundRemovalCommand
{
    /// <summary>
    /// 執行。長時間工作在呼叫端的背景執行緒上跑；只在讀寫圖層時短暫持鎖。
    /// 回傳 false = 圖層沒有內容、沒有動作。
    /// </summary>
    /// <param name="segment">premul BGRA 像素、寬、高 → 前景遮罩；平常是 <see cref="SubjectModel.Segment"/>，測試換成假的。</param>
    /// <param name="selection">只處理選取範圍（doc 座標；null = 整個圖層），範圍外一律清成透明。</param>
    public static bool Run(EditorSession session, RasterLayer layer,
        Func<uint[], int, int, CancellationToken, byte[]> segment, Selections.SelectionMask? selection = null,
        CancellationToken ct = default)
    {
        var doc = session.Document;
        if (layer.Document != doc) return false;
        if (selection is { IsEmpty: true }) selection = null;

        // ---- 1. 平面化（鎖內）----
        // 效果快取要先是最新的；RenderLayerNow 會等 worker 正在算的工作
        if (layer.HasActiveEffects) LayerEffectRenderer.RenderLayerNow(doc, layer);
        // 快速模式且有效果要烙：先在輸出解析度算好含效果的一份當來源，平面化不會把高清弄丟
        var flattenedSource = layer.HasActiveEffects ? Documents.OutputRender.RenderLayerAsSource(doc, layer) : null;

        TileSnapshot before;
        var effectsBefore = layer.Effects;
        Vectors.VectorElement[] elementsBefore;
        SKRectI affected; // 圖層座標
        LayerPixelSource? sourceOriginal; // 去背前的原始高清來源（undo 要接回去）
        lock (doc.SyncRoot)
        {
            before = layer.Surface.Snapshot();
            affected = layer.Surface.ContentBounds;
            sourceOriginal = layer.ValidPixelSource;
            if (sourceOriginal != null && (layer.HasActiveEffects || layer.HasElements))
            {
                layer.TakePixelSource(); // 平面化會寫像素，先拿下來留給 undo
                if (flattenedSource != null) layer.SetPixelSource(flattenedSource); // Revision 在平面化後對齊
            }

            if (layer.HasActiveEffects && layer.FxCache.Rendered)
            {
                var fxBounds = layer.FxCache.Surface.ContentBounds;
                if (!fxBounds.IsEmpty)
                {
                    LayerEffectCommands.CopyRegion(layer.FxCache.Surface, layer.Surface, fxBounds);
                    affected = Union(affected, fxBounds);
                }
            }
            if (layer.Effects.Count > 0) layer.SetEffects([]);

            elementsBefore = layer.Elements.ToArray();
            if (elementsBefore.Length > 0)
            {
                var rect = LayerCommands.RasterizeElementsLocked(layer, elementsBefore);
                affected = Union(affected, rect);
                foreach (var el in elementsBefore) layer.RemoveElement(el.Id);
            }
            if (layer.PixelSource is { } flattened) flattened.Revision = layer.Surface.Revision;
        }

        TileSnapshot? original = null; // 去掉之前的像素，留給橡皮擦的 Alt 刷回來
        try
        {
            // ---- 2. 讀內容外接框的像素（鎖內，很快）----
            SKRectI crop;
            var around = SKRectI.Empty; // 有選取時：整個內容外接框
            uint[] pixels;
            uint[]? aroundPixels = null;
            byte[]? coverage = null; // 選取覆蓋度（crop 內、圖層座標）
            LayerPixelSource? sourceBefore;
            lock (doc.SyncRoot)
            {
                // 快速模式／變形留下的原始高清來源：平面化沒動到像素時它還有效，
                // 去背要連它一起做（遮罩套到原圖上），輸出大圖時才不會拿代理解析度放大
                sourceBefore = layer.ValidPixelSource;
                crop = layer.Surface.ExactContentBounds();
                if (selection != null)
                {
                    around = crop;
                    // 選取是 doc 座標、圖層像素是圖層座標：把選取外接框搬到圖層座標再交集
                    var sb = selection.Bounds;
                    var selInLayer = new SKRectI(sb.Left - layer.Offset.X, sb.Top - layer.Offset.Y,
                        sb.Right - layer.Offset.X, sb.Bottom - layer.Offset.Y);
                    crop = SKRectI.Intersect(crop, selInLayer);
                }
                if (crop.Width <= 0 || crop.Height <= 0)
                {
                    Rollback();
                    return false;
                }
                pixels = ReadRegion(layer.Surface, crop);
                if (selection != null)
                {
                    coverage = ReadCoverage(selection, crop, layer.Offset);
                    if (around != crop) aroundPixels = ReadRegion(layer.Surface, around);
                }
            }

            // ---- 3. 推論（鎖外）----
            // 選取範圍外的像素照樣給模型看：挖掉會多出一圈假的硬邊，模型會把它當成物件的輪廓
            byte[] mask;
            LayerPixelSource? sourceAfter = null;
            var hiResRegion = sourceBefore?.SourceRegionFor(crop) ?? SKRectI.Empty;
            if (sourceBefore != null && !hiResRegion.IsEmpty)
            {
                var sourcePixels = sourceBefore.ReadPixels(hiResRegion);
                var hiResAround = aroundPixels == null ? hiResRegion : SKRectI.Union(hiResRegion, sourceBefore.SourceRegionFor(around));
                var sourceMask = SegmentIn(sourcePixels, hiResRegion,
                    hiResAround == hiResRegion ? null : sourceBefore.ReadPixels(hiResAround), hiResAround);
                // 代理畫布用的是同一份遮罩縮回來的，兩邊看到的是同一個輪廓
                mask = sourceBefore.ResampleMaskToLayer(sourceMask, hiResRegion, crop);
                var sourceCut = Cutout.Apply(sourcePixels, sourceMask, hiResRegion.Width, hiResRegion.Height);
                if (coverage != null) Multiply(sourceCut, sourceBefore.ResampleMaskToSource(coverage, crop, hiResRegion));
                sourceAfter = sourceBefore.WithRegionPixels(hiResRegion, sourceCut, ct);
            }
            else
            {
                mask = SegmentIn(pixels, crop, aroundPixels, around);
            }
            var layerPixels = Cutout.Apply(pixels, mask, crop.Width, crop.Height);
            if (coverage != null) Multiply(layerPixels, coverage);
            ct.ThrowIfCancellationRequested();

            // ---- 4. 寫回（鎖內）----
            IHistoryEntry historyEntry;
            lock (doc.SyncRoot)
            {
                if (layer.Document != doc) { sourceAfter?.Dispose(); Rollback(); return false; }
                // 目前掛著的來源（原始的、或平面化後算好的）拿下來：寫入後像素版本變了，它會被當成失效
                if (sourceBefore != null) layer.TakePixelSource();
                original = layer.Surface.Snapshot();
                WriteRegion(layer.Surface, crop, layerPixels);
                affected = Union(affected, crop);
                if (selection != null)
                {
                    // 選取範圍外（crop 之外的所有內容）一律清掉
                    var content = layer.Surface.ContentBounds;
                    ClearOutside(layer.Surface, crop);
                    affected = Union(affected, content);
                }

                if (sourceAfter != null)
                {
                    sourceAfter.Revision = layer.Surface.Revision;
                    layer.SetPixelSource(sourceAfter);
                }

                IHistoryEntry? pixelEntry = TileDeltaEntry.Capture("AI 去背", layer, before, affected);
                if (pixelEntry != null && (sourceOriginal != null || sourceAfter != null))
                    pixelEntry = new PixelSourceSwapEntry(pixelEntry, layer, sourceOriginal, sourceAfter);
                var stateEntry = new ActionHistoryEntry("AI 去背", doc.Bounds,
                    undo: d =>
                    {
                        lock (d.SyncRoot)
                        {
                            layer.SetEffects(effectsBefore);
                            foreach (var el in elementsBefore) layer.AddElement(el);
                        }
                        layer.InvalidateAll();
                    },
                    redo: d =>
                    {
                        lock (d.SyncRoot)
                        {
                            layer.SetEffects([]);
                            foreach (var el in elementsBefore) layer.RemoveElement(el.Id);
                        }
                        layer.InvalidateAll();
                    });
                historyEntry = pixelEntry != null
                    ? new CompositeHistoryEntry("AI 去背", pixelEntry, stateEntry)
                    : stateEntry;
            }
            // 離開文件鎖才 Push：這裡是背景執行緒，鎖內 Push 的順序（SyncRoot → 歷史鎖）
            // 與 Undo（歷史鎖 → SyncRoot）相反，兩邊撞上就互相卡死
            session.History.Push(historyEntry);
            session.EraseBaseline.AfterRemoval(original, layer, session.History);
            original = null;
            layer.InvalidateAll();
            return true;
        }
        catch
        {
            Rollback();
            throw;
        }
        finally
        {
            before.Dispose();
            original?.Dispose();
        }

        // 框選只該決定留哪裡，不該影響認不認得出主體：框得緊時少了周圍的線索，白帽子這種會缺一塊
        // （使用者 2026-12-22 回報）。所以整張再看一次，把框內漏掉的補回來。
        // 不能只往外擴一圈：那又是另一種構圖，一樣會看錯；跟整張比，框選才不會比不框選差
        byte[] SegmentIn(uint[] inside, SKRectI rect, uint[]? wide, SKRectI wideRect)
        {
            var found = segment(inside, rect.Width, rect.Height, ct);
            if (wide == null) return found;
            var wideMask = segment(wide, wideRect.Width, wideRect.Height, ct);
            var same = new byte[found.Length];
            for (var y = 0; y < rect.Height; y++)
                wideMask.AsSpan((y + rect.Top - wideRect.Top) * wideRect.Width + rect.Left - wideRect.Left, rect.Width)
                    .CopyTo(same.AsSpan(y * rect.Width));
            MaskCleanup.AddMissing(found, same, rect.Width, rect.Height);
            return found;
        }

        void Rollback()
        {
            lock (doc.SyncRoot)
            {
                foreach (var idx in TileIndex.CoveringRect(affected))
                    layer.Surface.RestoreTile(idx, before.GetTile(idx));
                // 像素放回去了：去背前的原始來源接回去（平面化算出的那份就不要了）
                var restore = sourceOriginal ?? layer.PixelSource;
                if (restore != null)
                {
                    if (!ReferenceEquals(layer.PixelSource, restore)) layer.TakePixelSource();
                    restore.Revision = layer.Surface.Revision;
                    layer.SetPixelSource(restore);
                }
                layer.SetEffects(effectsBefore);
                foreach (var el in elementsBefore)
                    if (layer.Elements.All(e => e.Id != el.Id)) layer.AddElement(el);
            }
            layer.InvalidateAll();
        }
    }

    /// <summary>premul 像素逐一乘上覆蓋度（就地）。</summary>
    private static void Multiply(uint[] pixels, byte[] coverage)
    {
        for (var i = 0; i < pixels.Length; i++)
            if (coverage[i] != 255) pixels[i] = LayerPixelSource.ScalePremul(pixels[i], coverage[i]);
    }

    private static SKRectI Union(SKRectI a, SKRectI b) =>
        a.IsEmpty ? b : b.IsEmpty ? a : SKRectI.Union(a, b);

    /// <summary>讀 rect（圖層座標）的 premul BGRA 像素；沒有 tile 的地方是 0。</summary>
    internal static unsafe uint[] ReadRegion(TileSurface surface, SKRectI rect)
    {
        var pixels = new uint[rect.Width * rect.Height];
        foreach (var idx in TileIndex.CoveringRect(rect))
        {
            var tile = surface.GetTileForRead(idx);
            if (tile == null) continue;
            var tileRect = idx.ToPixelRect();
            var inter = SKRectI.Intersect(tileRect, rect);
            if (inter.Width <= 0 || inter.Height <= 0) continue;
            var src = (uint*)tile.Pixels;
            for (var y = inter.Top; y < inter.Bottom; y++)
            {
                var srcRow = src + (y - tileRect.Top) * Tile.Size + (inter.Left - tileRect.Left);
                new ReadOnlySpan<uint>(srcRow, inter.Width)
                    .CopyTo(pixels.AsSpan((y - rect.Top) * rect.Width + (inter.Left - rect.Left), inter.Width));
            }
        }
        return pixels;
    }

    /// <summary>讀選取在 rect（圖層座標）內的覆蓋度；選取本身是 doc 座標，差一個圖層位移。</summary>
    internal static byte[] ReadCoverage(Selections.SelectionMask selection, SKRectI rect, SKPointI layerOffset)
    {
        var cov = new byte[rect.Width * rect.Height];
        for (var y = 0; y < rect.Height; y++)
        {
            var docY = rect.Top + y + layerOffset.Y;
            for (var x = 0; x < rect.Width; x++)
                cov[y * rect.Width + x] = selection.CoverageAt(rect.Left + x + layerOffset.X, docY);
        }
        return cov;
    }

    /// <summary>把 keep（圖層座標）以外的所有像素清成透明；整個 tile 都在外面就直接移除。</summary>
    private static unsafe void ClearOutside(TileSurface surface, SKRectI keep)
    {
        foreach (var idx in TileIndex.CoveringRect(surface.ContentBounds))
        {
            if (surface.GetTileForRead(idx) == null) continue;
            var tileRect = idx.ToPixelRect();
            var inter = SKRectI.Intersect(tileRect, keep);
            if (inter.Width <= 0 || inter.Height <= 0)
            {
                surface.RemoveTile(idx);
                continue;
            }
            if (inter == tileRect) continue; // 整塊都在保留範圍內
            var tile = surface.GetTileForWrite(idx);
            var px = (uint*)tile.Pixels;
            for (var y = tileRect.Top; y < tileRect.Bottom; y++)
            {
                var row = px + (y - tileRect.Top) * Tile.Size;
                if (y < inter.Top || y >= inter.Bottom)
                {
                    new Span<uint>(row, Tile.Size).Clear();
                    continue;
                }
                if (inter.Left > tileRect.Left)
                    new Span<uint>(row, inter.Left - tileRect.Left).Clear();
                if (inter.Right < tileRect.Right)
                    new Span<uint>(row + (inter.Right - tileRect.Left), tileRect.Right - inter.Right).Clear();
            }
            if (tile.IsBlank()) surface.RemoveTile(idx);
        }
    }

    /// <summary>把 rect（圖層座標）的像素整塊換成 <paramref name="pixels"/>（premul；0 就是透明）。</summary>
    internal static unsafe void WriteRegion(TileSurface surface, SKRectI rect, uint[] pixels)
    {
        foreach (var idx in TileIndex.CoveringRect(rect))
        {
            var tileRect = idx.ToPixelRect();
            var inter = SKRectI.Intersect(tileRect, rect);
            if (inter.Width <= 0 || inter.Height <= 0) continue;
            var tile = surface.GetTileForWrite(idx);
            var dst = (uint*)tile.Pixels;
            for (var y = inter.Top; y < inter.Bottom; y++)
            {
                var row = dst + (y - tileRect.Top) * Tile.Size + (inter.Left - tileRect.Left);
                pixels.AsSpan((y - rect.Top) * rect.Width + (inter.Left - rect.Left), inter.Width)
                    .CopyTo(new Span<uint>(row, inter.Width));
            }
            if (tile.IsBlank()) surface.RemoveTile(idx);
        }
    }
}
