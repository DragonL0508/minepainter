using System.Diagnostics;
using MinePainter.Core.Documents;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.Effects;

// 預覽：換了堆疊之後，正式結果（整層、全解析度）算好以前畫面看什麼。只有 GPU 畫面會看預覽；
// 烙印、匯出、魔術棒走 RenderLayerNow，永遠是完整結果。
public static partial class LayerEffectRenderer
{
    /// <summary>一張代理畫超過這麼久（毫秒）就先畫粗一階的，跟上滑桿要緊；對話框開著、手又停下來時再補清楚。</summary>
    private const int ProxyBudgetMs = 33;

    /// <summary>
    /// 縮小了算，跟算好再縮小看起來一樣：長度參數全都標了 Geometric，也沒有以像素為單位的雜訊、圖樣與筆觸。
    /// 其他只看鄰域的效果，檢視原寸時才有代理。
    /// </summary>
    private static bool ScalesDown(IEffect effect) => effect is AdjustmentEffect
        or GaussianBlurEffect or UnfocusEffect or BokehEffect or MotionBlurEffect or SurfaceBlurEffect
        or ColorToAlphaEffect or RedEyeRemovalEffect
        or ObjectOutlineEffect or ObjectShadowEffect or ObjectGlowEffect or ObjectFillEffect or ObjectFeatherEffect
        or InnerGlowEffect or InnerShadowEffect or BevelEmbossEffect;

    /// <summary>這串效果的代理最粗能縮到第幾階；-1＝沒辦法只算看得到的那一塊。</summary>
    internal static int CoarsestProxy(IReadOnlyList<LayerEffect> stack) =>
        stack.Count == 0 || !stack.All(e => CanRenderPart(e.Effect)) ? -1
        : stack.All(e => ScalesDown(e.Effect)) ? TileMip.MaxLevel
        : 0;

    /// <summary>
    /// 這一層的堆疊換過了，而畫面有辦法先給預覽（色彩濾鏡或代理）。
    /// 看不到的、在有效果的群組裡的（畫面拿的是整組算好的那份），預覽沒有人看。
    /// </summary>
    /// <param name="viewLevel">檢視用第幾階（1/2^L）；代理不必比它更清楚。-1＝畫面不看預覽。</param>
    private static bool CanPreview(LayerNode layer, SKRectI visible, int viewLevel)
    {
        var cache = layer.FxCache;
        if (viewLevel < 0 || visible.IsEmpty || layer is not RasterLayer || !cache.Restyled) return false;
        for (LayerNode? node = layer; node != null; node = node.Parent)
            if (!node.IsVisible || (node != layer && node.HasActiveEffects)) return false;
        return (cache.PendingAdjustment != null || CoarsestProxy(cache.Stack) >= viewLevel) &&
               IntersectsPriority(layer, visible);
    }

    /// <summary>
    /// 全解析度的這一份要讓預覽先走幾毫秒：對話框開著就等到它關；不然最多等到代理上畫面。
    /// 沒有預覽可看的馬上算。
    /// </summary>
    private static int PreviewLead(LayerNode layer, SKRectI visible, int viewLevel, long now)
    {
        if (!CanPreview(layer, visible, viewLevel)) return 0;
        var cache = layer.FxCache;
        if (cache.IsHeld) return int.MaxValue;
        return cache.PendingAdjustment != null || cache.HasCurrentProxy ? 0 : cache.ProxyHeadStart(now);
    }

    /// <summary>
    /// 幫一層還沒有最新樣子可看的圖層畫一張代理：只算 <paramref name="visible"/>（文件座標）那一塊、
    /// 用檢視的解析度算，長度參數跟著縮。檢視原寸（第 0 階）時每個像素都跟正式結果一樣。
    /// 回傳 false＝沒有要畫的；true＝畫了一張，馬上再來問（途中參數多半又動了）。
    /// </summary>
    internal static bool RenderProxy(Document doc, SKRectI visible, int viewLevel, CancellationToken ct = default)
    {
        EffectJob? job = null;
        EffectProxy? proxy = null;
        var sharpening = false;
        lock (doc.SyncRoot)
        {
            foreach (var layer in doc.Descendants())
            {
                if (!CanPreview(layer, visible, viewLevel) || layer.FxCache.PendingAdjustment != null) continue;
                var cache = layer.FxCache;
                var view = visible;
                view.Offset(-layer.EffectOffset.X, -layer.EffectOffset.Y);
                // 內容、參數、看得到的範圍都對了：只差補清楚。快要有正式結果可看的就不必補
                sharpening = cache.HasCurrentProxy && cache.Proxy!.Window.Contains(view);
                if (sharpening && (!cache.IsHeld || cache.Proxy!.Level <= viewLevel)) continue;

                var level = sharpening ? viewLevel : Math.Min(viewLevel + cache.ProxyCoarser, CoarsestProxy(cache.Stack));
                (job, proxy) = BuildProxyLocked(doc, (RasterLayer)layer, view, level, ct);
                if (sharpening) cache.Sharpen(job);
                break;
            }
        }
        if (job == null || proxy == null) return false;

        var target = job.Layer.FxCache;
        var cells = TileIndex.CoveringRect(job.Write).ToList();
        var built = new Tile?[cells.Count];
        var shown = false;
        var clock = Stopwatch.StartNew();
        try
        {
            uint[] result = [];
            if (job.Compute.Width > 0)
                result = ApplyStack(job.Layer, job.Effects, job.RasterSource!.Read(job.Token, proxy.Level), job.Compute,
                    job.Offset, job.DocSize, job.ContentRotation, job.Token, proxy.Level);
            BuildTiles(job, result, cells, built);
            for (var i = 0; i < built.Length; i++) proxy.Surface.RestoreTile(cells[i], built[i]);
            lock (doc.SyncRoot) shown = job.Layer.Document == doc && target.ShowProxy(proxy);

            var ms = clock.ElapsedMilliseconds;
            if (!sharpening || ms <= ProxyBudgetMs)
                target.ProxyCoarser = Math.Max(0,
                    proxy.Level - viewLevel + (ms > ProxyBudgetMs ? 1 : ms < ProxyBudgetMs / 4 ? -1 : 0));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 補清楚的途中參數又動了：先跟上新的
        }
        finally
        {
            target.Sharpen(null);
            foreach (var tile in built) tile?.Release();
            if (!shown) proxy.Surface.Dispose();
            job.Dispose();
        }
        return true;
    }

    private static (EffectJob, EffectProxy) BuildProxyLocked(Document doc, RasterLayer layer, SKRectI view, int level,
        CancellationToken ct)
    {
        var cache = layer.FxCache;
        // 整數的長度四捨五入，而且縮得到 0：1 像素的外框縮四倍還畫 1 像素的話，看起來是四倍粗
        var effects = level == 0 ? cache.Stack : cache.Stack.Select(e => e with
        {
            Effect = ScaleRules.ScaleLengths(e.Effect, 1.0 / (1 << level), (slider, value) => slider.Decimals > 0
                ? value
                : Math.Max(Math.Min(slider.Min, 0), Math.Round(value, MidpointRounding.AwayFromZero))),
        }).ToList();
        var margin = effects.Sum(e => EffectMargin(e.Effect));

        // 跟正式結果同一種算法：範圍＝內容往外 margin，寫回一塊就要讀到再往外 margin 的來源
        var window = SnapOutToTiles(Shrink(view, level));
        var region = ContentRegion(layer);
        if (!region.IsEmpty) region = LayerEffectCache.Inflated(Shrink(region, level), margin);
        var write = SKRectI.Intersect(window, region);
        var compute = SKRectI.Intersect(LayerEffectCache.Inflated(write, margin), region);
        if (write.Width <= 0 || write.Height <= 0) write = compute = SKRectI.Empty;

        // 沒變的格沿用原本那一格，貼圖就不必重傳
        var shown = cache.Proxy is { } old && old.Level == level ? old.Surface : cache.Surface;
        var job = new EffectJob(layer, ct)
        {
            Effects = effects,
            Margin = margin,
            Local = true,
            Region = region,
            DocSize = new SKSizeI(doc.Width >> level, doc.Height >> level), // 除不盡的那一排混了畫布外的透明，不算畫布裡
            Offset = layer.Offset,
            ContentRotation = ContentRotationOf(layer),
            Full = true,
            Write = write,
            Compute = compute,
            RasterSource = RasterEffectSource.Capture(layer, Grow(compute, level)),
            Previous = shown.Snapshot(write),
        };
        return (job, new EffectProxy(new TileSurface(), level, Grow(window, level), cache.Stack, cache.Edits));
    }

    /// <summary><see cref="Shrink"/> 的反向：代理的這一塊蓋住圖層的哪裡。</summary>
    private static SKRectI Grow(SKRectI rect, int level) =>
        new(rect.Left << level, rect.Top << level, rect.Right << level, rect.Bottom << level);
}
