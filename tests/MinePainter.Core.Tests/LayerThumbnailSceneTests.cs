using MinePainter.Core.Compositing;
using MinePainter.Core.Documents;
using MinePainter.Core.Effects;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using MinePainter.Core.Vectors;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>縮圖：畫出來跟原圖直接縮下來一樣、不佔文件鎖，而且「要不要重畫」只看內容。</summary>
public class LayerThumbnailSceneTests
{
    private static unsafe uint[] Pixels(int width, int height, Action<SKCanvas> draw)
    {
        var pixels = new uint[width * height];
        fixed (uint* address = pixels)
        {
            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(info, (IntPtr)address, width * 4);
            draw(surface.Canvas);
            surface.Canvas.Flush();
        }
        return pixels;
    }

    private static uint[] Draw(LayerThumbnailScene scene, int width, int height) =>
        Pixels(width, height, canvas => LayerThumbnailRenderer.Draw(canvas, scene, width, height));

    private static uint[] Draw(Document doc, LayerNode node, int width, int height) =>
        Pixels(width, height, canvas => LayerThumbnailRenderer.Draw(canvas, doc, node, width, height));

    /// <summary>平滑、不透明的內容：R 沿 x、G 沿 y 漸變，B 固定 128（棋盤格的 B 是 204 或 255，分得出哪裡有內容）。</summary>
    private static unsafe RasterLayer Gradient(int width, int height, SKPointI offset = default)
    {
        var pixels = new uint[width * height];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
            pixels[y * width + x] = 0xFF000080u | (uint)(x * 255 / width) << 16 | (uint)(y * 255 / height) << 8;
        var layer = new RasterLayer { Offset = offset };
        fixed (uint* address = pixels)
        {
            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var pixmap = new SKPixmap(info, (IntPtr)address, width * 4);
            layer.Surface.CopyFrom(pixmap, SKPointI.Empty);
        }
        return layer;
    }

    /// <summary>照定義畫：每一格都拿原圖直接縮下來。</summary>
    private static uint[] FromFullSize(Document doc, RasterLayer layer, int width, int height) => Pixels(width, height, canvas =>
    {
        LayerThumbnailRenderer.Draw(canvas, doc, new RasterLayer(), width, height); // 棋盤格與框線
        var dest = LayerThumbnailRenderer.FitRect(doc, width, height);
        canvas.ClipRect(dest);
        canvas.Translate(dest.Left, dest.Top);
        canvas.Scale(dest.Width / doc.Width);
        using var paint = new SKPaint { FilterQuality = SKFilterQuality.Medium };
        foreach (var (idx, tile) in layer.Surface.Tiles)
        {
            using var pixmap = tile.AsPixmap();
            using var image = SKImage.FromPixels(pixmap);
            canvas.DrawImage(image, idx.X * Tile.Size + layer.Offset.X, idx.Y * Tile.Size + layer.Offset.Y, paint);
        }
    });

    [Theory]
    [InlineData(2048, 1152, 48, 38)]   // 縮到 1/43：讀 1/8 的縮小版
    [InlineData(2048, 1152, 176, 132)] // 1/12：1/8
    [InlineData(1000, 700, 176, 132)]  // 1/6：1/4
    [InlineData(600, 400, 176, 132)]   // 1/3：1/2
    [InlineData(40, 30, 48, 38)]       // 放大：原圖
    public void 讀縮小版畫的縮圖_跟原圖直接縮下來看不出差別(int docWidth, int docHeight, int width, int height)
    {
        using var doc = new Document(docWidth, docHeight);
        var layer = Gradient(docWidth * 3 / 4, docHeight * 3 / 4, new SKPointI(docWidth / 10, docHeight / 8));
        doc.Root.Add(layer);
        var expected = FromFullSize(doc, layer, width, height);
        var actual = Draw(doc, layer, width, height);
        var empty = Draw(doc, new RasterLayer(), width, height);

        var dest = LayerThumbnailRenderer.FitRect(doc, width, height);
        var scale = dest.Width / docWidth;
        var content = SKRect.Create(dest.Left + layer.Offset.X * scale, dest.Top + layer.Offset.Y * scale,
            docWidth * 3 / 4 * scale, docHeight * 3 / 4 * scale);
        var frame = SKRect.Inflate(dest, -2, -2);
        var inside = SKRect.Inflate(content, -2, -2); // 邊緣那一圈怎麼暈開，本來就跟從哪一階取樣有關
        var outside = SKRect.Inflate(content, 2, 2);
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            if (!frame.Contains(x + 0.5f, y + 0.5f)) continue;
            uint a = actual[y * width + x], e = expected[y * width + x];
            if (!outside.Contains(x + 0.5f, y + 0.5f)) Assert.Equal(e, a);
            if (!inside.Contains(x + 0.5f, y + 0.5f)) continue;
            for (var shift = 0; shift < 32; shift += 8)
            {
                var difference = Math.Abs((int)(a >> shift & 255) - (int)(e >> shift & 255));
                Assert.True(difference <= 12, $"({x},{y}) 差了 {difference}：{a:X8}／{e:X8}");
            }
        }

        // 位置與大小：內容蓋住的面積與重心都要對得上（差一個縮圖像素，重心就差 1）
        var (area, centerX, centerY) = Coverage(actual);
        var (expectedArea, expectedX, expectedY) = Coverage(expected);
        Assert.InRange(area / expectedArea, 0.95, 1.05);
        Assert.InRange(centerX - expectedX, -0.5, 0.5);
        Assert.InRange(centerY - expectedY, -0.5, 0.5);

        (double Area, double X, double Y) Coverage(uint[] pixels)
        {
            double sum = 0, sumX = 0, sumY = 0;
            for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                if (!frame.Contains(x + 0.5f, y + 0.5f)) continue;
                double back = empty[y * width + x] & 255, covered = (back - (pixels[y * width + x] & 255)) / (back - 128);
                sum += covered;
                sumX += covered * x;
                sumY += covered * y;
            }
            return (sum, sumX / sum, sumY / sum);
        }
    }

    /// <summary>漏掉一種變動，縮圖就停在舊的樣子；沒變卻重畫，每次面板更新都白畫一整排。</summary>
    [Fact]
    public void 內容沒變就不必重畫_看得出來的變動一種都不漏()
    {
        using var doc = new Document(600, 400);
        var group = new GroupLayer();
        var bottom = Gradient(300, 200);
        var top = Gradient(200, 300);
        var text = new RasterLayer();
        doc.Root.Add(group);
        group.Add(bottom);
        group.Add(top);
        group.Add(text);
        var last = LayerThumbnailScene.Capture(doc, group)!;
        last.Dispose(); // 放掉 tile 之後，清單照樣能拿來比

        void Same(string what)
        {
            using var again = LayerThumbnailScene.Capture(doc, group, last);
            if (again != null) Assert.Fail($"{what}：畫出來一樣，不該重畫");
        }

        void Changed(string what, Action change)
        {
            change();
            using var now = LayerThumbnailScene.Capture(doc, group, last);
            if (now == null) Assert.Fail($"{what}：縮圖沒跟上");
            last = now;
            Same(what);
        }

        Same("什麼都沒動");
        Changed("改像素", () => bottom.Surface.Fill(new SKRectI(0, 0, 10, 10), SKColors.White));
        Changed("清掉一格", () => bottom.Surface.RemoveTile(new TileIndex(0, 0)));
        Changed("移動圖層", () => bottom.Offset = new SKPointI(5, 0));
        Changed("隱藏子層", () => top.IsVisible = false);
        Changed("顯示子層", () => top.IsVisible = true);
        Changed("不透明度歸零", () => top.Opacity = 0f);
        Changed("不透明度回來", () => top.Opacity = 0.5f);
        top.Opacity = 0.8f;
        Same("半透明的程度（縮圖不套不透明度）");
        Changed("換順序", () =>
        {
            group.Remove(top);
            group.Insert(0, top);
        });
        var word = new TextElement { Text = "字", Position = new SKPoint(20, 20), FontSize = 60, Color = SKColors.Black };
        Changed("加文字", () => text.AddElement(word));
        Changed("改文字", () => text.ReplaceElement(word with { Color = SKColors.Red }));
        Changed("加圖層", () => group.Add(Gradient(50, 50)));
        lock (doc.SyncRoot) bottom.SetEffects([LayerEffect.Create(new GaussianBlurEffect { Radius = 3 })]);
        Same("效果還沒算好（畫面上也還是原本的樣子）");
        Changed("效果算好了", () => LayerEffectRenderer.RenderLayerNow(doc, bottom));
        Changed("改畫布大小", () => doc.SetSize(500, 400));
    }

    [Fact]
    public void 抄下來之後圖層再怎麼改_畫出來仍是那一刻()
    {
        using var doc = new Document(600, 400);
        var layer = Gradient(600, 400);
        doc.Root.Add(layer);
        var expected = Draw(doc, layer, 48, 38);
        using var scene = LayerThumbnailScene.Capture(doc, layer)!;

        layer.Surface.Fill(new SKRectI(0, 0, 600, 200), SKColors.Black);
        layer.Surface.RemoveTile(new TileIndex(1, 1));
        layer.Offset = new SKPointI(80, 80);

        Assert.True(expected.AsSpan().SequenceEqual(Draw(scene, 48, 38)));
        Assert.False(expected.AsSpan().SequenceEqual(Draw(doc, layer, 48, 38)), "前提：圖層真的變了");
    }

    [Fact]
    public async Task 畫的時候不必等文件鎖()
    {
        using var doc = new Document(600, 400);
        doc.Root.Add(Gradient(600, 400));
        var text = new RasterLayer();
        text.AddElement(new TextElement { Text = "字", Position = new SKPoint(20, 20), FontSize = 60, Color = SKColors.Black });
        doc.Root.Add(text);
        using var scene = LayerThumbnailScene.Capture(doc, doc.Root)!;

        using var held = new ManualResetEventSlim();
        using var drawn = new ManualResetEventSlim();
        var holder = Task.Run(() =>
        {
            lock (doc.SyncRoot)
            {
                held.Set();
                return drawn.Wait(TimeSpan.FromSeconds(10)); // 畫的人要是在等這把鎖，這裡等到逾時
            }
        });
        held.Wait();
        Draw(scene, 48, 38);
        drawn.Set();

        Assert.True(await holder, "畫縮圖的時候在等文件鎖：編輯與畫面會被它擋住");
    }
}
