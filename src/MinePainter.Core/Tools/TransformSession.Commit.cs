using MinePainter.Core.Effects;
using MinePainter.Core.History;
using MinePainter.Core.Layers;
using MinePainter.Core.Vectors;
using SkiaSharp;

namespace MinePainter.Core.Tools;

// 收尾：放棄就無損還原，落地就把整趟記成一步 undo。
public sealed partial class TransformSession
{
    /// <summary>到目前為止只搬過位置：像素與物件在圖層座標裡都沒動，搬回去時效果不必重算。</summary>
    private bool OnlyMoved => !_pixelsStamped && !_elementsReshaped && !IsMeshMode;

    private static void Move(RasterLayer layer, SKPointI offset, VectorElement[] elements)
    {
        layer.MoveTo(offset, elements);
        layer.InvalidateAppearance();
    }

    /// <summary>回到開始時的原狀：還原像素快照、位移與文字物件（無損）。</summary>
    public void RestoreOriginal()
    {
        if (_disposed) return;
        DropStamp();
        if (OnlyMoved)
        {
            GroupMotion.Together(_doc, MovingNodes, SKPointI.Empty - OffsetDelta, () =>
            {
                RestoreMasks();
                if (OffsetDelta == SKPointI.Empty) return;
                foreach (var item in _items) Move(item.Layer, item.BaseOffset, item.StartElements);
            });
            ResetStampStateToOriginal();
            return;
        }
        lock (_doc.SyncRoot) RestoreMasks();
        foreach (var item in _items)
        {
            var touchedPixels = _pixelsStamped;
            lock (_doc.SyncRoot)
            {
                item.Layer.Offset = item.BaseOffset;
                if (touchedPixels)
                {
                    ClearPixelTiles(item.Layer);
                    foreach (var (idx, tile) in item.Before.Tiles)
                        item.Layer.Surface.RestoreTile(idx, tile);
                }
                foreach (var start in item.StartElements)
                {
                    // 手勢中取消時原件根本沒動過：再換一次只是讓效果白白重算
                    if (item.Layer.FindElement(start.Id) is { } current && !ReferenceEquals(current, start))
                        item.Layer.ReplaceElement(start);
                }
            }

            if (touchedPixels || OffsetDelta != SKPointI.Empty) Repaint(item, OffsetDelta, item.StartBounds);
        }
        if (_pixelsStamped) RepublishBorrowedSources();
        ResetStampStateToOriginal();
    }

    private void RestoreMasks()
    {
        foreach (var (node, mask) in _startMasks)
        {
            node.Mask = mask;
            node.InvalidateComposite(_doc.Bounds);
        }
    }

    /// <summary>
    /// session 期間圖層的像素完全歸本 session 管（開始時的內容已全部提起），
    /// 清空 = 移除所有 tile。
    /// </summary>
    private static void ClearPixelTiles(RasterLayer layer)
    {
        if (layer.Surface.TileCount == 0) return;
        foreach (var idx in layer.Surface.Tiles.Keys.ToList())
            layer.Surface.RemoveTile(idx);
    }

    /// <summary>
    /// 落地：以 High 品質蓋最後一章（純平移已無損則不重蓋），回傳單一 undo 步驟
    /// （各層像素差異 + 位移 + 文字物件變更）。identity 時回傳 null（呼叫端直接還原）。
    /// </summary>
    internal IHistoryEntry? BuildCommit(string label)
    {
        if (IsIdentity && OffsetDelta == SKPointI.Empty) return null;
        Apply(preview: false);

        var entries = new List<IHistoryEntry>();
        foreach (var (node, original) in _startMasks)
        {
            var current = node.Mask;
            if (ReferenceEquals(original, current)) continue;
            entries.Add(new ActionHistoryEntry(label, _doc.Bounds,
                undo: _ => { node.Mask = original; node.InvalidateComposite(_doc.Bounds); },
                redo: _ => { node.Mask = current; node.InvalidateComposite(_doc.Bounds); }));
        }
        foreach (var item in _items)
        {
            var layer = item.Layer;
            var olds = item.StartElements;

            if (_pixelsStamped)
            {
                TileDeltaEntry? pixelEntry;
                lock (_doc.SyncRoot)
                {
                    var affected = item.StartBounds.IsEmpty ? item.LastStamp
                        : item.LastStamp.IsEmpty ? item.StartBounds
                        : SKRectI.Union(item.StartBounds, item.LastStamp);
                    var layerRect = new SKRectI(
                        affected.Left - item.BaseOffset.X, affected.Top - item.BaseOffset.Y,
                        affected.Right - item.BaseOffset.X, affected.Bottom - item.BaseOffset.Y);
                    pixelEntry = TileDeltaEntry.Capture(label, layer, item.Before, layerRect);
                }
                if (pixelEntry != null)
                {
                    entries.Add(pixelEntry);
                    object oldFrame = layer.PixelFrame, newFrame = new();
                    layer.PixelFrame = newFrame;
                    entries.Add(new ActionHistoryEntry(label, SKRectI.Empty,
                        undo: _ => layer.PixelFrame = oldFrame,
                        redo: _ => layer.PixelFrame = newFrame));
                }
            }

            // 純平移落在 Offset：記位移變更
            if (OffsetDelta != SKPointI.Empty)
            {
                var oldOffset = item.BaseOffset;
                var newOffset = new SKPointI(
                    item.BaseOffset.X + OffsetDelta.X, item.BaseOffset.Y + OffsetDelta.Y);
                if (OnlyMoved)
                {
                    VectorElement[] carried;
                    lock (_doc.SyncRoot)
                        carried = [.. olds.Select(start => layer.FindElement(start.Id)).OfType<VectorElement>()];
                    entries.Add(new ActionHistoryEntry(label, SKRectI.Empty,
                        undo: _ => Move(layer, oldOffset, olds),
                        redo: _ => Move(layer, newOffset, carried)));
                    continue;
                }
                entries.Add(new ActionHistoryEntry(label, SKRectI.Empty,
                    undo: _ => { layer.Offset = oldOffset; layer.InvalidateAll(); },
                    redo: _ => { layer.Offset = newOffset; layer.InvalidateAll(); }));
            }

            // 文字物件：舊/新成對記錄（同 Id 替換）
            if (olds.Length > 0)
            {
                var news = new VectorElement?[olds.Length];
                var changed = false;
                lock (_doc.SyncRoot)
                {
                    for (var i = 0; i < olds.Length; i++)
                    {
                        news[i] = layer.FindElement(olds[i].Id);
                        changed |= news[i] != null && !Equals(news[i], olds[i]);
                    }
                }
                if (changed)
                {
                    var pairs = olds.Zip(news).Where(p => p.Second != null)
                        .Select(p => (Old: p.First, New: p.Second!)).ToArray();
                    entries.Add(new ActionHistoryEntry(label, SKRectI.Empty,
                        undo: _ =>
                        {
                            foreach (var (o, _) in pairs) layer.ReplaceElement(o);
                        },
                        redo: _ =>
                        {
                            foreach (var (_, n) in pairs) layer.ReplaceElement(n);
                        }));
                }
            }
        }

        return entries.Count switch
        {
            0 => null,
            1 => entries[0],
            _ => new CompositeHistoryEntry(label, entries.ToArray()),
        };
    }
}
