using MinePainter.Core.History;
using MinePainter.Core.Layers;
using SkiaSharp;

namespace MinePainter.Core.Tools;

/// <summary>落地之後原始高清像素歸誰、留哪一份（README 鐵律 5）：掛回圖層、跟著復原走、取消時放回去。</summary>
public sealed partial class TransformSession
{
    /// <summary>
    /// 落地後把「最初的原始像素 × 到目前為止的累積映射」掛回各個圖層（<see cref="LayerPixelSource"/>）：
    /// 之後不論隔多久、做過多少別的事、甚至存檔重開，只要沒有直接改到這層像素，
    /// 再變形都是從原始高清重取樣 —— 縮小落地後再拉大不會糊。
    /// 須在 <see cref="BuildCommit"/> 之後呼叫；像素的擁有權移交給圖層。
    /// </summary>
    internal void PublishPixelSources()
    {
        if (_disposed) return;
        if (!_pixelsStamped) return; // 像素沒被重取樣過（純平移）：原有的來源照舊有效

        // 彎曲不是矩陣、整數平移本來就無損 —— 兩種都沒有「保留原始」的價值，
        // 但像素已經被重蓋過，舊的來源對不上了，得清掉。
        var warped = _warp != null && IsWarpChanged;

        // 落地後 layer.Offset = BaseOffset + OffsetDelta，而 Matrix 是從（含位移的）TargetRect 算的，
        // 兩者指向同一個 doc 位置 —— 下一輪以 BaseOffset = 目前 Offset 蓋章，Pre 直接用 PixelMatrix 即可。
        // 四角模式落地後，下一輪的框是變形結果的外接矩形（PS 也一樣），角度視為 0（已烙進像素矩陣）
        var rect = _quad != null ? FrameRect : TargetRect;
        var rotation = _quad != null ? 0f : RotationDeg;

        foreach (var item in _items)
        {
            var layer = item.Layer;
            var pm = PixelMatrixOf(item);
            var bounds = item.SrcBounds;
            // 去背過的圖四周還是原圖的透明邊，拉斜之後那圈會伸進消失線：之後每次變形、開檔都拿整張去映射，
            // 外框是天文數字。內容都在框裡，只留那一塊（多幾個像素給邊緣取樣）
            var crop = _quad != null && !QuadGeometry.IsFarFromHorizon(pm, bounds);
            if (crop)
            {
                var inside = SKRectI.Ceiling(QuadGeometry.SourceOf(_quad, pm));
                inside.Inflate(4, 4);
                bounds = SKRectI.Intersect(bounds, inside);
            }
            if (warped || IsIntegerTranslation(pm) || item.Pixels is not { } pixels || bounds.IsEmpty ||
                !QuadGeometry.IsFarFromHorizon(pm, bounds))
            {
                layer.SetPixelSource(null);
                continue;
            }
            if (crop)
            {
                // 裁下來的是新的一張；整張的那份照舊歸這一輪（或復原步驟）管
                var part = bounds;
                part.Offset(-item.SrcBounds.Left, -item.SrcBounds.Top);
                layer.SetPixelSource(pixels.Subset(part) is { } cropped
                    ? new LayerPixelSource(cropped, bounds, pm, layer.Offset, rect, rotation, ResetSize, layer.Surface.Revision)
                    : null);
                continue;
            }
            // 借用中的那份就是同一張影像：先 Detach 讓舊來源別把它釋放掉
            item.Borrowed?.Detach();
            layer.SetPixelSource(new LayerPixelSource(pixels, item.SrcBounds, pm, layer.Offset,
                rect, rotation, ResetSize, layer.Surface.Revision));
            item.Pixels = null;      // 擁有權移交給圖層
            item.OwnsPixels = false;
        }
    }

    /// <summary>
    /// 落地前各層「變形前」的原始來源（續接時借來的那份）；沒有的是 null。
    /// 落地時影像的擁有權會交給新掛上去的那份（<see cref="PublishPixelSources"/> 把這份 Detach）。
    /// </summary>
    internal LayerPixelSource?[] SourcesBeforeCommit() => [.. _items.Select(i => i.Borrowed)];

    /// <summary>
    /// 讓 undo／redo 連原始來源一起換（README 鐵律 5）。以前變形的步驟只有像素差異，
    /// 復原之後來源對不上被丟掉 —— 快速模式下輸出就改拿代理像素放大。
    /// 在 <see cref="PublishPixelSources"/> 之後呼叫。
    /// </summary>
    internal IHistoryEntry WithSourceSwap(IHistoryEntry entry, LayerPixelSource?[] before)
    {
        if (!_pixelsStamped) return entry; // 純平移：來源沒換
        for (var i = 0; i < _items.Count; i++)
        {
            var layer = _items[i].Layer;
            var after = layer.PixelSource;
            if (before[i] == null && after == null) continue;
            entry = new PixelSourceSwapEntry(entry, layer, before[i], after);
        }
        return entry;
    }

    /// <summary>
    /// 像素還原成開始時的樣子之後，把借來的原始像素原封不動掛回圖層。
    /// 還原會動到像素（版本號變了），不重掛的話原本的來源會被判定失效、之後拉大就糊了。
    /// </summary>
    private void RepublishBorrowedSources()
    {
        foreach (var item in _items)
        {
            if (item.Borrowed is not { } source) continue;
            source.Revision = item.Layer.Surface.Revision;
            item.Layer.SetPixelSource(source);
        }
    }
}
