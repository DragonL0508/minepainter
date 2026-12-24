using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using MinePainter.App.Controls;
using MinePainter.App.Rendering;
using MinePainter.App.Views;
using MinePainter.Core.Adjustments;
using MinePainter.Core.Effects;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Tools;
using MinePainter.Core.Vectors;
using SkiaSharp;
using Xunit;

namespace MinePainter.App.Tests;

/// <summary>
/// 換了效果堆疊、正式結果還沒好的那幾幀（GpuLayerRenderer.ShootPixels）：看起來跟正式的一樣，換過去的那一刻也看不出來。
/// 預覽本身什麼時候算、算得對不對見 Core 的 EffectPreviewTests。
/// </summary>
public class EffectPreviewFrameTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    /// <summary>原寸、整數位移，畫布蓋滿整個檢視區。</summary>
    private static readonly ViewportTransform Actual = new(1, -20, -10);

    /// <param name="threads">效果的執行緒照開（代理是它們畫的）；不然都停掉，算不算由測試決定。</param>
    private static EditorSession Open(LayerNode layer, bool threads = false)
    {
        var doc = ImageCodec.CreateBlankDocument(700, 520, SKColors.White);
        lock (doc.SyncRoot)
        {
            DrawFrameTests.Noise(((RasterLayer)doc.ActiveLayer!).Surface, doc.Bounds, 1, opaque: true);
            doc.Root.Add(layer);
        }
        return threads ? new EditorSession(doc) { LiveElementRendering = true } : FrameStage.Open(doc);
    }

    /// <summary>半透明的雜點，圖層有位移。</summary>
    private static RasterLayer NoisyLayer()
    {
        var layer = new RasterLayer { Offset = new SKPointI(33, 18) };
        DrawFrameTests.Noise(layer.Surface, new SKRectI(40, 20, 560, 430), 2, opaque: false);
        return layer;
    }

    private static LayerEffect Fx(IEffect effect) => LayerEffect.Create(effect);

    private static void Restack(LayerNode layer, params LayerEffect[] effects)
    {
        lock (layer.Document!.SyncRoot) layer.SetEffects(effects);
    }

    private static void AssertFilled(SKColor color, uint[] frame) => Assert.Equal(new[] { (uint)color }, frame.Distinct());

    // ---- 只差一道色彩調整：畫面自己套濾鏡 ----

    /// <summary>剛換堆疊、還沒有人算的那一幀，要跟算好之後的一樣。</summary>
    private static void AssertLooksComputed(FrameStage stage, EditorSession session, RasterLayer layer, params LayerEffect[] effects)
    {
        var before = stage.Frame(session, Actual);
        Restack(layer, effects);
        var pending = stage.Frame(session, Actual);
        LayerEffectRenderer.RenderAllNow(session.Document);
        var computed = stage.Frame(session, Actual);
        Assert.Null(stage.Renderer.LastError);
        Assert.NotEqual(before, computed);
        FrameStage.Same(computed, pending, 2);
    }

    public static TheoryData<string> ColorAdjustments()
    {
        var ids = new TheoryData<string>();
        foreach (var entry in AdjustmentRegistry.All)
            if (!entry.CreateDefault().RequiresPixelPath) ids.Add(entry.TypeId);
        return ids;
    }

    [Theory]
    [MemberData(nameof(ColorAdjustments))]
    public void 調色還沒算好_畫面上已經是調過的樣子(string typeId)
    {
        object adjustment = AdjustmentRegistry.Find(typeId)!.CreateDefault();
        var at = .7;
        foreach (var def in ((IAdjustment)adjustment).Parameters) // 預設值多半等於沒調；色彩平衡三個通道調得一樣多會互相抵銷
        {
            if (def is SliderParam slider) adjustment = slider.With(adjustment, slider.Min + (slider.Max - slider.Min) * (at = 1 - at));
            if (def is CurvesParam curves) adjustment = curves.With(adjustment, [[(0f, .9f), (1f, .2f)]]);
        }
        var layer = NoisyLayer();
        layer.Opacity = .55f; // 先調色，再套圖層的不透明度與混合模式
        layer.BlendMode = BlendMode.Multiply;
        using var session = Open(layer);
        using var stage = new FrameStage();
        AssertLooksComputed(stage, session, layer, Fx(new AdjustmentEffect((IAdjustment)adjustment)));
    }

    [Fact]
    public void 調色還沒算好_圖層上的文字也是調過的顏色()
    {
        var layer = new RasterLayer();
        using var session = Open(layer);
        using var stage = new FrameStage();
        lock (session.Document.SyncRoot)
            layer.AddElement(new TextElement { Text = "尋找", FontSize = 110, Position = new SKPoint(60, 220), Color = SKColors.Red });
        AssertLooksComputed(stage, session, layer, Fx(new AdjustmentEffect(new InvertAdjustment())));
    }

    [Fact]
    public void 前面還有別的效果_調色套在算好的那份上_只有這一道就從底圖套起()
    {
        var layer = NoisyLayer();
        using var session = Open(layer);
        using var stage = new FrameStage();
        var outline = Fx(new ObjectOutlineEffect { Width = 9, Color = SKColors.Crimson });
        var hue = Fx(new AdjustmentEffect(new HueSaturationAdjustment(Hue: 40f)));
        Restack(layer, outline);
        LayerEffectRenderer.RenderAllNow(session.Document);
        AssertLooksComputed(stage, session, layer, outline, hue);

        Restack(layer, hue);
        LayerEffectRenderer.RenderAllNow(session.Document);
        AssertLooksComputed(stage, session, layer, hue with { Effect = new AdjustmentEffect(new HueSaturationAdjustment(Hue: -70f)) });
    }

    /// <summary>算好的那份再套一次濾鏡，負片就翻回來了：換像素與收掉濾鏡之間只要有一點縫，就有一幀是綠的。</summary>
    [Fact]
    public async Task 換成正式結果的過程_沒有一幀套了兩次或沒套()
    {
        using var session = FrameStage.Open(ImageCodec.CreateBlankDocument(700, 520, SKColors.Red));
        var layer = (RasterLayer)session.Document.ActiveLayer!;
        var fill = Fx(new ObjectFillEffect { Color = SKColors.Lime });
        var invert = Fx(new AdjustmentEffect(new InvertAdjustment()));
        using var stage = new FrameStage();
        for (var round = 0; round < 8; round++)
        {
            Restack(layer, fill);
            LayerEffectRenderer.RenderLayerNow(session.Document, layer);
            AssertFilled(SKColors.Lime, stage.Frame(session, Actual));

            Restack(layer, fill, invert);
            AssertFilled(SKColors.Magenta, stage.Frame(session, Actual));
            var work = Task.Run(() => LayerEffectRenderer.RenderLayerNow(session.Document, layer));
            do AssertFilled(SKColors.Magenta, stage.Frame(session, Actual));
            while (!work.IsCompleted);
            await work;
            AssertFilled(SKColors.Magenta, stage.Frame(session, Actual));
        }
    }

    // ---- 其他效果：看代理 ----

    /// <summary>畫到補齊為止：效果的執行緒都開著，隨時會搶到文件鎖。</summary>
    private static uint[] Settled(FrameStage stage, EditorSession session, ViewportTransform viewport)
    {
        uint[] frame = [];
        Assert.True(SpinWait.SpinUntil(() =>
        {
            frame = stage.Frame(session, viewport);
            return !stage.Renderer.NeedsAnotherFrame;
        }, Patience), "一直畫不完");
        Assert.Null(stage.Renderer.LastError);
        return frame;
    }

    /// <summary>等代理畫好，而且跟檢視一樣清楚了，回傳它蓋住的範圍（文件座標）。</summary>
    private static SKRectI WaitForProxy(EditorSession session, LayerNode layer, int viewLevel = 0)
    {
        var window = SKRectI.Empty;
        Assert.True(SpinWait.SpinUntil(() =>
        {
            lock (session.Document.SyncRoot)
            {
                if (!layer.FxCache.HasCurrentProxy || layer.FxCache.Proxy is not { } proxy || proxy.Level > viewLevel) return false;
                window = proxy.Window;
                window.Offset(layer.EffectOffset.X, layer.EffectOffset.Y);
                return true;
            }
        }, Patience), "代理沒有畫出來");
        return window;
    }

    [Theory]
    [InlineData("圖層", 0, false)]
    [InlineData("圖層", 2, true)]
    [InlineData("群組", 0, false)]
    [InlineData("群組", 2, true)]
    [InlineData("群組，文件裡有直通群組", 0, false)] // 走另一條合成路徑
    [InlineData("群組，文件裡有直通群組", 2, true)]
    public void 代理蓋住的地方跟正式結果一樣_蓋不到的照舊(string owner, int lastVisibleTile, bool everywhere)
    {
        LayerNode layer = NoisyLayer();
        if (owner != "圖層")
        {
            var above = new RasterLayer { Opacity = .6f };
            above.Surface.Fill(new SKRectI(200, 150, 480, 330), SKColors.Orange);
            var group = new GroupLayer { Opacity = .55f, BlendMode = BlendMode.Multiply };
            group.Add(layer);
            group.Add(above);
            layer = group;
        }
        using var session = Open(layer, threads: true);
        if (owner.Contains("直通"))
            lock (session.Document.SyncRoot) session.Document.Root.Add(new GroupLayer { IsPassThrough = true });
        session.Compositor.SetVisibleTiles(new SKRectI(0, 0, lastVisibleTile, lastVisibleTile));
        using var stage = new FrameStage();

        // 先是還沒算過（蓋不到的地方看原樣），再來是改已經算好的（看算好的那份）
        var outline = new ObjectOutlineEffect { Width = 12, Color = SKColors.Crimson };
        Check(outline, () => new LayerEffectPreview(session, layer, Fx(outline), isNew: true));
        Check(outline with { Width = 30 }, () => new LayerEffectPreview(session, layer, layer.Effects[0], isNew: false));

        void Check(IEffect effect, Func<LayerEffectPreview> open)
        {
            var before = Settled(stage, session, Actual);
            using var preview = open();
            preview.Preview(effect, CancellationToken.None);
            var window = WaitForProxy(session, layer);
            var during = Settled(stage, session, Actual);
            preview.Commit(effect);
            Assert.True(SpinWait.SpinUntil(() => layer.FxCache.UpToDate, Patience), "確定之後沒有算出正式的");
            var after = Settled(stage, session, Actual);

            bool Covered(int i) => window.Contains(i % FrameStage.Width + 20, i / FrameStage.Width + 10);
            Assert.Equal(everywhere, Enumerable.Range(0, during.Length).All(Covered));
            Assert.Contains(Enumerable.Range(0, during.Length), i => Covered(i) && before[i] != after[i]);
            var tolerance = layer is GroupLayer ? 2 : 0; // 整組的不透明度先套再疊、還是一次套，捨入不同
            FrameStage.Same(after, during, tolerance, Covered);
            FrameStage.Same(before, during, tolerance, i => !Covered(i));
        }
    }

    /// <summary>縮放之後代理的邊落在兩個螢幕像素中間，跟外面那圈舊的樣子接起來不能露出底下的棋盤格。</summary>
    [Theory]
    [InlineData(.6)]
    [InlineData(.3)] // 用縮小的來源算
    public void 縮放檢視時_代理跟旁邊接得起來(double scale)
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(2600, 1900, SKColors.White)) { LiveElementRendering = true };
        var layer = (RasterLayer)session.Document.ActiveLayer!;
        lock (session.Document.SyncRoot)
        {
            layer.Offset = new SKPointI(37, -21);
            layer.Surface.Fill(new SKRectI(-100, -100, 2700, 2000), SKColors.Red);
        }
        layer.InvalidateAll();
        session.Compositor.SetVisibleTiles(new SKRectI(0, 0, 2, 1), GpuLayerRenderer.LodLevelFor(scale));
        using var stage = new FrameStage();
        var viewport = new ViewportTransform(scale, -30.25, -20.25);
        AssertFilled(SKColors.Red, Settled(stage, session, viewport));

        using var preview = new LayerEffectPreview(session, layer, Fx(new ObjectFillEffect { Color = SKColors.Lime }), isNew: true);
        WaitForProxy(session, layer, GpuLayerRenderer.LodLevelFor(scale));
        Assert.Equal(new[] { (uint)SKColors.Lime, (uint)SKColors.Red }, Settled(stage, session, viewport).Distinct().Order());
    }

    /// <summary>改內容的代理畫原寸的，檢視卻是縮小的：貼圖一塊蓋好幾格，代理的邊落在貼圖中間，不能漏出底下的東西。</summary>
    [Theory]
    [InlineData(.3)]
    [InlineData(.2)]
    public void 縮小檢視時改一小塊_看不出代理的邊(double scale)
    {
        using var session = FrameStage.Open(ImageCodec.CreateBlankDocument(3400, 2600, SKColors.White));
        var doc = session.Document;
        var layer = (RasterLayer)doc.ActiveLayer!;
        Restack(layer, Fx(new ObjectFillEffect { Color = SKColors.Lime }));
        LayerEffectRenderer.RenderLayerNow(doc, layer);
        using var stage = new FrameStage();
        var viewport = new ViewportTransform(scale, -30.25, -20.25);
        AssertFilled(SKColors.Lime, stage.Frame(session, viewport));

        layer.Invalidate(new SKRectI(620, 620, 640, 640));
        layer.FxCache.Speed = (15, 0); // 別讓跑測試的機器快慢決定畫多清楚
        Assert.True(LayerEffectRenderer.RenderProxy(doc, doc.Bounds, GpuLayerRenderer.LodLevelFor(scale)));
        Assert.Equal((0, new SKRectI(512, 512, 768, 768)), (layer.FxCache.Proxy!.Level, layer.FxCache.Proxy.Window));
        AssertFilled(SKColors.Lime, stage.Frame(session, viewport));
    }

    // ---- 對話框 ----

    private sealed class SlowTarget : IEffectPreviewTarget
    {
        public readonly ManualResetEventSlim Ready = new();

        public void Preview(IEffect effect, CancellationToken ct) { }

        public long[] Histogram()
        {
            Ready.Wait(Patience);
            return new long[256];
        }

        public SKBitmap RenderThumbnail(int maxSize)
        {
            Ready.Wait(Patience);
            return new SKBitmap(new SKImageInfo(8, 4, SKColorType.Bgra8888, SKAlphaType.Premul));
        }
    }

    [AvaloniaFact]
    public async Task 對話框不等直方圖與底圖_算好了再補上()
    {
        await Check(new AdjustmentEffect(new LevelsAdjustment()), (HistogramView view) => view.Data);
        await Check(new AdjustmentEffect(new CurvesAdjustment()), (CurveEditor editor) => editor.Histogram);
        await Check(new VignetteEffect(), (PointPicker picker) => picker.Thumbnail);

        static async Task Check<T>(IEffect effect, Func<T, object?> backdrop)
        {
            var source = new SlowTarget();
            var dialog = new EffectDialog(source, effect, effect.Name);
            var controls = dialog.GetLogicalDescendants().OfType<T>().ToList(); // 曲線有兩個：各通道的與總曲線
            Assert.NotEmpty(controls);
            Assert.All(controls, control => Assert.Null(backdrop(control)));
            source.Ready.Set();
            await dialog.WaitIdleAsync();
            Assert.All(controls, control => Assert.NotNull(backdrop(control)));
        }
    }
}
