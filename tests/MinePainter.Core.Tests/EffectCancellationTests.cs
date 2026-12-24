using MinePainter.Core.Adjustments;
using MinePainter.Core.Compositing;
using MinePainter.Core.Documents;
using MinePainter.Core.Effects;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using MinePainter.Core.Vectors;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>效果算到一半來源又變了：沒人要的立刻停，還能用的照樣生效，最後的結果跟整層從頭算一模一樣。</summary>
public class EffectCancellationTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task 換了參數_正在算的那份立刻停手_只有最後一份上畫面()
    {
        using var doc = ImageCodec.CreateBlankDocument(256, 256, SKColors.Red);
        var layer = (RasterLayer)doc.ActiveLayer!;
        using var entered = new ManualResetEventSlim();
        var stopped = false;
        lock (doc.SyncRoot) layer.SetEffects([LayerEffect.Create(new ProbeEffect(ctx =>
        {
            entered.Set();
            stopped = ctx.Cancellation.WaitHandle.WaitOne(Patience);
            Array.Fill(ctx.Dst, (uint)SKColors.Lime);
        }))]);

        var published = 0;
        void Count(LayerNode node)
        {
            if (ReferenceEquals(node, layer)) Interlocked.Increment(ref published);
        }
        LayerEffectRenderer.LayerRendered += Count;
        try
        {
            var work = Task.Run(() => LayerEffectRenderer.RenderLayerNow(doc, layer));
            Assert.True(entered.Wait(Patience), "效果沒有開工");
            lock (doc.SyncRoot) layer.SetEffects([LayerEffect.Create(
                new ProbeEffect(ctx => Array.Fill(ctx.Dst, (uint)SKColors.Blue)))]);
            await work;
        }
        finally
        {
            LayerEffectRenderer.LayerRendered -= Count;
        }

        Assert.True(stopped, "舊參數沒有被叫停，要等它整份算完");
        Assert.Equal(1, published);
        Assert.DoesNotContain(LayerEffectRenderer.ReadPixels(layer.FxCache.Surface, doc.Bounds), p => p != (uint)SKColors.Blue);
    }

    /// <summary>一整層的效果算到一半，畫了一小筆：那份對其他格仍是對的，不能整份丟掉重來 —— 連續快畫時就永遠算不完。</summary>
    [Fact]
    public async Task 算到一半一角被改_其他格照樣上畫面_之後只補那一角()
    {
        using var doc = ImageCodec.CreateBlankDocument(768, 256, SKColors.Red);
        var layer = (RasterLayer)doc.ActiveLayer!;
        TileIndex kept = new(0, 0), edited = new(2, 0);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var widths = new List<int>();
        lock (doc.SyncRoot) layer.SetEffects([LayerEffect.Create(new ProbeEffect(ctx =>
        {
            ctx.CopySrcToDst();
            widths.Add(ctx.Width);
            if (widths.Count > 1) return;
            entered.Set();
            release.Wait(Patience);
        }, SourceMargin: 4))]);

        var published = new List<(bool Kept, bool Edited)>();
        void Note(LayerNode node)
        {
            if (!ReferenceEquals(node, layer)) return;
            lock (doc.SyncRoot)
            {
                var cache = layer.FxCache.Surface;
                published.Add((cache.GetTileForRead(kept) != null, cache.GetTileForRead(edited) != null));
            }
        }
        LayerEffectRenderer.LayerRendered += Note;
        try
        {
            var work = Task.Run(() => LayerEffectRenderer.RenderLayerNow(doc, layer));
            Assert.True(entered.Wait(Patience), "效果沒有開工");
            var dab = new SKRectI(600, 100, 620, 120);
            lock (doc.SyncRoot)
            {
                layer.Surface.Fill(dab, SKColors.Blue);
                layer.Invalidate(dab);
            }
            release.Set();
            await work;
        }
        finally
        {
            release.Set();
            LayerEffectRenderer.LayerRendered -= Note;
        }

        Assert.Equal([(true, false), (true, true)], published); // 先上沒被波及的，再補被改的那格
        Assert.InRange(widths[1], 1, 300);                       // 整層是 776 寬：不能升級成整層重算
        Assert.True(layer.FxCache.UpToDate);
        Assert.Equal(LayerEffectRenderer.ReadPixels(layer.Surface, doc.Bounds),
            LayerEffectRenderer.ReadPixels(layer.FxCache.Surface, doc.Bounds));
    }

    /// <summary>每個像素＝自己與左上、右下各 <paramref name="reach"/> 格的聯集：精確、只看附近，漏算哪一塊立刻看得出來。</summary>
    private static LayerEffect Spread(int reach) => LayerEffect.Create(new ProbeEffect(ctx => ctx.ForRows(y =>
    {
        for (var x = 0; x < ctx.Width; x++)
            ctx.Dst[y * ctx.Width + x] = ctx.SrcOrTransparent(x, y) |
                ctx.SrcOrTransparent(x - reach, y - reach) | ctx.SrcOrTransparent(x + reach, y + reach);
    }), SourceMargin: reach));

    [Fact]
    public async Task 邊算邊改_內容範圍忽大忽小_最後跟整層重算一模一樣()
    {
        using var doc = ImageCodec.CreateBlankDocument(1024, 768, SKColors.Transparent);
        var layer = (RasterLayer)doc.ActiveLayer!;
        lock (doc.SyncRoot) layer.SetEffects([Spread(9), Spread(4)]);

        using var stop = new CancellationTokenSource();
        var worker = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                LayerEffectRenderer.RenderLayerNow(doc, layer); // 不等冷卻：盡量多撞在一起
                Thread.Yield();
            }
        });
        var random = new Random(20261224);
        for (var i = 0; i < 240; i++)
        {
            var rect = SKRectI.Create(random.Next(-60, 1000), random.Next(-60, 740), random.Next(1, 220), random.Next(1, 220));
            var cell = TileIndex.FromPixel(rect.Left, rect.Top);
            lock (doc.SyncRoot)
            {
                switch (random.Next(4))
                {
                    case 0: // 整格拿掉，內容範圍跟著縮
                        layer.Surface.RemoveTile(cell);
                        rect = cell.ToPixelRect();
                        break;
                    case 1:
                        layer.Surface.Fill(rect, SKColors.Transparent);
                        break;
                    default:
                        layer.Surface.Fill(rect, new SKColor((uint)random.Next()).WithAlpha(255));
                        break;
                }
                layer.Invalidate(rect);
            }
            if (random.Next(4) == 0) Thread.Sleep(1);
        }
        stop.Cancel();
        await worker;
        LayerEffectRenderer.RenderLayerNow(doc, layer);

        var area = new SKRectI(-512, -512, 1536, 1280); // 畫布外的殘影也要抓得到
        Assert.True(EffectReference.FromScratch(layer, area).AsSpan()
            .SequenceEqual(LayerEffectRenderer.ReadPixels(layer.FxCache.Surface, area)), "局部重算留下了跟整層重算不同的像素");
    }

    /// <summary>畫面靠版本號決定要不要重傳貼圖：算出來一樣就不能換號，效果沒動到的格直接跟底圖共用。</summary>
    [Fact]
    public void 算出來一樣的格不換版本_效果沒動到的格跟底圖共用()
    {
        using var doc = ImageCodec.CreateBlankDocument(768, 512, SKColors.Red);
        var layer = (RasterLayer)doc.ActiveLayer!;
        lock (doc.SyncRoot)
        {
            layer.Surface.Fill(new SKRectI(100, 100, 200, 200), SKColors.Transparent); // 外框只會畫在第一格的這個洞裡
            layer.SetEffects([LayerEffect.Create(new ObjectOutlineEffect { Width = 4, Color = SKColors.Black })]);
        }
        LayerEffectRenderer.RenderLayerNow(doc, layer);
        var cache = layer.FxCache.Surface;
        TileIndex holed = new(0, 0), plain = new(2, 1);
        Assert.Same(layer.Surface.GetTileForRead(plain), cache.GetTileForRead(plain));
        Assert.NotSame(layer.Surface.GetTileForRead(holed), cache.GetTileForRead(holed));

        var before = cache.Tiles.ToDictionary(p => p.Key, p => (Tile: p.Value, p.Value.Version));
        layer.Invalidate(doc.Bounds); // 標髒了，內容卻沒變
        LayerEffectRenderer.RenderLayerNow(doc, layer);
        Assert.Equal(before.Count, cache.TileCount);
        foreach (var (idx, (tile, version)) in before)
        {
            Assert.Same(tile, cache.GetTileForRead(idx));
            Assert.Equal(version, tile.Version);
        }

        var dab = new SKRectI(600, 300, 620, 320);
        lock (doc.SyncRoot) layer.Surface.Fill(dab, SKColors.Transparent);
        layer.Invalidate(dab);
        LayerEffectRenderer.RenderLayerNow(doc, layer);
        Assert.Same(before[holed].Tile, cache.GetTileForRead(holed));
        Assert.NotSame(before[plain].Tile, cache.GetTileForRead(plain));
    }

    /// <summary>群組效果的來源一條一條握鎖讀、每條再分給多條執行緒：跟照定義一格一格合成的結果逐位元相同。</summary>
    [Fact]
    public unsafe void 群組來源分條分核讀_跟逐格合成一模一樣()
    {
        using var doc = new Document(2300, 600); // 比一條（8 格）寬
        var group = new GroupLayer { Name = "群組" };
        var inner = new GroupLayer { Name = "子群組", Opacity = 0.7f };
        doc.Root.Add(group);
        group.Add(Blocks(new SKPointI(13, -7), 1f, BlendMode.Normal, 1));
        group.Add(new AdjustmentLayer(new InvertAdjustment()) { Opacity = 0.4f });
        group.Add(inner);
        inner.Add(Blocks(new SKPointI(-40, 25), 0.6f, BlendMode.Multiply, 2));
        inner.Add(Blocks(default, 1f, BlendMode.Normal, 3));
        var text = new RasterLayer { Name = "文字" };
        text.AddElement(new TextElement
        {
            Text = "跨過好幾格的字", Position = new SKPoint(420, 200), FontSize = 120, Color = SKColors.Orange,
        });
        group.Add(text);
        lock (doc.SyncRoot) group.SetEffects([LayerEffect.Create(new ProbeEffect(ctx => ctx.CopySrcToDst(), SourceMargin: 5))]);
        LayerEffectRenderer.RenderLayerNow(doc, group);
        inner.Cache.MarkAllDirty(); // 對照組自己從頭合成，不沿用剛才留下的快取

        foreach (var idx in TileIndex.CoveringRect(doc.Bounds))
        {
            var expected = new uint[Tile.Size * Tile.Size];
            fixed (uint* pixels = expected)
            {
                using var surface = SKSurface.Create(Tile.Info, (IntPtr)pixels, Tile.RowBytes);
                lock (doc.SyncRoot)
                    TileCompositing.CompositeGroup(group, surface, idx.ToPixelRect(), null, null, (null, false));
                surface.Canvas.Flush();
            }
            Assert.True(expected.AsSpan().SequenceEqual(LayerEffectRenderer.ReadPixels(group.FxCache.Surface, idx.ToPixelRect())),
                $"第 {idx} 格跟直接合成的不一樣");
        }

        static RasterLayer Blocks(SKPointI offset, float opacity, BlendMode mode, int seed)
        {
            var layer = new RasterLayer { Offset = offset, Opacity = opacity, BlendMode = mode };
            var random = new Random(seed);
            for (var i = 0; i < 24; i++)
            {
                layer.Surface.Fill(SKRectI.Create(random.Next(2200), random.Next(560), random.Next(40, 500), random.Next(40, 300)),
                    new SKColor((uint)random.Next()).WithAlpha((byte)random.Next(60, 256)));
            }
            return layer;
        }
    }
}
