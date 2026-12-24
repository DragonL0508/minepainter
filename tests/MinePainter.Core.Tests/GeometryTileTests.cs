using MinePainter.Core.History;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Selections;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>翻轉與旋轉：一格換一格、位移照畫布轉（README 鐵律 17）。對照組是照定義一點一點搬。</summary>
public class GeometryTileTests
{
    private static readonly SKSizeI Canvas = new(700, 430); // 兩邊都不是 256 的倍數，也不相等

    public static TheoryData<GeometryOp> Ops() => new()
    {
        GeometryOp.FlipHorizontal, GeometryOp.FlipVertical,
        GeometryOp.Rotate90CW, GeometryOp.Rotate90CCW, GeometryOp.Rotate180,
    };

    private static (EditorSession Session, RasterLayer Layer) NewSession()
    {
        var session = new EditorSession(ImageCodec.CreateBlankDocument(Canvas.Width, Canvas.Height, SKColors.Transparent));
        return (session, (RasterLayer)session.Document.ActiveLayer!);
    }

    /// <summary>定義：畫布上的 (x, y) 轉完在哪裡；畫布外照樣成立。</summary>
    private static SKPointI Target(GeometryOp op, int x, int y) => op switch
    {
        GeometryOp.FlipHorizontal => new(Canvas.Width - 1 - x, y),
        GeometryOp.FlipVertical => new(x, Canvas.Height - 1 - y),
        GeometryOp.Rotate180 => new(Canvas.Width - 1 - x, Canvas.Height - 1 - y),
        GeometryOp.Rotate90CW => new(Canvas.Height - 1 - y, x),
        _ => new(y, Canvas.Width - 1 - x),
    };

    /// <summary>把一塊（文件座標、一列接一列）照定義搬到轉完的位置。</summary>
    private static T[] Turned<T>(GeometryOp op, T[] source, SKRectI rect)
    {
        var to = GeometryTransform.MapRect(op, rect, Canvas);
        var result = new T[source.Length];
        for (var y = rect.Top; y < rect.Bottom; y++)
        for (var x = rect.Left; x < rect.Right; x++)
        {
            var at = Target(op, x, y);
            result[(at.Y - to.Top) * to.Width + at.X - to.Left] = source[(y - rect.Top) * rect.Width + x - rect.Left];
        }
        return result;
    }

    [Theory, MemberData(nameof(Ops))]
    public void 照定義一點不差_含畫布外_復原拿回原來的位移與格子(GeometryOp op)
    {
        var content = new SKRectI(-90, -300, 900, 500);
        var size = GeometryTransform.ResultSize(op, Canvas);
        foreach (var offset in new[] { SKPointI.Empty, new SKPointI(-301, 77) })
        {
            var (session, layer) = NewSession();
            using var _ = session;
            layer.Offset = offset;
            PixelProbe.Paint(layer, content);
            var before = PixelProbe.Read(layer, content);
            var cells = layer.Surface.Tiles.Keys.ToHashSet();

            void AssertTurned()
            {
                Assert.Equal(new SKRectI(0, 0, size.Width, size.Height), session.Document.Bounds);
                PixelProbe.Equal(Turned(op, before, content),
                    PixelProbe.Read(layer, GeometryTransform.MapRect(op, content, Canvas)));
            }

            DocumentCommands.ApplyGeometry(session, op, "轉");
            AssertTurned();

            Assert.True(session.Undo());
            Assert.Equal(offset, layer.Offset);
            Assert.True(cells.SetEquals(layer.Surface.Tiles.Keys)); // 前面幾步的像素差異認的是格號
            PixelProbe.Equal(before, PixelProbe.Read(layer, content));

            Assert.True(session.Redo());
            AssertTurned();
        }
    }

    [Theory, MemberData(nameof(Ops))]
    public void 遮色片與效果遮罩一起轉_結果等於把合成好的圖轉過去(GeometryOp op)
    {
        var (session, _) = NewSession();
        using (session)
        {
            var doc = session.Document;
            PixelProbe.AddMaskedScene(doc);
            var before = PixelProbe.Composite(doc);
            var bounds = doc.Bounds;

            DocumentCommands.ApplyGeometry(session, op, "轉");
            PixelProbe.Equal(Turned(op, before, bounds), PixelProbe.Composite(doc), tolerance: 1);

            Assert.True(session.Undo());
            PixelProbe.Equal(before, PixelProbe.Composite(doc), tolerance: 1);
        }
    }

    [Theory, MemberData(nameof(Ops))]
    public void 記憶體不夠時一層一層轉_結果跟整份一起轉一樣(GeometryOp op)
    {
        var (session, _) = NewSession();
        using (session)
        {
            var doc = session.Document;
            PixelProbe.AddMaskedScene(doc);
            DocumentCommands.ApplyGeometry(session, op, "轉");
            var expected = PixelProbe.Composite(doc);
            Assert.True(session.Undo());

            lock (doc.SyncRoot)
            {
                DocumentCommands.TurnOneByOne(doc, op, Canvas);
                DocumentCommands.Refresh(doc, GeometryTransform.ResultSize(op, Canvas));
            }
            PixelProbe.Equal(expected, PixelProbe.Composite(doc), tolerance: 1);
        }
    }

    /// <summary>草稿不認得的節點：用來讓「一層一層轉」在半路失敗。</summary>
    private sealed class UnknownNode : LayerNode
    {
        public override SKRectI ContentBounds => SKRectI.Empty;
    }

    [Fact]
    public void 一層一層轉到一半失敗_轉過的轉回原樣()
    {
        var (session, layer) = NewSession();
        using (session)
        {
            var doc = session.Document;
            var area = new SKRectI(-90, -60, 760, 500);
            layer.Offset = new SKPointI(31, -17);
            PixelProbe.Paint(layer, area);
            var before = PixelProbe.Read(layer, area);

            lock (doc.SyncRoot)
            {
                var unknown = new UnknownNode();
                doc.Root.Add(unknown);
                Assert.Throws<NotSupportedException>(() => DocumentCommands.TurnOneByOne(doc, GeometryOp.Rotate90CW, Canvas));
                doc.Root.Remove(unknown); // 放開鎖之前拿掉：合成器也不認得它
            }

            Assert.Equal(new SKPointI(31, -17), layer.Offset);
            PixelProbe.Equal(before, PixelProbe.Read(layer, area));
        }
    }

    [Theory, MemberData(nameof(Ops))]
    public void 選取的軟邊逐點對得上_復原重做拿回同一份(GeometryOp op)
    {
        var (session, _) = NewSession();
        using (session)
        {
            var bounds = session.Document.Bounds;
            var selection = PixelProbe.Circle(bounds, 250.3f, 215.6f, 160.5f);
            session.ApplySelection(selection);

            DocumentCommands.ApplyGeometry(session, op, "轉");
            var turned = session.Selection;
            Assert.NotNull(turned);
            Assert.True(Turned(op, Coverage(selection, bounds), bounds).AsSpan()
                .SequenceEqual(Coverage(turned, session.Document.Bounds)));
            Assert.Equal(GeometryTransform.MapRect(op, selection.Bounds, Canvas), turned.Bounds);

            Assert.True(session.Undo());
            Assert.Same(selection, session.Selection);
            Assert.True(session.Redo());
            Assert.Same(turned, session.Selection);
        }
    }

    private static byte[] Coverage(SelectionMask selection, SKRectI rect)
    {
        var coverage = new byte[rect.Width * rect.Height];
        selection.Mask.CopyTo(rect, coverage);
        return coverage;
    }

    [Theory, MemberData(nameof(Ops))]
    public void 移動過再畫再轉再改_一路復原與重做都對得上(GeometryOp op)
    {
        var (session, layer) = NewSession();
        using (session)
        {
            var area = new SKRectI(-200, -200, 900, 640);
            PixelProbe.Paint(layer, area);
            lock (session.Document.SyncRoot) layer.Offset = new SKPointI(37, -21);
            var original = PixelProbe.Read(layer, area);

            session.ApplySelection(PixelProbe.Circle(session.Document.Bounds, 300, 200, 150));
            session.Foreground = SKColors.Red;
            EditCommands.FillSelection(session);
            var filled = PixelProbe.Read(layer, area);
            DocumentCommands.ApplyGeometry(session, op, "轉");
            EditCommands.EraseSelection(session);
            var turnedArea = GeometryTransform.MapRect(op, area, Canvas);
            var erased = PixelProbe.Read(layer, turnedArea);

            Assert.True(session.Undo());
            Assert.True(session.Undo());
            PixelProbe.Equal(filled, PixelProbe.Read(layer, area));
            Assert.True(session.Undo());
            PixelProbe.Equal(original, PixelProbe.Read(layer, area));

            for (var i = 0; i < 3; i++) Assert.True(session.Redo());
            PixelProbe.Equal(erased, PixelProbe.Read(layer, turnedArea));
        }
    }

    [Fact]
    public void 純色底的格子轉完照樣共用同一塊()
    {
        using var surface = new TileSurface();
        surface.Fill(new SKRectI(0, 0, 2048, 1024), SKColors.CornflowerBlue);
        Assert.Single(surface.Tiles.Values.Distinct()); // 前提

        using var turned = GeometryTransform.Transform(surface, GeometryOp.Rotate90CW);

        Assert.Equal(8 * 4, turned.TileCount);
        Assert.Single(turned.Tiles.Values.Distinct());
    }
}
