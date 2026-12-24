using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using MinePainter.Core.Compositing;
using MinePainter.Core.Documents;
using MinePainter.Core.Layers;
using SkiaSharp;

namespace MinePainter.App.Rendering;

/// <summary>
/// 圖層縮圖：介面執行緒只登記「這個框要顯示哪個節點」，抄內容與畫圖都在一條背景執行緒，畫好才換上去。
/// 要不要重畫看內容（<see cref="LayerThumbnailScene"/>），所以呼叫端不必知道哪一層變了 —— 有疑問就整排都問。
/// </summary>
public static class LayerThumbnail
{
    /// <summary>某個節點在某個尺寸的縮圖。跟著節點走：列重建、圖層復原回來時先拿得到舊的那張。</summary>
    private sealed class Shown
    {
        public LayerThumbnailScene? Scene; // 上次畫的是什麼內容（只有背景執行緒碰）
        public WriteableBitmap? Bitmap;    // 只有介面執行緒碰
    }

    private readonly record struct Request(
        Image Target, Document Doc, LayerNode Node, int Width, int Height, Shown Shown, Dispatcher Ui);

    private static readonly ConditionalWeakTable<LayerNode, Dictionary<(int, int), Shown>> Cache = new();
    private static readonly HashSet<Request> Waiting = new(); // 佇列裡有誰；兩者都由它當鎖
    private static readonly Queue<Request> Order = new();

    /// <summary>畫布上正按著滑鼠嗎（背景執行緒會問）。這段時間不畫縮圖 —— 那是在跟筆刷搶 CPU 與文件鎖 —— 放開後補一次。</summary>
    public static Func<bool> GestureActive { get; set; } = () => false;

    static LayerThumbnail() => new Thread(Loop) { Name = "MinePainter.Thumbnails", IsBackground = true }.Start();

    /// <summary>介面執行緒呼叫：讓 <paramref name="target"/> 顯示這個節點現在的樣子。</summary>
    public static void Show(Image target, Document doc, LayerNode node, int width, int height)
    {
        var sizes = Cache.GetOrCreateValue(node);
        if (!sizes.TryGetValue((width, height), out var shown)) sizes[(width, height)] = shown = new Shown();
        if (shown.Bitmap != null) target.Source = shown.Bitmap;

        var request = new Request(target, doc, node, width, height, shown, Dispatcher.UIThread);
        lock (Waiting)
        {
            if (!Waiting.Add(request)) return; // 還沒輪到：輪到時抄的就是最新的內容，不必再排
            Order.Enqueue(request);
            Monitor.Pulse(Waiting);
        }
    }

    private static void Loop()
    {
        while (true)
        {
            lock (Waiting)
                while (Order.Count == 0) Monitor.Wait(Waiting);
            while (GestureActive()) Thread.Sleep(30);

            Request request;
            lock (Waiting)
            {
                request = Order.Dequeue();
                Waiting.Remove(request);
            }
            try
            {
                Refresh(request);
            }
            catch (Exception ex)
            {
                // 丟回介面執行緒，跟其他沒人接的例外一樣進 crash.log；這條執行緒要活著，不然之後的縮圖全都不動
                request.Ui.Post(() => ExceptionDispatchInfo.Throw(ex));
            }
        }
    }

    private static void Refresh(Request request)
    {
        var (target, doc, node, width, height, shown, ui) = request;
        uint[]? pixels = null;
        using (var scene = LayerThumbnailScene.Capture(doc, node, shown.Scene))
        {
            if (scene != null)
            {
                pixels = Render(scene, width, height);
                shown.Scene = scene; // tile 出了這個區塊就放掉，留下的清單拿來跟下一次比
            }
        }
        // 沒重畫也要換一次：要求排隊的時候，這個節點的上一張可能還在往介面執行緒的路上
        ui.Post(() =>
        {
            if (pixels != null) shown.Bitmap = PresetPreview.ToBitmap(pixels, width, height);
            target.Source = shown.Bitmap;
        }, DispatcherPriority.Background);
    }

    private static unsafe uint[] Render(LayerThumbnailScene scene, int width, int height)
    {
        var pixels = new uint[width * height];
        fixed (uint* address = pixels)
        {
            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(info, (IntPtr)address, width * 4);
            LayerThumbnailRenderer.Draw(surface.Canvas, scene, width, height);
            surface.Canvas.Flush();
        }
        return pixels;
    }
}
