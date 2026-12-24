using MinePainter.Core.Documents;
using MinePainter.Core.History;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>
/// 快速模式（或變形後）的圖層帶著「原始高清來源」：AI 去背要把遮罩一起套到原圖上，
/// 輸出大圖時才是從去背後的原圖重畫，而不是拿代理解析度的結果放大。
/// </summary>
public class BackgroundRemovalSourceTests
{
    private static SKBitmap Disc(int side, SKColor fill, SKColor background)
    {
        var bitmap = new SKBitmap(new SKImageInfo(side, side, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(background);
        using var paint = new SKPaint { Color = fill, IsAntialias = true };
        canvas.DrawCircle(side / 2f, side / 2f, side * 0.3f, paint);
        canvas.Flush();
        return bitmap;
    }

    /// <summary>代理畫布 proxySide、原圖 originalSide 的圖層（像素縮小蓋上、來源指向原圖）。</summary>
    private static (EditorSession Session, RasterLayer Layer, SKBitmap Original) ProxyLayer(
        int originalSide, int proxySide, SKColor fill, SKColor background)
    {
        var original = Disc(originalSide, fill, background);
        var session = new EditorSession(ImageCodec.CreateBlankDocument(proxySide, proxySide, SKColors.Transparent));
        var doc = session.Document;
        var layer = Assert.IsType<RasterLayer>(doc.ActiveLayer);
        lock (doc.SyncRoot)
        {
            using var small = original.Resize(new SKImageInfo(proxySide, proxySide,
                SKColorType.Bgra8888, SKAlphaType.Premul), SKFilterQuality.High);
            using var pixmap = small.PeekPixels();
            layer.Surface.CopyFrom(pixmap, SKPointI.Empty);

            var scale = proxySide / (float)originalSide;
            layer.SetPixelSource(new LayerPixelSource(
                SKImage.FromBitmap(original),
                new SKRectI(0, 0, originalSide, originalSide),
                SKMatrix.CreateScale(scale, scale),
                SKPointI.Empty,
                SKRect.Create(0, 0, proxySide, proxySide),
                0f,
                new SKSize(originalSide, originalSide),
                layer.Surface.Revision));
        }
        doc.SetOutputSize(originalSide, originalSide);
        return (session, layer, original);
    }

    private static SKColor SourcePixel(LayerPixelSource source, int x, int y)
    {
        using var bitmap = SKBitmap.FromImage(source.Pixels);
        return bitmap.GetPixel(x, y);
    }

    [Fact]
    public void 遮罩依來源矩陣套到原圖上()
    {
        const int original = 512, proxy = 128;
        var (session, layer, bitmap) = ProxyLayer(original, proxy, SKColors.Red, SKColors.White);
        using (session)
        using (bitmap)
        {
            // 圖層座標的遮罩：左半邊留、右半邊去
            var mask = new byte[proxy * proxy];
            for (var y = 0; y < proxy; y++)
            for (var x = 0; x < proxy / 2; x++)
                mask[y * proxy + x] = 255;

            using var masked = layer.ValidPixelSource!.Masked(
                new SKRectI(0, 0, proxy, proxy), mask);

            Assert.Equal(new SKRectI(0, 0, original, original), masked.Bounds);
            Assert.Equal(255, SourcePixel(masked, 100, 256).Alpha); // 左半邊：原圖不動
            Assert.Equal(0, SourcePixel(masked, 400, 256).Alpha);   // 右半邊：去掉
            // 邊界（x = 256）附近一格內過渡，再過去就是全透明
            Assert.Equal(0, SourcePixel(masked, 262, 256).Alpha);
            Assert.Equal(255, SourcePixel(masked, 250, 256).Alpha);
        }
    }

    /// <summary>整塊同值就跳過的捷徑不能改變結果：對照每一點各自照矩陣雙線性取遮罩。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 遮罩一塊一塊套_跟逐點取樣一樣(bool keepOutside)
    {
        const int w = 300, h = 200;
        var outside = (byte)(keepOutside ? 255 : 0);
        using var painted = new RasterLayer();
        PixelProbe.Paint(painted, new SKRectI(0, 0, w, h));
        // 縮小又轉 30 度、圖層還有位移：原圖的塊跟遮罩的邊界怎麼擺都對不齊
        var matrix = SKMatrix.Concat(SKMatrix.CreateTranslation(60, 25),
            SKMatrix.Concat(SKMatrix.CreateRotationDegrees(30), SKMatrix.CreateScale(0.6f, 0.6f)));
        var bounds = SKRectI.Create(10, 20, w, h);
        var offset = new SKPointI(-12, 9);
        using var source = new LayerPixelSource(painted.Surface.ToImage(new SKRectI(0, 0, w, h)), bounds, matrix, offset,
            matrix.MapRect(bounds), 30f, new SKSize(w, h), 0);
        var crop = SKRectI.Create(20, 40, 140, 130); // 圖層座標
        var mask = new byte[crop.Width * crop.Height];
        var local = SKRectI.Create(crop.Width, crop.Height);
        PixelProbe.Circle(local, 70, 65, 50).Mask.CopyTo(local, mask);

        using var masked = source.Masked(crop, mask, outside);

        double At(int x, int y) => local.Contains(x, y) ? mask[y * crop.Width + x] : outside;
        var expected = new uint[w * h];
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            var at = matrix.MapPoint(bounds.Left + x + 0.5f, bounds.Top + y + 0.5f);
            var mx = at.X - offset.X - crop.Left - 0.5;
            var my = at.Y - offset.Y - crop.Top - 0.5;
            var x0 = (int)Math.Floor(mx);
            var y0 = (int)Math.Floor(my);
            var top = At(x0, y0) * (1 - (mx - x0)) + At(x0 + 1, y0) * (mx - x0);
            var bottom = At(x0, y0 + 1) * (1 - (mx - x0)) + At(x0 + 1, y0 + 1) * (mx - x0);
            expected[y * w + x] = LayerPixelSource.ScalePremul(PixelProbe.Pattern(x, y),
                (byte)Math.Round(top * (1 - (my - y0)) + bottom * (my - y0)));
        }
        PixelProbe.Equal(expected, PixelProbe.Read(masked.Pixels), tolerance: 2);
    }

    [Fact]
    public void 去背之後_原始高清來源也去了背_輸出大圖從它重畫()
    {
        const int original = 512, proxy = 128;
        var (session, layer, bitmap) = ProxyLayer(original, proxy, SKColors.Red, SKColors.White);
        using (session)
        using (bitmap)
        {
            var doc = session.Document;
            var before = layer.ValidPixelSource;
            Assert.NotNull(before);

            // 白底紅圓，圓留、底去
            Assert.True(BackgroundRemovalCommand.Run(session, layer, FakeSegmenter.WhiteIsBackground));

            var after = layer.ValidPixelSource;
            Assert.NotNull(after);
            Assert.NotSame(before, after);
            Assert.Equal(255, SourcePixel(after, original / 2, original / 2).Alpha); // 圓心留著
            Assert.Equal(0, SourcePixel(after, 8, 8).Alpha);                          // 角落的白底去掉

            // 輸出 4 倍：圓的邊緣要銳利（從原圖重畫），不是 128 放大來的軟邊
            using var output = OutputRender.Render(doc);
            using var pixels = SKBitmap.FromImage(output);
            Assert.Equal(original, output.Width);
            var edge = 0;
            var r = original * 0.3f;
            for (var x = 0; x < original; x++)
            {
                var a = pixels.GetPixel(x, original / 2).Alpha;
                if (a is > 20 and < 235) edge++;
            }
            Assert.True(edge <= 8, $"圓的水平切線上有 {edge} 個半透明像素 —— 邊緣是放大來的（半徑 {r}）");

            // undo：舊來源接回去、還有效
            session.History.Undo();
            Assert.Same(before, layer.ValidPixelSource);
            Assert.Equal(255, SourcePixel(before, 8, 8).Alpha);

            session.History.Redo();
            Assert.Same(after, layer.ValidPixelSource);
        }
    }
}
