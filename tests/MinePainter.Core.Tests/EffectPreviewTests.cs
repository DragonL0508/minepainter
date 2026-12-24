using MinePainter.Core.Adjustments;
using MinePainter.Core.Compositing;
using MinePainter.Core.Effects;
using MinePainter.Core.History;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>
/// 改了效果或內容、正式結果還沒好之前看到的預覽：樣子跟正式的一樣、不佔正式運算的時間，正式的一到就整份換掉。
/// 畫面怎麼把它畫出來見 App 的 EffectPreviewFrameTests。
/// </summary>
public class EffectPreviewTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    /// <summary>畫面上看得到的範圍：只碰得到第一格。</summary>
    private static readonly SKRectI Corner = new(0, 0, 200, 200);

    /// <summary>一份編輯中的文件，效果執行緒都停掉：輪到誰、畫不畫代理由測試一步一步叫。</summary>
    private static EditorSession Open(int width, int height, SKColor color)
    {
        var session = new EditorSession(ImageCodec.CreateBlankDocument(width, height, color));
        session.Compositor.StopRendering();
        return session;
    }

    private static RasterLayer LayerOf(EditorSession session) => (RasterLayer)session.Document.ActiveLayer!;

    private static void Restack(LayerNode layer, params LayerEffect[] effects)
    {
        lock (layer.Document!.SyncRoot) layer.SetEffects(effects);
    }

    private static bool RenderProxy(EditorSession session, SKRectI? visible = null, int level = 0) =>
        LayerEffectRenderer.RenderProxy(session.Document, visible ?? Corner, level);

    /// <summary>效果執行緒醒來領一份正式的，回傳還要等幾毫秒（int.MaxValue＝沒有事）。</summary>
    private static int RenderNext(EditorSession session) =>
        LayerEffectRenderer.RenderNext(session.Document, priority: Corner, viewLevel: 0);

    private static LayerEffect Paint(SKColor color, Action? onRender = null) => LayerEffect.Create(new ProbeEffect(ctx =>
    {
        onRender?.Invoke();
        Array.Fill(ctx.Dst, (uint)color);
    }));

    private static uint At(TileSurface surface, int x, int y) =>
        LayerEffectRenderer.ReadPixels(surface, SKRectI.Create(x, y, 1, 1))[0];

    // ---- 樣子 ----

    private static TheoryData<string> EffectsWhere(Func<IEffect, bool> filter)
    {
        var ids = new TheoryData<string>();
        foreach (var entry in EffectRegistry.All)
            if (filter(entry.Create())) ids.Add(entry.Id);
        return ids;
    }

    public static TheoryData<string> Every() => EffectsWhere(_ => true);

    /// <summary>內容比看得到的大、圖層有位移、看得到的地方有透明的洞也有一塊純色。</summary>
    private static EditorSession Scene()
    {
        var session = Open(1000, 600, SKColors.Transparent);
        var layer = LayerOf(session);
        layer.Offset = new SKPointI(37, -21);
        PixelProbe.Paint(layer, new SKRectI(100, 40, 900, 560));
        lock (session.Document.SyncRoot)
        {
            layer.Surface.Fill(new SKRectI(300, 330, 360, 380), SKColors.Transparent);
            layer.Surface.Fill(new SKRectI(420, 300, 500, 360), SKColors.Orange);
        }
        return session;
    }

    private static void AssertProxyIsExact(EditorSession session, int tolerance)
    {
        Assert.True(RenderProxy(session, new SKRectI(300, 290, 420, 400)));
        var layer = LayerOf(session);
        var proxy = layer.FxCache.Proxy!;
        Assert.Equal(new SKRectI(256, 256, 512, 512), proxy.Window); // 圖層座標，對齊到格線
        PixelProbe.Equal(EffectReference.FromScratch(layer, proxy.Window),
            LayerEffectRenderer.ReadPixels(proxy.Surface, proxy.Window), tolerance);
    }

    /// <summary>檢視原寸時，只算看得到的那一塊跟整層算完再裁下那一塊一樣：換成正式結果的時候畫面不會動。</summary>
    [Theory]
    [MemberData(nameof(Every))]
    public void 檢視原寸的代理_跟正式結果一樣(string id)
    {
        using var session = Scene();
        var effect = EffectSerializer.Load(id, null);
        Restack(LayerOf(session), LayerEffect.Create(effect));
        AssertProxyIsExact(session, EffectReference.Tolerance(effect));
    }

    /// <summary>代理的外擴進位過，比正式的寬一點：長到內容外面的那一圈也要一樣，不能多畫也不能濃淡不同。</summary>
    [Theory]
    [MemberData(nameof(Every))]
    public void 檢視原寸的代理_內容外面那一圈也跟正式結果一樣(string id)
    {
        using var session = Open(600, 500, SKColors.Transparent);
        var layer = LayerOf(session);
        layer.Offset = new SKPointI(60, 50);
        PixelProbe.Paint(layer, SKRectI.Create(60, 50, Tile.Size, Tile.Size)); // 剛好填滿一格：外擴從內容的邊上開始
        var effect = EffectSerializer.Load(id, null);
        var outline = LayerEffect.Create(new ObjectOutlineEffect { Width = 3 });
        foreach (var stack in new LayerEffect[][] { [LayerEffect.Create(effect)], [outline, LayerEffect.Create(effect)] })
        {
            Restack(layer, stack);
            layer.FxCache.Speed = (15, 0); // 別讓跑測試的機器快慢決定畫多清楚
            Assert.True(RenderProxy(session, session.Document.Bounds));
            var proxy = layer.FxCache.Proxy!;
            PixelProbe.Equal(EffectReference.FromScratch(layer, proxy.Window),
                LayerEffectRenderer.ReadPixels(proxy.Surface, proxy.Window), EffectReference.Tolerance(effect));
        }
    }

    [Fact]
    public void 疊了好幾道_有的只套在選取裡_代理一樣逐位元相同()
    {
        using var session = Scene();
        var layer = LayerOf(session);
        var selection = PixelProbe.Circle(session.Document.Bounds, 330, 330, 70);
        Restack(layer,
            LayerEffect.CreateFor(layer, session.Document.Bounds, new AdjustmentEffect(new InvertAdjustment()), selection),
            LayerEffect.Create(new ObjectOutlineEffect { Width = 9, Color = SKColors.Crimson }),
            LayerEffect.Create(new ObjectShadowEffect { OffsetX = 12, OffsetY = -7, Blur = 9 }) with { Enabled = false },
            LayerEffect.CreateFor(layer, session.Document.Bounds, new GaussianBlurEffect { Radius = 6 }, selection));
        AssertProxyIsExact(session, 0);
    }

    public static TheoryData<string> Scalable() => EffectsWhere(effect =>
        LayerEffectRenderer.ScalesDown(effect) && effect.Parameters.Any(def => def is SliderParam { Geometric: true }));

    /// <summary>
    /// 縮小檢視時用縮小的來源算，長度參數跟著縮。要像「算好再縮小」；對照組是忘了縮參數的樣子（外框會粗成四倍）。
    /// </summary>
    [Theory]
    [MemberData(nameof(Scalable))]
    public void 縮小檢視的代理_看起來是正式結果縮小後的樣子(string id)
    {
        const int level = 2;
        var small = SKRectI.Create(1024 >> level, 768 >> level);
        var effect = EffectSerializer.Load(id, null);
        foreach (var slider in effect.Parameters.OfType<SliderParam>().Where(slider => slider.Geometric))
            effect = (IEffect)slider.With(effect, Math.Round(slider.Max / 10) * 4); // 夠長才看得出差別，除得盡才沒有捨入

        using var session = Open(1024, 768, SKColors.Transparent);
        var layer = LayerOf(session);
        lock (session.Document.SyncRoot)
        {
            // 邊都在四的倍數上：縮小之後一樣是乾淨的邊
            layer.Surface.Fill(new SKRectI(256, 160, 768, 608), SKColors.SteelBlue);
            layer.Surface.Fill(new SKRectI(320, 224, 448, 352), SKColors.Orange);
            layer.Surface.Fill(new SKRectI(576, 224, 672, 288), SKColors.Transparent);
        }
        using var source = layer.Surface.Snapshot();
        using var preview = new LayerEffectPreview(session, layer, LayerEffect.Create(effect), isNew: true);
        Assert.True(RenderProxy(session, session.Document.Bounds, level));
        var shown = layer.FxCache.Proxy!;
        Assert.Equal(level, shown.Level);
        var proxy = LayerEffectRenderer.ReadPixels(shown.Surface, small);
        LayerEffectRenderer.RenderLayerNow(session.Document, layer); // 正式的好了，代理當場收掉
        using var formal = layer.FxCache.Surface.Snapshot();
        var expected = TileMip.Read(formal, level, small);

        using var shrunk = Open(small.Width, small.Height, SKColors.Transparent);
        var unscaled = LayerOf(shrunk);
        lock (shrunk.Document.SyncRoot)
            BackgroundRemovalCommand.WriteRegion(unscaled.Surface, small, TileMip.Read(source, level, small));
        Restack(unscaled, LayerEffect.Create(effect));
        LayerEffectRenderer.RenderLayerNow(shrunk.Document, unscaled);

        var off = PixelProbe.Distance(expected, proxy);
        var wrong = PixelProbe.Distance(expected, LayerEffectRenderer.ReadPixels(unscaled.FxCache.Surface, small));
        Assert.True(off * 4 <= wrong, $"代理平均差 {off:0.00}，參數沒縮的差 {wrong:0.00}");
    }

    // ---- 什麼時候算什麼 ----

    [Fact]
    public void 對話框開著只畫代理_確定後正式的馬上開工_代理留到換好的那一刻()
    {
        using var session = Open(1024, 256, SKColors.Red);
        var cache = LayerOf(session).FxCache;
        var runs = new List<(int Width, bool ProxyShown)>();
        var effect = new ProbeEffect(ctx =>
        {
            runs.Add((ctx.Width, cache.Proxy != null));
            Array.Fill(ctx.Dst, (uint)SKColors.Blue);
        });
        using var preview = new LayerEffectPreview(session, LayerOf(session), LayerEffect.Create(effect), isNew: true);

        Assert.Equal(int.MaxValue, RenderNext(session));
        Assert.True(RenderProxy(session));
        Assert.False(RenderProxy(session), "已經是最新的，不必再畫");
        Assert.Equal(int.MaxValue, RenderNext(session));
        Assert.Equal((uint)SKColors.Blue, At(cache.Proxy!.Surface, 10, 10));
        Assert.False(cache.UpToDate);

        preview.Commit(effect);
        Assert.NotNull(cache.Proxy);
        Assert.Equal(0, RenderNext(session)); // 不等手停下來
        Assert.Null(cache.Proxy);
        Assert.True(cache.UpToDate);
        Assert.Equal([(Tile.Size, false), (1024, true)], runs);
        Assert.Equal((uint)SKColors.Blue, At(cache.Surface, 1000, 10));
    }

    [Fact]
    public void 畫面移到別處_代理跟過去()
    {
        using var session = Open(1024, 256, SKColors.Red);
        var cache = LayerOf(session).FxCache;
        using var preview = new LayerEffectPreview(session, LayerOf(session), Paint(SKColors.Blue), isNew: true);
        var elsewhere = new SKRectI(800, 0, 1000, 200);

        Assert.True(RenderProxy(session));
        Assert.True(RenderProxy(session, elsewhere));
        Assert.True(cache.Proxy!.Window.Contains(elsewhere));
        Assert.Equal((uint)SKColors.Blue, At(cache.Proxy.Surface, 900, 100));
        Assert.False(RenderProxy(session, elsewhere));
    }

    /// <summary>取消對話框、復原：堆疊回到算好的那一份，畫面當場就對，什麼都不必再算。</summary>
    [Fact]
    public void 堆疊改回算好的那份_不重算_代理當場收掉()
    {
        using var session = Open(512, 256, SKColors.Red);
        var layer = LayerOf(session);
        var cache = layer.FxCache;
        var runs = 0;
        var original = Paint(SKColors.Blue, () => runs++);
        var changed = Paint(SKColors.Lime).Effect;
        Restack(layer, original);
        LayerEffectRenderer.RenderLayerNow(session.Document, layer);
        var tile = cache.Surface.GetTileForRead(new TileIndex(1, 0));

        using (var preview = new LayerEffectPreview(session, layer, original, isNew: false))
        {
            preview.Preview(changed, CancellationToken.None);
            Assert.True(RenderProxy(session));
            Assert.NotNull(cache.Proxy);
            Assert.False(cache.UpToDate);
            preview.Cancel();
        }
        AssertUntouched();

        LayerEffectCommands.Replace(session.Document, session.History, layer, original with { Effect = changed });
        Assert.True(RenderProxy(session));
        Assert.False(cache.UpToDate);
        Assert.True(session.Undo());
        AssertUntouched();

        void AssertUntouched()
        {
            Assert.True(cache.UpToDate);
            Assert.Null(cache.Proxy);
            Assert.Equal(int.MaxValue, RenderNext(session));
            Assert.Same(tile, cache.Surface.GetTileForRead(new TileIndex(1, 0)));
            Assert.Equal(1, runs);
        }
    }

    /// <summary>落地的筆劃、放開的變形都在等效果快取跟上，對話框不能把它們一起擋住。</summary>
    [Fact]
    public void 對話框開著時像素變了_正式的照算()
    {
        using var session = Open(256, 256, SKColors.Red);
        var layer = LayerOf(session);
        var original = Paint(SKColors.Blue);
        Restack(layer, original);
        LayerEffectRenderer.RenderLayerNow(session.Document, layer);
        using var preview = new LayerEffectPreview(session, layer, original, isNew: false);
        preview.Preview(Paint(SKColors.Lime).Effect, CancellationToken.None);
        Assert.True(SpinWait.SpinUntil(() => RenderNext(session) == int.MaxValue, Patience)); // 手停下來也不算
        Assert.False(layer.FxCache.UpToDate);

        layer.InvalidateAll();
        Assert.True(SpinWait.SpinUntil(() => RenderNext(session) != 0 && layer.FxCache.UpToDate, Patience), "對話框把它擋住了");
    }

    [Theory]
    [InlineData("圖層關著")]
    [InlineData("在有效果的群組裡")] // 畫面拿的是整組算好的那份
    [InlineData("不在畫面上")]
    public void 沒有預覽可看的_正式的不等對話框關(string what)
    {
        using var session = Open(1024, 512, SKColors.Red);
        var doc = session.Document;
        var layer = new RasterLayer { IsVisible = what != "圖層關著" };
        lock (doc.SyncRoot)
        {
            var parent = doc.Root;
            if (what == "在有效果的群組裡")
            {
                doc.Root.Add(parent = new GroupLayer());
                parent.SetEffects([LayerEffect.Create(new ObjectOutlineEffect())]);
            }
            parent.Add(layer);
            layer.Surface.Fill(what == "不在畫面上" ? new SKRectI(800, 300, 900, 400) : new SKRectI(50, 50, 150, 150), SKColors.Blue);
        }
        using var preview = new LayerEffectPreview(session, layer, LayerEffect.Create(new ObjectFillEffect()), isNew: true);

        Assert.False(RenderProxy(session));
        while (RenderNext(session) == 0) { }
        Assert.True(layer.FxCache.UpToDate);
    }

    [Fact]
    public void 畫得慢就先給粗的_手停了補清楚_確定之後不必補()
    {
        using var session = Open(1024, 1024, SKColors.Red);
        var cache = LayerOf(session).FxCache;
        var view = new SKRectI(0, 0, 900, 900);
        using var preview = new LayerEffectPreview(session, LayerOf(session), LayerEffect.Create(new ObjectFillEffect()), isNew: true);

        cache.Speed = (150, 0); // 照檢視的清晰度畫要 45 毫秒，趕不上手
        Assert.True(RenderProxy(session, view, 1));
        Assert.Equal(2, cache.Proxy!.Level);
        Assert.True(RenderProxy(session, view, 1));
        Assert.Equal(1, cache.Proxy!.Level);
        Assert.False(RenderProxy(session, view, 1));

        cache.Speed = (150, 1);
        var final = new ObjectFillEffect { Opacity = 50 };
        preview.Preview(final, CancellationToken.None);
        Assert.True(RenderProxy(session, view, 1));
        Assert.Equal(2, cache.Proxy!.Level);
        preview.Commit(final);
        Assert.False(RenderProxy(session, view, 1), "正式的正在算了，別跟它搶核心");
    }

    /// <summary>手不停的時候，每一張畫好都已經不是最新的：只收最新的話，畫面就一直停在更舊的那份。</summary>
    [Fact]
    public void 畫代理的途中像素又變了_先上畫面_再照新的畫()
    {
        using var session = Open(256, 256, SKColors.Red);
        var layer = LayerOf(session);
        var edited = false;
        Restack(layer, LayerEffect.Create(new ProbeEffect(ctx =>
        {
            ctx.CopySrcToDst();
            if (edited) return;
            edited = true;
            lock (session.Document.SyncRoot) layer.Surface.Fill(session.Document.Bounds, SKColors.Blue);
            layer.InvalidateAll();
        })));

        Assert.True(RenderProxy(session));
        Assert.Equal((uint)SKColors.Red, At(layer.FxCache.Proxy!.Surface, 10, 10));
        Assert.True(RenderProxy(session));
        Assert.Equal((uint)SKColors.Blue, At(layer.FxCache.Proxy!.Surface, 10, 10));
        Assert.False(RenderProxy(session));
    }

    // ---- 內容變了 ----

    /// <summary>打字、復原、清除：旁邊沒變的照看算好的那份，只補變了的那一帶，而且兩邊要接得起來。</summary>
    [Fact]
    public void 只改一小塊_預覽只畫那一帶_跟正式結果逐位元相同()
    {
        using var session = Scene();
        var doc = session.Document;
        var layer = LayerOf(session);
        var cache = layer.FxCache;
        Restack(layer,
            LayerEffect.Create(new ObjectOutlineEffect { Width = 9, Color = SKColors.Crimson }),
            LayerEffect.Create(new ObjectShadowEffect { OffsetX = 12, OffsetY = -7, Blur = 9 }));
        LayerEffectRenderer.RenderLayerNow(doc, layer);
        Assert.False(RenderProxy(session, doc.Bounds, 1), "沒有東西變，不必畫");
        cache.Speed = (15, 0); // 別讓跑測試的機器快慢決定畫多清楚

        var hole = new SKRectI(630, 370, 650, 390); // 圖層座標，在 (2,1) 那一格的正中間
        lock (doc.SyncRoot)
        {
            layer.Surface.Fill(hole, SKColors.Transparent);
            hole.Offset(layer.Offset.X, layer.Offset.Y);
            layer.Invalidate(hole);
        }
        Assert.True(cache.Rendered, "旁邊的還是對的");
        Assert.True(RenderProxy(session, doc.Bounds, 1));
        var proxy = cache.Proxy!;
        Assert.Equal((0, new SKRectI(512, 256, 768, 512)), (proxy.Level, proxy.Window)); // 夠快就畫原寸的
        PixelProbe.Equal(EffectReference.FromScratch(layer, proxy.Window),
            LayerEffectRenderer.ReadPixels(proxy.Surface, proxy.Window));
        Assert.False(RenderProxy(session, doc.Bounds, 1));

        LayerEffectRenderer.RenderLayerNow(doc, layer);
        Assert.Null(cache.Proxy);
        lock (doc.SyncRoot) cache.ShowPlain();
        Assert.True(cache.UpToDate, "已經是對的，沒有理由退回沒套效果的樣子");
    }

    /// <summary>原寸的跟旁邊接得起來；趕不上手就跟檢視一樣清楚，再不行才更粗。</summary>
    [Theory]
    [InlineData(15.0, 0)]
    [InlineData(100.0, 1)]
    [InlineData(500.0, 2)]
    public void 改內容的預覽_算得越慢畫得越粗(double msPerMegapixel, int level)
    {
        using var session = Open(1024, 1024, SKColors.Red);
        var layer = LayerOf(session);
        Restack(layer, LayerEffect.Create(new ObjectFillEffect()));
        LayerEffectRenderer.RenderLayerNow(session.Document, layer);
        layer.InvalidateAll();
        layer.FxCache.Speed = (msPerMegapixel, 0);
        Assert.True(RenderProxy(session, session.Document.Bounds, 1));
        Assert.Equal(level, layer.FxCache.Proxy!.Level);
    }

    /// <summary>縮小了看起來就不一樣的效果，只能畫原寸的：要很久的話就不先畫，免得跟正式的搶核心。</summary>
    [Fact]
    public void 只能畫原寸的效果_檢視縮小又算得慢就直接等正式的()
    {
        using var session = Open(1024, 1024, SKColors.Red);
        var layer = LayerOf(session);
        Restack(layer, Paint(SKColors.Blue));
        layer.FxCache.Speed = (500, 0);
        Assert.False(RenderProxy(session, session.Document.Bounds, 1));
        layer.FxCache.Speed = (15, 0);
        Assert.True(RenderProxy(session, session.Document.Bounds, 1));
        Assert.Equal(0, layer.FxCache.Proxy!.Level);
    }

    /// <summary>關掉算好的那份（變形放開、輸入法打完字）是要畫面別再看舊的：新的還是要有預覽。</summary>
    [Fact]
    public void 退回沒套效果的樣子之後_一樣有預覽()
    {
        foreach (var effect in new IEffect[] { new ObjectShadowEffect(), new AdjustmentEffect(new InvertAdjustment()) })
        {
            using var session = Open(256, 256, SKColors.Red);
            var layer = LayerOf(session);
            var cache = layer.FxCache;
            Restack(layer, LayerEffect.Create(effect));
            LayerEffectRenderer.RenderLayerNow(session.Document, layer);
            lock (session.Document.SyncRoot)
            {
                cache.MarkAllDirty();
                cache.ShowPlain();
            }
            Assert.False(cache.Rendered);
            Assert.Equal(effect is AdjustmentEffect, cache.PendingAdjustment != null); // 色彩濾鏡就夠了
            Assert.Equal(effect is ObjectShadowEffect, RenderProxy(session));
            Assert.Equal(effect is ObjectShadowEffect, cache.Proxy != null);
        }
    }

    /// <summary>東西提到覆疊上了，畫面正在看的預覽裡還留著它，就是兩份。整張收掉則是旁邊的外框也跟著不見。</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void 東西被提走_預覽裡只挖掉那一塊(int level)
    {
        using var session = Open(512, 256, SKColors.Red);
        var layer = LayerOf(session);
        using var preview = new LayerEffectPreview(session, layer,
            LayerEffect.Create(new ObjectOutlineEffect { Width = 2 }), isNew: true);
        Assert.True(RenderProxy(session, session.Document.Bounds, level));
        lock (session.Document.SyncRoot) LayerEffectRenderer.ClearCacheRegionLocked(layer, new SKRectI(100, 40, 140, 80));

        var proxy = layer.FxCache.Proxy!;
        Assert.Equal(level, proxy.Level);
        Assert.Equal(0u, At(proxy.Surface, 120 >> level, 60 >> level));
        Assert.Equal((uint)SKColors.Red, At(proxy.Surface, 80 >> level, 60 >> level));
        Assert.Equal((uint)SKColors.Red, At(proxy.Surface, 300 >> level, 60 >> level));
        Assert.True(RenderProxy(session, session.Document.Bounds, level), "補過的只是撐場面，要照現在的內容再畫");
    }

    [Fact]
    public void 畫預覽的途中東西被提走_那張不上畫面()
    {
        using var session = Open(256, 256, SKColors.Red);
        var doc = session.Document;
        var layer = LayerOf(session);
        var lifted = false;
        Restack(layer, LayerEffect.Create(new ProbeEffect(ctx =>
        {
            ctx.CopySrcToDst();
            if (lifted) return;
            lifted = true;
            lock (doc.SyncRoot)
            {
                layer.Surface.Fill(doc.Bounds, SKColors.Transparent);
                LayerEffectRenderer.ClearCacheRegionLocked(layer, doc.Bounds);
            }
        })));
        Assert.True(RenderProxy(session));
        Assert.Null(layer.FxCache.Proxy);
        Assert.True(RenderProxy(session));
        Assert.Equal(0u, At(layer.FxCache.Proxy!.Surface, 10, 10));
    }

    /// <summary>拖滑桿時一秒重畫幾十張：每張都新配好幾塊、一塊好幾 MB 的話，垃圾回收會讓整個程式一頓一頓。</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void 拖滑桿時撿上一張用過的暫存_不再一直新配(int level)
    {
        using var session = Open(1200, 800, SKColors.Red);
        var least = long.MaxValue;
        // 別的測試同時在跑，留著的隨時會被垃圾回收收走：一直往下拉，直到有一張整套都撿得到
        for (var width = 3; width < 100 && least > 1 << 20; width++)
        {
            Restack(LayerOf(session), LayerEffect.Create(new ObjectOutlineEffect { Width = width, Smooth = 4 }));
            var before = GC.GetAllocatedBytesForCurrentThread();
            Assert.True(RenderProxy(session, session.Document.Bounds, level));
            least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        Assert.True(least <= 1 << 20, $"最省的那張也新配了 {least:N0} 位元組");
    }

    // ---- 正式結果 ----

    [Fact]
    public void 對話框開著時匯出與烙印_拿到的是整層算完的()
    {
        using var session = Open(1024, 256, SKColors.Red);
        var layer = LayerOf(session);
        using var preview = new LayerEffectPreview(session, layer,
            LayerEffect.Create(new ObjectFillEffect { Color = SKColors.Lime }), isNew: true);
        Assert.True(RenderProxy(session, level: 1)); // 只有一角，而且是縮小的
        Assert.DoesNotContain(PixelProbe.Composite(session.Document), p => p != (uint)SKColors.Lime);

        preview.Preview(new ObjectFillEffect { Color = SKColors.Blue }, CancellationToken.None);
        Assert.True(RenderProxy(session, level: 1));
        Assert.True(LayerEffectCommands.Bake(session, layer));
        Assert.DoesNotContain(PixelProbe.Read(layer, session.Document.Bounds), p => p != (uint)SKColors.Blue);
    }

    /// <summary>
    /// 堆疊從 <paramref name="before"/>（萊姆綠那一道會在第二次算的時候停下來等）換成 <paramref name="after"/>，
    /// 算到一半右邊那一格又畫了一筆。依序記下每次寫回時左右兩格的顏色。
    /// </summary>
    private static async Task<List<(uint Left, uint Right)>> EditDuringRestack(
        Func<LayerEffect, LayerEffect[]> before, Func<LayerEffect, LayerEffect[]> after, Action<RasterLayer>? onPublished = null)
    {
        using var session = Open(768, 256, SKColors.Red);
        var doc = session.Document;
        var layer = LayerOf(session);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var armed = false;
        var lime = Paint(SKColors.Lime, () =>
        {
            if (!armed || entered.IsSet) return;
            entered.Set();
            release.Wait(Patience);
        });
        Restack(layer, before(lime));
        LayerEffectRenderer.RenderLayerNow(doc, layer);
        armed = true;
        Restack(layer, after(lime));

        var published = new List<(uint, uint)>();
        void Note(LayerNode node)
        {
            if (!ReferenceEquals(node, layer)) return;
            lock (doc.SyncRoot) published.Add((At(layer.FxCache.Surface, 10, 10), At(layer.FxCache.Surface, 700, 10)));
            onPublished?.Invoke(layer);
        }
        LayerEffectRenderer.LayerRendered += Note;
        try
        {
            var work = Task.Run(() => LayerEffectRenderer.RenderLayerNow(doc, layer));
            Assert.True(entered.Wait(Patience), "效果沒有開工");
            var dab = new SKRectI(600, 100, 620, 120);
            lock (doc.SyncRoot) layer.Surface.Fill(dab, SKColors.Black);
            layer.Invalidate(dab);
            release.Set();
            await work;
        }
        finally
        {
            release.Set();
            LayerEffectRenderer.LayerRendered -= Note;
        }
        Assert.True(layer.FxCache.UpToDate);
        return published;
    }

    private static readonly LayerEffect Invert = LayerEffect.Create(new AdjustmentEffect(new InvertAdjustment()));

    /// <summary>畫面正拿算好的那份再套一道濾鏡：先換好的那幾格會套到兩次，所以要換就一次全換。</summary>
    [Fact]
    public async Task 只加一道調色_結果一次全換_途中像素又變了就整份重來() =>
        Assert.Equal([((uint)SKColors.Magenta, (uint)SKColors.Magenta)],
            await EditDuringRestack(lime => [lime], lime => [lime, Invert]));

    /// <summary>接著畫的每一筆都把整份叫停的話，手不停就一直看不到新的效果。沒畫到的地方先換上去。</summary>
    [Fact]
    public async Task 換參數之後接著畫_沒畫到的地方先換成新的() =>
        Assert.Equal([((uint)SKColors.Lime, (uint)SKColors.Blue), ((uint)SKColors.Lime, (uint)SKColors.Lime)],
            await EditDuringRestack(_ => [Paint(SKColors.Blue)], lime => [lime]));

    /// <summary>拿掉調色只換到一半，又把調色加回來：還沒換到的那幾格本來就調過，畫面不能再套一次。</summary>
    [Fact]
    public async Task 堆疊只換到一半_畫面不拿它來套濾鏡()
    {
        var seen = new List<bool>();
        await EditDuringRestack(lime => [lime, Invert], lime => [lime], layer =>
        {
            lock (layer.Document!.SyncRoot)
            {
                var now = layer.Effects;
                layer.SetEffects([.. now, Invert]);
                seen.Add(layer.FxCache.PendingAdjustment != null);
                layer.SetEffects(now);
            }
        });
        Assert.Equal([false, true], seen); // 全部換好之後就可以了
    }

    // ---- 只差一道色彩調整 ----

    [Fact]
    public void 只差一道色彩調整_告訴畫面濾鏡要套在哪一份上()
    {
        using var session = Open(256, 256, SKColors.Red);
        var layer = LayerOf(session);
        var cache = layer.FxCache;
        var fill = LayerEffect.Create(new ObjectFillEffect { Color = SKColors.Lime });
        var invert = LayerEffect.Create(new AdjustmentEffect(new InvertAdjustment()));
        var limited = LayerEffect.Create(invert.Effect, PixelProbe.Circle(session.Document.Bounds, 100, 100, 50).Mask);

        Restack(layer, invert);
        Assert.Equal((invert, true), cache.PendingAdjustment!.Value);
        Assert.False(RenderProxy(session)); // 色彩濾鏡就夠了
        Restack(layer, fill, invert);
        Assert.Null(cache.PendingAdjustment); // 前面那道也還沒算
        Restack(layer, limited);
        Assert.Null(cache.PendingAdjustment); // 只套在選取裡
        Restack(layer, LayerEffect.Create(new AdjustmentEffect(new LutAdjustment())));
        Assert.Null(cache.PendingAdjustment); // 色彩濾鏡做不到

        Restack(layer, fill);
        LayerEffectRenderer.RenderLayerNow(session.Document, layer);
        Restack(layer, fill, invert);
        Assert.Equal((invert, false), cache.PendingAdjustment!.Value);
        Restack(layer, fill, limited);
        Assert.Null(cache.PendingAdjustment);
        Restack(layer, fill with { Enabled = false }, invert);
        Assert.Equal((invert, true), cache.PendingAdjustment!.Value);

        LayerEffectRenderer.RenderLayerNow(session.Document, layer);
        Assert.Null(cache.PendingAdjustment); // 算好的那份已經套過了
        Assert.Equal((uint)SKColors.Cyan, At(cache.Surface, 10, 10));
    }

    // ---- 接到合成器上 ----

    [Fact]
    public void 畫面走GPU時_合成器自己畫代理並叫醒畫面_確定後補上正式的()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(1024, 1024, SKColors.Red));
        var doc = session.Document;
        var cache = LayerOf(session).FxCache;
        session.Compositor.OnDemand = true;
        session.Compositor.SetVisibleTiles(new SKRectI(0, 0, 1, 1), 1);
        using var redraw = new ManualResetEventSlim();
        session.Compositor.TilesReady += () =>
        {
            lock (doc.SyncRoot)
                if (cache.HasCurrentProxy) redraw.Set();
        };

        var effect = new ObjectFillEffect { Color = SKColors.Lime };
        using var preview = new LayerEffectPreview(session, LayerOf(session), LayerEffect.Create(effect), isNew: true);
        Assert.True(redraw.Wait(Patience), "沒有畫代理，或畫好了沒有人叫畫面");
        lock (doc.SyncRoot)
        {
            Assert.Equal(1, cache.Proxy!.Level);
            Assert.False(cache.Rendered, "對話框還開著就在算全解析度的");
        }

        preview.Commit(effect);
        Assert.True(SpinWait.SpinUntil(() => cache.UpToDate, Patience), "確定之後沒有補上正式的");
        lock (doc.SyncRoot)
        {
            Assert.Null(cache.Proxy);
            Assert.Equal((uint)SKColors.Lime, At(cache.Surface, 1000, 1000));
        }
    }
}
