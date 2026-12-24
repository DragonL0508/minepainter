using System.Runtime.InteropServices;
using MinePainter.Core.Compositing;
using MinePainter.Core.Documents;
using MinePainter.Core.Effects;
using MinePainter.Core.History;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Selections;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using MinePainter.Core.Vectors;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>
/// 按下複製只拍快照，影像之後才在背景畫：這中間圖怎麼改，複製到的都要是按下當時的樣子。
/// </summary>
public class CopySnapshotTests
{
    private const int Width = 700, Height = 500;

    /// <summary>群組裡一張位移過、上面有字的半透明圖，和一層帶外框的文字；效果都還沒算。</summary>
    private static EditorSession NewScene()
    {
        var session = new EditorSession(ImageCodec.CreateBlankDocument(Width, Height, SKColors.White));
        var doc = session.Document;
        var group = new GroupLayer { Name = "群組" };
        var art = new RasterLayer { Name = "圖", Offset = new SKPointI(-30, 45) };
        art.Surface.Fill(new SKRectI(60, 10, 420, 330), new SKColor(220, 40, 40, 180));
        var text = new RasterLayer { Name = "字" };
        lock (doc.SyncRoot)
        {
            group.Add(art);
            group.Add(text);
            doc.Root.Add(group);
            art.AddElement(new TextElement // 橫跨好幾格，還超出像素的範圍
            {
                Text = "Wg", Position = new SKPoint(200, 240), FontSize = 160, Color = new SKColor(0, 120, 60, 200),
            });
            text.AddElement(new TextElement
            {
                Text = "AB", Position = new SKPoint(200, 150), FontSize = 90, Color = SKColors.Blue,
            });
            text.SetEffects([LayerEffect.Create(new ObjectOutlineEffect { Width = 4 })]);
        }
        return session;
    }

    private static SKBitmap Render(CopySnapshot snapshot) =>
        snapshot.Render() ?? throw new InvalidOperationException("記憶體不夠");

    private static SKBitmap Output(Document doc)
    {
        using var image = OutputRender.Render(doc);
        return SKBitmap.FromImage(image);
    }

    private static void AssertSame(SKBitmap expected, SKBitmap actual, string what)
    {
        Assert.Equal(expected.Info.Size, actual.Info.Size);
        Assert.True(expected.GetPixelSpan().SequenceEqual(actual.GetPixelSpan()), what);
    }

    [Fact]
    public void 剪下_影像還沒畫圖層就清掉了_複製到的仍是原本的內容()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(Width, Height, SKColors.White));
        var layer = (RasterLayer)session.Document.ActiveLayer!;
        lock (session.Document.SyncRoot) layer.Surface.Fill(new SKRectI(100, 100, 300, 300), SKColors.Red);
        using var path = new SKPath();
        path.AddRect(SKRect.Create(50, 60, 400, 300));
        session.Selection = SelectionMask.FromPath(path, session.Document.Bounds);

        using var snapshot = CopySnapshot.OfActiveLayer(session)!;
        EditCommands.EraseSelection(session);
        using (var cleared = ImageCommands.ReadRegion(layer.Surface, new SKRectI(110, 110, 111, 111)))
            Assert.Equal(0, cleared.GetPixel(0, 0).Alpha); // 前置：圖層真的清掉了
        using var pixels = Render(snapshot);

        Assert.Equal(new SKPointI(50, 60), snapshot.Origin);
        Assert.Equal(new SKSizeI(400, 300), snapshot.Size);
        Assert.Equal(SKColors.Red, pixels.GetPixel(110 - 50, 110 - 60));
        Assert.Equal(SKColors.White, pixels.GetPixel(5, 5));
    }

    [Theory]
    [InlineData("圖")]
    [InlineData("字")]
    [InlineData("群組")]
    [InlineData("合併的影像")]
    public void 拍完之後圖層被改掉_分頁也關了_畫出來的還是按下當時的樣子(string what)
    {
        var session = NewScene();
        var doc = session.Document;
        doc.ActiveLayer = doc.Descendants().FirstOrDefault(node => node.Name == what);
        CopySnapshot Take() => what == "合併的影像" ? CopySnapshot.OfDocument(doc) : CopySnapshot.OfActiveLayer(session)!;

        using var first = Take();
        using var expected = Render(first); // 什麼都還沒改
        Assert.True(expected.GetPixelSpan().IndexOfAnyExcept((byte)0) >= 0, "對照組是空的，這個測試沒有測到東西");

        using var snapshot = Take();
        lock (doc.SyncRoot)
        {
            foreach (var layer in doc.Descendants().OfType<RasterLayer>().ToList())
            {
                layer.Surface.Fill(new SKRectI(-100, -100, Width, Height), SKColors.Black);
                layer.SetEffects([]);
                foreach (var element in layer.Elements.ToList()) layer.RemoveElement(element.Id);
                layer.Offset = new SKPointI(7, 7);
            }
        }
        session.Dispose();

        using var actual = Render(snapshot);
        AssertSame(expected, actual, $"{what}：複製到的混進了之後才改的內容");
    }

    /// <summary>
    /// 複製是逐格平行畫的，要跟整塊照順序合成的一樣；
    /// 節點自己的不透明度與混合模式是它跟底下那些層的關係，不跟著複製走。
    /// </summary>
    [Theory]
    [InlineData("圖")]
    [InlineData("群組")]
    public void 複製圖層與群組_跟整塊照順序合成的逐位元相同(string what)
    {
        using var session = NewScene();
        var doc = session.Document;
        var group = doc.Root.Children.OfType<GroupLayer>().Single();
        var node = doc.Descendants().First(n => n.Name == what);
        LayerEffectRenderer.RenderAllNow(doc, Compositor.StaticGroupSourceLocked);
        uint[] expected;
        lock (doc.SyncRoot)
        {
            if (node != group) // 一層的樣子＝群組裡只剩它
                foreach (var other in group.Children) other.IsVisible = other == node;
            expected = Compositor.StaticGroupSourceLocked(group, doc.Bounds);
            (node.Opacity, node.BlendMode) = (0.4f, BlendMode.Multiply);
        }
        doc.ActiveLayer = node;

        using var snapshot = CopySnapshot.OfActiveLayer(session)!;
        using var actual = Render(snapshot);

        Assert.True(MemoryMarshal.AsBytes<uint>(expected).SequenceEqual(actual.GetPixelSpan()), $"{what}：複製到的跟畫面上的不一樣");
    }

    [Fact]
    public void 效果已經算好的_複製時共用那份_不再算一次()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(Width, Height, SKColors.Transparent));
        var doc = session.Document;
        var layer = (RasterLayer)doc.ActiveLayer!;
        layer.Name = Guid.NewGuid().ToString(); // 事件是全域的：靠名字認出是這一層（複本沿用原名）
        lock (doc.SyncRoot)
        {
            layer.Surface.Fill(new SKRectI(100, 100, 300, 250), SKColors.Red);
            layer.SetEffects([LayerEffect.Create(new ObjectOutlineEffect { Width = 6 })]);
        }
        LayerEffectRenderer.RenderLayerNow(doc, layer);
        lock (doc.SyncRoot) Assert.True(layer.FxCache.UpToDate, "前置：效果快取要先算好");

        var renders = 0;
        void Count(LayerNode node)
        {
            // 原本那一層剛才算好的通知可能晚一步才到，那不算
            if (node != layer && node.Name == layer.Name) Interlocked.Increment(ref renders);
        }
        LayerEffectRenderer.LayerRendered += Count;
        try
        {
            using var snapshot = CopySnapshot.OfActiveLayer(session)!;
            using var actual = Render(snapshot);
            Assert.Equal(0, renders);
            using var shown = MaskedCopy.Render(layer.FxCache.Surface, layer.Offset, doc.Bounds, null)!;
            AssertSame(shown, actual, "複製到的不是畫面上那份算好的效果");
        }
        finally
        {
            LayerEffectRenderer.LayerRendered -= Count;
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)] // 快速模式：要的是輸出解析度的圖，不是畫布上的代理
    public void 合併的影像跟輸出的一模一樣(int outputScale)
    {
        using var session = NewScene();
        var doc = session.Document;
        doc.SetOutputSize(Width * outputScale, Height * outputScale);
        using var expected = Output(doc);

        using var snapshot = CopySnapshot.OfDocument(doc);
        Assert.Equal(new SKSizeI(Width * outputScale, Height * outputScale), snapshot.Size);
        using var actual = Render(snapshot);
        AssertSame(expected, actual, "複製到的合併影像跟輸出的不一樣");
    }

    [Fact]
    public void 快速模式_拍完之後原圖被丟掉_影像仍從原圖畫()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(128, 128, SKColors.Transparent));
        var doc = session.Document;
        doc.SetOutputSize(512, 512);
        using var original = new SKBitmap(new SKImageInfo(512, 512, SKColorType.Bgra8888, SKAlphaType.Premul));
        for (var y = 0; y < 512; y++)
        for (var x = 0; x < 512; x++)
            original.SetPixel(x, y, new SKColor((byte)x, (byte)y, (byte)(x ^ y)));
        var layer = ImageCommands.ImportImageLayer(session, original, "圖");
        using var expected = Output(doc);

        using var snapshot = CopySnapshot.OfDocument(doc);
        LayerPixelSource source;
        lock (doc.SyncRoot) source = layer.TakePixelSource()!;
        source.Dispose(); // 影像還沒畫，使用者就又變形了一次、或關了分頁
        Assert.True(source.Pixels.Handle != IntPtr.Zero, "還有人要畫的原圖被釋放了：讀它是原生層直接當掉");

        using var actual = Render(snapshot);
        AssertSame(expected, actual, "複製到的不是從原圖畫的");
    }
}
