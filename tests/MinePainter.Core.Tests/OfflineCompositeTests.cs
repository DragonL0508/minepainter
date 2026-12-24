using MinePainter.Core.Adjustments;
using MinePainter.Core.Compositing;
using MinePainter.Core.Documents;
using MinePainter.Core.Effects;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>
/// 整張合成（匯出、縮圖、平面化）分給多條執行緒算：結果要跟一格一格照順序合成逐位元相同，
/// 途中要讓別人拿得到文件鎖，算壞了要說。
/// </summary>
public class OfflineCompositeTests
{
    /// <summary>每一種會走不同路徑的圖層都有：混合模式、自訂混合、遮罩、群組、調整。尺寸不是格子的整數倍。</summary>
    private static Document Everything()
    {
        var doc = new Document(2700, 1100); // 11×5 格，會分成兩批
        var random = new Random(3);

        RasterLayer Noise(string name)
        {
            var layer = new RasterLayer { Name = name };
            foreach (var idx in TileIndex.CoveringRect(doc.Bounds))
                random.NextBytes(layer.Surface.GetTileForWrite(idx).PixelSpan);
            foreach (var tile in layer.Surface.Tiles.Values) MakePremul(tile);
            return layer;
        }

        var background = new RasterLayer { Name = "底" };
        background.Surface.Fill(doc.Bounds, new SKColor(40, 90, 200));
        var moved = Noise("位移過的");
        moved.Offset = new SKPointI(37, -19);
        moved.BlendMode = BlendMode.Multiply;
        moved.Opacity = 0.7f;
        var custom = Noise("Skia 沒有的混合");
        custom.BlendMode = BlendMode.VividLight;
        var masked = Noise("有遮罩");
        masked.Mask = new LayerMask(new SKRectI(300, 200, 1500, 900), [.. Enumerable.Repeat((byte)90, 1200 * 700)], 255);
        var grouped = Noise("組裡");
        grouped.BlendMode = BlendMode.Screen;
        var group = new GroupLayer { Name = "群組", Opacity = 0.5f };

        doc.Root.Add(background);
        doc.Root.Add(moved);
        doc.Root.Add(custom);
        doc.Root.Add(masked);
        doc.Root.Add(group);
        group.Add(grouped);
        doc.Root.Add(new AdjustmentLayer(new BrightnessContrastAdjustment(0.2f, 0.1f)) { Opacity = 0.6f });
        return doc;
    }

    private static unsafe void MakePremul(Tile tile)
    {
        var pixels = (byte*)tile.Pixels;
        for (var i = 0; i < Tile.BytesPerTile; i += 4)
            for (var c = 0; c < 3; c++) pixels[i + c] = (byte)(pixels[i + c] * pixels[i + 3] / 255);
    }

    [Fact]
    public unsafe void 平行合成整張_與一格一格照順序合成逐位元相同()
    {
        using var doc = Everything();
        using var image = Compositor.RenderComposite(doc);
        var actual = new uint[2700 * 1100];
        fixed (uint* p = actual)
            Assert.True(image.ReadPixels(new SKImageInfo(2700, 1100, SKColorType.Bgra8888, SKAlphaType.Premul), (IntPtr)p, 2700 * 4, 0, 0));

        using var again = Everything(); // 另一份：群組的格子快取不能跟上面那次共用
        uint[] expected;
        lock (again.SyncRoot) expected = Compositor.StaticGroupSourceLocked(again.Root, again.Bounds);

        var at = expected.AsSpan().CommonPrefixLength(actual);
        Assert.True(at == expected.Length, $"({at % 2700}, {at / 2700}) 合成出來的不一樣");
    }

    /// <summary>每合成一格呼叫一次，用來看現在做到第幾格。</summary>
    private sealed record PerCell(Action Cell) : IAdjustment
    {
        public string DisplayName => "數格子";
        public string TypeId => "perCell";
        public IReadOnlyList<ParamDef> Parameters => [];
        public bool RequiresPixelPath => true;
        public SKColorFilter CreateColorFilter() => throw new NotSupportedException();
        public void ApplyPixels(uint[] pixels, int count) => Cell();
        public Dictionary<string, float> SaveParams() => new();
    }

    [Fact]
    public void 整張合成做一批放一次手_別人不必等到全部做完()
    {
        using var doc = new Document(2048, 8192); // 256 格，分成八批
        var layer = new RasterLayer();
        layer.Surface.Fill(doc.Bounds, SKColors.Red);
        doc.Root.Add(layer);

        int done = 0, doneWhenLocked = 0;
        var other = new Thread(() =>
        {
            lock (doc.SyncRoot) doneWhenLocked = Volatile.Read(ref done);
        })
        {
            Priority = ThreadPriority.Highest, // 鎖一放開就輪到它，不必跟同時在跑的別的測試搶核心
        };
        doc.Root.Add(new AdjustmentLayer(new PerCell(() =>
        {
            if (Interlocked.Increment(ref done) == 1) other.Start(); // 第一格正在合成，它這時候才來排隊
        })));

        Compositor.RenderComposite(doc).Dispose();
        other.Join();
        Assert.Equal(256, done);
        Assert.InRange(doneWhenLocked, 1, 255);
    }

    private sealed record Broken : IAdjustment
    {
        public string DisplayName => "壞掉的調整";
        public string TypeId => "broken";
        public IReadOnlyList<ParamDef> Parameters => [];
        public SKColorFilter CreateColorFilter() => throw new InvalidOperationException("算壞了");
        public Dictionary<string, float> SaveParams() => new();
    }

    [Fact]
    public void 有格子算壞時要丟出來_不能匯出少一塊的圖()
    {
        using var doc = new Document(1200, 1000);
        var layer = new RasterLayer();
        layer.Surface.Fill(doc.Bounds, SKColors.Red);
        doc.Root.Add(layer);
        doc.Root.Add(new AdjustmentLayer(new Broken()));

        var error = Assert.Throws<InvalidOperationException>(() => Compositor.RenderComposite(doc));
        Assert.Equal("算壞了", error.Message);
    }
}
