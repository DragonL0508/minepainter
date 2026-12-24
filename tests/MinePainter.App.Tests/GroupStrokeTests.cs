using MinePainter.App.Rendering;
using MinePainter.Core.Effects;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.App.Tests;

/// <summary>
/// 在有效果的群組裡畫筆刷、擦除：整組的效果在背景重算，追不上手。算好之前筆跡就要看得到、層序要對，
/// 別的地方的效果也不能跟著消失。合成器的 worker 停掉了，效果什麼時候算好由測試決定。
/// </summary>
public sealed class GroupStrokeTests : IDisposable
{
    private static readonly SKPoint OnGreen = new(120, 200), OnRed = new(180, 200), OnBlue = new(220, 200);
    private static readonly SKPoint Outside = new(70, 200), Frame = new(97, 120); // 綠塊外面；它左邊的黑外框

    private readonly FrameStage _stage = new();

    public void Dispose() => _stage.Dispose();

    /// <summary>
    /// 白底上一個掛著黑外框的群組，裡面由下往上：綠塊、紅塊（正在畫的那一層）、一小塊藍。
    /// <paramref name="psd"/>＝文件裡有直通群組，走另一條合成路徑。
    /// </summary>
    private static EditorSession Open(bool psd)
    {
        var doc = ImageCodec.CreateBlankDocument(FrameStage.Width, FrameStage.Height, SKColors.White);
        var group = new GroupLayer();
        group.SetEffects([LayerEffect.Create(new ObjectOutlineEffect { Width = 6 })]);
        lock (doc.SyncRoot)
        {
            doc.Root.Add(group);
            Fill(new SKRectI(100, 100, 300, 300), SKColors.Lime);
            Fill(new SKRectI(150, 150, 250, 250), SKColors.Red);
            doc.ActiveLayer = group.Children[1];
            Fill(new SKRectI(200, 150, 240, 250), SKColors.Blue);
            if (psd) doc.Root.Add(new GroupLayer { IsPassThrough = true });
        }
        var session = FrameStage.Open(doc);
        session.Foreground = SKColors.Magenta;
        foreach (var brush in new[] { session.Brush, session.Eraser })
        {
            brush.Settings.Radius = 10;
            brush.Settings.Hardness = 1f;
        }
        LayerEffectRenderer.RenderAllNow(doc);
        return session;

        void Fill(SKRectI rect, SKColor color)
        {
            var layer = new RasterLayer();
            layer.Surface.Fill(rect, color);
            group.Add(layer);
        }
    }

    private static void Draw(EditorSession session, BrushTool brush, float y)
    {
        brush.OnPointerDown(new ToolPointerEvent(new SKPoint(60, y), 1f), session);
        for (var x = 80; x <= 400; x += 20) // 落筆比游標晚一個採樣，一次拖到底的話什麼都還沒畫
            brush.OnPointerMove(new ToolPointerEvent(new SKPoint(x, y), 1f), session);
    }

    private static void Release(EditorSession session, BrushTool brush, float y) =>
        brush.OnPointerUp(new ToolPointerEvent(new SKPoint(400, y), 1f), session);

    private void Shows(EditorSession session, string when, params (SKPoint At, SKColor Color)[] expected)
    {
        var frame = _stage.Frame(session, ViewportTransform.Identity);
        foreach (var (at, color) in expected)
        {
            var shown = frame[(int)at.Y * FrameStage.Width + (int)at.X];
            Assert.True(FrameStage.Difference(shown, (uint)color) <= 2, $"{when}：{at} 應該是 {color}，畫面上是 {(SKColor)shown}");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 畫筆刷_效果算好之前就看得到_別處的外框還在(bool psd)
    {
        using var session = Open(psd);
        var group = (GroupLayer)session.Document.ActiveLayer!.Parent!;
        (SKPoint, SKColor)[] first =
        [
            (Outside, SKColors.Magenta), (OnGreen, SKColors.Magenta), (OnRed, SKColors.Magenta),
            (OnBlue, SKColors.Blue), // 上面那一層照樣擋著
            (Frame, SKColors.Black),
        ];
        Draw(session, session.Brush, 200);
        Shows(session, "畫到一半", first);
        Release(session, session.Brush, 200);
        Shows(session, "剛放開", first);

        (SKPoint, SKColor)[] both = [.. first, (new SKPoint(70, 280), SKColors.Magenta)];
        Draw(session, session.Brush, 280);
        Shows(session, "緊接著畫第二筆", both);
        Release(session, session.Brush, 280);
        Shows(session, "第二筆放開", both);

        LayerEffectRenderer.RenderAllNow(session.Document);
        Shows(session, "效果算好了", [.. both, (new SKPoint(70, 187), SKColors.Black)]); // 筆跡自己的外框
        lock (session.Document.SyncRoot) Assert.Empty(session.StrokeBuffer.MissingFrom(group));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 半透明的筆劃_顏色從頭到尾一樣(bool psd)
    {
        using var session = Open(psd);
        session.Brush.Settings.Opacity = .5f;
        Draw(session, session.Brush, 200);
        var drawing = _stage.Frame(session, ViewportTransform.Identity);
        Release(session, session.Brush, 200);
        var landed = _stage.Frame(session, ViewportTransform.Identity);
        LayerEffectRenderer.RenderAllNow(session.Document);
        var settled = _stage.Frame(session, ViewportTransform.Identity);

        // 只看綠塊裡面的筆跡：外面的那一段，效果算好之後底下會多出自己的外框
        bool InStroke(int i) => i % FrameStage.Width is >= 110 and < 290 && i / FrameStage.Width is >= 192 and < 208;
        FrameStage.Same(settled, drawing, 2, InStroke);
        FrameStage.Same(settled, landed, 2, InStroke);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 擦除_只擦掉那一層_露出組裡下面的東西(bool psd)
    {
        using var session = Open(psd);
        (SKPoint, SKColor)[] erased =
            [(OnGreen, SKColors.Lime), (OnRed, SKColors.Lime), (OnBlue, SKColors.Blue), (Frame, SKColors.Black)];
        Draw(session, session.Eraser, 200);
        Shows(session, "擦到一半", erased);
        Release(session, session.Eraser, 200);
        Shows(session, "剛放開", erased);
        LayerEffectRenderer.RenderAllNow(session.Document);
        Shows(session, "效果算好了", erased);
    }

    /// <summary>剛畫完就去調群組的效果：預覽裡已經有那一筆了，不能再蓋一份沒套效果的上去。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 剛畫完就調群組的效果_筆跡也跟著變(bool psd)
    {
        using var session = Open(psd);
        var doc = session.Document;
        var group = (GroupLayer)doc.ActiveLayer!.Parent!;
        Draw(session, session.Brush, 200);
        Release(session, session.Brush, 200);
        using var preview = new LayerEffectPreview(session, group,
            LayerEffect.Create(new ObjectFillEffect { Color = SKColors.Blue }), isNew: true);
        LayerEffectRenderer.RenderLayerNow(doc, group); // 像素變了，對話框開著也照算；算好之前滑桿又動了
        preview.Preview(new ObjectFillEffect { Color = SKColors.Orange }, CancellationToken.None);
        Assert.True(LayerEffectRenderer.RenderProxy(doc, doc.Bounds, 0));
        Shows(session, "拖滑桿", (Outside, SKColors.Orange), (OnGreen, SKColors.Orange), (OnBlue, SKColors.Orange));
    }
}
