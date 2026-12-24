using System.Runtime.CompilerServices;
using MinePainter.Core.Adjustments;
using MinePainter.Core.Effects;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Selections;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>效果省下來的工（大陣列不清零、暫存借來借去、調色分帶、只算選取碰得到的那一塊、直方圖逐格數），結果都跟照定義整塊算一樣。</summary>
public unsafe class EffectShortcutTests
{
    /// <summary>左邊一截全透明、右邊一截全不透明，中間混著：「透明就跳過」「不透明就直抄」的分支都走得到。</summary>
    private static uint[] Source(int width, int height)
    {
        var pixels = new uint[width * height];
        for (var y = 0; y < height; y++)
        for (var x = width / 4; x < width; x++)
            pixels[y * width + x] = PixelProbe.Pattern(x, y) | (x < width * 3 / 4 ? 0u : 0xFF000000u);
        return pixels;
    }

    /// <summary>每個參數各自推到底：不同的值走不同的分支，有的提早返回，有的只寫一部分。</summary>
    private static IEnumerable<IEffect> Variants(IEffect effect)
    {
        yield return effect;
        foreach (var def in effect.Parameters)
        {
            switch (def)
            {
                case SliderParam slider:
                    yield return (IEffect)slider.With(effect, slider.Min);
                    yield return (IEffect)slider.With(effect, slider.Max);
                    break;
                case BoolParam box:
                    yield return (IEffect)box.With(effect, !box.Get(effect));
                    break;
                case ChoiceParam choice:
                    for (var i = 0; i < choice.Options.Length; i++) yield return (IEffect)choice.With(effect, i);
                    break;
            }
        }
    }

    private static IEnumerable<IEffect> Adjustments() => AdjustmentRegistry.All.Select(e => new AdjustmentEffect(e.CreateDefault()));

    /// <summary>結果的緩衝區不先清零，裡面是上一個人留下的東西：每個像素都要寫到，透明的也要寫 0。</summary>
    [Fact]
    public void 結果的緩衝區本來有什麼都不影響()
    {
        const int width = 64, height = 48;
        var source = Source(width, height);
        foreach (var effect in EffectRegistry.All.Select(e => e.Create()).Concat(Adjustments()).SelectMany(e => Variants(e)))
        {
            uint[] Render(uint leftover)
            {
                var ctx = EffectContext.FromPixels(source, width, height, effect.SourceMargin);
                Array.Fill(ctx.Dst, leftover);
                effect.Render(ctx);
                return ctx.Dst;
            }
            if (!Render(0).AsSpan().SequenceEqual(Render(0xCDCDCDCD))) Assert.Fail($"有像素沒寫到：{effect}");
        }
    }

    [Fact]
    public void 還回來的暫存下一個人拿得到_還沒還的拿不到()
    {
        const int length = 123_457; // 別的測試不會剛好要這麼長的
        var first = ScratchArrays.Rent<float>(length);
        Assert.NotSame(first, ScratchArrays.Rent<float>(length));
        ScratchArrays.Return(first);
        Assert.Same(first, ScratchArrays.Rent<float>(length));

        float[]? inside = null;
        Assert.Throws<OperationCanceledException>(() => ScratchArrays.Reclaim(() =>
        {
            inside = ScratchArrays.Rent<float>(length);
            throw new OperationCanceledException(); // 被叫停的也要收回來
        }));
        Assert.Same(inside, ScratchArrays.Rent<float>(length));
    }

    /// <summary>收得走的話，拖滑桿途中一次垃圾回收就清空整套，重配又逼出下一次。</summary>
    [Fact]
    public void 剛還回來的暫存_垃圾回收收不走()
    {
        // 抓著的只有最近幾塊，別的測試同時也在還：被擠掉就再試一次
        Assert.True(SpinWait.SpinUntil(() =>
        {
            var used = Use();
            GC.Collect();
            return used.IsAlive;
        }, TimeSpan.FromSeconds(10)));

        [MethodImpl(MethodImplOptions.NoInlining)]
        static WeakReference Use()
        {
            var array = ScratchArrays.Rent<float>(123_461);
            ScratchArrays.Return(array);
            return new WeakReference(array);
        }
    }

    /// <summary>
    /// 小張的暫存是各配各的，大張的借來借去。同一個東西放在兩種大小的圖裡，算出來要一樣
    /// （平滑是浮點累加，起點不同會捨入到隔壁那個值）：有人還了還在看、或以為借來的是乾淨的，大張就會不對。
    /// 好幾條執行緒一起算，搶的是同一堆。
    /// </summary>
    [Fact]
    public void 借暫存算出來的_跟各自新配的一樣()
    {
        var canvas = new SKSizeI(600, 500);
        var block = SKRectI.Create(280, 240, 24, 18);
        var effects = EffectRegistry.All.Select(e => e.Create())
            .SelectMany(e => Variants(e).Concat(e.Parameters.OfType<SliderParam>()
                .Select(slider => (IEffect)slider.With(e, Math.Clamp(6, slider.Min, slider.Max)))))
            .Where(e => e.SourceMargin is >= 0 and <= 30 && // 再大的話，小張的暫存也大到要用借的
                        LayerEffectRenderer.CoarsestProxy([LayerEffect.Create(e)]) == TileMip.MaxLevel)
            .ToList();
        Assert.Contains(effects, e => e is ObjectOutlineEffect { Smooth: > 0 });

        Parallel.ForEach(effects.Concat(effects), effect =>
        {
            var entry = LayerEffect.Create(effect);
            var area = LayerEffectCache.Inflated(block, Math.Max(effect.SourceMargin, effect.OutputMargin) + 1);
            var around = LayerEffectCache.Inflated(area, effect.SourceMargin);
            var pixels = new uint[around.Width * around.Height];
            for (var y = block.Top; y < block.Bottom; y++)
            for (var x = block.Left; x < block.Right; x++)
                pixels[(y - around.Top) * around.Width + x - around.Left] = PixelProbe.Pattern(x, y);
            var alone = new EffectContext(area, around, pixels, canvas) { PrimaryColor = entry.Color };
            effect.Render(alone);

            using var doc = ImageCodec.CreateBlankDocument(canvas.Width, canvas.Height, SKColors.Transparent);
            var layer = (RasterLayer)doc.ActiveLayer!;
            PixelProbe.Paint(layer, block);
            lock (doc.SyncRoot) layer.SetEffects([entry]);
            LayerEffectRenderer.RenderLayerNow(doc, layer);
            PixelProbe.Equal(alone.Dst, LayerEffectRenderer.ReadPixels(layer.FxCache.Surface, area), tolerance: 1);
        });
    }

    [Fact]
    public void 調色分帶平行畫_跟整塊一次過濾鏡逐位元相同()
    {
        const int width = 211, height = 397; // 不是一帶的整數倍
        var source = Source(width, height);
        foreach (var effect in Adjustments().SelectMany(e => Variants(e)))
        {
            var adjustment = ((AdjustmentEffect)effect).Adjustment;
            if (adjustment.RequiresPixelPath) continue;
            var ctx = EffectContext.FromPixels(source, width, height, margin: 3); // 來源比目標大一圈：起點與列距都要對
            effect.Render(ctx);

            var expected = new uint[source.Length];
            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
            fixed (uint* from = source, to = expected)
            {
                using var image = SKImage.FromPixelCopy(info, (IntPtr)from, info.RowBytes);
                using var surface = SKSurface.Create(info, (IntPtr)to, info.RowBytes);
                using var filter = adjustment.CreateColorFilter();
                using var paint = new SKPaint { ColorFilter = filter, BlendMode = SKBlendMode.Src };
                surface.Canvas.DrawImage(image, 0, 0, paint);
                surface.Canvas.Flush();
            }
            if (!expected.AsSpan().SequenceEqual(ctx.Dst)) Assert.Fail($"跟整塊一次畫的不一樣：{effect}");
        }
    }

    // ---- 直方圖、底圖 ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 直方圖逐格數_跟一個一個像素數一樣(bool selected)
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(600, 420, SKColors.Transparent));
        var doc = session.Document;
        var layer = (RasterLayer)doc.ActiveLayer!;
        layer.Offset = new SKPointI(37, -21);
        PixelProbe.Paint(layer, new SKRectI(-30, 40, 530, 400)); // 有一截在畫布外：不算
        if (selected) session.Selection = PixelProbe.Circle(doc.Bounds, 280, 215, 170);
        using var fx = new EffectSession(session, layer);

        var region = fx.Region;
        var pixels = PixelProbe.Read(layer, region);
        var expected = new long[256];
        for (var i = 0; i < pixels.Length; i++)
        {
            if (session.Selection?.CoverageAt(region.Left + i % region.Width, region.Top + i / region.Width) == 0) continue;
            EffectMath.Unpremul(pixels[i], out var b, out var g, out var r, out var a);
            if (a == 0) continue;
            expected[r]++;
            expected[g]++;
            expected[b]++;
        }
        Assert.True(expected.Sum() > 100_000, "前提：真的有東西可以數");
        Assert.Equal(expected, fx.Histogram());
        if (!selected) Assert.Equal(expected, EffectSession.HistogramOf(pixels)); // 群組走這條：整塊緩衝區
    }

    /// <summary>選點器的底圖從縮小版縮下去，不必讀整張相片：大小與內容要跟讀整張的一樣。</summary>
    [Fact]
    public void 選點器的底圖從縮小版來_跟讀整張縮的一樣()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(2600, 1400, SKColors.White));
        var doc = session.Document;
        var layer = (RasterLayer)doc.ActiveLayer!;
        lock (doc.SyncRoot)
        {
            layer.Surface.Fill(new SKRectI(0, 0, 1300, 700), SKColors.Red);
            layer.Surface.Fill(new SKRectI(1300, 700, 2600, 1400), SKColors.Blue);
        }
        using var fx = new EffectSession(session, layer);
        using var thumb = fx.RenderThumbnail(320);
        using var expected = EffectSession.ThumbnailOf(PixelProbe.Read(layer, doc.Bounds), doc.Bounds, 320);
        Assert.Equal(expected.Info.Size, thumb.Info.Size);
        foreach (var (x, y) in new[] { (0.2, 0.2), (0.8, 0.2), (0.2, 0.8), (0.8, 0.8), (0.45, 0.45), (0.55, 0.55) })
        {
            var at = new SKPointI((int)(x * thumb.Width), (int)(y * thumb.Height));
            Assert.Equal(expected.GetPixel(at.X, at.Y), thumb.GetPixel(at.X, at.Y));
        }
    }

    // ---- 限選取範圍的效果 ----

    public static TheoryData<string> EveryEffect()
    {
        var ids = new TheoryData<string>();
        foreach (var entry in EffectRegistry.All) ids.Add(entry.Id);
        ids.Add(EffectSerializer.AdjustmentPrefix + "invert");
        return ids;
    }

    /// <summary>照定義：整層算完，再依選取的覆蓋度跟底圖混。</summary>
    [Theory]
    [MemberData(nameof(EveryEffect))]
    public void 限選取範圍的效果_跟整層算完再依選取混一樣(string id)
    {
        var area = new SKRectI(-100, -100, 420, 420); // 圖層座標，連長到內容外面的部分
        var effect = EffectSerializer.Load(id, null);
        var selection = PixelProbe.Circle(new SKRectI(0, 0, 300, 280), 150, 140, 90);
        var (source, whole) = Render(null);
        var (_, limited) = Render(selection);

        var expected = new uint[whole.Length];
        for (var i = 0; i < expected.Length; i++)
        {
            var m = selection.CoverageAt(area.Left + i % area.Width + 12, area.Top + i / area.Width - 9);
            expected[i] = m == 0 ? source[i] : m == 255 ? whole[i] : EffectMath.Lerp256(source[i], whole[i], m + (m >> 7));
        }
        PixelProbe.Equal(expected, limited, EffectReference.Tolerance(effect));

        (uint[] Source, uint[] Result) Render(SelectionMask? limit)
        {
            using var doc = ImageCodec.CreateBlankDocument(300, 280, SKColors.Transparent);
            var layer = (RasterLayer)doc.ActiveLayer!;
            layer.Offset = new SKPointI(12, -9);
            PixelProbe.Paint(layer, new SKRectI(40, 10, 290, 270));
            lock (doc.SyncRoot)
            {
                layer.Surface.Fill(new SKRectI(90, 100, 150, 160), SKColors.Transparent);
                layer.SetEffects([LayerEffect.CreateFor(layer, doc.Bounds, effect, limit)]);
            }
            LayerEffectRenderer.RenderLayerNow(doc, layer);
            return (LayerEffectRenderer.ReadPixels(layer.Surface, area), LayerEffectRenderer.ReadPixels(layer.FxCache.Surface, area));
        }
    }

    [Fact]
    public void 選一小角_只算那一格附近_其餘的格跟底圖共用()
    {
        using var doc = ImageCodec.CreateBlankDocument(1024, 768, SKColors.Red);
        var layer = (RasterLayer)doc.ActiveLayer!;
        using var path = new SKPath();
        path.AddRect(new SKRect(300, 300, 340, 330));
        var mask = SelectionMask.FromPath(path, doc.Bounds).Mask;
        var sizes = new List<SKSizeI>();
        lock (doc.SyncRoot) layer.SetEffects([LayerEffect.Create(new ProbeEffect(ctx =>
        {
            sizes.Add(ctx.Region.Size);
            Array.Fill(ctx.Dst, (uint)SKColors.Blue);
        }, SourceMargin: 5), mask)]);
        LayerEffectRenderer.RenderLayerNow(doc, layer);

        Assert.Equal([new SKSizeI(Tile.Size + 10, Tile.Size + 10)], sizes);
        var cache = layer.FxCache.Surface;
        var inside = new TileIndex(1, 1);
        foreach (var cell in TileIndex.CoveringRect(doc.Bounds).Where(cell => cell != inside))
            Assert.Same(layer.Surface.GetTileForRead(cell), cache.GetTileForRead(cell));
        var changed = LayerEffectRenderer.ReadPixels(cache, inside.ToPixelRect());
        for (var i = 0; i < changed.Length; i++)
        {
            int x = Tile.Size + i % Tile.Size, y = Tile.Size + i / Tile.Size;
            Assert.Equal(path.Contains(x + .5f, y + .5f) ? SKColors.Blue : SKColors.Red, (SKColor)changed[i]);
        }
    }
}
