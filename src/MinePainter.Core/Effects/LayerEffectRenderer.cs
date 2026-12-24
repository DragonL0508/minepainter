using MinePainter.Core.Documents;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.Effects;

/// <summary>
/// 把圖層效果堆疊算進快取：鎖內只抓來源與堆疊的快照，鎖外計算、連要寫回的 tile 都備好，鎖內過戶。
/// 平常由合成器的效果執行緒一份一份領（<see cref="RenderNext"/>）；匯出、拍快照時當場算（<see cref="RenderLayerNow"/>）。
/// 這個檔案管「輪到誰、算哪一塊」，計算與寫回在 LayerEffectRenderer.Compute.cs。
///
/// 失效邏輯（殘留像素的根本解）：來源在 D 變了，輸出會變的範圍是 D 外擴「總 margin」
/// （外框／陰影／光暈會把顏色畫到內容之外），所以**寫回範圍 = D + margin**、
/// 計算範圍 = 寫回範圍再 + margin；寫回範圍內沒算到的地方一律清成透明，
/// 舊內容搬走後留下的外框才不會殘留。有「整層來源」效果時整層重算，範圍以外的舊格一個都不留。
/// </summary>
public static partial class LayerEffectRenderer
{
    /// <summary>某層的效果快取剛寫回（背景執行緒、文件鎖外觸發）：GPU 畫面與縮圖不看合成器，靠它更新。</summary>
    public static event Action<LayerNode>? LayerRendered;

    /// <summary>
    /// 某一條效果算到一半炸掉（worker 執行緒上觸發）。那條效果會被略過、其餘照算，
    /// 畫面因此少了一層效果卻沒有任何提示 —— 使用者只看到「我的光暈怎麼不見了」。
    /// App 接這個事件記 log ＋ toast。同一條效果連續失敗只報一次（髒區重算會一直打到它），
    /// 算成功一次之後再失敗才會再報。
    /// </summary>
    public static event Action<LayerNode, LayerEffect, Exception>? EffectFailed;

    private static readonly HashSet<Guid> FailedEffectIds = new();

    private static void ReportFailure(LayerNode layer, LayerEffect entry, Exception ex)
    {
        lock (FailedEffectIds)
        {
            if (!FailedEffectIds.Add(entry.Id)) return;
        }
        EffectFailed?.Invoke(layer, entry, ex);
    }

    private static void ClearFailure(LayerEffect entry)
    {
        lock (FailedEffectIds) FailedEffectIds.Remove(entry.Id);
    }

    /// <summary>
    /// 立刻把畫面正在看的效果結果裡這一塊（doc 座標）清成透明，不等背景重算。
    ///
    /// 用在「物件被藏起來」的那一刻：拖曳中原件改由覆疊代表，可是快取裡還留著**上一份**
    /// 算好的樣子（含外框／陰影），而快取重算要幾百毫秒 —— 那段期間畫面上會同時有兩份文字
    /// （使用者 2026-09-05 回報）。清掉之後那一塊立刻空掉，正確內容照舊由背景補上。
    ///
    /// 範圍會往外加上整串效果的 margin：外框／光暈畫到內容之外，只清內容框會留下一圈殘影。
    /// 呼叫端須持有 Document.SyncRoot。
    /// </summary>
    public static void ClearCacheRegionLocked(LayerNode layer, SKRectI docRect)
    {
        var cache = layer.FxCache;
        if (docRect.IsEmpty) return;

        // 純文字層的傾斜等效果可能把像素移到原框以外；藏起唯一文字時，整份輸出都屬於它。
        if (layer is RasterLayer { Elements.Count: 1 } textLayer && textLayer.Surface.Tiles.Count == 0)
        {
            cache.ClearTiles();
            cache.DropProxy();
            return;
        }

        var margin = TotalMargin(layer);
        docRect.Inflate(margin + 1, margin + 1);
        cache.Patch(cache.Mark(), layer.EffectOffset, null, docRect, SKColors.White, SKBlendMode.DstOut);
        docRect.Offset(-layer.EffectOffset.X, -layer.EffectOffset.Y);
        cache.MarkDirty(docRect); // 正確內容還是要重算
    }

    /// <summary>
    /// 這份文件還有沒有效果要算（含已被取走、正在鎖外計算的）。
    /// 合成器靠它決定「現在合成出來的會不會是舊的效果」—— 會的話就等，
    /// 不然畫面會先閃過一版沒有效果／效果還在舊位置的樣子。自行取 SyncRoot。
    /// </summary>
    public static bool HasPendingWork(Document doc)
    {
        lock (doc.SyncRoot) return doc.Descendants().Any(n => n.HasActiveEffects && n.FxCache.Busy);
    }

    /// <summary>
    /// 領一份到期的工作算完。回傳多久（毫秒）之後才有下一份：0＝剛做完一份，馬上再來問；int.MaxValue＝沒有事。
    /// <paramref name="priority"/>＝畫面上看得到的範圍（doc 座標）：碰得到它的圖層先算。
    /// <paramref name="viewLevel"/>＝檢視用第幾階（見 <see cref="CanPreview"/>），-1＝畫面不看預覽，一律照算。
    /// <paramref name="ct"/> 被取消時丟 OperationCanceledException，算到一半的範圍會還回去。
    /// </summary>
    public static int RenderNext(Document doc, CancellationToken ct = default,
        GroupPixelReader? groupReader = null, SKRectI priority = default, int viewLevel = -1)
    {
        EffectJob? job;
        int wait;
        lock (doc.SyncRoot) job = TakeLocked(doc, null, priority, viewLevel, Environment.TickCount64, ct, out wait);
        if (job == null) return wait;
        try
        {
            Execute(doc, job, groupReader);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // 作廢（來源又變了）或算壞了：範圍已經還回去，到期再算。不該拖垮別的圖層
        }
        return 0;
    }

    /// <summary>
    /// 同步把某一層算到最新（烙印／匯出／拖曳快照前用），不管冷卻到了沒。
    /// 效果執行緒可能已經領走這層的工作、正在鎖外計算 —— 那就等它寫回，不然會拿到舊快取。
    /// </summary>
    public static void RenderLayerNow(Document doc, LayerNode layer, GroupPixelReader? groupReader = null)
    {
        while (true)
        {
            EffectJob? job;
            lock (doc.SyncRoot)
            {
                if (!layer.HasActiveEffects || layer.Document != doc) return;
                job = TakeLocked(doc, layer, default, -1, long.MaxValue, CancellationToken.None, out _);
                if (job == null)
                {
                    if (!layer.FxCache.Busy) return;
                    Monitor.Wait(doc.SyncRoot, 20); // 那一份寫回或作廢時會 PulseAll；逾時再檢查一次
                    continue;
                }
            }
            try
            {
                Execute(doc, job, groupReader);
            }
            catch (OperationCanceledException) when (job.Cancelled)
            {
                // 算的時候來源又變了：拿最新的再算一次
            }
        }
    }

    /// <summary>
    /// 同步把整份文件的效果堆疊算到最新（匯出／離線合成用）。
    /// 效果執行緒已領走、正在鎖外算的工作也會等它寫回，
    /// 否則 RenderComposite 會拿到「效果尚未套用」的基底像素（偶發）。
    /// </summary>
    public static void RenderAllNow(Document doc, GroupPixelReader? groupReader = null)
    {
        List<LayerNode> layers;
        // 由內而外：群組效果的來源是「這一組合成起來的樣子」，子層要先算完
        lock (doc.SyncRoot) layers = EffectOrder(doc).Where(l => l.HasActiveEffects).ToList();
        foreach (var layer in layers) RenderLayerNow(doc, layer, groupReader);
    }

    /// <summary>
    /// 效果的計算順序：後序（子層先於它所在的群組）。
    /// 群組效果吃的是子層算完之後的樣子，順序反了會先用舊的算一次再重算。
    /// </summary>
    private static IEnumerable<LayerNode> EffectOrder(Document doc) => EffectOrderOf(doc.Root);

    private static IEnumerable<LayerNode> EffectOrderOf(GroupLayer group)
    {
        foreach (var child in group.Children)
        {
            if (child is GroupLayer g)
            {
                foreach (var nested in EffectOrderOf(g)) yield return nested;
            }
            yield return child;
        }
    }

    /// <summary>作用中效果的總 margin（有限值相加；整層來源的效果不計）。</summary>
    /// <summary>
    /// 一個效果在快取上要留的餘裕：來源餘裕（讀得到足夠的鄰域）與輸出餘裕（結果長到內容外）取大。
    /// 整層來源的效果（漸層外框）來源餘裕不算數，靠輸出餘裕撐住快取範圍。
    /// </summary>
    private static int EffectMargin(IEffect effect)
    {
        var src = effect.SourceMargin;
        return Math.Max(src == EffectContext.WholeLayer ? 0 : Math.Max(0, src), effect.OutputMargin);
    }

    public static int TotalMargin(LayerNode layer)
    {
        var margin = 0;
        foreach (var e in layer.Effects)
        {
            if (!e.Enabled) continue;
            margin += EffectMargin(e.Effect);
        }
        return margin;
    }

    /// <summary>
    /// 圖層內容在圖層座標的範圍（基底像素 ∪ 物件，不含畫布內編輯中被藏起來的物件）。
    /// </summary>
    public static SKRectI ContentRegion(LayerNode node)
    {
        // 群組：效果吃的是整組合成起來的樣子，範圍就是這一組的內容（doc 座標＝快取座標）
        if (node is not RasterLayer layer) return node.ContentBounds;
        return LayerEffectCache.Union(layer.Surface.ContentBounds, ElementRegion(layer));
    }

    /// <summary>看得到的物件在圖層座標的範圍。</summary>
    private static SKRectI ElementRegion(RasterLayer layer)
    {
        var bounds = SKRectI.Empty;
        foreach (var el in layer.Elements)
        {
            if (layer.IsElementHidden(el.Id)) continue;
            var b = el.Bounds;
            if (b.IsEmpty) continue;
            var lb = new SKRectI(b.Left - layer.Offset.X, b.Top - layer.Offset.Y,
                b.Right - layer.Offset.X, b.Bottom - layer.Offset.Y);
            bounds = bounds.IsEmpty ? lb : SKRectI.Union(bounds, lb);
        }
        return bounds;
    }

    /// <summary>
    /// 領一份工作。<paramref name="priority"/>（doc 座標，通常是畫面上看得到的範圍）
    /// 不影響「算什麼」，只影響「先算誰」—— GIMP 的 projection 也是這個形狀：
    /// 失效範圍照算，但看得到的那塊先排。沒有到期的就回 null，<paramref name="wait"/>＝最快還要幾毫秒。
    /// </summary>
    private static EffectJob? TakeLocked(Document doc, LayerNode? only, SKRectI priority, int viewLevel, long now,
        CancellationToken ct, out int wait)
    {
        wait = int.MaxValue;
        // 第一輪：每層的簿記（沒有效果就丟快取、位置變了就標髒）一律照做，然後把「到期」的層依後序收起來。
        List<LayerNode>? ready = null;
        List<LayerNode>? busy = null;
        foreach (var layer in EffectOrder(doc))
        {
            if (!layer.CanHaveEffects) continue;
            if (only != null && !ReferenceEquals(layer, only)) continue;
            var cache = layer.FxCache;
            if (!layer.HasActiveEffects)
            {
                cache.Reset();
                continue;
            }
            wait = Math.Min(wait, TrackPlacement(doc, layer, now));

            var due = cache.DueIn(now);
            if (due == 0) due = PreviewLead(layer, priority, viewLevel, now);
            // 正在算的、和底下有人正在算的群組先跳過：群組吃的是子層算完的樣子，拿舊的算等於白做
            if (cache.InFlight ||
                (due == 0 && layer is GroupLayer group && busy?.Exists(b => IsDescendantOf(b, group)) == true))
                (busy ??= []).Add(layer);
            else if (due == 0) (ready ??= []).Add(layer);
            else wait = Math.Min(wait, due);
        }
        if (ready == null) return null;

        // 看得到的先算。後序（子層先於群組）不能破壞 —— 群組效果吃的是子層算完的樣子，
        // 所以只有「底下沒有還在等的子層」的層才准插隊。
        if (!priority.IsEmpty && ready.Count > 1)
        {
            for (var i = 1; i < ready.Count; i++)
            {
                var candidate = ready[i];
                if (!IntersectsPriority(candidate, priority)) continue;
                if (candidate is GroupLayer g && ready.Take(i).Any(p => IsDescendantOf(p, g))) continue;
                ready.RemoveAt(i);
                ready.Insert(0, candidate);
                break;
            }
        }

        foreach (var layer in ready)
        {
            if (BuildJobLocked(doc, layer, ct) is { } job) return job;
        }
        return null;
    }

    /// <summary>看畫布位置的效果，圖層停住這麼久（毫秒）才照新的位置重算。</summary>
    private const int StillMs = 60;

    /// <summary>
    /// 圖層、物件、畫布的相對位置變了沒：會影響快取內容的就標髒。
    /// 回傳還要幾毫秒才看得出圖層停住了沒（int.MaxValue＝不必再看）。
    /// </summary>
    private static int TrackPlacement(Document doc, LayerNode layer, long now)
    {
        var cache = layer.FxCache;

        // 物件是 doc 座標：Offset 變了而物件沒跟著動，物件在圖層座標裡就搬家了
        // （像素跟物件一起動時，物件的 ReplaceElement 已經標髒）。只標物件範圍，不整層重算。
        if (layer is RasterLayer { HasElements: true } withElements &&
            cache.HasLastOffset && cache.LastOffset != layer.EffectOffset)
        {
            foreach (var el in withElements.Elements)
            {
                var b = el.Bounds;
                if (b.IsEmpty) continue;
                cache.MarkDirty(new SKRectI(b.Left - cache.LastOffset.X, b.Top - cache.LastOffset.Y,
                    b.Right - cache.LastOffset.X, b.Bottom - cache.LastOffset.Y));
                cache.MarkDirty(new SKRectI(b.Left - withElements.Offset.X, b.Top - withElements.Offset.Y,
                    b.Right - withElements.Offset.X, b.Bottom - withElements.Offset.Y));
            }
        }
        cache.LastOffset = layer.EffectOffset;
        cache.HasLastOffset = true;

        // 上次算的範圍被裁過（或效果本身看畫布）＝這份快取與「畫布落在圖層的哪裡」有關：
        // 圖層一平移，看得到的那一塊就換人，得重算（沒裁到的話快取與畫布無關，平移不必重算）。
        var canvas = CanvasInLayer(doc, layer);
        if (canvas == cache.LastCanvas || cache.DirtyAll) return int.MaxValue;
        if (cache.Stack.Any(e => !e.Effect.IsPositionIndependent) || (!cache.LastClipped && ReachedCanvasEdge(layer, canvas)))
        {
            // 手還在搬：每一步都照新位置算的話，算好又過期，暈影一下跟著圖層走、一下彈回畫布中央。
            // 有人當場要（long.MaxValue）就不等
            if (now != long.MaxValue)
            {
                if (cache.SeenCanvas != canvas) (cache.SeenCanvas, cache.SeenAt) = (canvas, now);
                if (now - cache.SeenAt < StillMs) return (int)(cache.SeenAt + StillMs - now);
            }
            cache.MarkAllDirty();
        }
        else if (cache.LastClipped) cache.MarkAllDirty();
        return int.MaxValue;
    }

    /// <summary>
    /// 圖層搬過，而且搬之前或之後碰到畫布的邊：放過畫布邊的效果（<see cref="IEffect.SparesCanvasEdge"/>），
    /// 邊上那幾格要換樣子了。碰到的可能是前一道效果長出去的外框、陰影，不只內容自己；框抓大一點，寧可多算一次。
    /// </summary>
    private static bool ReachedCanvasEdge(LayerNode layer, SKRectI canvas)
    {
        var cache = layer.FxCache;
        if (canvas == cache.LastCanvas || !cache.Stack.Any(e => e.Effect.SparesCanvasEdge)) return false;
        var content = ContentRegion(layer);
        if (!content.IsEmpty) content = LayerEffectCache.Inflated(content, TotalMargin(layer));
        return !LayerEffectCache.Inflated(cache.LastCanvas, -1).Contains(content) ||
               !LayerEffectCache.Inflated(canvas, -1).Contains(content);
    }

    /// <summary>畫布在圖層座標的範圍。</summary>
    private static SKRectI CanvasInLayer(Document doc, LayerNode layer) => new(
        -layer.EffectOffset.X, -layer.EffectOffset.Y,
        doc.Width - layer.EffectOffset.X, doc.Height - layer.EffectOffset.Y);

    /// <summary>這層（含效果外擴）在 doc 座標上碰不碰得到優先範圍。</summary>
    private static bool IntersectsPriority(LayerNode layer, SKRectI priority)
    {
        var region = ContentRegion(layer);
        if (region.IsEmpty) return true; // 算不出範圍就別排到後面去
        var margin = TotalMargin(layer);
        if (margin > 0) region.Inflate(margin, margin);
        var off = layer.EffectOffset;
        var docRegion = new SKRectI(region.Left + off.X, region.Top + off.Y,
            region.Right + off.X, region.Bottom + off.Y);
        return docRegion.IntersectsWith(priority);
    }

    internal static bool IsDescendantOf(LayerNode node, GroupLayer group)
    {
        for (var g = node.Parent; g != null; g = g.Parent)
        {
            if (ReferenceEquals(g, group)) return true;
        }
        return false;
    }

    /// <summary>把這一層的待處理範圍打包成一份工作（髒區從此歸它）。null＝這層沒事可做。</summary>
    private static EffectJob? BuildJobLocked(Document doc, LayerNode layer, CancellationToken ct)
    {
        var cache = layer.FxCache;
        var effects = cache.Stack;
        var margin = effects.Sum(e => EffectMargin(e.Effect));
        var region = ResultRegion(doc, layer, effects, margin, out var content);
        var wasClipped = cache.LastClipped;
        cache.LastClipped = !content.IsEmpty && region != content;
        var canvas = CanvasInLayer(doc, layer);
        var edgeMoved = ReachedCanvasEdge(layer, canvas);
        cache.LastCanvas = canvas;

        var job = new EffectJob(layer, ct)
        {
            Effects = effects,
            Margin = margin,
            // 位置相關的效果只算髒區不行：髒區會被當成整個範圍，圓心與半對角線跟著變（IEffect.IsPositionIndependent
            // 的契約本來就是「必須整層重算」，但這裡以前沒照做）。使用者 2026-09-06 回報：群組套「聚焦 - 亮度」，
            // 關掉群組顯示再打開就變深 —— 顯示切換只標髒畫布範圍，局部重算的圓跟第一次整份算的不一樣。
            Local = effects.All(e => e.Effect.SourceMargin != EffectContext.WholeLayer && e.Effect.IsPositionIndependent),
            Region = region,
            Canvas = cache.LastCanvas,
            Offset = layer.EffectOffset,
            ContentRotation = ContentRotationOf(layer),
            PatternOrigin = PatternOriginOf(layer),
        };
        cache.Take(job);
        if (region.IsEmpty && cache.Surface.TileCount == 0)
        {
            // 沒內容，快取也本來就是空的（合成器拿到空表面 = 什麼都不畫），不必排工作
            cache.LastRegion = region;
            cache.End(job, complete: true);
            job.Dispose();
            return null;
        }

        // 上次裁掉一部分、這次整份都要：以前沒算的那些從來沒有人標髒過，得整層補齊。畫布的邊換了地方也一樣
        job.TakenAll |= (wasClipped && !cache.LastClipped) || edgeMoved;
        // 整張畫布都髒了＝整個換過樣子（藏起一層、改不透明度、去背……），標的人只知道畫布多大：
        // 伸出畫布的那一截不一起算的話，整組、整層搬進來看到的還是以前的
        job.Full = job.TakenAll || !job.Local || job.Restacked || cache.Shift != SKPointI.Empty || region.IsEmpty ||
                   job.Taken.Contains(canvas);
        if (job.Full)
        {
            job.Write = region;
            job.Compute = region;
        }
        else
        {
            // 來源在 Taken 變了 → 輸出在 Taken+margin 內會變（外框畫到內容外）；
            // 算這塊又需要再往外 margin 的來源。寫回範圍不裁到 region：
            // 內容搬走後 region 縮了，舊位置的外框也要被清掉。
            var write = job.Taken;
            write.Inflate(margin, margin);
            if (!region.Contains(cache.LastRegion)) write = LayerEffectCache.Union(write, cache.LastRegion); // 範圍縮了：舊範圍一併清
            var compute = write;
            compute.Inflate(margin, margin);
            compute = SKRectI.Intersect(compute, region);
            if (compute.Width <= 0 || compute.Height <= 0) compute = SKRectI.Empty;
            (job.Write, job.Compute) = (write, compute);
        }
        job.Touched = TouchedCells(layer, effects);
        if (job.Touched is { } touched)
        {
            job.Compute = SKRectI.Intersect(job.Compute, LayerEffectCache.Inflated(touched, margin));
            if (job.Compute.Width <= 0 || job.Compute.Height <= 0) job.Compute = SKRectI.Empty;
        }

        try
        {
            job.Previous = job.Full ? cache.Surface.Snapshot() : cache.Surface.Snapshot(job.Write);
            if (layer is RasterLayer raster)
                job.RasterSource = RasterEffectSource.Capture(raster, job.Compute, job.Touched == null ? default : job.Write);
        }
        catch
        {
            cache.GiveBack(job, RetryMs); // 來源配置失敗時也不能留下永遠無人完成的工作
            job.Dispose();
            throw;
        }
        return job;
    }

    /// <summary>
    /// 整份結果涵蓋的範圍（圖層座標）。要看整層、看位置的效果拿它當座標系（圓心、半徑、邊界），
    /// 所以正式結果與預覽要用同一塊，不然按下確定畫面會跳一下。
    /// </summary>
    /// <param name="content">內容加上外擴。回傳的跟它不一樣，就是這份結果與畫布落在圖層的哪裡有關。</param>
    private static SKRectI ResultRegion(Document doc, LayerNode layer, IReadOnlyList<LayerEffect> effects, int margin,
        out SKRectI content)
    {
        var canvasInLayer = CanvasInLayer(doc, layer);

        // 只算「看得到的那塊」：畫布外的部分算了也永遠不會被合成到（合成器只走畫布內的
        // tile），可是成本照付（實測：完全在畫布外的 3200×370 文字，外框＋陰影仍要 113 ms）。
        // 往外留 margin：畫布外的內容，它的外框／陰影還是可能伸進畫布裡。
        // 先對齊 tile 再加 margin —— 內容範圍是「tile 粒度的內容框再外擴 margin」，
        // 視窗要蓋得住同一個算法，完全在畫布內的圖層才不會被誤判成被裁到。
        // 視窗要蓋得住「tile 粒度的內容框再外擴 margin」：內容框是 256 對齊的保守值，
        // 不多留一圈 tile 的話，實際上就在畫布內的東西也會被算成「有一大半在畫布外」。
        var visibleWindow = SnapOutToTiles(canvasInLayer);
        visibleWindow.Inflate(Tile.Size + margin, Tile.Size + margin);

        content = ContentRegion(layer);
        if (!content.IsEmpty && margin > 0) content.Inflate(margin, margin);

        // 裁不裁，看的是「這個物件有多少看得到」而不是它多大：
        // - 大半看得到 → 不裁。裁過的快取蓋不到整個物件，拖曳快照就得整份現算，
        //   使用者看到的是「拖一下閃一下、先出現沒有外框的字」（2026-09-04 回報的迴歸）。
        // - 大半在畫布外 → 裁。省下的是實打實的計算，而且那種情況的拖曳快照
        //   本來就得整份現算（快取裡那塊也是空的），裁不裁都一樣。
        var clipped = content.IsEmpty ? content : SKRectI.Intersect(content, visibleWindow);
        if (clipped.Width <= 0 || clipped.Height <= 0) clipped = SKRectI.Empty;
        var contentArea = (long)Math.Max(0, content.Width) * Math.Max(0, content.Height);
        var visibleArea = (long)Math.Max(0, clipped.Width) * Math.Max(0, clipped.Height);
        var worthClipping = visibleArea * 2 < contentArea;

        // 位置相關的效果（暈影、聚焦、像素化…）以「範圍」為座標系：圓心＝範圍中心、半對角線＝範圍的。
        // 使用者調的中心與半徑是對著畫布看的（選點器的圈畫在畫布縮圖上、破壞性套用也是以畫布為範圍），
        // 所以範圍就是畫布本身，不能拿內容框去聯集 —— 內容框是 tile 對齊的保守值，
        // 128×128 的圖會變成 256×256 的範圍，圓心就從畫布中央跑到右下角去了。
        // 拖曳把唯一文字藏起來後，這些效果對透明輸入仍是透明；不必為傾斜配置整張 4K
        // 畫布再跑外框／陰影／光暈。會自行產生像素的效果仍保留原本的畫布計算路徑。
        var emptyStaysEmpty = content.IsEmpty && effects.All(e => e.Effect is
            ObjectGradientEffect or ObjectOutlineEffect or ObjectShadowEffect or ObjectGlowEffect or SkewEffect);
        if (!emptyStaysEmpty && effects.Any(e => !e.Effect.IsPositionIndependent)) return canvasInLayer;
        return worthClipping ? clipped : content;
    }

    /// <summary>
    /// 每一條效果都只作用在遮罩裡面的話，別的格算出來就是底圖：成本跟選取的大小走，不是跟圖層走。
    /// null＝整層都會變。物件是畫在底圖上面的，它們那幾格也不等於底圖。
    /// </summary>
    private static SKRectI? TouchedCells(LayerNode layer, IReadOnlyList<LayerEffect> effects)
    {
        if (layer is not RasterLayer raster) return null;
        var touched = ElementRegion(raster);
        foreach (var entry in effects)
        {
            if (entry.Mask == null || !CanRenderPart(entry.Effect)) return null;
            touched = LayerEffectCache.Union(touched, MaskExtent(entry.Mask, entry.MaskAnchor ?? layer.EffectOffset));
        }
        return SnapOutToTiles(touched);
    }

    /// <summary>
    /// 把可見視窗往外對齊到 tile 邊界。點陣圖層的內容範圍本身就是 tile 粒度
    /// （<see cref="Tiles.TileSurface.ContentBounds"/>，256 的倍數），視窗不對齊的話
    /// 連完全在畫布內的小圖層都會被判成「被裁到」，白白失去「平移不必重算」這個性質。
    /// </summary>
    internal static SKRectI SnapOutToTiles(SKRectI rect)
    {
        static int Floor(int v) => (int)Math.Floor(v / (double)Tile.Size) * Tile.Size;
        static int Ceil(int v) => (int)Math.Ceiling(v / (double)Tile.Size) * Tile.Size;
        return new SKRectI(Floor(rect.Left), Floor(rect.Top), Ceil(rect.Right), Ceil(rect.Bottom));
    }

    /// <summary>
    /// 這層內容自己的角度：只有「這層剛好就是一個文字物件」時才說得準（文字圖層的常態）。
    /// 其他情況（多個物件、純像素、群組）回 0 ＝不轉。
    /// </summary>
    private static float ContentRotationOf(LayerNode layer) =>
        layer is RasterLayer { Elements.Count: 1 } single && single.Elements[0] is Vectors.TextElement text
            ? text.Rotation
            : 0f;

    /// <summary>雜訊圖樣的原點（圖層座標）：整層就是一個物件時是它的左上角，不然是圖層的原點。</summary>
    private static SKPointI PatternOriginOf(LayerNode layer) =>
        layer is RasterLayer { Elements.Count: 1, Surface.TileCount: 0 } single
            ? new SKPointI(single.Elements[0].Bounds.Left - single.Offset.X, single.Elements[0].Bounds.Top - single.Offset.Y)
            : SKPointI.Empty;
}
