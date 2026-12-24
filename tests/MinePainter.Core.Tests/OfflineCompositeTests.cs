using MinePainter.Core.Adjustments;
using MinePainter.Core.Compositing;
using MinePainter.Core.Documents;
using MinePainter.Core.Effects;
using MinePainter.Core.History;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using MinePainter.Core.Vectors;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>
/// 整張合成（匯出、縮圖、平面化）分給多條執行緒算：結果要跟一格一格照順序合成逐位元相同，
/// 途中別人照樣改得動文件、又不會混進正在算的這張，算壞了要說。
/// </summary>
public class OfflineCompositeTests
{
    /// <summary>每一種會走不同路徑的圖層都有：混合模式、自訂混合、遮罩、群組、效果、文字、調整。尺寸不是格子的整數倍。</summary>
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
        var outlined = Outlined(new SKRectI(200, 200, 420, 420));
        outlined.Offset = new SKPointI(15, 8);
        var text = new RasterLayer { Name = "文字" };
        text.AddElement(new TextElement { Text = "Ag", Position = new SKPoint(900, 480), FontSize = 120, Rotation = 10 });
        var outlinedGroup = new GroupLayer { Name = "整組一起外框" };
        outlinedGroup.SetEffects([LayerEffect.Create(new ObjectOutlineEffect { Width = 9 })]);

        doc.Root.Add(background);
        doc.Root.Add(moved);
        doc.Root.Add(custom);
        doc.Root.Add(masked);
        doc.Root.Add(group);
        group.Add(grouped);
        doc.Root.Add(outlined);
        doc.Root.Add(text);
        doc.Root.Add(outlinedGroup);
        outlinedGroup.Add(Outlined(new SKRectI(1700, 600, 1900, 800)));
        doc.Root.Add(new AdjustmentLayer(new BrightnessContrastAdjustment(0.2f, 0.1f)) { Opacity = 0.6f });
        return doc;
    }

    /// <summary>一塊紅色，外面描一圈 6 px 的黑框。</summary>
    private static RasterLayer Outlined(SKRectI square)
    {
        var layer = new RasterLayer { Name = "有外框" };
        layer.Surface.Fill(square, SKColors.Red);
        layer.SetEffects([LayerEffect.Create(new ObjectOutlineEffect { Width = 6 })]);
        return layer;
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
        LayerEffectRenderer.RenderAllNow(again, Compositor.StaticGroupSourceLocked);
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

    /// <summary>第一格算到一半時，使用者從浮動面板（進度視窗擋不到）改文件：要馬上改得動，不必等整張合成完。</summary>
    private static void ChangeDuringComposite(Document doc, Action change)
    {
        var cells = 0;
        doc.Root.Add(new AdjustmentLayer(new PerCell(() =>
        {
            if (Interlocked.Increment(ref cells) != 1) return;
            var user = new Thread(() => change()) { IsBackground = true };
            user.Start();
            if (!user.Join(TimeSpan.FromSeconds(30))) throw new TimeoutException("合成期間拿不到文件鎖，介面會跟著停住");
        })));
    }

    [Fact]
    public unsafe void 合成到一半有人改文件_出來的整張都是開始那一刻的樣子()
    {
        using var doc = new Document(2048, 2048); // 64 格，分成兩批
        var layer = new RasterLayer();
        layer.Surface.Fill(doc.Bounds, SKColors.Red);
        doc.Root.Add(layer);
        ChangeDuringComposite(doc, () =>
        {
            lock (doc.SyncRoot)
            {
                layer.Surface.Fill(doc.Bounds, SKColors.Blue);
                layer.Opacity = 0.5f;
            }
        });

        using var image = Compositor.RenderComposite(doc);
        var pixels = new uint[2048 * 2048];
        fixed (uint* p = pixels)
            Assert.True(image.ReadPixels(new SKImageInfo(2048, 2048, SKColorType.Bgra8888, SKAlphaType.Premul), (IntPtr)p, 2048 * 4, 0, 0));
        var at = pixels.AsSpan().IndexOfAnyExcept(0xFFFF0000u);
        Assert.True(at < 0, $"({at % 2048}, {at / 2048}) 混進了合成途中才改的樣子");
    }

    private sealed class OnReport(Action<double> action) : IProgress<double>
    {
        public void Report(double value) => action(value);
    }

    [Theory]
    [InlineData(".psd")]
    [InlineData(".pdn")]
    public void 分層檔寫到一半有人改文件_每一層都是開始那一刻的樣子(string format)
    {
        using var doc = new Document(64, 64);
        foreach (var name in new[] { "下", "上" })
        {
            var layer = new RasterLayer { Name = name };
            layer.Surface.Fill(doc.Bounds, SKColors.Red);
            doc.Root.Add(layer);
        }
        var changed = false;
        var progress = new OnReport(done =>
        {
            if (done <= 0.2 || changed) return; // 下面那層寫完了，還沒輪到上面那層
            changed = true;
            lock (doc.SyncRoot)
            {
                doc.Root.Children[1].Name = "改過";
                ((RasterLayer)doc.Root.Children[1]).Surface.Fill(doc.Bounds, SKColors.Blue);
            }
        });

        using var stream = new MemoryStream();
        if (format == ".psd") PsdFormat.Save(doc, stream, progress, out _);
        else PdnFormat.Save(doc, stream, progress, out _);
        Assert.True(changed);

        stream.Position = 0;
        using var loaded = format == ".psd" ? PsdFormat.Load(stream, out _) : PdnFormat.Load(stream, out _);
        var top = Assert.IsType<RasterLayer>(loaded.Root.Children[1]);
        Assert.Equal("上", top.Name);
        Assert.Equal(0xFFFF0000u, LayerEffectRenderer.ReadPixels(top.Surface, new SKRectI(5, 5, 6, 6))[0]);
    }

    [Fact]
    public void 平面化到一半又加了圖層_復原之後一層都不少()
    {
        using var doc = new Document(800, 800);
        using var history = new HistoryManager(doc);
        var bottom = new RasterLayer();
        bottom.Surface.Fill(doc.Bounds, SKColors.Red);
        doc.Root.Add(bottom);
        var added = new RasterLayer();
        ChangeDuringComposite(doc, () => LayerCommands.InsertLayer(doc, history, doc.Root, 1, added));

        Assert.True(LayerCommands.Flatten(doc, history));
        Assert.Single(doc.Root.Children);
        history.Undo();
        Assert.Equal(3, doc.Root.Children.Count);
        Assert.Same(added, doc.Root.Children[1]);
        history.Undo(); // 加圖層那一步也還退得回去
        Assert.Equal(2, doc.Root.Children.Count);
        Assert.Null(added.Document);
    }

    [Fact]
    public void 算好的效果直接帶進複本_不必整層再算一次()
    {
        using var doc = new Document(600, 600);
        var layer = Outlined(new SKRectI(100, 100, 300, 300));
        layer.Offset = new SKPointI(30, 40);
        // 暈影跟畫布的位置有關：少帶了「上次對著哪裡算」就會被當成搬過家，整層重算
        layer.SetEffects([.. layer.Effects, LayerEffect.Create(new VignetteEffect())]);
        doc.Root.Add(layer);
        LayerEffectRenderer.RenderAllNow(doc);

        using var frozen = OutputRender.Freeze(doc);
        LayerEffectRenderer.RenderAllNow(frozen);
        var tiles = layer.FxCache.Surface.Tiles;
        Assert.NotEmpty(tiles);
        foreach (var (idx, tile) in tiles)
            Assert.Same(tile, frozen.Root.Children[0].FxCache.Surface.GetTileForRead(idx));
    }

    [Fact]
    public void 效果剛算好又被改過的圖層_合成出來是新的樣子()
    {
        using var doc = new Document(600, 300);
        var changed = Outlined(new SKRectI(50, 50, 100, 100));
        var last = Outlined(new SKRectI(450, 50, 500, 100));
        doc.Root.Add(changed);
        doc.Root.Add(last);

        void ChangeAfterItsTurn(LayerNode rendered) // 輪到最後一層時，前面算好的那層又被畫了一筆
        {
            if (!ReferenceEquals(rendered, last)) return;
            changed.Surface.Fill(new SKRectI(200, 50, 250, 100), SKColors.Red);
            changed.InvalidateAll();
        }
        LayerEffectRenderer.LayerRendered += ChangeAfterItsTurn;
        try
        {
            using var image = Compositor.RenderComposite(doc);
            using var pixels = image.PeekPixels();
            Assert.Equal(SKColors.Red, pixels.GetPixelColor(225, 75));
            Assert.Equal(SKColors.Black, pixels.GetPixelColor(197, 75)); // 新畫的那一筆也有外框
        }
        finally
        {
            LayerEffectRenderer.LayerRendered -= ChangeAfterItsTurn;
        }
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
