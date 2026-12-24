using MinePainter.Core.Effects;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Tools;
using MinePainter.Core.Vectors;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>整層搬位置（效果快取是圖層座標，README 鐵律 7）：搬過去、復原、重做、取消，效果都不必重算。</summary>
public class LayerMoveEffectTests
{
    private static readonly SKRectI Pixels = new(60, 60, 200, 160);

    private static EditorSession NewSession(bool text, out RasterLayer layer, Action? onRender = null)
    {
        var session = new EditorSession(ImageCodec.CreateBlankDocument(400, 300, SKColors.Transparent))
        {
            LiveElementRendering = true, // 畫面走 GPU 的常態：文字跟著每一步搬
        };
        session.Compositor.StopRendering();
        layer = (RasterLayer)session.Document.ActiveLayer!;
        if (!text) layer.Surface.Fill(Pixels, SKColors.Red);
        else layer.AddElement(new TextElement { Text = "搬", FontSize = 80, Position = new SKPoint(230.3f, 140.6f) });
        layer.SetEffects([
            LayerEffect.Create(new ProbeEffect(ctx => { onRender?.Invoke(); ctx.CopySrcToDst(); })),
            LayerEffect.Create(new ObjectOutlineEffect { Width = 6 }),
        ]);
        LayerEffectRenderer.RenderAllNow(session.Document);
        session.ActiveTool = session.Move;
        return session;
    }

    private static ToolPointerEvent At(float x, float y) => new(new SKPoint(x, y), 1f);

    private static void Drag(EditorSession session, int dx, int dy)
    {
        session.Move.OnPointerDown(At(20, 250), session); // 內容以外的空白處：拖的是整層
        session.Move.OnPointerMove(At(20 + dx / 2, 250 + dy / 2), session);
        session.Move.OnPointerMove(At(20 + dx, 250 + dy), session);
        session.Move.OnPointerUp(At(20 + dx, 250 + dy), session);
    }

    private static TransformSession Shift(EditorSession session, int dx, int dy)
    {
        var transform = session.BeginTransform()!;
        foreach (var part in new[] { 1, 2 }) // 分兩步走
        {
            var target = transform.SourceRect;
            target.Offset(dx * part / 2, dy * part / 2);
            transform.TargetRect = target;
            transform.Apply(preview: part == 1);
        }
        return transform;
    }

    [Theory]
    [InlineData("拖曳", false)]
    [InlineData("拖曳", true)]
    [InlineData("方向鍵", false)]
    [InlineData("方向鍵", true)]
    [InlineData("變形框", false)]
    [InlineData("變形框", true)]
    public void 整層只是搬位置_復原重做都不重算效果_也跟整份重算一樣(string how, bool text)
    {
        var runs = 0;
        using var session = NewSession(text, out var layer, () => Interlocked.Increment(ref runs));
        var doc = session.Document;
        var before = PixelProbe.Composite(doc);
        runs = 0;

        if (how == "拖曳") Drag(session, 24, -10);
        else if (how == "方向鍵") Assert.True(MoveTool.Nudge(session, 24, -10));
        else
        {
            Shift(session, 24, -10);
            session.CommitTransform();
        }
        Assert.Equal(new SKPointI(24, -10), layer.Offset);
        Settled();
        var moved = PixelProbe.Composite(doc);
        Assert.NotEqual(before, moved);

        Assert.True(session.Undo());
        Settled();
        PixelProbe.Equal(before, PixelProbe.Composite(doc));
        Assert.True(session.Redo());
        Settled();
        PixelProbe.Equal(moved, PixelProbe.Composite(doc));

        layer.FxCache.MarkAllDirty(); // 對照：真的整份重算一遍
        LayerEffectRenderer.RenderAllNow(doc);
        PixelProbe.Equal(moved, PixelProbe.Composite(doc));

        void Settled()
        {
            Assert.True(layer.FxCache.UpToDate, "效果被標成要重算");
            LayerEffectRenderer.RenderAllNow(doc); // 掃過一遍，位置的簿記也不會說它變了
            Assert.Equal(0, runs);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 變形框只搬了位置就取消_回到原狀_不重算效果(bool text)
    {
        var runs = 0;
        using var session = NewSession(text, out var layer, () => Interlocked.Increment(ref runs));
        var before = PixelProbe.Composite(session.Document);
        var elements = layer.Elements.ToArray();
        runs = 0;

        Shift(session, 30, 14);
        Assert.Equal(new SKPointI(30, 14), layer.Offset);
        session.CancelTransform();

        Assert.Equal(SKPointI.Empty, layer.Offset);
        Assert.Equal(elements, layer.Elements);
        LayerEffectRenderer.RenderAllNow(session.Document);
        Assert.Equal(0, runs);
        PixelProbe.Equal(before, PixelProbe.Composite(session.Document));
    }

    /// <summary>
    /// 圖層自己先搬走、物件留在原地：物件在圖層座標裡搬家了，要重算。還沒輪到背景補算，整層又連物件一起搬了一次，
    /// 前面欠的那一段還是得補，不然文字的外框會一直留在錯的地方。
    /// </summary>
    [Fact]
    public void 圖層單獨搬走_馬上再連物件一起搬_欠的那一段照樣補算()
    {
        using var session = NewSession(text: true, out var layer);
        var doc = session.Document;
        lock (doc.SyncRoot)
        {
            layer.MoveTo(new SKPointI(0, 40), []);
            layer.MoveTo(new SKPointI(5, 40), [.. layer.Elements.Select(e => e.Translated(5, 0))]);
        }
        LayerEffectRenderer.RenderAllNow(doc);
        var shown = PixelProbe.Composite(doc);

        layer.FxCache.MarkAllDirty();
        LayerEffectRenderer.RenderAllNow(doc);
        PixelProbe.Equal(PixelProbe.Composite(doc), shown);
    }
}
