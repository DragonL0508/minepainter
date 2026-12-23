using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using MinePainter.Core.Vectors;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>鋼筆工具：錨點／把手互動、封閉、轉選取、描邊與填滿。</summary>
public class PenToolTests
{
    private static ToolPointerEvent Ev(float x, float y, ToolModifiers mods = ToolModifiers.None) =>
        new(new SKPoint(x, y), 1f, mods, 1, 1f);

    private static SKColor LayerPx(RasterLayer layer, int docX, int docY)
    {
        var lx = docX - layer.Offset.X;
        var ly = docY - layer.Offset.Y;
        var idx = TileIndex.FromPixel(lx, ly);
        var tile = layer.Surface.GetTileForRead(idx);
        if (tile == null) return SKColors.Transparent;
        var rect = idx.ToPixelRect();
        using var pixmap = tile.AsPixmap();
        return pixmap.GetPixelColor(lx - rect.Left, ly - rect.Top);
    }

    private static void Click(PenTool pen, EditorSession s, float x, float y)
    {
        pen.OnPointerDown(Ev(x, y), s);
        pen.OnPointerUp(Ev(x, y), s);
    }

    [Fact]
    public void Click_AddsCornerAnchors_ClickOnFirst_ClosesPath()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(256, 256, SKColors.Transparent));
        var pen = session.Pen;
        session.ActiveTool = pen;

        Click(pen, session, 20, 20);
        Click(pen, session, 120, 30);
        Click(pen, session, 100, 130);
        var path = session.PenPath!;
        Assert.Equal(3, path.Count);
        Assert.All(path.Anchors, a => Assert.False(a.IsSmooth));
        Assert.True(path.IsAppendable);
        Assert.Equal(2, path.Active);

        Click(pen, session, 21, 19); // 點回起點（容差內）
        path = session.PenPath!;
        Assert.True(path.Closed);
        Assert.False(path.IsAppendable);
        Assert.Equal(3, path.Count);

        using var sk = path.ToSKPath();
        Assert.Equal(20, sk.Bounds.Left, 1);
        Assert.Equal(130, sk.Bounds.Bottom, 1);
    }

    [Fact]
    public void Drag_CreatesSmoothAnchor_WithMirroredHandles()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(256, 256, SKColors.Transparent));
        var pen = session.Pen;
        session.ActiveTool = pen;

        pen.OnPointerDown(Ev(50, 50), session);
        pen.OnPointerMove(Ev(80, 40), session);
        pen.OnPointerUp(Ev(80, 40), session);

        var a = session.PenPath!.Anchors[0];
        Assert.True(a.IsSmooth);
        Assert.Equal(new SKPoint(80, 40), a.HandleOut);
        Assert.Equal(new SKPoint(20, 60), a.HandleIn); // 鏡射
    }

    [Fact]
    public void DragHandle_RotatesOpposite_KeepingItsLength_AltBreaks()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(256, 256, SKColors.Transparent));
        var pen = session.Pen;
        session.ActiveTool = pen;

        pen.OnPointerDown(Ev(50, 50), session);
        pen.OnPointerMove(Ev(90, 50), session); // out=(90,50) in=(10,50)，長度各 40
        pen.OnPointerUp(Ev(90, 50), session);

        // 拖 out 把手到 (50, 90)（往下、長度 40）→ in 轉到 (50, 10)
        pen.OnPointerDown(Ev(90, 50), session);
        pen.OnPointerMove(Ev(50, 90), session);
        pen.OnPointerUp(Ev(50, 90), session);
        var a = session.PenPath!.Anchors[0];
        Assert.Equal(new SKPoint(50, 90), a.HandleOut);
        Assert.Equal(50, a.HandleIn.X, 2);
        Assert.Equal(10, a.HandleIn.Y, 2);

        // Alt 拖 in 把手：只動自己
        pen.OnPointerDown(Ev(50, 10), session);
        pen.OnPointerMove(Ev(30, 20, ToolModifiers.Alt), session);
        pen.OnPointerUp(Ev(30, 20, ToolModifiers.Alt), session);
        a = session.PenPath!.Anchors[0];
        Assert.Equal(new SKPoint(30, 20), a.HandleIn);
        Assert.Equal(new SKPoint(50, 90), a.HandleOut);
    }

    [Fact]
    public void DragAnchor_MovesItWithHandles_RemoveLast_Clear()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(256, 256, SKColors.Transparent));
        var pen = session.Pen;
        session.ActiveTool = pen;

        Click(pen, session, 20, 20);
        pen.OnPointerDown(Ev(100, 20), session);
        pen.OnPointerMove(Ev(120, 40), session);
        pen.OnPointerUp(Ev(120, 40), session);
        Click(pen, session, 100, 120);

        // 拖第二個錨點
        pen.OnPointerDown(Ev(100, 20), session);
        pen.OnPointerMove(Ev(110, 25), session);
        pen.OnPointerUp(Ev(110, 25), session);
        var moved = session.PenPath!.Anchors[1];
        Assert.Equal(new SKPoint(110, 25), moved.Point);
        Assert.Equal(new SKPoint(130, 45), moved.HandleOut);
        Assert.Equal(3, session.PenPath.Count);

        PenCommands.RemoveLast(session);
        // 刪的是選中的那個（剛拖過的第二個），不是最後一個
        Assert.Equal(2, session.PenPath!.Count);
        Assert.Equal(new SKPoint(100, 120), session.PenPath.Anchors[1].Point);
        PenCommands.Clear(session);
        Assert.Null(session.PenPath);
    }

    [Fact]
    public void MakeSelection_FromOpenPath_ClosesWithStraightLine_KeepsPath()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(256, 256, SKColors.Transparent));
        var pen = session.Pen;
        session.ActiveTool = pen;
        Click(pen, session, 20, 20);
        Click(pen, session, 200, 20);
        Click(pen, session, 200, 200);
        Click(pen, session, 20, 200);

        Assert.True(PenCommands.MakeSelection(session));
        var sel = session.Selection;
        Assert.NotNull(sel);
        Assert.False(sel!.IsEmpty);
        Assert.Equal(255, sel.CoverageAt(100, 100));
        Assert.Equal(0, sel.CoverageAt(10, 10));
        Assert.NotNull(session.PenPath); // 工作路徑保留
        Assert.False(session.PenPath!.IsAppendable);
        Assert.Equal("路徑轉選取", session.History.UndoLabel);
    }

    [Fact]
    public void StrokeAndFill_RasterizeIntoActiveLayer_WithUndo()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(256, 256, SKColors.Transparent));
        var layer = (RasterLayer)session.Document.ActiveLayer!;
        var pen = session.Pen;
        session.ActiveTool = pen;
        session.Foreground = new SKColor(255, 0, 0);
        Click(pen, session, 20, 20);
        Click(pen, session, 200, 20);
        Click(pen, session, 200, 200);

        Assert.True(PenCommands.StrokePath(session, 6f));
        Assert.True(LayerPx(layer, 100, 20).Alpha > 200); // 上邊線上
        Assert.Equal(0, LayerPx(layer, 100, 100).Alpha);  // 三角形內部沒填
        Assert.Equal("描邊路徑", session.History.UndoLabel);

        Assert.True(PenCommands.FillPath(session));
        Assert.True(LayerPx(layer, 150, 100).Alpha > 200); // 內部（直線封回）
        Assert.Equal("填滿路徑", session.History.UndoLabel);

        session.Undo();
        Assert.Equal(0, LayerPx(layer, 150, 100).Alpha);
        session.Undo();
        Assert.Equal(0, LayerPx(layer, 100, 20).Alpha);
    }

    [Fact]
    public void Stroke_RefusedOnTextLayer()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(256, 256, SKColors.Transparent));
        var doc = session.Document;
        var text = new RasterLayer { Name = "T" };
        lock (doc.SyncRoot)
        {
            doc.Root.Add(text);
            text.AddElement(new TextElement { Text = "Hi", Position = new SKPoint(40, 80), FontSize = 32 });
            doc.ActiveLayer = text;
        }
        var pen = session.Pen;
        session.ActiveTool = pen;
        Click(pen, session, 20, 20);
        Click(pen, session, 200, 20);
        Assert.False(PenCommands.StrokePath(session, 4f));
        Assert.False(text.ViolatesTextLayerInvariant);
    }

    [Fact]
    public void 點錨點刪除_點線段加點_形狀不變()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(256, 256, SKColors.Transparent));
        var pen = session.Pen;
        session.ActiveTool = pen;
        Click(pen, session, 20, 20);
        pen.OnPointerDown(Ev(120, 20), session);
        pen.OnPointerMove(Ev(160, 60), session); // 平滑點
        pen.OnPointerUp(Ev(160, 60), session);
        Click(pen, session, 200, 200);

        // 點在曲線段上（第一段中間）→ 多一個錨點，曲線外框不變
        using var before = session.PenPath!.ToSKPath();
        var path = session.PenPath!;
        var from = path.Anchors[0];
        var to = path.Anchors[1];
        using var probe = new SKPath();
        probe.MoveTo(from.Point);
        probe.CubicTo(from.HandleOut, to.HandleIn, to.Point);
        using var measure = new SKPathMeasure(probe);
        var mid = measure.GetPosition(measure.Length / 2);
        Assert.Equal(PenHint.Insert, pen.HintAt(mid, 1f, ToolModifiers.None, path));
        Click(pen, session, mid.X, mid.Y);
        Assert.Equal(4, session.PenPath!.Count);
        Assert.Equal(1, session.PenPath.Active);
        using var after = session.PenPath.ToSKPath();
        Assert.True(Math.Abs(before.TightBounds.Left - after.TightBounds.Left) < 0.5f &&
                    Math.Abs(before.TightBounds.Top - after.TightBounds.Top) < 0.5f &&
                    Math.Abs(before.TightBounds.Right - after.TightBounds.Right) < 0.5f,
            "線段上加錨點不該改變曲線形狀");

        // 點既有錨點（不拖）→ 刪除；Ctrl＋點只選取
        var added = session.PenPath.Anchors[1].Point;
        Assert.Equal(PenHint.Delete, pen.HintAt(added, 1f, ToolModifiers.None, session.PenPath));
        pen.OnPointerDown(Ev(added.X, added.Y, ToolModifiers.Ctrl), session);
        pen.OnPointerUp(Ev(added.X, added.Y, ToolModifiers.Ctrl), session);
        Assert.Equal(4, session.PenPath!.Count);
        Click(pen, session, added.X, added.Y);
        Assert.Equal(3, session.PenPath!.Count);
        Assert.Equal(new SKPoint(120, 20), session.PenPath.Anchors[1].Point);

        // Ctrl+Z：誤刪的錨點救得回來，一路退到空路徑；重做再回來
        session.Undo();
        Assert.Equal(4, session.PenPath!.Count);
        session.Undo(); // Ctrl＋點（只換選取）
        session.Undo(); // 加點
        Assert.Equal(3, session.PenPath!.Count);
        session.Undo();
        session.Undo();
        session.Undo();
        Assert.Null(session.PenPath);
        session.Redo();
        Assert.Equal(1, session.PenPath!.Count);
    }

    [Fact]
    public void 拖線段只彎那一段_折斷的把手之後各自獨立()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(256, 256, SKColors.Transparent));
        var pen = session.Pen;
        session.ActiveTool = pen;
        Click(pen, session, 20, 100);
        pen.OnPointerDown(Ev(120, 100), session);
        pen.OnPointerMove(Ev(150, 100), session); // out=(150,100) in=(90,100)
        pen.OnPointerUp(Ev(150, 100), session);
        Click(pen, session, 220, 100);
        var start = session.PenPath!;

        // 拖第二段（120→220，直線＋起點有把手）往下：只動這一段的把手，第一段用到的 in 把手不動
        using (var seg = new SKPath())
        {
            seg.MoveTo(start.Anchors[1].Point);
            seg.CubicTo(start.Anchors[1].HandleOut, start.Anchors[2].HandleIn, start.Anchors[2].Point);
            using var m = new SKPathMeasure(seg);
            var grab = m.GetPosition(m.Length / 2);
            pen.OnPointerDown(Ev(grab.X, grab.Y), session);
            pen.OnPointerMove(Ev(grab.X, grab.Y + 40), session);
            pen.OnPointerUp(Ev(grab.X, grab.Y + 40), session);
        }
        var bent = session.PenPath!;
        Assert.Equal(3, bent.Count);
        Assert.Equal(start.Anchors[1].HandleIn, bent.Anchors[1].HandleIn);
        Assert.Equal(start.Anchors[0], bent.Anchors[0]);
        Assert.True(bent.Anchors[1].HandleOut.Y > 100 && bent.Anchors[2].HandleIn.Y > 100, "這一段應該被往下彎");
        Assert.False(bent.Anchors[1].IsLinked);

        // 把手已經不共線：不按 Alt 拖 out，in 也不該跟著轉（以前會被重新連動回去）
        var o = bent.Anchors[1].HandleOut;
        pen.OnPointerDown(Ev(o.X, o.Y), session);
        pen.OnPointerMove(Ev(o.X + 20, o.Y + 30), session);
        pen.OnPointerUp(Ev(o.X + 20, o.Y + 30), session);
        Assert.Equal(start.Anchors[1].HandleIn, session.PenPath!.Anchors[1].HandleIn);
        Assert.Equal(new SKPoint(o.X + 20, o.Y + 30), session.PenPath.Anchors[1].HandleOut);
    }

    [Fact]
    public void 形狀工具_圓角矩形與三角形()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(256, 256, SKColors.Transparent));
        var layer = (RasterLayer)session.Document.ActiveLayer!;
        var shape = session.Shape;
        session.ActiveTool = shape;
        session.Foreground = new SKColor(255, 0, 0);

        shape.CornerRadius = 30;
        shape.OnPointerDown(Ev(20, 20), session);
        shape.OnPointerMove(Ev(120, 120), session);
        shape.OnPointerUp(Ev(120, 120), session);
        Assert.Equal(0, LayerPx(layer, 22, 22).Alpha);        // 角被削圓
        Assert.True(LayerPx(layer, 70, 70).Alpha > 200);
        Assert.True(LayerPx(layer, 70, 22).Alpha > 200);      // 邊中段還在

        shape.CornerRadius = 0;
        shape.Kind = ShapeKind.Triangle;
        shape.OnPointerDown(Ev(140, 140), session);
        shape.OnPointerMove(Ev(240, 240), session);
        shape.OnPointerUp(Ev(240, 240), session);
        Assert.Equal(0, LayerPx(layer, 145, 145).Alpha);      // 左上角在三角形外
        Assert.True(LayerPx(layer, 190, 150).Alpha > 200);    // 頂點下方
        Assert.True(LayerPx(layer, 145, 236).Alpha > 200);    // 左下角
    }
}
