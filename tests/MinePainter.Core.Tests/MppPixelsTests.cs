using System.IO.Compression;
using MinePainter.Core.Adjustments;
using MinePainter.Core.Documents;
using MinePainter.Core.Effects;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>
/// 專案檔裡的圖：存了再開一個位元都不能差、稀疏的圖層仍然稀疏、舊版寫的檔照樣打得開；
/// 自動備份在使用者作畫時跑，不能佔著文件鎖，途中被換掉的原始來源也不能讓它讀到已釋放的記憶體。
/// </summary>
public class MppPixelsTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"mp-pixels-{Guid.NewGuid():N}.mpp");
    private readonly Random _random = new(11);

    public void Dispose() => File.Delete(_path);

    private sealed class OnReport(Action<double> action) : IProgress<double>
    {
        public void Report(double value) => action(value);
    }

    /// <summary>這一刻別條執行緒（介面）拿不拿得到文件鎖。</summary>
    private static bool CanLock(Document doc)
    {
        var taken = false;
        var other = new Thread(() =>
        {
            taken = Monitor.TryEnter(doc.SyncRoot);
            if (taken) Monitor.Exit(doc.SyncRoot);
        });
        other.Start();
        other.Join();
        return taken;
    }

    /// <summary>一格塞滿合法的 premul 亂數（含全透明與半透明）。</summary>
    private unsafe void Scribble(TileSurface surface, TileIndex idx)
    {
        var pixels = (uint*)surface.GetTileForWrite(idx).Pixels;
        for (var i = 0; i < Tile.Size * Tile.Size; i++)
        {
            var alpha = _random.Next(256);
            pixels[i] = (uint)alpha << 24 | (uint)_random.Next(alpha + 1) << 16 |
                        (uint)_random.Next(alpha + 1) << 8 | (uint)_random.Next(alpha + 1);
        }
    }

    private static void AssertSamePixels(RasterLayer expected, LayerNode actual)
    {
        var surface = Assert.IsType<RasterLayer>(actual).Surface;
        Assert.Equal(expected.Surface.Tiles.Keys.OrderBy(i => (i.Y, i.X)), surface.Tiles.Keys.OrderBy(i => (i.Y, i.X)));
        foreach (var (idx, tile) in expected.Surface.Tiles)
            Assert.True(tile.PixelSpan.SequenceEqual(surface.GetTileForRead(idx)!.PixelSpan), $"{expected.Name} 的 {idx} 不一樣");
    }

    /// <summary>把檔案裡的圖換成 Skia 編的：改用平行寫出器之前存的專案檔就長這樣。</summary>
    private void RewriteWithSkia()
    {
        using var zip = ZipFile.Open(_path, ZipArchiveMode.Update);
        foreach (var entry in zip.Entries.Where(e => e.Name.EndsWith(".png")).ToList())
        {
            using var copy = new MemoryStream();
            using (var stream = entry.Open()) stream.CopyTo(copy);
            using var bitmap = SKBitmap.Decode(copy.ToArray());
            using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            var name = entry.FullName;
            entry.Delete();
            using var target = zip.CreateEntry(name).Open();
            data.SaveTo(target);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 存了再開_像素逐位元相同_稀疏的還是稀疏(bool writtenBySkia)
    {
        using var doc = new Document(3000, 2000);
        var sparse = new RasterLayer { Name = "兩個角落", Offset = new SKPointI(13, -7) };
        Scribble(sparse.Surface, new TileIndex(-2, -1)); // 畫布外、負座標
        Scribble(sparse.Surface, new TileIndex(9, 6));
        var solid = new RasterLayer { Name = "底色" };
        solid.Surface.Fill(doc.Bounds, new SKColor(10, 200, 30, 128));
        doc.Root.Add(solid);
        doc.Root.Add(sparse);

        MppFormat.Save(doc, _path);
        if (writtenBySkia) RewriteWithSkia();
        using var loaded = MppFormat.Load(_path);

        AssertSamePixels(solid, loaded.Root.Children[0]);
        AssertSamePixels(sparse, loaded.Root.Children[1]);
        Assert.Equal(2, ((RasterLayer)loaded.Root.Children[1]).Surface.TileCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 存了再開_圖層遮罩與效果遮罩每一點都相同(bool writtenBySkia)
    {
        using var doc = new Document(900, 700);
        var layer = new RasterLayer { Name = "有遮罩" };
        layer.Surface.Fill(doc.Bounds, SKColors.CornflowerBlue);
        var maskBounds = new SKRectI(-30, 40, 700, 600);
        var alpha = new byte[maskBounds.Width * maskBounds.Height];
        _random.NextBytes(alpha);
        layer.Mask = new LayerMask(maskBounds, alpha, 77);

        var effectMask = new MaskSurface();
        var effectBounds = new SKRectI(100, 90, 820, 650); // 中間那幾格整格是 0
        _random.NextBytes(effectMask.GetForWrite(new TileIndex(0, 1)).Alpha.AsSpan(0, 100 * MaskTile.Size));
        _random.NextBytes(effectMask.GetForWrite(new TileIndex(3, 2)).Alpha.AsSpan(0, 100 * MaskTile.Size));
        effectMask.ExtendBounds(effectBounds);
        layer.SetEffects([LayerEffect.Create(new AdjustmentEffect(new InvertAdjustment()), effectMask)]);
        doc.Root.Add(layer);

        MppFormat.Save(doc, _path);
        if (writtenBySkia) RewriteWithSkia();
        using var loaded = MppFormat.Load(_path);

        var back = Assert.IsType<RasterLayer>(loaded.Root.Children[0]);
        Assert.Equal(maskBounds, back.Mask!.Bounds);
        Assert.Equal(77, back.Mask.DefaultValue);
        Assert.True(back.Mask.Alpha.AsSpan().SequenceEqual(alpha), "圖層遮罩變了");

        var mask = back.Effects[0].Mask!;
        Assert.Equal(effectBounds, mask.Bounds);
        Assert.Equal(2, mask.TileCount);
        for (var y = effectBounds.Top; y < effectBounds.Bottom; y++)
        for (var x = effectBounds.Left; x < effectBounds.Right; x++)
        {
            if (At(mask, x, y) != At(effectMask, x, y))
                Assert.Fail($"效果遮罩 ({x},{y}) 應為 {At(effectMask, x, y)}，讀到 {At(mask, x, y)}");
        }
    }

    private static byte At(MaskSurface mask, int x, int y) =>
        mask.GetForRead(TileIndex.FromPixel(x, y))?.Alpha[(y & 255) * MaskTile.Size + (x & 255)] ?? 0;

    [Fact]
    public void 自動備份_編碼時不佔文件鎖也不寫縮圖_內容照樣完整()
    {
        using var doc = new Document(900, 700);
        var layer = new RasterLayer { Name = "圖" };
        Scribble(layer.Surface, new TileIndex(1, 1));
        doc.Root.Add(layer);

        var blocked = 0;
        MppFormat.Save(doc, _path, new OnReport(_ => blocked += CanLock(doc) ? 0 : 1), background: true);
        Assert.Equal(0, blocked);
        using (var zip = ZipFile.OpenRead(_path)) Assert.Null(zip.GetEntry("thumbnail.png"));
        using (var backup = MppFormat.Load(_path)) AssertSamePixels(layer, backup.Root.Children[0]);

        MppFormat.Save(doc, _path);
        using (var zip = ZipFile.OpenRead(_path)) Assert.NotNull(zip.GetEntry("thumbnail.png")); // 使用者自己存的要有
    }

    /// <summary>使用者按下存檔就會接著畫，寫檔在那之後才做。</summary>
    [Fact]
    public void 拍好之後文件改了又關掉_寫出來的還是拍的那一刻()
    {
        using var original = new RasterLayer { Name = "圖" };
        Scribble(original.Surface, new TileIndex(1, 1));
        var doc = new Document(900, 700);
        var layer = new RasterLayer();
        foreach (var (idx, tile) in original.Surface.Tiles) layer.Surface.RestoreTile(idx, tile);
        doc.Root.Add(layer);

        using (var capture = new MppFormat.Capture(doc))
        {
            lock (doc.SyncRoot) layer.Surface.Fill(doc.Bounds, SKColors.Red);
            doc.Dispose();
            capture.WriteTo(_path);
        }

        using var saved = MppFormat.Load(_path);
        AssertSamePixels(original, saved.Root.Children[0]);
    }

    private static LayerPixelSource Source(int size, SKColor color, int revision)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Premul));
        bitmap.Erase(color);
        return new LayerPixelSource(SKImage.FromBitmap(bitmap), new SKRectI(0, 0, size, size),
            SKMatrix.CreateScale(0.25f, 0.25f), SKPointI.Empty, SKRect.Create(0, 0, size / 4f, size / 4f), 0f,
            new SKSize(size, size), revision);
    }

    private static bool Freed(LayerPixelSource source) => source.Pixels.Handle == IntPtr.Zero;

    private static bool FreedSoon(LayerPixelSource source) => PixelProbe.FreedSoon(source.Pixels);

    [Fact]
    public void 存檔途中原始來源被丟掉_檔案照樣完整_存完才釋放()
    {
        using var doc = new Document(200, 200);
        var layers = new[] { SKColors.Red, SKColors.Lime }.Select(color =>
        {
            var layer = new RasterLayer();
            layer.Surface.Fill(new SKRectI(0, 0, 128, 128), color);
            layer.SetPixelSource(Source(512, color, layer.Surface.Revision));
            doc.Root.Add(layer);
            return layer;
        }).ToArray();
        var dropped = layers[1].ValidPixelSource!;

        // 還沒開始編碼，使用者就把第二層又變形了一次：舊的原始來源當場被 Dispose
        MppFormat.Save(doc, _path, new OnReport(_ =>
        {
            lock (doc.SyncRoot) layers[1].SetPixelSource(null);
            dropped.Dispose();
            Assert.False(Freed(dropped), "存檔還要讀它，不能這時候釋放");
        }));

        Assert.True(FreedSoon(dropped), "存完檔，被丟掉的原始來源一直沒有釋放（一張就是一百多 MB）");
        using var loaded = MppFormat.Load(_path);
        var back = Assert.IsType<RasterLayer>(loaded.Root.Children[1]).ValidPixelSource;
        Assert.NotNull(back);
        using var pixels = SKBitmap.FromImage(back.Pixels);
        Assert.Equal((512, 512), (pixels.Width, pixels.Height));
        Assert.Equal(SKColors.Lime, pixels.GetPixel(300, 40));
    }

    [Fact]
    public void 原始像素有兩個人佔著_都放手才釋放()
    {
        var source = Source(16, SKColors.Red, 0);
        var first = LayerPixelSource.HoldPixels();
        var second = LayerPixelSource.HoldPixels();
        source.Dispose();
        first.Dispose();
        first.Dispose(); // 同一個人重複放手只算一次
        Assert.False(Freed(source));
        second.Dispose();
        Assert.True(FreedSoon(source));
    }
}
