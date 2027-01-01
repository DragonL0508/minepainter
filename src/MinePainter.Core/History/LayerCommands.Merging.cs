using MinePainter.Core.Compositing;
using MinePainter.Core.Documents;
using MinePainter.Core.Effects;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using MinePainter.Core.Vectors;
using SkiaSharp;

namespace MinePainter.Core.History;

/// <summary>
/// 把好幾份內容烘成一份像素：向下合併、平面化文字、平面化整張影像。
/// 都直接合成進目的格、格與格平行，不先拼成一整張；握著 SyncRoot，所以只能用 <see cref="CompositeWorkers"/>。
/// </summary>
public static partial class LayerCommands
{
    /// <summary>
    /// 向下合併：把上層照畫面上的樣子（效果、遮色片、混合模式、不透明度）烘進下層，
    /// 下層自己的混合模式與不透明度保持不變（相對於更下方圖層的關係不該改變）。
    /// 上層的效果還沒算完的話會等它，別在介面執行緒上呼叫。
    /// </summary>
    public static bool MergeLayerDown(Document doc, HistoryManager history, RasterLayer source)
    {
        var parent = source.Parent;
        if (parent == null) return false;
        var index = parent.IndexOf(source);
        if (index <= 0) return false;
        if (parent.Children[index - 1] is not RasterLayer target) return false;
        LayerEffectRenderer.RenderLayerNow(doc, source);

        // 合併結果一定是純像素圖層（文字圖層不變式）：下層自己的文字先烙進像素，
        // 上層的像素與文字再以上層的混合模式／不透明度烘上去；文字物件不搬家。
        TileDeltaEntry? pixelEntry;
        IHistoryEntry removeEntry;
        VectorElement[] targetElements;
        lock (doc.SyncRoot)
        {
            using var before = target.Surface.Snapshot();
            targetElements = target.Elements.ToArray();
            var affected = MergeInto(source, target, targetElements);
            pixelEntry = affected.IsEmpty
                ? null
                : TileDeltaEntry.Capture("合併圖層", target, before, affected);
            target.Name = target.Name; // 文字快不在了：把上面的字留下來當名字
            foreach (var element in targetElements) target.RemoveElement(element.Id);
            removeEntry = RemoveEntry(doc, source, "移除已合併圖層", next: target);
        }

        var elementEntry = new ActionHistoryEntry("合併物件", SKRectI.Empty,
            undo: _ =>
            {
                foreach (var element in targetElements) target.AddElement(element);
            },
            redo: _ =>
            {
                foreach (var element in targetElements) target.RemoveElement(element.Id);
            });

        history.Push(pixelEntry != null
            ? new CompositeHistoryEntry("向下合併圖層", pixelEntry, elementEntry, removeEntry)
            : new CompositeHistoryEntry("向下合併圖層", elementEntry, removeEntry));
        target.InvalidateAll();
        return true;
    }

    /// <summary>
    /// 把 target 自己的文字、再把 source 的像素與文字（含 source 的 opacity/blend）畫進 target 像素；
    /// 回傳受影響範圍（target 圖層座標）。
    /// </summary>
    private static SKRectI MergeInto(RasterLayer source, RasterLayer target, VectorElement[] targetElements)
    {
        var area = source.DisplayContentBounds; // 文件座標，像素、文字、效果長出去的部分都在內
        foreach (var el in targetElements)
        {
            if (el.Bounds.IsEmpty) continue;
            area = area.IsEmpty ? el.Bounds : SKRectI.Union(area, el.Bounds);
        }
        if (area.IsEmpty) return SKRectI.Empty;

        area.Offset(-target.Offset.X, -target.Offset.Y);
        var sourceElements = source.EffectsRendered ? [] : source.Elements.ToArray(); // 套過效果的那份已經含文字
        var cells = TileIndex.CoveringRect(area).ToArray();
        CompositeWorkers.Run(cells.Length, i => MergeCell(source, sourceElements, target, targetElements, cells[i]));
        return area;
    }

    private static void MergeCell(RasterLayer source, VectorElement[] sourceElements,
        RasterLayer target, VectorElement[] targetElements, TileIndex idx)
    {
        var cell = idx.ToPixelRect();
        cell.Offset(target.Offset.X, target.Offset.Y); // 這一格在文件上的位置
        var onSource = cell;
        onSource.Offset(-source.Offset.X, -source.Offset.Y);
        var coverage = TileCompositing.ClassifyMask(source.Mask, cell);
        var masked = coverage == TileCompositing.MaskCoverage.Empty; // 整格被遮掉：上層在這裡等於沒有東西
        // 落在這格上的來源 tile（最多 4 格）；全掃的話兩張 4K 滿版圖層合併是六萬多次建圖，都在鎖內
        var tiles = masked ? [] : TileIndex.CoveringRect(onSource).Where(s => source.DisplaySurface.GetTileForRead(s) != null).ToArray();
        var below = targetElements.Where(el => el.Bounds.IntersectsWith(cell)).ToArray();
        var above = masked ? [] : sourceElements.Where(el => el.Bounds.IntersectsWith(cell)).ToArray();
        if (tiles.Length + below.Length + above.Length == 0) return; // 沒東西落在這格：別建空 tile（會白進 undo）

        var tile = target.Surface.GetTileForWrite(idx);
        using (var surface = SKSurface.Create(Tile.Info, tile.Pixels, Tile.RowBytes))
        {
            var canvas = surface.Canvas;
            canvas.Translate(-cell.Left, -cell.Top);

            // 1) 下層自己的文字（原本就合成在它像素之上）
            foreach (var el in below) el.Render(canvas);

            // 2) 上層。遮色片與限制通道跟合成器同一套：先留一份畫之前的樣子，畫完再套回去
            var needsBackdrop = source.RestrictedChannels != 0 || coverage == TileCompositing.MaskCoverage.Partial;
            var backdrop = needsBackdrop ? TileCompositing.ReadCompositePixels(surface) : null;
            try
            {
                DrawMerged(source, tiles, above, surface, cell);
                canvas.ResetMatrix();
                if (backdrop != null) TileCompositing.RestoreChannels(surface, backdrop, source.RestrictedChannels, source.Mask, cell);
            }
            finally
            {
                backdrop?.Release();
            }
            canvas.Flush();
        }
        if (tile.IsBlank()) target.Surface.RemoveTile(idx);
    }

    /// <summary>
    /// 上層（像素＋文字）以自己的 opacity/blend 整體疊到這一格上。有文字的格要先畫在隔離層，
    /// 文字與像素重疊處才不會算兩次；Skia 沒有的混合模式先畫到暫存 tile，再由 CustomBlend 疊上去。
    /// </summary>
    private static void DrawMerged(RasterLayer source, TileIndex[] tiles, VectorElement[] above, SKSurface surface, SKRectI cell)
    {
        using var paint = new SKPaint
        {
            Color = SKColors.White.WithAlpha((byte)(source.Opacity * 255)),
            BlendMode = source.BlendMode.ToSkia(),
        };
        var canvas = surface.Canvas;
        var custom = CustomBlend.IsCustom(source.BlendMode);
        var isolate = !custom && above.Length > 0;
        using var scratch = custom ? SKSurface.Create(Tile.Info) : null;
        var into = scratch?.Canvas ?? canvas;
        if (custom)
        {
            into.Clear(SKColors.Transparent);
            into.Translate(-cell.Left, -cell.Top); // 與 canvas 同一套座標
        }
        else if (isolate) canvas.SaveLayer(paint);
        foreach (var s in tiles)
        {
            var at = s.ToPixelRect();
            using var pixmap = source.DisplaySurface.GetTileForRead(s)!.AsPixmap();
            using var image = SKImage.FromPixels(pixmap);
            into.DrawImage(image, at.Left + source.Offset.X, at.Top + source.Offset.Y, custom || isolate ? null : paint);
        }
        foreach (var el in above) el.Render(into);
        if (custom)
        {
            into.Flush();
            using var content = scratch!.Snapshot();
            CustomBlend.DrawImage(surface, content, 0, 0, source.Opacity, source.BlendMode);
        }
        else if (isolate) canvas.Restore();
    }

    /// <summary>
    /// 把圖層上的文字物件烙成像素（PS 的「點陣化文字」）：文字畫進本層像素、物件移除，
    /// 單一步 undo（像素差異 + 物件放回）。沒有文字物件回傳 false。
    /// 文字物件本來就在像素之上合成，直接以 SrcOver 畫上去結果與原本畫面相同。
    /// </summary>
    public static bool FlattenText(Document doc, HistoryManager history, RasterLayer layer)
    {
        VectorElement[] elements;
        TileDeltaEntry? pixelEntry;
        SKRectI docRect;
        lock (doc.SyncRoot)
        {
            elements = layer.Elements.ToArray();
            if (elements.Length == 0) return false;

            using var before = layer.Surface.Snapshot();
            var layerRect = RasterizeElementsLocked(layer, elements);
            docRect = layerRect.IsEmpty ? SKRectI.Empty : new SKRectI(
                layerRect.Left + layer.Offset.X, layerRect.Top + layer.Offset.Y,
                layerRect.Right + layer.Offset.X, layerRect.Bottom + layer.Offset.Y);
            pixelEntry = layerRect.IsEmpty ? null : TileDeltaEntry.Capture("平面化文字", layer, before, layerRect);

            foreach (var el in elements) layer.RemoveElement(el.Id);
        }

        var elementEntry = new ActionHistoryEntry("移除文字物件", docRect,
            undo: _ =>
            {
                foreach (var el in elements) layer.AddElement(el); // 依原順序放回，疊放次序不變
            },
            redo: _ =>
            {
                foreach (var el in elements) layer.RemoveElement(el.Id);
            });

        history.Push(pixelEntry != null
            ? new CompositeHistoryEntry("平面化文字", pixelEntry, elementEntry)
            : elementEntry);
        if (!docRect.IsEmpty) layer.Invalidate(docRect);
        return true;
    }

    /// <summary>
    /// 把物件以 SrcOver 畫進圖層像素（不移除物件、不記 history；在 SyncRoot 內）。
    /// 回傳受影響範圍（圖層座標；沒有物件範圍時為 Empty）。
    /// </summary>
    internal static SKRectI RasterizeElementsLocked(RasterLayer layer, IReadOnlyList<VectorElement> elements)
    {
        layer.Name = layer.Name; // 文字快不在了：把上面的字留下來當名字
        var area = SKRectI.Empty;
        foreach (var el in elements)
        {
            if (el.Bounds.IsEmpty) continue;
            area = area.IsEmpty ? el.Bounds : SKRectI.Union(area, el.Bounds);
        }
        if (area.IsEmpty) return SKRectI.Empty;

        var offset = layer.Offset;
        area.Offset(-offset.X, -offset.Y);
        var cells = TileIndex.CoveringRect(area).ToArray();
        CompositeWorkers.Run(cells.Length, i =>
        {
            var cell = cells[i].ToPixelRect();
            cell.Offset(offset.X, offset.Y); // 這一格在文件上的位置
            // 沒有文字碰到的格子不要建（空 tile 也會進 undo 記錄）
            var here = elements.Where(el => el.Bounds.IntersectsWith(cell)).ToArray();
            if (here.Length == 0) return;

            var tile = layer.Surface.GetTileForWrite(cells[i]);
            using (var surface = SKSurface.Create(Tile.Info, tile.Pixels, Tile.RowBytes))
            {
                surface.Canvas.Translate(-cell.Left, -cell.Top);
                foreach (var el in here) el.Render(surface.Canvas);
                surface.Canvas.Flush();
            }
            if (tile.IsBlank()) layer.Surface.RemoveTile(cells[i]);
        });
        return area;
    }

    /// <summary>
    /// 平面化：把整份文件合成成單一圖層，取代原本的所有節點。
    /// undo 只要把舊的節點清單放回去（零像素拷貝）。
    /// </summary>
    public static bool Flatten(Document doc, HistoryManager history)
    {
        List<LayerNode> oldChildren = [];
        lock (doc.SyncRoot)
        {
            if (doc.Root.Children.Count <= 1 && doc.Root.Children.FirstOrDefault() is RasterLayer { HasElements: false })
                return false; // 已經是單一純點陣圖層
        }

        var flattened = new RasterLayer { Name = "背景" };
        flattened.ReplaceSurface(TileCompositing.RenderToSurface(doc));

        void ApplyFlatten()
        {
            lock (doc.SyncRoot)
            {
                oldChildren = [.. doc.Root.Children]; // 換上去這一刻才記：合成期間圖層清單變了，復原才對得上
                while (doc.Root.Children.Count > 0) doc.Root.RemoveAt(doc.Root.Children.Count - 1);
                doc.Root.Add(flattened);
                doc.ActiveLayer = flattened;
            }
        }

        void RestoreLayers()
        {
            lock (doc.SyncRoot)
            {
                doc.Root.Remove(flattened);
                foreach (var child in oldChildren) doc.Root.Add(child);
                doc.ActiveLayer = oldChildren.LastOrDefault();
            }
        }

        ApplyFlatten();
        history.Push(new ActionHistoryEntry("平面化", doc.Bounds,
            undo: _ => RestoreLayers(),
            redo: _ => ApplyFlatten(),
            memoryCost: undone => undone
                ? ContentDraft.CostOf(flattened)
                : oldChildren.Sum(node => ContentDraft.CostOf(node)),
            // 不在文件上的那一邊從此回不來：復原過就是平面化的結果，沒復原就是原本那些圖層
            onDispose: undone =>
            {
                foreach (var node in undone ? [flattened] : oldChildren)
                    if (node.Document == null) DisposeSubtree(node);
            }));
        return true;
    }
}
