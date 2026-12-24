using MinePainter.Core.Effects;
using MinePainter.Core.History;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Selections;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>魔術棒與油漆桶的擴散：位元版選到的，要跟一個像素一個像素走的直白版一模一樣。</summary>
public class FloodFillReferenceTests
{
    // 不是 64 也不是 256 的倍數：最右邊那個 word 只有一部分在畫布內
    private const int Width = 430, Height = 300;

    /// <summary>照定義走：4 連通、各通道最大差不超過容差、只在畫布內。回傳逐像素有沒有選到。</summary>
    private static unsafe bool[] Reference(TileSurface surface, SKPointI offset, SKPointI seed, byte tolerance)
    {
        var pixels = new uint[Width * Height];
        for (var y = 0; y < Height; y++)
        for (var x = 0; x < Width; x++)
        {
            int lx = x - offset.X, ly = y - offset.Y;
            var tile = surface.GetTileForRead(TileIndex.FromPixel(lx, ly));
            if (tile != null) pixels[y * Width + x] = ((uint*)tile.Pixels)[(ly & 255) * Tile.Size + (lx & 255)];
        }

        var target = pixels[seed.Y * Width + seed.X];
        bool Near(uint c)
        {
            for (var shift = 0; shift < 32; shift += 8)
                if (Math.Abs((int)(c >> shift & 255) - (int)(target >> shift & 255)) > tolerance) return false;
            return true;
        }

        var selected = new bool[pixels.Length];
        var pending = new Queue<SKPointI>();
        void Visit(int x, int y)
        {
            if (x < 0 || y < 0 || x >= Width || y >= Height) return;
            if (selected[y * Width + x] || !Near(pixels[y * Width + x])) return;
            selected[y * Width + x] = true;
            pending.Enqueue(new SKPointI(x, y));
        }

        Visit(seed.X, seed.Y);
        while (pending.TryDequeue(out var p))
        {
            Visit(p.X - 1, p.Y);
            Visit(p.X + 1, p.Y);
            Visit(p.X, p.Y - 1);
            Visit(p.X, p.Y + 1);
        }
        return selected;
    }

    private static void AssertSame(bool[] expected, SelectionMask actual, string what)
    {
        for (var y = 0; y < Height; y++)
        for (var x = 0; x < Width; x++)
        {
            if (actual.CoverageAt(x, y) != (expected[y * Width + x] ? 255 : 0))
                Assert.Fail($"{what}：({x},{y}) 應該{(expected[y * Width + x] ? "" : "不")}選到，得到 {actual.CoverageAt(x, y)}");
        }
        AssertNothingOutside(actual, new SKRectI(0, 0, Width, Height));
    }

    private static void AssertNothingOutside(SelectionMask mask, SKRectI canvas)
    {
        foreach (var (idx, tile) in mask.Mask.Tiles)
        {
            var cell = idx.ToPixelRect();
            for (var i = 0; i < tile.Alpha.Length; i++)
                Assert.True(tile.Alpha[i] == 0 || canvas.Contains(cell.Left + i % 256, cell.Top + i / 256), "選到畫布外面去了");
        }
    }

    /// <summary>
    /// 上半：六成多的像素同色，連成一大片又彎又碎、滿是洞的迷宮（4 連通剛過臨界點）。
    /// 下半：幾乎全同色、零星雜點，橫條一路跨過好幾個 word 與兩格。雜點跟底色的差各種大小都有。
    /// </summary>
    private static unsafe void Paint(RasterLayer layer, int seed)
    {
        var random = new Random(seed);
        for (var y = 0; y < Height; y++)
        for (var x = 0; x < Width; x++)
        {
            var color = 0xFF406080u;
            if (random.NextDouble() > (y < Height / 2 ? 0.63 : 0.995))
                color = 0xFF006000u | (0x40u + (uint)random.Next(90)) << 16 | (uint)random.Next(256);
            var tile = layer.Surface.GetTileForWrite(TileIndex.FromPixel(x, y));
            ((uint*)tile.Pixels)[(y & 255) * Tile.Size + (x & 255)] = color;
        }
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(40, 0, 0)]
    [InlineData(255, 0, 0)]
    [InlineData(0, -37, 21)]    // 圖層格線跟畫布格線錯開：一列像素要從兩格拼起來
    [InlineData(40, -37, 21)]
    [InlineData(40, 300, -260)] // 畫布左邊與下面沒有圖層內容（透明，沒有格）
    [InlineData(255, 300, -260)]
    public void 跟逐像素走的結果一樣(byte tolerance, int offsetX, int offsetY)
    {
        using var doc = ImageCodec.CreateBlankDocument(Width, Height, SKColors.Transparent);
        var layer = (RasterLayer)doc.ActiveLayer!;
        Paint(layer, tolerance + 1);
        layer.Offset = new SKPointI(offsetX, offsetY);

        // 迷宮裡、長橫條裡、四個角、沒有內容的地方
        foreach (var seed in new SKPointI[]
                 {
                     new(215, 70), new(216, 71), new(240, 110), new(260, 230), new(330, 20), new(60, 170),
                     new(0, 0), new(Width - 1, 0), new(0, Height - 1), new(Width - 1, Height - 1),
                 })
        {
            AssertSame(Reference(layer.Surface, layer.Offset, seed, tolerance),
                FloodFiller.Fill(layer, seed, tolerance, doc.Bounds), $"種子 {seed}");
        }
    }

    /// <summary>整片同色：每一格都要滿到畫布邊，一個像素都不能多。</summary>
    [Theory]
    [InlineData(1, 1)]
    [InlineData(64, 3)]
    [InlineData(65, 300)]
    [InlineData(256, 256)]
    [InlineData(1000, 257)]
    public void 純色整片_剛好鋪滿畫布(int width, int height)
    {
        using var doc = ImageCodec.CreateBlankDocument(width, height, SKColors.CornflowerBlue);
        var mask = FloodFiller.Fill((RasterLayer)doc.ActiveLayer!, new SKPointI(width / 2, height / 2), 0, doc.Bounds);
        Assert.Equal(doc.Bounds, mask.Bounds);
        Assert.True(mask.Mask.IsSolid(doc.Bounds));
        AssertNothingOutside(mask, doc.Bounds);
    }

    [Fact]
    public void 種子在畫布外_什麼都不選()
    {
        using var doc = ImageCodec.CreateBlankDocument(100, 100, SKColors.White);
        Assert.True(FloodFiller.Fill((RasterLayer)doc.ActiveLayer!, new SKPointI(100, 50), 0, doc.Bounds).IsEmpty);
    }

    /// <summary>魔術棒讀的是效果算完的樣子（rendered），油漆桶讀基底。</summary>
    [Fact]
    public void 套了變形效果_照畫面上的樣子擴散()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(Width, Height, SKColors.Transparent));
        var layer = (RasterLayer)session.Document.ActiveLayer!;
        lock (session.Document.SyncRoot) layer.Surface.Fill(new SKRectI(100, 50, 250, 250), SKColors.Red);
        layer.InvalidateAll();
        LayerEffectCommands.Add(session.Document, session.History, layer,
            LayerEffect.Create(new SkewEffect { Horizontal = 30f, Pivot = 2 }));
        LayerEffectRenderer.RenderLayerNow(session.Document, layer);

        var seed = new SKPointI(200, 150);
        var shown = Reference(layer.DisplaySurface, layer.Offset, seed, 40);
        var stored = Reference(layer.Surface, layer.Offset, seed, 40);
        Assert.NotEqual(shown, stored); // 測試前提：效果真的把形狀改掉了
        AssertSame(shown, FloodFiller.Fill(layer, seed, 40, session.Document.Bounds, rendered: true), "畫面上的樣子");
        AssertSame(stored, FloodFiller.Fill(layer, seed, 40, session.Document.Bounds), "基底像素");
    }
}
