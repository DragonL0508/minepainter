using MinePainter.Core.Effects;
using MinePainter.Core.History;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Selections;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using MinePainter.Core.Vectors;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>
/// 裁切、調整影像大小、畫布大小、平面化、向下合併：結果對照「照定義一點一點算」；
/// 復原與重做是同一份內容換來換去（畫布大小是搬回去），不重算（README 鐵律 2）。
/// </summary>
public class ContentSwapTests
{
    private static (EditorSession Session, RasterLayer Layer) NewSession(int width, int height, SKColor? background = null)
    {
        var session = new EditorSession(ImageCodec.CreateBlankDocument(width, height, background ?? SKColors.Transparent));
        return (session, (RasterLayer)session.Document.ActiveLayer!);
    }

    [Fact]
    public void 裁切_照覆蓋度留下_畫布外清掉_復原重做一點不差()
    {
        var (session, layer) = NewSession(700, 520);
        using var _ = session;
        var doc = session.Document;
        layer.Offset = new SKPointI(-37, 21);
        var area = new SKRectI(-150, -100, 800, 600); // 四邊都超出畫布
        PixelProbe.Paint(layer, area);
        var before = PixelProbe.Read(layer, area);
        var selection = PixelProbe.Circle(doc.Bounds, 330.4f, 250.7f, 190.5f);
        session.ApplySelection(selection);
        var rect = selection.Bounds;

        // 定義：選取外接矩形以外是透明，以內四個通道各乘上覆蓋度
        uint Scaled(uint pixel, uint coverage)
        {
            uint result = 0;
            for (var shift = 0; shift < 32; shift += 8) result |= (pixel >> shift & 255) * coverage / 255 << shift;
            return result;
        }
        var expected = new uint[before.Length];
        for (var y = rect.Top; y < rect.Bottom; y++)
        for (var x = rect.Left; x < rect.Right; x++)
        {
            var at = (y - area.Top) * area.Width + x - area.Left;
            expected[at] = Scaled(before[at], selection.CoverageAt(x, y));
        }
        var moved = area;
        moved.Offset(-rect.Left, -rect.Top);

        DocumentCommands.CropToSelection(session);
        Assert.Equal(new SKRectI(0, 0, rect.Width, rect.Height), doc.Bounds);
        Assert.Null(session.Selection);
        PixelProbe.Equal(expected, PixelProbe.Read(layer, moved));
        var cropped = layer.Surface;

        Assert.True(session.Undo());
        Assert.Equal(new SKRectI(0, 0, 700, 520), doc.Bounds);
        Assert.Same(selection, session.Selection);
        PixelProbe.Equal(before, PixelProbe.Read(layer, area));

        Assert.True(session.Redo());
        Assert.Same(cropped, layer.Surface);
        PixelProbe.Equal(expected, PixelProbe.Read(layer, moved));
    }

    [Fact]
    public void 裁切_整格都在選取裡的跟原本共用同一塊()
    {
        var (session, layer) = NewSession(1536, 1536);
        using var _ = session;
        PixelProbe.Paint(layer, session.Document.Bounds);
        var kept = new SKRectI(100, 100, 1400, 1400);
        using var path = new SKPath();
        path.AddRect(kept);
        session.ApplySelection(SelectionMask.FromPath(path, session.Document.Bounds));
        var inside = layer.Surface.Tiles.Where(t => kept.Contains(t.Key.ToPixelRect())).ToArray();
        Assert.Equal(4 * 4, inside.Length); // 前提：中間 4×4 格沒碰到邊界

        DocumentCommands.CropToSelection(session);

        Assert.All(inside, t => Assert.Same(t.Value, layer.Surface.GetTileForRead(t.Key)));
    }

    [Theory]
    [InlineData(0.5f, ResampleMode.Bicubic)]
    [InlineData(1.5f, ResampleMode.Bicubic)]
    [InlineData(2f, ResampleMode.Bicubic)]
    [InlineData(2f, ResampleMode.Bilinear)] // Skia 的雙線性權重只有 1/16 一階：除不盡的倍率，從哪裡開始畫會差一階
    [InlineData(2f, ResampleMode.Nearest)]
    public void 調整影像大小_跟整張一次畫的結果一樣_重做不重算(float scale, ResampleMode resample)
    {
        var (session, layer) = NewSession(700, 520);
        using var _ = session;
        var doc = session.Document;
        layer.Offset = new SKPointI(-37, 21);
        var area = new SKRectI(-150, -100, 800, 600);
        PixelProbe.Paint(layer, area);
        var before = PixelProbe.Read(layer, area);
        var target = SKRectI.Round(new SKRect(area.Left * scale, area.Top * scale, area.Right * scale, area.Bottom * scale));

        uint[] expected;
        using (var image = layer.Surface.ToImage(new SKRectI(
                   area.Left + 37, area.Top - 21, area.Right + 37, area.Bottom - 21)))
        using (var whole = SKSurface.Create(new SKImageInfo(target.Width, target.Height, SKColorType.Bgra8888, SKAlphaType.Premul)))
        using (var paint = new SKPaint
               {
                   IsAntialias = resample != ResampleMode.Nearest,
                   FilterQuality = resample switch
                   {
                       ResampleMode.Nearest => SKFilterQuality.None,
                       ResampleMode.Bilinear => SKFilterQuality.Low,
                       _ => SKFilterQuality.High,
                   },
               })
        {
            whole.Canvas.DrawImage(image, SKRect.Create(0, 0, target.Width, target.Height), paint);
            using var snapshot = whole.Snapshot();
            expected = PixelProbe.Read(snapshot);
        }

        ImageCommands.ResizeImage(session, (int)(700 * scale), (int)(520 * scale), resample: resample);
        Assert.Equal(new SKRectI(0, 0, (int)(700 * scale), (int)(520 * scale)), doc.Bounds);
        PixelProbe.Equal(expected, PixelProbe.Read(layer, target), tolerance: 2);
        var resized = layer.Surface;

        Assert.True(session.Undo());
        Assert.Equal(new SKPointI(-37, 21), layer.Offset);
        PixelProbe.Equal(before, PixelProbe.Read(layer, area));
        Assert.True(session.Redo());
        Assert.Same(resized, layer.Surface);
    }

    /// <summary>縮放會把圖層位移併進像素：遮罩錨點沒跟著扣掉的話，效果會蓋到旁邊去。</summary>
    [Fact]
    public void 調整影像大小_搬過的圖層_效果遮罩還蓋在原本的內容上()
    {
        var (session, layer) = NewSession(200, 200, SKColors.White);
        using var _ = session;
        var doc = session.Document;
        using var path = new SKPath();
        path.AddRect(new SKRect(0, 0, 100, 200));
        session.ApplySelection(SelectionMask.FromPath(path, doc.Bounds)); // 只有左半套效果
        LayerEffectCommands.Add(doc, session.History, layer, LayerEffect.CreateFor(layer, doc.Bounds,
            new AdjustmentEffect(new Adjustments.InvertAdjustment()), session.Selection));
        lock (doc.SyncRoot) layer.Offset = new SKPointI(60, 0);

        ImageCommands.ResizeImage(session, 400, 400);

        var pixels = PixelProbe.Composite(doc);
        Assert.Equal(0u, pixels[200 * 400 + 100]);          // 圖層從 x=120 才開始
        Assert.Equal(0xFF000000, pixels[200 * 400 + 220]);  // 內容的左半：負片
        Assert.Equal(0xFFFFFFFF, pixels[200 * 400 + 360]);  // 內容的右半：原樣
    }

    [Fact]
    public void 畫布加大置中_遮色片與效果遮罩跟著內容平移()
    {
        var (session, _) = NewSession(700, 430);
        using (session)
        {
            var doc = session.Document;
            PixelProbe.AddMaskedScene(doc);
            var text = new RasterLayer { Name = "文字" };
            text.AddElement(new TextElement { Text = "跟著走", Position = new SKPoint(220, 160), FontSize = 64 });
            lock (doc.SyncRoot)
            {
                doc.Root.Add(text);
                text.SetEffects([LayerEffect.Create(new ObjectOutlineEffect())]);
            }
            var before = PixelProbe.Composite(doc);

            ImageCommands.ResizeCanvas(session, 800, 490, 0.5f, 0.5f);
            Assert.True(text.FxCache.UpToDate); // 在圖層座標裡沒動：外框不必重算
            Assert.Equal(0, session.History.TotalMemoryCost); // 只改位移，什麼都不必留
            PixelProbe.Equal(before, Middle(), tolerance: 1);

            Assert.True(session.Undo());
            PixelProbe.Equal(before, PixelProbe.Composite(doc), tolerance: 1);
            Assert.True(session.Redo());
            PixelProbe.Equal(before, Middle(), tolerance: 1);

            uint[] Middle()
            {
                using var image = Compositing.Compositor.RenderComposite(doc);
                using var middle = image.Subset(SKRectI.Create(50, 30, 700, 430));
                return PixelProbe.Read(middle);
            }
        }
    }

    [Fact]
    public void 平面化_畫面一點不變_復原也是()
    {
        var (session, _) = NewSession(700, 430);
        using (session)
        {
            var doc = session.Document;
            PixelProbe.AddMaskedScene(doc);
            var before = PixelProbe.Composite(doc);

            Assert.True(LayerCommands.Flatten(doc, session.History));
            PixelProbe.Equal(before, PixelProbe.Composite(doc));
            Assert.True(session.Undo());
            PixelProbe.Equal(before, PixelProbe.Composite(doc));
        }
    }

    [Fact]
    public void 平面化_空白的格與畫布外都不建()
    {
        var (session, layer) = NewSession(1000, 1000);
        using var _ = session;
        layer.Surface.Fill(new SKRectI(900, 900, 1200, 1200), SKColors.Red); // 跨出畫布右下角
        LayerCommands.InsertLayer(session.Document, session.History, session.Document.Root, 1, new RasterLayer());

        Assert.True(LayerCommands.Flatten(session.Document, session.History));

        var flat = (RasterLayer)session.Document.Root.Children.Single();
        Assert.Equal(new TileIndex(3, 3), Assert.Single(flat.Surface.Tiles).Key);
        Assert.Equal(new SKRectI(900, 900, 1000, 1000), flat.Surface.ExactContentBounds());
    }

    [Theory]
    [InlineData(BlendMode.Normal)]
    [InlineData(BlendMode.Multiply)]
    public void 向下合併_畫面不變_沒被上層碰到的格不動(BlendMode mode)
    {
        var (session, bottom) = NewSession(1000, 600, SKColors.CornflowerBlue);
        using var _ = session;
        var doc = session.Document;
        var top = new RasterLayer { Offset = new SKPointI(-37, 21), Opacity = 0.5f, BlendMode = mode };
        PixelProbe.Paint(top, new SKRectI(-150, 100, 420, 700));
        LayerCommands.InsertLayer(doc, session.History, doc.Root, 1, top);
        var before = PixelProbe.Composite(doc);
        var untouched = bottom.Surface.GetTileForRead(new TileIndex(3, 0));

        Assert.True(LayerCommands.MergeLayerDown(doc, session.History, top));

        PixelProbe.Equal(before, PixelProbe.Composite(doc), tolerance: 1);
        Assert.Same(untouched, bottom.Surface.GetTileForRead(new TileIndex(3, 0)));
        Assert.True(session.Undo());
        PixelProbe.Equal(before, PixelProbe.Composite(doc));
    }

    /// <summary>外框、遮色片、限制通道都是畫面的一部分：合併完不能少一圈外框，也不能露出被遮掉的地方。</summary>
    [Fact]
    public void 向下合併_上層的外框與遮色片照樣留下()
    {
        var (session, bottom) = NewSession(1000, 600, SKColors.CornflowerBlue);
        using var _ = session;
        var doc = session.Document;
        bottom.Offset = new SKPointI(13, -9);
        var top = new RasterLayer
        {
            Opacity = 0.6f,
            RestrictedChannels = 1,
            Mask = new LayerMask(new SKRectI(300, 0, 420, 600), [.. Enumerable.Repeat((byte)90, 120 * 600)], 255),
        };
        top.AddElement(new TextElement { Text = "HHH", FontSize = 300, Position = new SKPoint(60, 60), Color = SKColors.White });
        top.SetEffects([LayerEffect.Create(new ObjectOutlineEffect { Width = 24, Color = SKColors.Black })]);
        LayerCommands.InsertLayer(doc, session.History, doc.Root, 1, top);
        var before = PixelProbe.Composite(doc);

        Assert.True(LayerCommands.MergeLayerDown(doc, session.History, top));

        PixelProbe.Equal(before, PixelProbe.Composite(doc), tolerance: 1);
        Assert.True(session.Undo());
        PixelProbe.Equal(before, PixelProbe.Composite(doc));
    }
}
