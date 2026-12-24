using MinePainter.Core.Effects;
using MinePainter.Core.History;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Tools;
using MinePainter.Core.Vectors;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>圖層搬動過、裁切過（位移不是 0）、長度縮小過之後，效果還是同一個樣子。</summary>
public class EffectPlacementTests
{
    private static EditorSession Open(int width, int height)
    {
        var session = new EditorSession(ImageCodec.CreateBlankDocument(width, height, SKColors.Transparent));
        session.Compositor.StopRendering();
        return session;
    }

    private static RasterLayer LayerOf(EditorSession session) => (RasterLayer)session.Document.ActiveLayer!;

    private static SKRectI OnLayer(RasterLayer layer, SKRectI rect)
    {
        rect.Offset(-layer.Offset.X, -layer.Offset.Y);
        return rect;
    }

    /// <summary>圓心、畫布的邊都是畫布上的位置：拿圖層座標去比的話，搬過的圖層會糊出條紋、該亮的邊不亮。</summary>
    [Fact]
    public void 看畫布位置的效果_圖層有位移也算出同一張()
    {
        foreach (var effect in new IEffect[]
                 {
                     new RadialBlurEffect { Angle = 60 }, new VignetteEffect(), new FocusEffect(),
                     new InnerGlowEffect { GlowCanvasEdge = true }, new ObjectFeatherEffect { FeatherCanvasEdge = true },
                 })
        {
            var results = new List<uint[]>();
            foreach (var offset in new[] { SKPointI.Empty, new SKPointI(-130, 75) })
            {
                using var session = Open(400, 300);
                var layer = LayerOf(session);
                lock (session.Document.SyncRoot)
                {
                    layer.Offset = offset;
                    layer.Surface.Fill(OnLayer(layer, new SKRectI(-60, -60, 460, 360)), SKColors.SteelBlue);
                    layer.Surface.Fill(OnLayer(layer, new SKRectI(40, 0, 90, 300)), SKColors.Orange);
                    layer.SetEffects([LayerEffect.Create(effect)]);
                }
                LayerEffectRenderer.RenderLayerNow(session.Document, layer);
                results.Add(LayerEffectRenderer.ReadPixels(layer.FxCache.Surface, OnLayer(layer, session.Document.Bounds)));
            }
            PixelProbe.Equal(results[0], results[1]);
        }
    }

    /// <summary>
    /// 看畫布位置的效果，手還在搬就照新位置算的話，算好又過期：圓心一下跟著圖層走、一下彈回畫布中央。
    /// 停住了才算，算好的跟從頭算的一樣。
    /// </summary>
    [Fact]
    public void 拖曳暈影的圖層_停住了才照新位置算()
    {
        using var session = Open(400, 300);
        var doc = session.Document;
        var layer = LayerOf(session);
        lock (doc.SyncRoot)
        {
            layer.Surface.Fill(new SKRectI(-100, -100, 500, 400), SKColors.SteelBlue);
            layer.SetEffects([LayerEffect.Create(new VignetteEffect())]);
        }
        LayerEffectRenderer.RenderLayerNow(doc, layer);

        for (var i = 1; i <= 5; i++)
        {
            lock (doc.SyncRoot) layer.MoveTo(new SKPointI(i * 9, i * 4), []);
            Assert.InRange(LayerEffectRenderer.RenderNext(doc, priority: doc.Bounds, viewLevel: 0), 1, 100);
            Assert.True(layer.FxCache.UpToDate, "手還在搬就重算了");
        }
        Assert.True(SpinWait.SpinUntil(() =>
            LayerEffectRenderer.RenderNext(doc, priority: doc.Bounds, viewLevel: 0) == int.MaxValue, TimeSpan.FromSeconds(10)));
        var view = OnLayer(layer, doc.Bounds);
        PixelProbe.Equal(EffectReference.FromScratch(layer, view), LayerEffectRenderer.ReadPixels(layer.FxCache.Surface, view));
    }

    /// <summary>
    /// 沒勾「畫布邊緣也羽化／也發光」：貼著畫布邊的那一側照原樣，去背的人站在畫布底，腳下不能被吃掉一圈。
    /// 搬開了它就是一般的邊；本來有一截在畫布外的，搬到剛好貼齊也算貼著。
    /// </summary>
    [Fact]
    public void 沒勾畫布邊緣_貼著畫布的那一側不算物件的邊()
    {
        var steel = (uint)SKColors.SteelBlue;
        foreach (var effect in new IEffect[]
                 { new ObjectFeatherEffect(), new InnerGlowEffect(), new InnerGlowEffect { Directional = true, Angle = 270 } })
        foreach (var bottom in new[] { 300, 340 })
        {
            using var session = Open(400, 300);
            var doc = session.Document;
            var layer = LayerOf(session);
            lock (doc.SyncRoot)
            {
                layer.Surface.Fill(new SKRectI(100, 100, 300, bottom), SKColors.SteelBlue);
                layer.SetEffects([LayerEffect.Create(effect)]);
            }
            foreach (var up in new[] { 0, 40, 0 })
            {
                lock (doc.SyncRoot) layer.MoveTo(new SKPointI(0, -up), []);
                LayerEffectRenderer.RenderLayerNow(doc, layer);

                var edge = LayerEffectRenderer.ReadPixels(layer.FxCache.Surface, SKRectI.Create(200, bottom - 1, 1, 1))[0];
                Assert.True((edge == steel) == (bottom - up == 300), $"{effect.Name}：下緣在 {bottom - up}，畫布底在 300");
                var view = OnLayer(layer, doc.Bounds);
                PixelProbe.Equal(EffectReference.FromScratch(layer, view), LayerEffectRenderer.ReadPixels(layer.FxCache.Surface, view));
            }
        }
    }

    /// <summary>碰到畫布邊的可能是前一道效果長出去的外框，不是內容自己：搬開了一樣要重算，不然那兩側永遠沒有光暈。</summary>
    [Fact]
    public void 只有外框碰到畫布邊_搬開了後面的效果也照新位置算()
    {
        foreach (var effect in new IEffect[] { new InnerGlowEffect { Size = 30 }, new ObjectFeatherEffect { Radius = 30 } })
        {
            using var session = Open(800, 600);
            var doc = session.Document;
            var layer = LayerOf(session);
            lock (doc.SyncRoot)
            {
                layer.Offset = new SKPointI(10, 10);
                layer.Surface.Fill(SKRectI.Create(200, 120), SKColors.SteelBlue);
                layer.SetEffects([LayerEffect.Create(new ObjectOutlineEffect { Width = 20 }), LayerEffect.Create(effect)]);
            }
            LayerEffectRenderer.RenderLayerNow(doc, layer);
            lock (doc.SyncRoot) layer.MoveTo(new SKPointI(300, 200), []);
            LayerEffectRenderer.RenderLayerNow(doc, layer);
            var view = OnLayer(layer, doc.Bounds);
            PixelProbe.Equal(EffectReference.FromScratch(layer, view), LayerEffectRenderer.ReadPixels(layer.FxCache.Surface, view));
        }
    }

    /// <summary>
    /// 藏起一層、改不透明度、去背只標了畫布那麼大：伸出畫布的那一截不一起算的話，
    /// 整組、整層拖進來，看到的還是以前的樣子。
    /// </summary>
    [Fact]
    public void 整個換過樣子_伸出畫布的那一截也要重算()
    {
        using var session = Open(400, 300);
        var doc = session.Document;
        var (group, small, big) = (new GroupLayer(), new RasterLayer(), new RasterLayer());
        var outline = LayerEffect.Create(new ObjectOutlineEffect { Width = 6 });
        lock (doc.SyncRoot)
        {
            doc.Root.Add(group);
            group.Add(big);
            group.Add(small);
            small.Surface.Fill(new SKRectI(100, 100, 200, 200), SKColors.Orange);
            big.Surface.Fill(new SKRectI(-60, -60, 460, 360), SKColors.SteelBlue);
            big.SetEffects([outline]);
            group.SetEffects([outline]);
        }
        LayerEffectRenderer.RenderAllNow(doc);

        LayerCommands.SetVisible(doc, session.History, big, false);
        SameAsAfresh(group);
        LayerCommands.SetVisible(doc, session.History, big, true);
        lock (doc.SyncRoot)
        {
            big.Surface.Fill(new SKRectI(-60, -60, 460, 360), SKColors.Crimson);
            big.InvalidateAll();
        }
        SameAsAfresh(big);

        void SameAsAfresh(LayerNode node)
        {
            var around = new SKRectI(-100, -100, 500, 400);
            LayerEffectRenderer.RenderAllNow(doc);
            var shown = LayerEffectRenderer.ReadPixels(node.FxCache.Surface, around);
            lock (doc.SyncRoot) node.FxCache.MarkAllDirty();
            LayerEffectRenderer.RenderAllNow(doc);
            PixelProbe.Equal(LayerEffectRenderer.ReadPixels(node.FxCache.Surface, around), shown);
        }
    }

    /// <summary>搬到畫布邊、又馬上畫了一筆：先補那一小塊的話，不能把「邊換了地方」給忘了。</summary>
    [Fact]
    public void 剛搬到畫布邊就畫一筆_貼著的那一側也補得到()
    {
        using var session = Open(400, 300);
        var doc = session.Document;
        var layer = LayerOf(session);
        lock (doc.SyncRoot)
        {
            layer.Surface.Fill(new SKRectI(100, 60, 300, 260), SKColors.SteelBlue);
            layer.SetEffects([LayerEffect.Create(new ObjectFeatherEffect())]);
        }
        LayerEffectRenderer.RenderLayerNow(doc, layer);

        lock (doc.SyncRoot)
        {
            layer.MoveTo(new SKPointI(0, 40), []);
            layer.Surface.Fill(SKRectI.Create(120, 80, 4, 4), SKColors.Orange);
            layer.Invalidate(SKRectI.Create(120, 80, 4, 4));
        }
        Assert.True(SpinWait.SpinUntil(() =>
            LayerEffectRenderer.RenderNext(doc, priority: doc.Bounds, viewLevel: 0) == int.MaxValue, TimeSpan.FromSeconds(10)));
        var view = OnLayer(layer, doc.Bounds);
        PixelProbe.Equal(EffectReference.FromScratch(layer, view), LayerEffectRenderer.ReadPixels(layer.FxCache.Surface, view));
    }

    /// <summary>文字拖曳中是一張跟著走的快照：放開重算的圖樣要跟快照一樣，不能換一片雲。</summary>
    [Fact]
    public void 整層只有一段文字_搬走圖樣跟著走()
    {
        foreach (var effect in new IEffect[] { new CloudsEffect { Scale = 60 }, new DentsEffect() })
        {
            using var session = Open(900, 500);
            var doc = session.Document;
            var layer = LayerOf(session);
            var text = new TextElement { Text = "Ab", Position = new SKPoint(150, 120), FontSize = 90, Color = SKColors.White };
            lock (doc.SyncRoot)
            {
                layer.AddElement(text);
                layer.SetEffects([LayerEffect.Create(effect)]);
            }
            LayerEffectRenderer.RenderLayerNow(doc, layer);
            var place = text.Bounds;
            var before = LayerEffectRenderer.ReadPixels(layer.FxCache.Surface, place);

            VectorCommands.ReplaceElement(doc, session.History, layer, text, text.Translated(237, 141), "搬");
            LayerEffectRenderer.RenderLayerNow(doc, layer);
            place.Offset(237, 141);
            PixelProbe.Equal(before, LayerEffectRenderer.ReadPixels(layer.FxCache.Surface, place), tolerance: 1);
        }
    }

    /// <summary>上限也是像素：縮小了算預覽時不一起縮的話，滑桿拉到底看到的比正式的重好幾倍。</summary>
    [Fact]
    public void 縮小了算_長度的上限也一起縮()
    {
        var source = new uint[48 * 48];
        for (var i = 0; i < source.Length; i++) source[i] = PixelProbe.Pattern(i % 48 * 5, i / 48 * 3) | 0xFF000000;
        uint[] Quarter(IEffect effect)
        {
            var area = SKRectI.Create(48, 48);
            var ctx = new EffectContext(area, area, source, area.Size) { Scale = .25f };
            effect.Render(ctx);
            return ctx.Dst.AsSpan(0, source.Length).ToArray();
        }
        Assert.Equal(Quarter(new MedianEffect { Radius = 25 }), Quarter(new MedianEffect { Radius = 50 }));
        Assert.Equal(Quarter(new ReduceNoiseEffect { Radius = 25 }), Quarter(new ReduceNoiseEffect { Radius = 50 }));
        Assert.Equal(Quarter(new OutlineEffect { Thickness = 12 }), Quarter(new OutlineEffect { Thickness = 50 }));
    }

    /// <summary>影像縮小一半，預設的筆尖 2 就變成 1：以前糊不開，整張變成白紙。</summary>
    [Fact]
    public void 鉛筆素描的筆尖縮到最細_還是有線()
    {
        var source = new uint[64 * 64];
        for (var i = 0; i < source.Length; i++) source[i] = (uint)(i / 8 % 2 == 0 ? SKColors.Black : SKColors.White);
        var ctx = EffectContext.FromPixels(source, 64, 64);
        new PencilSketchEffect { PencilTipSize = 1 }.Render(ctx);
        Assert.Contains(ctx.Dst.AsSpan(0, source.Length).ToArray(), pixel => (pixel & 255) < 200);
    }
}
