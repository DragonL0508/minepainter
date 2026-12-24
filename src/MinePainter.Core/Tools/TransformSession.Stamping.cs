using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.Tools;

/// <summary>
/// 蓋章：把「原始像素 × 累積矩陣」重取樣進圖層。分三段走 ——
/// 定下要蓋什麼（<see cref="PlanStamp"/>）→ 算（<see cref="RenderStamp"/>，不碰圖層、不握鎖）→
/// 換進圖層（<see cref="LandStamp"/>，鎖內只換指標）。
///
/// 拆開是為了大圖：8000×4501 放大 1.5 倍要重取樣 8100 萬像素，全部核心一起算也要兩百多毫秒。
/// 握著文件鎖算，畫面與合成器就跟著停；在介面執行緒算，放開滑鼠就頓一下。
/// 所以手勢放開後丟到背景算（<see cref="EndGesture"/> 的 defer），這段期間畫面照舊由覆疊代表。
/// </summary>
public sealed partial class TransformSession
{
    /// <summary>一章的全部輸入。建好之後與 session 的現況無關，哪條執行緒算都一樣。</summary>
    private sealed record StampPlan(SKMatrix Matrix, float Sx, float Sy, float Rot, SKRect Target,
        SKPoint[]? Quad, WarpMesh? Warp, bool High, StampArea[] Areas);

    /// <summary><paramref name="Bounds"/>＝蓋到的 doc 範圍（Offset=Base 基準）；空的＝這一層沒有像素。</summary>
    private readonly record struct StampArea(TransformItem Item, SKMatrix Pixels, SKRectI Bounds, SKFilterQuality Quality);

    private sealed record PendingStamp(StampPlan Plan, Task<TileStamp?[]> Work, CancellationTokenSource Cancel);

    private PendingStamp? _pending;

    /// <summary>縮放/旋轉變了：位移歸零、以累積矩陣全量重蓋章。</summary>
    private void StampAll(bool preview)
    {
        var plan = PlanStamp(preview);
        LandStamp(plan, RenderStamp(plan, default));
    }

    private StampPlan PlanStamp(bool preview)
    {
        var (sx, sy) = Scales;
        var high = true;
        var areas = new StampArea[_items.Count];
        for (var i = 0; i < areas.Length; i++)
        {
            var item = _items[i];
            // 無損＝像素矩陣（含續接的前段）是整數平移：None 取樣、逐位元不變。
            // 續接時本輪就算是純平移，前段仍帶縮放/旋轉，得照常重取樣。彎曲一律重取樣。
            var pm = PixelMatrixOf(item);
            var lossless = _warp == null && IsIntegerTranslation(pm);
            high &= lossless || !preview;
            var bounds = SKRectI.Empty;
            if (item.Pixels != null)
            {
                SKRect source = item.SrcBounds;
                bounds = SKRectI.Ceiling(
                    _warp != null ? _warp.Bounds // 曲面落在控制點凸包內
                    // 縮小過又去背（清掉四周）的圖層，框只貼著剩下的內容，來源卻還是整張原圖：
                    // 框外透明的部分一拉斜就跨過消失線，映射出來是十幾億格。內容一定在框內，算框就好
                    : _quad != null && !QuadGeometry.IsFarFromHorizon(pm, source) ? QuadGeometry.Bounds(_quad)
                    : pm.MapRect(source));
                bounds.Inflate(2, 2); // 重取樣的邊緣餘裕
            }
            areas[i] = new StampArea(item, pm, bounds,
                lossless ? SKFilterQuality.None : preview ? SKFilterQuality.Low : SKFilterQuality.High);
        }
        return new StampPlan(Matrix, sx, sy, Math.Abs(RotationDeg) < 0.01f ? 0f : RotationDeg, TargetRect,
            (SKPoint[]?)_quad?.Clone(), _warp, high, areas);
    }

    /// <summary>算出每一層的新像素；與 <see cref="StampPlan.Areas"/> 同序，沒有像素的層是 null。不可握著 Document.SyncRoot。</summary>
    private static TileStamp?[] RenderStamp(StampPlan plan, CancellationToken cancel)
    {
        var stamps = new TileStamp?[plan.Areas.Length];
        try
        {
            for (var i = 0; i < stamps.Length; i++)
            {
                var (item, matrix, bounds, quality) = plan.Areas[i];
                if (item.Pixels is not { } pixels) continue;
                var origin = item.BaseOffset;
                var layerRect = bounds;
                layerRect.Offset(-origin.X, -origin.Y);
                stamps[i] = TileStamp.Render(pixels, layerRect, canvas =>
                {
                    canvas.Translate(-origin.X, -origin.Y);
                    if (plan.Warp is { } warp)
                    {
                        warp.Draw(canvas, pixels, item.SrcBounds, matrix, quality);
                        return;
                    }
                    using var paint = new SKPaint { FilterQuality = quality, IsAntialias = quality != SKFilterQuality.None };
                    var m = matrix;
                    canvas.Concat(ref m);
                    canvas.DrawImage(pixels, item.SrcBounds.Left, item.SrcBounds.Top, paint);
                }, budgetBytes: AI.SystemMemory.SafeRequestBytes, cancel: cancel);
            }
            return stamps;
        }
        catch
        {
            foreach (var stamp in stamps) stamp?.Dispose();
            throw;
        }
    }

    /// <summary>把算好的一章換進圖層：遮色片、所有層的像素與物件在同一把鎖裡一起換，畫面不會看到換一半的樣子。</summary>
    private void LandStamp(StampPlan plan, TileStamp?[] stamps)
    {
        // 遮罩已在本 session 起點的文件座標；續接像素的前段矩陣不可重套。
        SKRect? frame = plan.Quad is { } quad ? QuadGeometry.Bounds(quad) : null;
        var masks = _startMasks.Select(s => (s.Layer, Mask: s.Mask.Transformed(plan.Matrix, plan.Warp, frame))).ToArray();
        lock (_doc.SyncRoot)
        {
            foreach (var (node, mask) in masks)
            {
                node.Mask = mask;
                node.InvalidateComposite(_doc.Bounds);
            }
            for (var i = 0; i < stamps.Length; i++)
            {
                var item = plan.Areas[i].Item;
                item.Layer.Offset = item.BaseOffset; // 蓋章一律以基準位移為準
                ClearPixelTiles(item.Layer);
                stamps[i]?.LandOn(item.Layer.Surface);
                foreach (var start in item.StartElements)
                {
                    if (item.Layer.FindElement(start.Id) != null)
                        item.Layer.ReplaceElement(TransformedElement(item, start, plan.Matrix, plan.Sx, plan.Sy));
                }
            }
        }

        var oldDelta = OffsetDelta;
        OffsetDelta = SKPointI.Empty;
        _stampedParams = (plan.Sx, plan.Sy, plan.Rot, plan.Target.Width, plan.Target.Height);
        _stampedOrigin = new SKPoint(plan.Target.Left, plan.Target.Top);
        _stampedQuad = plan.Quad;
        _stampedWarp = plan.Warp;
        _stampedHigh = plan.High;
        _pixelsStamped = true;

        foreach (var (item, _, bounds, _) in plan.Areas) Repaint(item, oldDelta, bounds);
    }

    /// <summary>
    /// 位移歸零、像素換到 <paramref name="bounds"/> 之後要重畫的範圍。舊內容要算兩處：畫面上搬過去的地方，
    /// 以及搬之前的地方 —— 搬移不動效果快取（它是圖層座標），位移一歸零它就回到那裡，
    /// 漏掉的話舊的外框／陰影會一直留在畫面上，匯出也有。
    /// </summary>
    private static void Repaint(TransformItem item, SKPointI oldDelta, SKRectI bounds)
    {
        var dirty = bounds;
        foreach (var old in new[] { OffsetRect(item.LastStamp, oldDelta), item.LastStamp })
        {
            if (!old.IsEmpty) dirty = dirty.IsEmpty ? old : SKRectI.Union(dirty, old);
        }
        if (!dirty.IsEmpty) item.Layer.Invalidate(dirty);
        item.LastStamp = bounds;
    }

    /// <summary>
    /// 手勢結束：補一次 High 蓋章（覆疊殘影等合成器追上才收，不閃）；沒走覆疊就照舊補 High。
    /// </summary>
    /// <param name="defer">
    /// 在背景算，馬上返回；算好之後由 <see cref="LandFinishedStamp"/> 換進圖層。
    /// 只有每幀都會呼叫它的介面可以用（<see cref="EditorSession.DeferStamping"/>）。
    /// </param>
    public void EndGesture(bool defer = false)
    {
        if (_disposed) return;
        if (!_gestureOverlay)
        {
            Apply(preview: false);
            return;
        }

        if (IsIdentity)
        {
            _gestureOverlay = false;
            HandOver(() =>
            {
                _elementPreviews.Unfreeze();
                RestoreOriginal();
            });
            return;
        }

        var plan = PlanStamp(preview: false);
        // 覆疊畫在最上面的那種（見 _liveOverlay）手勢中圖層的像素是拿掉的：要當場補回去，不能讓自動備份撞見空圖層
        if (defer && _liveOverlay)
        {
            var cancel = new CancellationTokenSource();
            _pending = new PendingStamp(plan, Task.Run(() => RenderStamp(plan, cancel.Token), cancel.Token), cancel);
            _gestureOverlay = false;
            return;
        }
        // 算不出來（放大到記憶體不夠）就在這裡丟出去，手勢還留著：覆疊照樣跟著走、Esc 有效、下次落地再算一次
        var stamps = RenderStamp(plan, default);
        _gestureOverlay = false;
        LandGesture(plan, stamps);
    }

    /// <summary>每幀：背景那一章算好了就換進圖層。算不出來回傳原因（不在幀回呼裡丟例外），變形留在使用者手上。</summary>
    internal Exception? LandFinishedStamp()
    {
        if (_pending is not { Work.IsCompleted: true }) return null;
        try
        {
            FinishStamp();
            return null;
        }
        catch (Exception ex)
        {
            return ex.GetBaseException();
        }
    }

    /// <summary>
    /// 放開之後還在背景算的那一章：等它算完、換進圖層。沒有就什麼都不做。
    /// 要讀這一層的像素、或要動圖層之前都得先過這裡。不可握著 Document.SyncRoot。
    /// </summary>
    public void FinishStamp()
    {
        if (_pending is not { } pending) return;
        _pending = null;
        TileStamp?[] stamps;
        try
        {
            stamps = pending.Work.GetAwaiter().GetResult();
        }
        catch
        {
            _gestureOverlay = true; // 當作還沒放開（見 EndGesture）：先當成放開的話，變形會跟著這個例外一起不見
            throw;
        }
        LandGesture(pending.Plan, stamps);
    }

    /// <summary>背景那一章不要了：等它停手才返回，之後才能釋放原始像素。</summary>
    private void DropStamp()
    {
        if (_pending is not { } pending) return;
        _pending = null;
        pending.Cancel.Cancel();
        Task.WaitAny(pending.Work); // 不用 Wait：被取消、算壞都不必理會，反正不要了
        if (!pending.Work.IsCompletedSuccessfully) return;
        foreach (var stamp in pending.Work.Result) stamp?.Dispose();
    }

    private void LandGesture(StampPlan plan, TileStamp?[] stamps) => HandOver(() =>
    {
        _elementPreviews.Unfreeze(); // 先放回原件再落地，才得到正確的位置
        LandStamp(plan, stamps);
    });

    /// <summary>
    /// 手勢收尾：<paramref name="land"/> 把圖層換成放開後的樣子，覆疊繼續頂到畫面接得上為止（<see cref="CollectOverlay"/>）。
    /// </summary>
    private void HandOver(Action land)
    {
        if (_liveOverlay)
        {
            var moved = OffsetDelta != SKPointI.Empty; // land 會把位移歸零
            // 換像素、關掉舊效果、宣布換好了要在同一把鎖：中間插進一張代理的話，畫出來的是舊位置
            lock (_doc.SyncRoot)
            {
                land();
                // 扭曲中的文字拍不成快照，沒有覆疊可以交接。照樣立起來的話沒有人收：
                // 重設之後的手勢以為覆疊還在、不再拍快照，每一步都得重算整串效果
                _handoverReady = _overlay != null;
                // 提早收工（Enter、換工具）時覆疊會馬上消失：效果還沒重算完的話，
                // 寧可先看到還沒套效果的新位置，也不要效果快取裡舊位置的那份
                foreach (var node in NodesWithEffects())
                {
                    // 沒有覆疊頂著的，舊效果留到新的算好；但這一輪先搬過的話，它會跳回搬之前的位置，不能留
                    if (IsOverlaid(node) || (moved && node is RasterLayer)) node.FxCache.ShowPlain();
                }
            }
            return;
        }

        // 交接的範圍要含物件快照的落點：合成器把那塊畫好之前，快照得繼續頂著（不然會閃一下）
        var elementHandover = ElementHandoverRegion();
        land();
        foreach (var item in _items)
        {
            if (item.ElementPreview == null) continue;
            item.Layer.Invalidate(elementHandover); // 舊位置與新位置都要重畫
        }
        PublishOverlay(handingOver: true, elementHandover);
    }

    /// <summary>
    /// 這個節點現在的樣子由覆疊代表。透視／彎曲中的文字拍不成快照，沒有東西頂著，
    /// 舊效果一關，放開的瞬間外框就會整個消失一下。
    /// </summary>
    private bool IsOverlaid(LayerNode node) => _overlay is { } overlay && node switch
    {
        RasterLayer raster => overlay.ItemOf(raster) != null,
        GroupLayer group => overlay.IsInside(group),
        _ => false,
    };
}
