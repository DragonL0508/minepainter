using MinePainter.Core.History;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Tools;
using MinePainter.Core.Vectors;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>
/// 向量設計（使用者 2026-12-19：做縮圖要拉字體的筆畫）：文字轉為路徑後外形不變、
/// 節點工具拉得動錨點且一步可復原、輪廓物件存得進 .mpp、變形框的彎曲也吃得到。
/// </summary>
public class PathElementTests
{
    private static (EditorSession Session, RasterLayer Layer, TextElement Text) TextDoc()
    {
        var session = new EditorSession(ImageCodec.CreateBlankDocument(400, 200, SKColors.Transparent));
        var doc = session.Document;
        var layer = new RasterLayer { Name = "字" };
        var text = new TextElement
        {
            Text = "拉長E",
            FontFamily = "Microsoft JhengHei",
            FontSize = 72,
            Color = SKColors.Red,
            Position = new SKPoint(40, 50),
        };
        lock (doc.SyncRoot)
        {
            doc.Root.Add(layer);
            layer.AddElement(text);
            doc.ActiveLayer = layer;
        }
        return (session, layer, text);
    }

    private static long Ink(VectorElement element)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(400, 200, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.Transparent);
            element.Render(canvas);
        }
        long sum = 0;
        for (var y = 0; y < bitmap.Height; y++)
        for (var x = 0; x < bitmap.Width; x++)
            sum += bitmap.GetPixel(x, y).Alpha;
        return sum;
    }

    [Fact]
    public void 文字轉為路徑_外形與位置不變_一步復原()
    {
        var (session, layer, text) = TextDoc();
        using var _ = session;

        Assert.Equal(1, VectorCommands.TextToPath(session.Document, session.History, layer));

        var path = Assert.IsType<PathElement>(Assert.Single(layer.Elements));
        Assert.Equal(text.Id, path.Id);
        Assert.Equal(SKColors.Red, path.Color);
        Assert.NotEmpty(path.Contours);

        // 著墨量差 3% 以內、框差 2px 以內（字是 hinting 過的點陣，輪廓是純幾何，不會一模一樣）
        var before = Ink(text);
        Assert.InRange(Ink(path), before * 0.97, before * 1.03);
        var a = text.FrameBounds;
        var b = path.FrameBounds;
        Assert.InRange(b.Left, a.Left - 2, a.Left + 2);
        Assert.InRange(b.Top, a.Top - 2, a.Top + 2);
        Assert.InRange(b.Right, a.Right - 2, a.Right + 2);
        Assert.InRange(b.Bottom, a.Bottom - 2, a.Bottom + 2);

        Assert.Equal("文字轉為路徑", session.History.UndoLabel);
        session.Undo();
        Assert.Same(text, Assert.Single(layer.Elements));
        session.Redo();
        Assert.Same(path, Assert.Single(layer.Elements));
    }

    [Fact]
    public void 節點工具_框選右半邊往右拖_只有那一側變長_一步復原()
    {
        var (session, layer, _) = TextDoc();
        using var __ = session;
        VectorCommands.TextToPath(session.Document, session.History, layer);
        var before = (PathElement)layer.Elements[0];
        var frame = before.FrameBounds;

        session.ActiveTool = session.Node;
        Assert.NotNull(session.NodeEdit); // 切過來就看得到錨點

        // 空白處起手，框住右邊四分之一的錨點
        var from = new SKPoint(frame.Right - frame.Width / 4, frame.Top - 10);
        var to = new SKPoint(frame.Right + 10, frame.Bottom + 10);
        session.Node.OnPointerDown(new ToolPointerEvent(from, 1f), session);
        session.Node.OnPointerMove(new ToolPointerEvent(to, 1f), session);
        session.Node.OnPointerUp(new ToolPointerEvent(to, 1f), session);
        var selected = session.NodeEdit!.Selected;
        Assert.NotEmpty(selected);
        Assert.Null(session.NodeEdit.Marquee);
        Assert.Equal("文字轉為路徑", session.History.UndoLabel); // 框選不是一步編輯

        // 抓其中一個選中的錨點往右拖 30
        var (contour, anchor) = selected.First();
        var grab = before.Contours[contour].Anchors[anchor].Point;
        session.Node.OnPointerDown(new ToolPointerEvent(grab, 1f), session);
        session.Node.OnPointerMove(new ToolPointerEvent(new SKPoint(grab.X + 30, grab.Y), 1f), session);
        session.Node.OnPointerUp(new ToolPointerEvent(new SKPoint(grab.X + 30, grab.Y), 1f), session);

        var after = (PathElement)layer.Elements[0];
        Assert.Equal(frame.Right + 30, after.FrameBounds.Right, 1);
        Assert.Equal(frame.Left, after.FrameBounds.Left, 1);
        Assert.Equal(selected, session.NodeEdit!.Selected); // 拖完選取還在，可以接著拉
        Assert.Equal("編輯節點", session.History.UndoLabel);

        session.Undo();
        Assert.Same(before, layer.Elements[0]);
        Assert.Same(before, session.NodeEdit!.Element); // 畫面上的錨點跟著回去
        session.Redo();
        Assert.Same(after, layer.Elements[0]);
    }

    [Fact]
    public void 輪廓物件_存讀檔與彎曲變形()
    {
        var (session, layer, _) = TextDoc();
        using var __ = session;
        var doc = session.Document;
        VectorCommands.TextToPath(doc, session.History, layer);
        var path = (PathElement)layer.Elements[0];

        var file = Path.Combine(Path.GetTempPath(), $"mp-path-{Guid.NewGuid():N}.mpp");
        try
        {
            MppFormat.Save(doc, file);
            using var loaded = MppFormat.Load(file);
            var back = loaded.Descendants().OfType<RasterLayer>().SelectMany(l => l.Elements).OfType<PathElement>().Single();
            Assert.Equal(path.Id, back.Id);
            Assert.Equal(path.Color, back.Color);
            Assert.Equal(path.Contours.Length, back.Contours.Length);
            Assert.Equal(path.Contours.SelectMany(c => c.Anchors), back.Contours.SelectMany(c => c.Anchors));
        }
        finally
        {
            File.Delete(file);
        }

        // 變形框的彎曲：直接烙進點座標，仍然是輪廓物件
        session.ActiveTool = session.Move;
        session.RefreshSelectionHandles();
        var t = session.EnterTransformMode(TransformMode.Warp)!;
        Assert.True(t.SetWarp(WarpMesh.Drag(t.Warp!, 5, new SKPoint(10, 10))));
        t.Apply(preview: false);
        session.CommitTransform();
        var warped = Assert.IsType<PathElement>(Assert.Single(layer.Elements));
        Assert.NotEqual(path.Contours.SelectMany(c => c.Anchors), warped.Contours.SelectMany(c => c.Anchors));
    }
}
