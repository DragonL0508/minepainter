using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using MinePainter.App.Rendering;
using MinePainter.Core.Documents;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using SkiaSharp;
using Xunit;

namespace MinePainter.App.Tests;

/// <summary>縮圖在背景畫：介面執行緒只登記，內容沒變的不重畫，手勢進行中先讓路。</summary>
public class LayerThumbnailSchedulerTests
{
    private static void Until(Func<bool> done, string otherwise)
    {
        var deadline = Environment.TickCount64 + 10_000;
        while (!done())
        {
            Assert.True(Environment.TickCount64 < deadline, otherwise);
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
    }

    /// <summary>排隊的都處理完、換上去了：同一條執行緒依序做，排在最後的記號出現就代表前面的都好了。</summary>
    private static void Drain()
    {
        using var doc = new Document(8, 8);
        var marker = new Image();
        LayerThumbnail.Show(marker, doc, doc.Root, 4, 4);
        Until(() => marker.Source != null, "縮圖執行緒沒有在動");
    }

    private static IImage? Shown(Image image, Document doc, LayerNode node)
    {
        LayerThumbnail.Show(image, doc, node, 48, 38);
        Drain();
        return image.Source;
    }

    [AvaloniaFact]
    public void 內容沒變不重畫_變了才換新的_重建的列立刻有舊圖()
    {
        using var doc = ImageCodec.CreateBlankDocument(600, 400, SKColors.Red);
        var layer = (RasterLayer)doc.ActiveLayer!;
        var image = new Image();

        var first = Shown(image, doc, layer);
        Assert.NotNull(first);
        Assert.Same(first, Shown(image, doc, layer));

        lock (doc.SyncRoot) layer.Surface.Fill(new SKRectI(0, 0, 50, 50), SKColors.Blue);
        var second = Shown(image, doc, layer);
        Assert.NotNull(second);
        Assert.NotSame(first, second);

        var rebuilt = new Image(); // 面板結構一變，列就整批重建
        LayerThumbnail.Show(rebuilt, doc, layer, 48, 38);
        Assert.Same(second, rebuilt.Source); // 還沒輪到它畫就有圖：不閃空白
        Drain();
        Assert.Same(second, rebuilt.Source);
    }

    [AvaloniaFact]
    public void 手勢進行中不畫_放開後補上最新的()
    {
        using var doc = ImageCodec.CreateBlankDocument(600, 400, SKColors.Red);
        var layer = (RasterLayer)doc.ActiveLayer!;
        var image = new Image();
        var before = Shown(image, doc, layer);
        var pressed = true;
        LayerThumbnail.GestureActive = () => Volatile.Read(ref pressed);
        try
        {
            lock (doc.SyncRoot) layer.Surface.Fill(new SKRectI(0, 0, 50, 50), SKColors.Blue);
            LayerThumbnail.Show(image, doc, layer, 48, 38);
            Thread.Sleep(200);
            Dispatcher.UIThread.RunJobs();
            Assert.Same(before, image.Source);

            Volatile.Write(ref pressed, false);
            Until(() => !ReferenceEquals(before, image.Source), "放開之後沒有補畫");
        }
        finally
        {
            LayerThumbnail.GestureActive = () => false;
        }
    }

    /// <summary>圖多大、背景在忙什麼都不關介面執行緒的事：要一張縮圖只是登記，連文件鎖都不碰。</summary>
    [AvaloniaFact]
    public async Task 要縮圖的時候不等文件鎖()
    {
        using var doc = ImageCodec.CreateBlankDocument(8000, 4501, SKColors.Red);
        using var held = new ManualResetEventSlim();
        using var asked = new ManualResetEventSlim();
        var holder = Task.Run(() =>
        {
            lock (doc.SyncRoot)
            {
                held.Set();
                return asked.Wait(TimeSpan.FromSeconds(10));
            }
        });
        held.Wait();
        var image = new Image();
        LayerThumbnail.Show(image, doc, doc.Root, 48, 38);
        asked.Set();

        Assert.True(await holder, "介面執行緒在等文件鎖");
        Drain();
        Assert.NotNull(image.Source);
    }
}
