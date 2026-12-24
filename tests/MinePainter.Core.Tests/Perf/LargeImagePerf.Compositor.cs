using System.Diagnostics;
using MinePainter.Core.Compositing;
using MinePainter.Core.History;
using MinePainter.Core.Layers;
using MinePainter.Core.Tools;
using Xunit;

namespace MinePainter.Core.Tests.Perf;

public sealed partial class LargeImagePerf
{
    [Fact]
    public void CompositorOps() => Run("合成器", () => Scene(FullCanvasRecomposite));

    private void FullCanvasRecomposite()
    {
        // 這一項的兩個數字要從同一個起點算（session 一建好合成器就開工了），所以不走 Measure
        var sw = Stopwatch.StartNew();
        using var s = NewSession(PhotoDocument());
        s.Compositor.OnDemand = false; // 這裡量的就是整份文件重新合成：GPU 畫不出來時的退路
        var created = sw.Elapsed.TotalMilliseconds;
        WaitForCanvas(s);
        Write("開新相片文件（複製像素＋new EditorSession）", Ms(created));
        Write("開新相片文件 →畫布合成完成", Ms(sw.Elapsed.TotalMilliseconds));

        var doc = s.Document;
        var photo = (RasterLayer)doc.ActiveLayer!;
        Recomposite(s, photo, "整個畫布失效後重新合成（1 層）");

        Must(LayerCommands.DuplicateNode(doc, s.History, photo) is RasterLayer, "複製不了");
        LayerCommands.SetOpacity(doc, s.History, doc.Root.Children[^1], 0.5f);
        WaitForCanvas(s);
        Recomposite(s, photo, "整個畫布失效後重新合成（2 層，上層 50%）");

        // 合成器忙的時候 UI 執行緒要等多久才拿得到文件鎖：手勢卡不卡，最後都卡在這一下
        photo.Invalidate(doc.Bounds);
        MeasureSteps("合成中 UI 執行緒等文件鎖（2 層，每 8 ms 取一次）", 150, _ =>
        {
            lock (doc.SyncRoot)
            {
            }
        });
        WaitForCanvas(s);

        Measure(s, "Compositor.RenderComposite（同步合成整張，匯出用；2 層）", () => Compositor.RenderComposite(doc).Dispose());
    }

    private void Recomposite(EditorSession s, RasterLayer layer, string op)
    {
        var compositor = s.Compositor;
        var tiles = compositor.TilesRendered;
        var busy = compositor.RenderTime;
        compositor.TakeMaxBatchLockMs(); // 歸零：只看這一趟

        if (!Measure(s, op, () => layer.Invalidate(s.Document.Bounds), Wait.Canvas)) return;
        Note($"{op}：合成 {compositor.TilesRendered - tiles} 格、各批耗時合計 " +
             $"{Ms((compositor.RenderTime - busy).TotalMilliseconds)} ms、單批握住文件鎖最久 {Ms(compositor.TakeMaxBatchLockMs())} ms");
    }
}
