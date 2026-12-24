using MinePainter.App.Rendering;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.App.Tests;

/// <summary>
/// 疊在圖層上的大影像（貼上、變形手勢、落地殘影）分塊上傳、拼好再貼：畫面要跟整張直接畫一樣，看不出是拼的。
/// </summary>
public unsafe class LargeOverlayTests
{
    private const int ImageWidth = 1300, ImageHeight = 900; // 超過一百萬像素才分塊
    private static readonly SKPointI Place = new(100, 50);

    /// <summary>平緩的波紋：錯開一個像素就看得出來，縮小時又不會因為取樣方式不同而差很多。</summary>
    private static SKImage Waves()
    {
        using var bitmap = new SKBitmap(new SKImageInfo(ImageWidth, ImageHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
        var pixels = (uint*)bitmap.GetPixels();
        for (var y = 0; y < ImageHeight; y++)
        for (var x = 0; x < ImageWidth; x++)
        {
            static uint Wave(double phase) => (uint)(128 + 100 * Math.Sin(phase));
            pixels[y * ImageWidth + x] = 0xFF000000 | Wave(x / 20.0) << 16 | Wave(y / 20.0) << 8 | Wave((x + y) / 30.0);
        }
        return SKImage.FromBitmap(bitmap);
    }

    /// <summary>離影像外緣至少三個像素的地方：接縫、錯位都會出現在這裡。外緣的反鋸齒本來就會差一點，不比。</summary>
    private static bool[] Interior(uint[] alone)
    {
        const int Margin = 3;
        var inside = new bool[alone.Length];
        for (var y = Margin; y < FrameStage.Height - Margin; y++)
        for (var x = Margin; x < FrameStage.Width - Margin; x++)
        {
            var solid = true;
            for (var dy = -Margin; solid && dy <= Margin; dy++)
            for (var dx = -Margin; solid && dx <= Margin; dx++)
                solid = alone[(y + dy) * FrameStage.Width + x + dx] >> 24 == 255;
            inside[y * FrameStage.Width + x] = solid;
        }
        return inside;
    }

    [Theory]
    [InlineData(20, 30)]     // 看得到左上角
    [InlineData(-300, -200)] // 四邊都在畫面外
    public void 貼上的大圖_原寸逐位元相同_落地那一刻也不會變樣(double x, double y)
    {
        var viewport = new ViewportTransform(1, x, y);
        using var session = FrameStage.Open(ImageCodec.CreateBlankDocument(1600, 1200, SKColors.White));
        using var stage = new FrameStage();
        var image = Waves();
        var expected = FrameStage.OnScreen(session.Document, viewport, canvas =>
        {
            canvas.DrawColor(SKColors.White);
            canvas.DrawImage(image, Place.X, Place.Y);
        });
        Assert.True(session.PasteImage(image, Place));
        FrameStage.Same(expected, stage.Frame(session, viewport));
        Assert.True(stage.Renderer.LastUploads > 4); // 真的有分塊（白底整片共用一張）

        // 落地之後：拿不到鎖的幀還是落地前那一份，拿到鎖就是圖層裡的那一份，中間沒有別的樣子
        session.CommitFloating();
        Assert.Null(session.Floating);
        FrameStage.WhileLocked(session, () => FrameStage.Same(expected, stage.Frame(session, viewport)));
        FrameStage.Same(expected, stage.Frame(session, viewport));
        Assert.Null(stage.Renderer.LastError);
    }

    [Theory]
    [InlineData(0.3, false)]
    [InlineData(0.3, true)]
    [InlineData(1.0, false)]
    [InlineData(1.0, true)]
    [InlineData(2.6, false)]
    [InlineData(2.6, true)]
    public void 旋轉與彎曲_跟整張直接畫一樣_塊與塊之間沒有接縫(double scale, bool warp)
    {
        // 影像中心擺在檢視區中間：0.3 倍看得到整張，放大時只看得到中間一段
        var viewport = new ViewportTransform(scale, FrameStage.Width / 2.0 - 750 * scale, FrameStage.Height / 2.0 - 500 * scale);
        var doc = ImageCodec.CreateBlankDocument(1600, 1200, SKColors.Transparent);
        using (var image = Waves())
        using (var pixels = image.PeekPixels())
            ((RasterLayer)doc.ActiveLayer!).Surface.CopyFrom(pixels, Place);
        using var session = FrameStage.Open(doc);
        using var stage = new FrameStage();

        var transform = session.BeginTransform()!;
        if (warp) Assert.True(transform.EnterWarpMode());
        transform.BeginGesturePreview(live: true);
        if (warp) Assert.True(transform.SetWarp(WarpMesh.Drag(transform.Warp!, 5, new SKPoint(90, 70))));
        else transform.RotationDeg = 17;
        transform.Apply(preview: true);

        var overlay = transform.Overlay!;
        var alone = FrameStage.OnScreen(doc, viewport, canvas =>
        {
            foreach (var item in overlay.Items) PlacedImage.Of(item, overlay.Warp).Draw(canvas);
        });
        var inside = Interior(alone);
        Assert.True(inside.Count(v => v) > 20_000);
        FrameStage.Same(alone, stage.Frame(session, viewport), tolerance: 3, where: i => inside[i]);
        Assert.True(stage.Renderer.LastUploads > 1);
        Assert.Null(stage.Renderer.LastError);

        stage.Frame(session, viewport); // 影像沒換，拖曳中的每一步都不該再傳
        Assert.Equal(0, stage.Renderer.LastUploads);
    }

    [Fact]
    public void 大圖也守上傳上限_第一幀先粗的_補齊後一模一樣()
    {
        const long budget = 2 * Tile.BytesPerTile;
        var viewport = new ViewportTransform(1, -300, -200);
        using var session = FrameStage.Open(ImageCodec.CreateBlankDocument(1600, 1200, SKColors.White));
        using var stage = new FrameStage();
        stage.Frame(session, viewport); // 白底先傳好
        Assert.True(session.PasteImage(Waves(), Place));
        var settled = FrameStage.Direct(session, viewport);

        var frame = stage.Frame(session, viewport, budget: budget);
        FrameStage.Same(settled, frame, tolerance: 16); // 頂著用的是 1/4 解析度：糊一點，但不是空的
        Assert.InRange(stage.Renderer.LastUploads, 1, 4);
        Assert.True(stage.Renderer.NeedsAnotherFrame);
        for (var more = 0; stage.Renderer.NeedsAnotherFrame; more++)
        {
            Assert.True(more < 20, "一直補不完");
            frame = stage.Frame(session, viewport, changed: false, budget: budget);
        }
        FrameStage.Same(settled, frame);
    }
}
