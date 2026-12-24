using MinePainter.App.Rendering;
using MinePainter.App.Views;
using MinePainter.Core.Effects;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Selections;
using MinePainter.Core.Tools;
using MinePainter.Core.Vectors;
using SkiaSharp;
using Xunit;

namespace MinePainter.App.Tests;

/// <summary>
/// 有外框的圖層（或群組）上做手勢的舞台。合成器的 worker 停掉了，效果什麼時候算好由測試決定。
/// </summary>
public abstract class EffectStage : IDisposable
{
    protected static readonly SKRectI Home = new(100, 100, 160, 160);
    protected static readonly SKRectI Midway = new(200, 170, 260, 230);
    protected static readonly SKRectI Away = new(300, 240, 360, 300);
    private static readonly SKRectI Blind = new(330, 250, 350, 270); // 在 Away 裡，被上面那一層擋住

    /// <summary>手勢的途中，背景剛好做到哪裡。</summary>
    public enum Background { 還沒動, 預覽到了, 算好了 }

    private readonly FrameStage _stage = new();

    public void Dispose() => _stage.Dispose();

    /// <summary>
    /// 白底上一個群組，裡面一層紅方塊。黑外框掛在群組（<paramref name="onGroup"/>）或那一層上；
    /// <paramref name="covered"/>＝上面還有一層，擋住目的地的一小塊。
    /// </summary>
    protected static EditorSession Open(bool onGroup, bool covered, bool element = false, bool empty = false, byte alpha = 255)
    {
        var red = SKColors.Red.WithAlpha(alpha);
        var doc = ImageCodec.CreateBlankDocument(FrameStage.Width, FrameStage.Height, SKColors.White);
        var group = new GroupLayer();
        var layer = new RasterLayer();
        if (element) layer.AddElement(Square(Home, red));
        else if (!empty) layer.Surface.Fill(Home, red);
        LayerNode framed = onGroup ? group : layer;
        framed.SetEffects([LayerEffect.Create(new ObjectOutlineEffect { Width = 6 })]);
        lock (doc.SyncRoot)
        {
            doc.Root.Add(group);
            group.Add(layer);
            if (covered)
            {
                var above = new RasterLayer();
                above.Surface.Fill(Blind, SKColors.Blue);
                doc.Root.Add(above);
            }
            doc.ActiveLayer = layer;
        }
        var session = FrameStage.Open(doc);
        session.ActiveTool = session.Move;
        LayerEffectRenderer.RenderAllNow(doc);
        return session;
    }

    protected static PathElement Square(SKRectI at, SKColor color)
    {
        using var path = new SKPath();
        path.AddRect(at);
        return new PathElement { Color = color, Contours = PathElement.ContoursFrom(path, p => p) };
    }

    protected static SKPoint Center(SKRectI rect) => new(rect.MidX, rect.MidY);

    protected static void Select(EditorSession session, SKRectI rect)
    {
        using var path = new SKPath();
        path.AddRect(rect);
        SelectionCommands.SetSelection(session, SelectionMask.FromPath(path, session.Document.Bounds), "選取");
    }

    protected static void Press(EditorSession session, SKPoint at) => session.Move.OnPointerDown(new ToolPointerEvent(at, 1f), session);
    protected static void Drag(EditorSession session, SKPoint at) => session.Move.OnPointerMove(new ToolPointerEvent(at, 1f), session);
    protected static void Release(EditorSession session, SKPoint at) => session.Move.OnPointerUp(new ToolPointerEvent(at, 1f), session);

    /// <summary>沿著 y 畫半透明的一劃，畫到一半就停。</summary>
    protected static void Draw(EditorSession session, BrushTool brush, float y, float opacity = .5f)
    {
        brush.Settings.Radius = 12;
        brush.Settings.Opacity = opacity;
        brush.OnPointerDown(new ToolPointerEvent(new SKPoint(60, y), 1f), session);
        for (var x = 80; x <= 240; x += 20) brush.OnPointerMove(new ToolPointerEvent(new SKPoint(x, y), 1f), session);
    }

    protected static void Lift(EditorSession session, BrushTool brush, float y) =>
        brush.OnPointerUp(new ToolPointerEvent(new SKPoint(240, y), 1f), session);

    /// <summary>介面的一輪：收殘影、畫一幀。</summary>
    protected uint[] Frame(EditorSession session)
    {
        session.CollectOverlayGhost();
        return _stage.Frame(session, ViewportTransform.Identity);
    }

    protected static void CatchUp(EditorSession session, Background background)
    {
        if (background == Background.預覽到了)
        {
            foreach (var layer in session.Document.Descendants()) layer.FxCache.Speed = (15, 0); // 一律畫原寸的，不看機器快慢
            while (LayerEffectRenderer.RenderProxy(session.Document, session.Document.Bounds, 0)) { }
        }
        if (background == Background.算好了) LayerEffectRenderer.RenderAllNow(session.Document);
    }

    /// <summary>畫面上的紅色剛好就是 <paramref name="places"/>，扣掉被上面擋住的。</summary>
    protected void Shows(EditorSession session, string when, params SKRectI[] places)
    {
        var frame = Frame(session);
        var covered = session.Document.Root.Children.Count > 2;
        int missing = 0, extra = 0;
        for (var i = 0; i < frame.Length; i++)
        {
            int x = i % FrameStage.Width, y = i / FrameStage.Width;
            var wanted = false;
            foreach (var place in places) wanted |= place.Contains(x, y);
            wanted &= !(covered && Blind.Contains(x, y));
            var shown = FrameStage.Difference(frame[i], (uint)SKColors.Red) <= 8;
            if (wanted && !shown) missing++;
            if (shown && !wanted) extra++;
        }
        Assert.True(missing + extra == 0, $"{when}：該有的少了 {missing} 個像素，不該有的多了 {extra} 個");
    }

    /// <summary>手勢中的一刻；背景剛好在這時追上來（<paramref name="background"/>）的話，追上前後都要對。</summary>
    /// <param name="framed">外框也要一直都在。</param>
    protected void During(EditorSession session, Background background, string when, SKRectI place, bool framed = false)
    {
        Shows(session, when, place);
        if (framed) Framed(session, when, place);
        if (background == Background.還沒動) return;
        CatchUp(session, background);
        Shows(session, $"{when}，{background}", place);
        if (framed) Framed(session, $"{when}，{background}", place);
    }

    /// <summary>外框剛好包著 <paramref name="place"/>：寬 6 像素，裡外都不多不少。</summary>
    protected void Framed(EditorSession session, string when, SKRectI place)
    {
        var frame = Frame(session);
        for (var x = place.Left - 9; x < place.Left; x++)
            Assert.True(frame[place.MidY * FrameStage.Width + x] == (uint)(x < place.Left - 6 ? SKColors.White : SKColors.Black),
                $"{when}：({x},{place.MidY}) 是 {frame[place.MidY * FrameStage.Width + x]:X8}，外框不在該在的地方");
    }

    /// <summary>放下之後先來預覽、再算好：東西一直在那裡，算好了殘影收掉、外框也回來了。</summary>
    protected void Settles(EditorSession session, params SKRectI[] places)
    {
        CatchUp(session, Background.預覽到了);
        Shows(session, "放下之後預覽先到", places);
        CatchUp(session, Background.算好了);
        Shows(session, "放下之後效果算好了", places);
        Assert.Null(session.Ghost);
        foreach (var place in places) Framed(session, "放下之後效果算好了", place);
    }
}
