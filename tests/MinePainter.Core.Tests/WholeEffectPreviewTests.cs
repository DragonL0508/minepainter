using MinePainter.Core.Adjustments;
using MinePainter.Core.Effects;
using MinePainter.Core.History;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using MinePainter.Core.Vectors;
using SkiaSharp;
using Xunit;
using static MinePainter.Core.Effects.EffectMath;

namespace MinePainter.Core.Tests;

/// <summary>
/// 要看整層、看位置，或縮小了就走樣的效果，拖滑桿時也馬上有東西看：整塊範圍一起縮小了算，手停下來再換成正式的。
/// 什麼時候算、怎麼收掉見 <see cref="EffectPreviewTests"/>。
/// </summary>
public class WholeEffectPreviewTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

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

    private static bool RenderProxy(EditorSession session, int level) =>
        LayerEffectRenderer.RenderProxy(session.Document, session.Document.Bounds, level);

    // ---- 樣子 ----

    private const int PhotoWidth = 1000, PhotoHeight = 600; // 縮到八分之一也除得盡

    /// <summary>像照片的來源：大塊的明暗、細碎的紋理、幾道銳利的邊。</summary>
    private static readonly Lazy<uint[]> Photo = new(() =>
    {
        var pixels = new uint[PhotoWidth * PhotoHeight];
        Parallel.For(0, PhotoHeight, y =>
        {
            for (var x = 0; x < PhotoWidth; x++)
            {
                var light = 125 + 110 * Fbm(x / 170f, y / 170f, 7, .5f, 5);
                var hue = 45 * Fbm(x / 260f, y / 260f, 2, .5f, 9);
                var ring = (int)(MathF.Sqrt((x - 640) * (x - 640) + (y - 300) * (y - 300)) / 45) is 1 or 3 or 4 ? 60 : 0;
                pixels[y * PhotoWidth + x] = Pack((int)(light - hue - ring), (int)(light + hue / 2), (int)(light + hue + ring), 255);
            }
        });
        return pixels;
    });

    /// <summary>
    /// 縮小了算的只是個大概也沒關係，但一定要比「還沒套的樣子」像正式結果：不然拖了滑桿，看到的是在騙人。
    /// 說好看起來一樣的（正式的要等按下確定），門檻高一點。
    /// </summary>
    [Theory]
    [MemberData(nameof(EffectPreviewTests.Every), MemberType = typeof(EffectPreviewTests))]
    public void 縮小了算的預覽_比還沒套的樣子更像正式結果(string id)
    {
        using var session = Open(PhotoWidth, PhotoHeight, SKColors.Transparent);
        var doc = session.Document;
        var layer = LayerOf(session);
        var cache = layer.FxCache;
        layer.Offset = new SKPointI(-40, 24);
        var view = SKRectI.Create(40, -24, PhotoWidth, PhotoHeight); // 圖層座標
        lock (doc.SyncRoot) BackgroundRemovalCommand.WriteRegion(layer.Surface, view, Photo.Value);

        using var preview = new LayerEffectPreview(session, layer, LayerEffect.Create(EffectSerializer.Load(id, null)), isNew: true);
        var shown = new List<uint[]>();
        foreach (var (level, speed) in new[] { (1, 60), (2, 150), (3, 400) }) // 慢到剛好得縮到這一階才趕得上手
        {
            cache.Speed = (speed, 0);
            Assert.True(RenderProxy(session, level));
            Assert.Equal(level, cache.Proxy!.Level);
            shown.Add(LayerEffectRenderer.ReadPixels(cache.Proxy.Surface, TileMip.Shrink(view, level)));
            lock (doc.SyncRoot) cache.DropProxy();
        }
        LayerEffectRenderer.RenderLayerNow(doc, layer);

        var share = LayerEffectRenderer.ScalesDown(preview.Entry.Effect) ? .5 : .8;
        using var formal = cache.Surface.Snapshot();
        using var plain = layer.Surface.Snapshot();
        for (var level = 1; level <= TileMip.MaxLevel; level++)
        {
            var expected = TileMip.Read(formal, level, TileMip.Shrink(view, level));
            var original = TileMip.Read(plain, level, TileMip.Shrink(view, level));
            var untouched = PixelProbe.Distance(expected, original);
            var off = preview.Entry.Effect is AddNoiseEffect // 雜訊每次都不一樣，比的是一樣吵
                ? Math.Abs(PixelProbe.Distance(shown[level - 1], original) - untouched)
                : PixelProbe.Distance(expected, shown[level - 1]);
            Assert.True(off <= Math.Max(3, untouched * share), $"第 {level} 階：預覽平均差 {off:0.0}，還沒套的差 {untouched:0.0}");
        }
    }

    /// <summary>畫布的長寬除不盡時，縮小後最外一排混了畫布外的透明：夾住邊緣取樣的效果會把它一路拖進畫面裡。</summary>
    [Fact]
    public void 畫布除不盡_預覽裡不會混進畫布外的透明()
    {
        foreach (var effect in new IEffect[] { new RadialBlurEffect { Angle = 90 }, new GlitchEffect { Edge = 0 }, new FocusEffect() })
        {
            using var session = Open(1001, 603, SKColors.Red);
            var cache = LayerOf(session).FxCache;
            using var preview = new LayerEffectPreview(session, LayerOf(session), LayerEffect.Create(effect), isNew: true);
            cache.Speed = (400, 0);
            Assert.True(RenderProxy(session, 3));
            Assert.Equal(3, cache.Proxy!.Level);
            Assert.DoesNotContain(LayerEffectRenderer.ReadPixels(cache.Proxy.Surface, SKRectI.Create(1001 >> 3, 603 >> 3)),
                pixel => A(pixel) != 255);
        }
    }

    /// <summary>格子大小縮小後帶小數：捨入成整數的話，愈往右下錯得愈遠，拖的時候看到的格子跟按下確定的對不上。</summary>
    [Fact]
    public void 馬賽克的格子縮成小數_排過去不會錯開()
    {
        using var session = Open(PhotoWidth, PhotoHeight, SKColors.Transparent);
        var layer = LayerOf(session);
        lock (session.Document.SyncRoot) BackgroundRemovalCommand.WriteRegion(layer.Surface, session.Document.Bounds, Photo.Value);
        using var preview = new LayerEffectPreview(session, layer, LayerEffect.Create(new PixelateEffect { CellSize = 26 }), isNew: true);
        Assert.True(RenderProxy(session, 2)); // 26 ÷ 4 = 6.5
        Assert.Equal(2, layer.FxCache.Proxy!.Level);
        var small = TileMip.Shrink(session.Document.Bounds, 2);
        var shown = LayerEffectRenderer.ReadPixels(layer.FxCache.Proxy.Surface, small);
        LayerEffectRenderer.RenderLayerNow(session.Document, layer);
        using var formal = layer.FxCache.Surface.Snapshot();
        Assert.InRange(PixelProbe.Distance(TileMip.Read(formal, 2, small), shown), 0, 1.5);
    }

    // ---- 什麼時候算什麼 ----

    /// <summary>
    /// 對話框開著、拖一下滑桿再停手：依序看到第幾階的預覽，最後有沒有換成正式的。一百萬像素要幾毫秒由參數決定，
    /// 每一張畫完都釘回去，不看跑測試的機器：<paramref name="guess"/>＝還沒畫過時的估計，<paramref name="actual"/>＝畫了才知道的。
    /// </summary>
    private static string DragAndPause(int viewLevel, double guess, double actual, params IEffect[] stack)
    {
        using var session = Open(1024, 1024, SKColors.Red);
        var doc = session.Document;
        var layer = LayerOf(session);
        var cache = layer.FxCache;
        Restack(layer, [.. stack[..^1].Select(e => LayerEffect.Create(e))]);
        using var preview = new LayerEffectPreview(session, layer, LayerEffect.Create(stack[^1]), isNew: true);
        var seen = new List<object>();
        for (cache.Speed = (guess, 0); RenderProxy(session, viewLevel); cache.Speed = (actual, 0)) seen.Add(cache.Proxy!.Level);
        cache.Speed = (actual, 0);
        Assert.True(SpinWait.SpinUntil(() =>
            LayerEffectRenderer.RenderNext(doc, priority: doc.Bounds, viewLevel: viewLevel) == int.MaxValue, Patience));
        Assert.Equal(cache.UpToDate, cache.Proxy == null);
        if (cache.UpToDate) seen.Add("正式");
        return string.Join(" ", seen);
    }

    /// <summary>雜訊、筆觸、圖樣縮小了只有個大概：照它調參數會調錯，停手就要算正式的。其他的等按下確定。</summary>
    [Fact]
    public void 縮小了會走樣的_對話框開著也在停手後換成正式的()
    {
        Assert.Equal("1", DragAndPause(1, 80, 80, new TwistEffect()));
        Assert.Equal("1", DragAndPause(1, 80, 80, new ObjectOutlineEffect(), new VignetteEffect()));
        Assert.Equal("1 正式", DragAndPause(1, 80, 80, new OilPaintingEffect()));
        Assert.Equal("1 正式", DragAndPause(1, 80, 80, new AddNoiseEffect(), new ObjectOutlineEffect())); // 有一道會走樣就算
    }

    /// <summary>畫了一張才知道原寸的也趕得上手：正式的不會來，預覽自己要補到原寸，不能停在走樣的那張。</summary>
    [Fact]
    public void 縮小了會走樣的_原寸的趕得上手就補到原寸() =>
        Assert.Equal("1 0", DragAndPause(1, 80, 15, new OilPaintingEffect()));

    /// <summary>檢視原寸時最後要看到原寸的，中間幾階先頂著。要看整層的，原寸那張跟正式的一樣貴：直接算正式的。</summary>
    [Fact]
    public void 檢視原寸_手停了一階一階補清楚()
    {
        Assert.Equal("3 2 1 0", DragAndPause(0, 400, 400, new ObjectOutlineEffect()));
        Assert.Equal("3 2 1 正式", DragAndPause(0, 400, 400, new TwistEffect()));
    }

    /// <summary>前面要看整層的那道已經算好，後面只加一道調色：色彩濾鏡就是正式的樣子，停手也不必整層重算。</summary>
    [Fact]
    public void 整層的效果後面加調色_對話框開著不重算()
    {
        using var session = Open(256, 256, SKColors.Red);
        var layer = LayerOf(session);
        Restack(layer, LayerEffect.Create(new TwistEffect()));
        LayerEffectRenderer.RenderLayerNow(session.Document, layer);
        using var preview = new LayerEffectPreview(session, layer,
            LayerEffect.Create(new AdjustmentEffect(new InvertAdjustment())), isNew: true);
        Assert.True(SpinWait.SpinUntil(() => LayerEffectRenderer.RenderNext(session.Document,
            priority: session.Document.Bounds, viewLevel: 0) == int.MaxValue, Patience));
        Assert.False(layer.FxCache.UpToDate);
    }

    /// <summary>要看整層的，改一小塊也是整張跟著變：預覽整個畫面一起換。只有糊的可以換就不換，免得畫一筆整個畫面糊一下。</summary>
    [Theory]
    [InlineData(15.0, 0)]
    [InlineData(100.0, 1)] // 跟檢視一樣清楚
    [InlineData(500.0, -1)]
    public void 改一小塊內容_整個畫面一起換_不拿比檢視糊的來換(double msPerMegapixel, int level)
    {
        using var session = Open(1024, 1024, SKColors.Red);
        var doc = session.Document;
        var layer = LayerOf(session);
        Restack(layer, LayerEffect.Create(new VignetteEffect()));
        LayerEffectRenderer.RenderLayerNow(doc, layer);
        var dab = new SKRectI(600, 600, 640, 640);
        lock (doc.SyncRoot) layer.Surface.Fill(dab, SKColors.Blue);
        layer.Invalidate(dab);

        layer.FxCache.Speed = (msPerMegapixel, 0);
        Assert.Equal(level >= 0, RenderProxy(session, 1));
        if (level < 0) return;
        var proxy = layer.FxCache.Proxy!;
        Assert.Equal((level, doc.Bounds), (proxy.Level, proxy.Window));
        if (level == 0)
            PixelProbe.Equal(EffectReference.FromScratch(layer, doc.Bounds), LayerEffectRenderer.ReadPixels(proxy.Surface, doc.Bounds));
    }

    // ---- 圖樣釘在圖層上 ----

    /// <summary>只補變了的那一塊，要跟旁邊接得起來。亂數的那兩個除外：那一塊換一批雜訊看不出來，不值得整層重算。</summary>
    [Theory]
    [MemberData(nameof(EffectPreviewTests.Every), MemberType = typeof(EffectPreviewTests))]
    public void 畫一筆之後補算的_跟整層重算的一樣(string id)
    {
        var effect = EffectSerializer.Load(id, null);
        if (effect is AddNoiseEffect or FrostedGlassEffect) return;
        using var session = Open(700, 500, SKColors.Transparent);
        var doc = session.Document;
        var layer = LayerOf(session);
        layer.Offset = new SKPointI(37, -21);
        PixelProbe.Paint(layer, new SKRectI(60, 40, 640, 460));
        Restack(layer, LayerEffect.Create(effect));
        LayerEffectRenderer.RenderLayerNow(doc, layer);

        lock (doc.SyncRoot) layer.Surface.Fill(new SKRectI(270, 230, 310, 260), SKColors.Orange);
        layer.Invalidate(SKRectI.Create(270 + 37, 230 - 21, 40, 30));
        LayerEffectRenderer.RenderLayerNow(doc, layer);
        var everywhere = new SKRectI(-200, -200, 1000, 800);
        PixelProbe.Equal(EffectReference.FromScratch(layer, everywhere),
            LayerEffectRenderer.ReadPixels(layer.FxCache.Surface, everywhere), EffectReference.Tolerance(effect));
    }

    /// <summary>拖曳時單獨重畫的那一份，圖樣要跟畫面上的一樣：搬過的圖層用文件座標去算，一拿起來雲就換一片。</summary>
    [Fact]
    public void 搬過的文字拿起來_雲朵與凹痕的圖樣不變()
    {
        using var session = Open(600, 300, SKColors.Transparent);
        var doc = session.Document;
        var layer = LayerOf(session);
        layer.Offset = new SKPointI(133, 57);
        var text = new TextElement { Text = "Ab", Position = new SKPoint(180, 90), FontSize = 90, Color = SKColors.White };
        lock (doc.SyncRoot) layer.AddElement(text);
        foreach (var effect in new IEffect[] { new CloudsEffect { Scale = 60 }, new DentsEffect() })
        {
            Restack(layer, LayerEffect.Create(effect));
            LayerEffectRenderer.RenderLayerNow(doc, layer);
            var alone = LayerEffectRenderer.RenderElementPreview(layer, text, out var bounds);
            var onLayer = bounds;
            onLayer.Offset(-layer.Offset.X, -layer.Offset.Y);
            var cached = LayerEffectRenderer.ReadPixels(layer.FxCache.Surface, onLayer);
            for (var i = 0; i < alone.Length; i++)
                if (i % bounds.Width == 0 || i % bounds.Width == bounds.Width - 1 || i < bounds.Width || i >= alone.Length - bounds.Width)
                    alone[i] = cached[i]; // 多留的那一圈餘裕不比：雲朵連透明的地方都畫
            PixelProbe.Equal(cached, alone, tolerance: 1);
        }
    }
}
