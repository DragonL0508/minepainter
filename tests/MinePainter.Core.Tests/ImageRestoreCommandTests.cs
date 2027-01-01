using MinePainter.Core.AI;
using MinePainter.Core.Documents;
using MinePainter.Core.History;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Selections;
using MinePainter.Core.Tools;
using MinePainter.Core.Vectors;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>AI 修復畫質：模型換成假的，測的是切塊接縫、透明度、選取、原始像素與 undo。</summary>
public class ImageRestoreCommandTests
{
    /// <summary>假模型：每個像素照原樣放大四倍，再乘上 <paramref name="gain"/>。</summary>
    private static Func<float[], CancellationToken, float[]> Fake(float gain = 1f) => (tile, _) =>
    {
        const int side = RestoreModel.Side, scale = RestoreModel.Scale, wide = side * scale;
        Assert.Equal(side * side * 3, tile.Length);
        var big = new float[wide * wide * 3];
        for (var c = 0; c < 3; c++)
        for (var y = 0; y < wide; y++)
        for (var x = 0; x < wide; x++)
            big[(c * wide + y) * wide + x] = tile[(c * side + y / scale) * side + x / scale] * gain;
        return big;
    };

    private static (EditorSession Session, RasterLayer Layer) Scene(int width, int height, Func<int, int, uint> pixel)
    {
        var session = new EditorSession(ImageCodec.CreateBlankDocument(width, height, SKColors.Transparent));
        var layer = (RasterLayer)session.Document.ActiveLayer!;
        var pixels = new uint[width * height];
        for (var i = 0; i < pixels.Length; i++) pixels[i] = pixel(i % width, i / width);
        lock (session.Document.SyncRoot)
            BackgroundRemovalCommand.WriteRegion(layer.Surface, new SKRectI(0, 0, width, height), pixels);
        return (session, layer);
    }

    private static uint Gradient(int x, int y) => 0xFF000000u | (uint)(x % 256) << 16 | (uint)(y % 256) << 8 | 90;

    private static uint[] Read(EditorSession session, RasterLayer layer)
    {
        lock (session.Document.SyncRoot) return BackgroundRemovalCommand.ReadRegion(layer.Surface, session.Document.Bounds);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(2)]
    [InlineData(1)]
    public void 切塊接回來_每個像素都在原位_沒有接縫(int scale)
    {
        const int w = 500, h = 300; // 超過一塊，而且不是整數塊
        var pixels = new uint[w * h];
        for (var i = 0; i < pixels.Length; i++) pixels[i] = Gradient(i % w, i / w);
        var region = new SKRectI(30, 20, 480, 290);

        var result = TiledRestore.Run(pixels, w, h, region, scale, Fake(), null, default);

        for (var i = 0; i < result.Length; i++)
        {
            int x = i % (region.Width * scale) / scale + region.Left, y = i / (region.Width * scale) / scale + region.Top;
            Assert.Equal(pixels[y * w + x], result[i]);
        }
    }

    [Fact]
    public void 整層_大小位置不變_多出來的細節留著_一步復原()
    {
        var (session, layer) = Scene(300, 200, (_, _) => 0xFF404040);
        using (session)
        {
            var before = Read(session, layer);
            Assert.True(ImageRestoreCommand.Run(session, layer, Fake(2f)));

            var after = Read(session, layer);
            Assert.Equal(0xFF808080u, after[100 * 300 + 150]);
            lock (session.Document.SyncRoot) Assert.Equal(session.Document.Bounds, layer.Surface.ExactContentBounds());
            Assert.Equal(new SKSizeI(1200, 800), layer.ValidPixelSource!.Bounds.Size);
            Assert.Equal(new SKSize(300, 200), layer.ValidPixelSource.OriginalSize);

            session.Undo();
            Assert.Equal(before, Read(session, layer));
            Assert.Null(layer.ValidPixelSource);
            Assert.False(session.History.CanUndo);
            session.Redo();
            Assert.Equal(after, Read(session, layer));
            Assert.NotNull(layer.ValidPixelSource);
        }
    }

    [Fact]
    public void 有選取_只修選到的_外面一個像素都不動()
    {
        var (session, layer) = Scene(300, 200, (_, _) => 0xFF404040);
        using (session)
        {
            using var path = new SKPath();
            path.AddRect(SKRect.Create(50, 40, 100, 60));
            var selection = SelectionMask.FromPath(path, session.Document.Bounds);

            Assert.True(ImageRestoreCommand.Run(session, layer, Fake(2f), selection));

            var after = Read(session, layer);
            for (var i = 0; i < after.Length; i++)
                Assert.Equal(new SKRectI(50, 40, 150, 100).Contains(i % 300, i / 300) ? 0xFF808080u : 0xFF404040u, after[i]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 小圖拉大的圖層_修的是原本那張小圖_位置不變(bool select)
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(400, 400, SKColors.Transparent));
        var layer = (RasterLayer)session.Document.ActiveLayer!;
        using var small = new SKBitmap(new SKImageInfo(80, 80, SKColorType.Bgra8888, SKAlphaType.Premul));
        small.Erase(new SKColor(0xFF404040));
        // 80×80 放大四倍，擺在 (40,40)
        var source = new LayerPixelSource(SKImage.FromBitmap(small), SKRectI.Create(40, 40, 80, 80),
            SKMatrix.CreateScale(4, 4, 40, 40), default, SKRect.Create(40, 40, 320, 320), 0, new SKSize(80, 80), 0);
        lock (session.Document.SyncRoot)
        {
            source.RenderInto(layer);
            source.Revision = layer.Surface.Revision;
            layer.SetPixelSource(source);
        }
        SelectionMask? selection = null;
        if (select)
        {
            using var path = new SKPath();
            path.AddRect(SKRect.Create(100, 100, 120, 120));
            selection = SelectionMask.FromPath(path, session.Document.Bounds);
        }
        var before = Read(session, layer);
        var tiles = 0;
        Assert.True(ImageRestoreCommand.Run(session, layer, (tile, ct) => { tiles++; return Fake(2f)(tile, ct); }, selection));

        Assert.Equal(1, tiles); // 修的是 80×80，不是畫面上的 320×320
        Assert.Equal(new SKSizeI(320, 320), layer.ValidPixelSource!.Bounds.Size);
        var after = Read(session, layer);
        Assert.Equal(0xFF808080u, after[160 * 400 + 160]);
        Assert.Equal(select ? 0xFF404040u : 0xFF808080u, after[300 * 400 + 300]);
        Assert.Equal(0u, after[20 * 400 + 20]);
        Assert.Equal(0u, after[380 * 400 + 380]);

        session.Undo();
        Assert.Equal(before, Read(session, layer));
        Assert.Same(source, layer.ValidPixelSource);
    }

    [Fact]
    public void 去過背的圖_透明還是透明_實心還是實心_模型看不到黑邊()
    {
        static bool Inside(int x, int y) => (x - 150) * (x - 150) + (y - 100) * (y - 100) < 70 * 70;
        var (session, layer) = Scene(300, 200, (x, y) => Inside(x, y) ? 0xFFE0E0E0u : 0u);
        using (session)
        {
            var darkest = new List<float>();
            Assert.True(ImageRestoreCommand.Run(session, layer, (tile, ct) =>
            {
                darkest.Add(tile.Min());
                return Fake()(tile, ct);
            }));
            Assert.Contains(darkest, d => d > 0.8f); // 顏色那次：透明處補成附近的顏色（另一次是透明度本身）

            var after = Read(session, layer);
            Assert.Equal(0u, after[5 * 300 + 5]);
            Assert.Equal(0xFFE0E0E0u, after[100 * 300 + 150]);
        }
    }

    [Fact]
    public void 失敗時圖層原封不動_文字圖層沒有東西可修()
    {
        var (session, layer) = Scene(300, 200, Gradient);
        using (session)
        {
            var before = Read(session, layer);
            Assert.Throws<InvalidOperationException>(() =>
                ImageRestoreCommand.Run(session, layer, (_, _) => throw new InvalidOperationException("壞了")));
            Assert.Equal(before, Read(session, layer));
            Assert.False(session.History.CanUndo);

            var text = VectorCommands.CreateTextLayerSilently(session.Document);
            lock (session.Document.SyncRoot) text.AddElement(new TextElement { Text = "字", FontSize = 40 });
            Assert.False(ImageRestoreCommand.Run(session, text, Fake()));
        }
    }
}
