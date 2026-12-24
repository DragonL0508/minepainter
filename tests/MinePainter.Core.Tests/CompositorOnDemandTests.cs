using MinePainter.Core.Adjustments;
using MinePainter.Core.Compositing;
using MinePainter.Core.Documents;
using MinePainter.Core.Effects;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>合成器「有人要才算」：平常不動、不佔記憶體，要的時候拿得到最新的，而且從頭到尾不謊報乾淨。</summary>
public class CompositorOnDemandTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    /// <summary>4×3 格的紅底文件，合成器（平常模式）已經整份合成好。</summary>
    private static (Document Doc, RasterLayer Layer, Compositor Compositor) Settled()
    {
        var doc = ImageCodec.CreateBlankDocument(1024, 768, SKColors.Red);
        var compositor = new Compositor(doc);
        Assert.True(SpinWait.SpinUntil(() => compositor is { DirtyCount: 0, TilesRendered: >= 12 }, Patience),
            "前提：平常模式會整份合成好");
        Assert.Equal(12, compositor.CachedTileCount);
        return (doc, (RasterLayer)doc.ActiveLayer!, compositor);
    }

    private static void Paint(Document doc, RasterLayer layer, SKRectI rect, SKColor color)
    {
        lock (doc.SyncRoot) layer.Surface.Fill(rect, color);
        layer.Invalidate(rect);
    }

    private static SKColor Center(SKImage? image)
    {
        using var bitmap = SKBitmap.FromImage(image);
        return bitmap.GetPixel(Tile.Size / 2, Tile.Size / 2);
    }

    [Fact]
    public void 沒有人要就不合成_快取還給系統_也不謊報乾淨()
    {
        var (doc, layer, compositor) = Settled();
        using var ownedDoc = doc;
        using var owned = compositor;

        compositor.OnDemand = true;
        Assert.Equal(0, compositor.CachedTileCount);
        Assert.Equal(0, compositor.CachedBytes);
        Assert.Equal(0, compositor.DirtyCount);
        Assert.All(TileIndex.CoveringRect(doc.Bounds), idx => Assert.False(compositor.IsTileClean(idx), $"{idx} 根本沒有圖"));
        Assert.False(compositor.IsRegionClean(new SKRectI(600, 300, 610, 310)));

        var rendered = compositor.TilesRendered;
        Paint(doc, layer, doc.Bounds, SKColors.Blue);
        Thread.Sleep(Compositor.DirtyCoolDownMs * 3); // 平常模式早就整份重算完了
        Assert.Equal(rendered, compositor.TilesRendered);
    }

    [Fact]
    public void 要哪一格才合成哪一格_改過之後再要拿得到新的()
    {
        var (doc, layer, compositor) = Settled();
        using var ownedDoc = doc;
        using var owned = compositor;
        compositor.OnDemand = true;
        var rendered = compositor.TilesRendered;
        var idx = new TileIndex(2, 1);

        Assert.False(compositor.TryGetTile(idx, out _));
        Assert.True(SpinWait.SpinUntil(() => compositor.IsTileClean(idx), Patience), "要了卻沒有人合成");
        Assert.True(compositor.TryGetTile(idx, out var image));
        Assert.Equal(SKColors.Red, Center(image));
        Assert.True(SpinWait.SpinUntil(() => compositor.TilesRendered == rendered + 1, Patience), "只要了一格，不該合成別的");
        Assert.False(compositor.IsTileClean(new TileIndex(0, 0)));

        Paint(doc, layer, idx.ToPixelRect(), SKColors.Blue);
        Assert.False(compositor.IsTileClean(idx));
        Assert.True(compositor.TryGetTile(idx, out _), "舊圖要先給，畫面才不會破一格");
        Assert.True(SpinWait.SpinUntil(() => compositor.IsTileClean(idx), Patience), "改過之後再要，沒有人重新合成");
        Assert.True(compositor.TryGetTile(idx, out image));
        Assert.Equal(SKColors.Blue, Center(image));
    }

    [Fact]
    public void 切回平常模式_整份補齊()
    {
        var (doc, layer, compositor) = Settled();
        using var ownedDoc = doc;
        using var owned = compositor;
        compositor.OnDemand = true;
        Paint(doc, layer, doc.Bounds, SKColors.Blue);

        compositor.OnDemand = false;

        Assert.True(SpinWait.SpinUntil(() => compositor.DirtyCount == 0, Patience), "切回來之後沒有補齊");
        Assert.All(TileIndex.CoveringRect(doc.Bounds), idx =>
        {
            Assert.True(compositor.IsTileClean(idx));
            Assert.True(compositor.TryGetTile(idx, out var image));
            Assert.Equal(SKColors.Blue, Center(image));
        });
    }

    /// <summary>
    /// 打開 3D LUT 的眼睛就會切回平常模式，手上一張圖都沒有：這時還照「停手才合成」的規矩等，使用者看到的就是棋盤格。
    /// </summary>
    [Fact]
    public void 手上沒有圖的格_有人要就馬上合成_不等停手()
    {
        var (doc, layer, compositor) = Settled();
        using var ownedDoc = doc;
        using var owned = compositor;
        compositor.OnDemand = true; // 快取還給系統
        compositor.OnDemand = false;
        var idx = new TileIndex(2, 1);

        Assert.True(SpinWait.SpinUntil(() =>
        {
            layer.InvalidateAppearance(); // 每一輪都又改一次：冷卻一直重新計時，照等的話永遠輪不到
            if (compositor.TryGetTile(idx, out _)) return true;
            Thread.Sleep(10);
            return false;
        }, Patience), "要了卻一直在等停手");
    }

    /// <summary>3D LUT 的替身，準的那份要等放行才算得出來：近似版是藍的，準的是綠的。</summary>
    private sealed record HeldAdjustment(ManualResetEventSlim Release) : IAdjustment
    {
        public string DisplayName => "等放行";
        public string TypeId => "held";
        public IReadOnlyList<ParamDef> Parameters => [];
        public Dictionary<string, float> SaveParams() => [];
        public bool RequiresPixelPath => true;
        public SKColorFilter CreateColorFilter() => SKColorFilter.CreateLighting(SKColors.Black, SKColors.Blue);

        public void ApplyPixels(uint[] pixels, int count)
        {
            Release.Wait(Patience);
            Array.Fill(pixels, (uint)SKColors.Lime, 0, count);
        }
    }

    /// <summary>
    /// 打開 3D LUT 的眼睛時手上一張圖都沒有，準的要一秒多才補得完：先給近似的，不能一路露著棋盤格。
    /// 但近似的不算數：報成乾淨的話覆疊與殘影會太早交還，在群組快取裡算數的話準的就再也不會來。
    /// </summary>
    [Theory]
    [InlineData("最上層")]
    [InlineData("群組裡")]
    [InlineData("直通群組裡")]
    public void 逐像素的調整還沒算好_看得到的格先給近似的_再換成準的(string where)
    {
        var (doc, layer, compositor) = Settled();
        using var ownedDoc = doc;
        using var release = new ManualResetEventSlim();
        using var owned = compositor;
        var tiles = TileIndex.CoveringRect(doc.Bounds).ToArray();
        compositor.SetVisibleTiles(new SKRectI(0, 0, 3, 2));
        compositor.OnDemand = true; // 眼睛打開之前是 GPU 在畫
        lock (doc.SyncRoot)
        {
            var parent = doc.Root;
            if (where != "最上層")
            {
                parent = new GroupLayer { IsPassThrough = where == "直通群組裡" };
                doc.Root.Add(parent);
                doc.Root.Remove(layer);
                parent.Add(layer);
            }
            parent.Add(new AdjustmentLayer(new HeldAdjustment(release)));
        }

        compositor.OnDemand = false;
        try
        {
            // 看格數而不是一格一格去要：先要到的那格會接著去算準的，卡在那裡，後面的格就沒有人做了
            Assert.True(SpinWait.SpinUntil(() => compositor.CachedTileCount == tiles.Length, Patience), "準的還沒好就一直是棋盤格");
            Assert.All(tiles, idx =>
            {
                Assert.True(compositor.TryGetTile(idx, out var image));
                Assert.Equal(SKColors.Blue, Center(image));
                Assert.False(compositor.IsTileClean(idx));
            });
        }
        finally
        {
            release.Set();
        }

        Assert.True(SpinWait.SpinUntil(() => compositor.DirtyCount == 0, Patience), "準的沒有補上");
        Assert.All(tiles, idx =>
        {
            Assert.True(compositor.TryGetTile(idx, out var image));
            Assert.Equal(SKColors.Lime, Center(image));
        });
    }

    /// <summary>
    /// 切走分頁之後還會有遲到的一幀來要格子、剛好算完的效果來標髒。那些格在切回來時都不算新的，
    /// 而合成執行緒看過一眼就睡下了：沒有人叫它，看合成結果的分頁（例如有 3D LUT 的）就一直是棋盤格。
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 切走分頁之後又有格標髒_背景不合成_切回來照樣補齊(bool lateFrame)
    {
        var (doc, layer, compositor) = Settled();
        using var ownedDoc = doc;
        using var owned = compositor;
        var rendered = compositor.TilesRendered;

        compositor.Suspend();
        if (lateFrame)
            Assert.All(TileIndex.CoveringRect(doc.Bounds), idx => Assert.False(compositor.TryGetTile(idx, out _)));
        else
            Paint(doc, layer, doc.Bounds, SKColors.Blue);
        Thread.Sleep(Compositor.DirtyCoolDownMs * 2); // 讓合成執行緒看過一眼、睡下去
        Assert.Equal(rendered, compositor.TilesRendered);
        Assert.Equal(0, compositor.CachedTileCount);

        compositor.Resume();

        // 補齊之前不能用 TryGetTile 看：要不到圖的那一問自己就會叫醒它
        Assert.True(SpinWait.SpinUntil(() => compositor.DirtyCount == 0, Patience), "切回來之後沒有人合成");
        Assert.All(TileIndex.CoveringRect(doc.Bounds), idx =>
        {
            Assert.True(compositor.TryGetTile(idx, out var image));
            Assert.Equal(lateFrame ? SKColors.Red : SKColors.Blue, Center(image));
        });
    }

    /// <summary>一格要 5 ms 的調整圖層：每條執行緒做完一格就超過一批的時間了。</summary>
    private sealed record SlowAdjustment : IAdjustment
    {
        public string DisplayName => "很慢";
        public string TypeId => "slow";
        public IReadOnlyList<ParamDef> Parameters => [];
        public Dictionary<string, float> SaveParams() => [];

        public SKColorFilter CreateColorFilter()
        {
            Thread.Sleep(5);
            return SKColorFilter.CreateLighting(SKColors.White, SKColors.Black);
        }
    }

    [Fact]
    public void 一格很慢的文件_做幾格就放一次文件鎖_沒輪到的一格不少()
    {
        using var doc = ImageCodec.CreateBlankDocument(1024, 768, SKColors.Red);
        doc.Root.Add(new AdjustmentLayer(new SlowAdjustment()));
        var batches = 0;
        using var compositor = new Compositor(doc, floatingProvider: () =>
        {
            Interlocked.Increment(ref batches); // 每批取到鎖之後問一次
            return null;
        });

        Assert.True(SpinWait.SpinUntil(() => compositor is { DirtyCount: 0, TilesRendered: >= 12 }, Patience), "沒有全部補完");
        Assert.Equal(12, compositor.TilesRendered);
        Assert.Equal(12, compositor.CachedTileCount);
        Assert.True(batches >= 3, $"最多 5 條執行緒、每條一格就該收手，12 格卻只分了 {batches} 批"); // CompositeWorkers 4 條＋呼叫者
    }

    /// <summary>滴管按下去要的是現在的顏色：不等合成器、不給上一次合成的。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 滴管剛改完就取色_拿到的是最新的(bool onDemand)
    {
        var (doc, layer, compositor) = Settled();
        using var ownedDoc = doc;
        using var owned = compositor;
        compositor.OnDemand = onDemand;

        foreach (var color in new[] { SKColors.Blue, SKColors.Lime, new SKColor(12, 34, 56) })
        {
            Paint(doc, layer, new SKRectI(500, 300, 560, 360), color); // 橫跨兩格
            Assert.Equal(color, compositor.SamplePixel(505, 330));
            Assert.Equal(color, compositor.SamplePixel(550, 330));
        }
        Assert.Equal(SKColors.Red, compositor.SamplePixel(1020, 760));
        Assert.Equal(SKColors.Empty, compositor.SamplePixel(-1, 10));
        Assert.Equal(SKColors.Empty, compositor.SamplePixel(10, 768));
    }
}
