using System.Diagnostics;
using MinePainter.Core.Documents;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.Effects;

// 預覽：換了堆疊、改了內容之後，正式結果（整塊、全解析度）算好以前畫面看什麼。只有 GPU 畫面會看預覽；
// 烙印、匯出、魔術棒走 RenderLayerNow，永遠是完整結果。
public static partial class LayerEffectRenderer
{
    /// <summary>一張代理打算畫多久（毫秒）。</summary>
    private const int ProxyBudgetMs = 33;

    /// <summary>只改這一下的話，看起來已經跟檢視一樣清楚了，寧可等這麼久（毫秒）也不要變糊。</summary>
    private const int ProxyPatienceMs = 100;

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
    /// 算好的那份還沒跟上，而畫面有辦法先給預覽（色彩濾鏡或代理）。
    /// 看不到的、在有效果的群組裡的（畫面拿的是整組算好的那份），預覽沒有人看。
    /// 群組只有對話框試參數的時候有：組裡有東西在動的話，畫面改看子層（GpuLayerRenderer.OpenGroups）。
    /// </summary>
    /// <param name="viewLevel">檢視用第幾階（1/2^L）。-1＝畫面不看預覽。</param>
    /// <param name="part">代理要蓋住哪裡：看得到、而且還不對的那一塊（圖層座標）。</param>
    /// <param name="level">代理用第幾階畫。</param>
    internal static bool CanPreview(LayerNode layer, SKRectI visible, int viewLevel, out SKRectI part, out int level)
    {
        (part, level) = (SKRectI.Empty, 0);
        var cache = layer.FxCache;
        if (viewLevel < 0 || visible.IsEmpty || !cache.IsBehind || (cache.IsGroup && !cache.IsHeld)) return false;
        for (LayerNode? node = layer; node != null; node = node.Parent)
            if (!node.IsVisible || (node != layer && node.HasActiveEffects)) return false;
        var stale = cache.Stale;
        if (stale == null && !IntersectsPriority(layer, visible)) return false;
        if (cache.PendingAdjustment != null) return true;

        var margin = TotalMargin(layer);
        part = visible;
        part.Offset(-layer.EffectOffset.X, -layer.EffectOffset.Y);
        if (stale is { } behind) part = SKRectI.Intersect(part, LayerEffectCache.Inflated(behind, margin));
        if (part.Width <= 0 || part.Height <= 0) return false;

        var content = ContentRegion(layer);
        var compute = content.IsEmpty ? content : SKRectI.Intersect(
            LayerEffectCache.Inflated(part, margin), LayerEffectCache.Inflated(content, margin));
        level = ProxyLevel(cache, (double)compute.Width * compute.Height, viewLevel);
        return level >= 0;
    }

    /// <summary>
    /// 代理用第幾階畫；-1＝畫不了，或只能畫得比檢視清楚、卻要等很久。
    ///
    /// 改內容的那種，夠快就畫原寸的：跟正式結果逐位元相同，跟旁邊算好的接得起來，正式的來了也不會動一下。
    /// 對話框開著、手還在拖：檢視看得出來的清晰度就夠，趕得上手要緊，停下來會再補清楚。
    /// </summary>
    private static int ProxyLevel(LayerEffectCache cache, double pixels, int viewLevel)
    {
        var coarsest = CoarsestProxy(cache.Stack);
        if (coarsest < 0) return -1;
        var patience = cache.Preview == null ? ProxyPatienceMs : ProxyBudgetMs;
        var level = cache.Preview == null ? 0 : Math.Min(viewLevel, coarsest);
        while (level < coarsest && Cost() > (level < viewLevel ? ProxyBudgetMs : patience)) level++;
        return level < viewLevel && Cost() > patience ? -1 : level;

        double Cost() => cache.EstimateMs(pixels, level);
    }

    /// <summary>
    /// 全解析度的這一份要讓預覽先走幾毫秒：對話框開著就等到它關；不然最多等到代理上畫面。
    /// 沒有預覽可看的馬上算。
    /// </summary>
    private static int PreviewLead(LayerNode layer, SKRectI visible, int viewLevel, long now)
    {
        if (!CanPreview(layer, visible, viewLevel, out _, out _)) return 0;
        var cache = layer.FxCache;
        if (cache.IsHeld) return int.MaxValue;
        return cache.PendingAdjustment != null || cache.HasCurrentProxy ? 0 : cache.ProxyHeadStart(now);
    }

    /// <summary>
    /// 幫一層還沒有最新樣子可看的圖層畫一張代理：只算 <paramref name="visible"/>（文件座標）裡還不對的那一塊，
    /// 縮小了算的話長度參數跟著縮。原寸（第 0 階）的每個像素都跟正式結果一樣。
    /// 回傳 false＝沒有要畫的；true＝畫了一張，馬上再來問（途中參數多半又動了）。
    /// </summary>
    internal static bool RenderProxy(Document doc, SKRectI visible, int viewLevel, CancellationToken ct = default,
        GroupPixelReader? groupReader = null)
    {
        EffectJob? job = null;
        EffectProxy? proxy = null;
        var sharpening = false;
        lock (doc.SyncRoot)
        {
            foreach (var layer in doc.Descendants())
            {
                var cache = layer.FxCache;
                if (!CanPreview(layer, visible, viewLevel, out var part, out var level) || cache.PendingAdjustment != null) continue;
                // 內容、參數、看得到的範圍都對了：只差補清楚。快要有正式結果可看的就不必補
                sharpening = cache.HasCurrentProxy && cache.Proxy!.Window.Contains(part);
                if (sharpening && (!cache.IsHeld || cache.Proxy!.Level <= viewLevel)) continue;

                (job, proxy) = BuildProxyLocked(doc, layer, part, sharpening ? viewLevel : level, ct);
                if (sharpening) cache.Sharpen(job);
                break;
            }
        }
        if (job == null || proxy == null) return false;

        var target = job.Layer.FxCache;
        var cells = TileIndex.CoveringRect(job.Write).ToList();
        var built = new Tile?[cells.Count];
        var shown = false;
        try
        {
            uint[] result = [];
            if (job.Compute.Width > 0)
            {
                if (job.Layer is GroupLayer group) proxy = proxy with { Source = SourceOf(doc, group, job, proxy, groupReader) };
                var started = Stopwatch.GetTimestamp();
                var source = proxy.Source?.Read(job.Compute) ?? job.RasterSource!.Read(job.Token, proxy.Level);
                result = ApplyStack(job.Layer, job.Effects, source, job.Compute, job.Offset, job.DocSize, job.ContentRotation, job.Token, proxy.Level);
                target.Measured(job.Compute, proxy.Level, Stopwatch.GetElapsedTime(started));
            }
            BuildTiles(job, result, cells, built);
            ScratchArrays.Return(result);
            for (var i = 0; i < built.Length; i++) proxy.Surface.RestoreTile(cells[i], built[i]);
            lock (doc.SyncRoot) shown = job.Layer.Document == doc && target.ShowProxy(proxy);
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

    /// <summary>
    /// 縮小 2^<paramref name="level"/> 倍來算時的參數。整數的長度四捨五入，而且縮得到 0：
    /// 1 像素的外框縮四倍還畫 1 像素的話，看起來是四倍粗。
    /// </summary>
    private static IEffect Shrunk(IEffect effect, int level)
    {
        var small = ScaleRules.ScaleLengths(effect, 1.0 / (1 << level), (slider, value) => slider.Decimals > 0
            ? value
            : Math.Max(Math.Min(slider.Min, 0), Math.Round(value, MidpointRounding.AwayFromZero)));
        return effect is ObjectShadowEffect shadow
            ? ((ObjectShadowEffect)small) with { ExtrudeAlong = (shadow.OffsetX, shadow.OffsetY) }
            : small;
    }

    /// <summary>
    /// 群組的來源要先把整組疊起來再縮小，一張大圖就要上百毫秒。拖滑桿時組裡沒有變，上一張用過的夠用就接著用；
    /// 上一張比較清楚（手停下來補過的）也是，縮小就好。
    /// </summary>
    private static GroupSource SourceOf(Document doc, GroupLayer group, EffectJob job, EffectProxy proxy, GroupPixelReader? reader)
    {
        var rect = TileMip.Grow(job.Compute, proxy.Level);
        GroupSource? last;
        lock (doc.SyncRoot) last = group.FxCache.Proxy is { } shown && shown.Edits == proxy.Edits ? shown.Source : null;
        if (last != null && last.Level <= proxy.Level && TileMip.Grow(last.Rect, last.Level).Contains(rect))
            return last.Shrink(proxy.Level);

        rect = SnapOutToTiles(LayerEffectCache.Inflated(rect, Tile.Size)); // 多讀一圈：外框再拉寬一點也還夠用
        var small = TileMip.Shrink(rect, proxy.Level);
        var source = new GroupSource(ScratchArrays.Rent<uint>(small.Width * small.Height), small, proxy.Level);
        for (var top = rect.Top; top < rect.Bottom; top += Tile.Size)
        {
            var row = ReadGroupSource(doc, group, SKRectI.Create(rect.Left, top, rect.Width, Tile.Size), reader, job.Token);
            TileMip.Shrink(row, rect.Width, proxy.Level, source.Pixels, (top - rect.Top >> proxy.Level) * small.Width);
            ScratchArrays.Return(row);
        }
        return source;
    }

    private static (EffectJob, EffectProxy) BuildProxyLocked(Document doc, LayerNode layer, SKRectI part, int level,
        CancellationToken ct)
    {
        var cache = layer.FxCache;
        var effects = level == 0 ? cache.Stack : cache.Stack.Select(e => e with { Effect = Shrunk(e.Effect, level) }).ToList();
        // 進位到 16 的倍數：拖滑桿時前後幾步要的暫存才會一樣大，撿得回上一張用過的（ScratchArrays）。
        // 多出來那一圈是透明的，不影響結果；只有這三個看得出範圍到哪裡（雲朵連透明的地方都畫，
        // 圓盤模糊碰到邊就少算幾格），原寸時要跟正式的一樣大
        var margin = effects.Sum(e => EffectMargin(e.Effect));
        if (level > 0 || !effects.Any(e => e.Effect is CloudsEffect or UnfocusEffect or BokehEffect))
            margin = (margin + 15) & ~15;

        // 跟正式結果同一種算法：範圍＝內容往外 margin，寫回一塊就要讀到再往外 margin 的來源
        var window = SnapOutToTiles(TileMip.Shrink(part, level));
        var region = ContentRegion(layer);
        if (!region.IsEmpty) region = LayerEffectCache.Inflated(TileMip.Shrink(region, level), margin);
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
            Offset = layer.EffectOffset,
            ContentRotation = ContentRotationOf(layer),
            Full = true,
            Write = write,
            Compute = compute,
            RasterSource = layer is RasterLayer raster ? RasterEffectSource.Capture(raster, TileMip.Grow(compute, level)) : null,
            Previous = shown.Snapshot(write),
        };
        return (job, new EffectProxy(new TileSurface(), level, TileMip.Grow(window, level), cache.Stack, cache.Edits));
    }
}
