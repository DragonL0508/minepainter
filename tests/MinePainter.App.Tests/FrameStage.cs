using MinePainter.App.Rendering;
using MinePainter.Core.Documents;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.App.Tests;

/// <summary>一個 640×480 的檢視區：走真正上屏的那條路（畫面快取、取鎖、上傳預算）畫一幀，把螢幕上的像素拿回來比。</summary>
internal sealed unsafe class FrameStage : IDisposable
{
    public const int Width = 640, Height = 480;
    private static readonly SKImageInfo Info = new(Width, Height, SKColorType.Bgra8888, SKAlphaType.Premul);

    private readonly SKSurface _screen = SKSurface.Create(Info);
    private long _content;

    public GpuLayerRenderer Renderer { get; } = new();

    /// <summary>view 座標→螢幕：視窗裡的位移與顯示器縮放。</summary>
    public SKMatrix ToDevice { get; init; } = SKMatrix.Identity;

    /// <summary>開一份編輯中的文件。合成器的 worker 停掉：它會跟畫面搶文件鎖，這裡要的是「誰握著鎖」由測試決定。</summary>
    public static EditorSession Open(Document doc)
    {
        var session = new EditorSession(doc) { LiveElementRendering = true };
        session.Compositor.StopRendering();
        return session;
    }

    /// <summary>畫一幀，回傳螢幕上的像素（premul BGRA）。</summary>
    /// <param name="changed">false＝內容序號沿用上一幀的（螞蟻線在走、滑鼠只是經過）。</param>
    public uint[] Frame(EditorSession session, ViewportTransform viewport, bool changed = true,
        long budget = long.MaxValue, Func<SKCanvas, int>? drawTiles = null)
    {
        if (changed) _content++;
        var canvas = _screen.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.SetMatrix(ToDevice);
        Renderer.DrawFrame(canvas, session, new SKSize(Width, Height), viewport, _content, null, SKFilterQuality.None,
            drawTiles ?? (_ => 0), budget);
        canvas.ResetMatrix();
        return Read(_screen);
    }

    /// <summary>對照組：在空白的螢幕上照視口直接畫，夾在檢視區與畫布以內。</summary>
    public static uint[] OnScreen(Document doc, ViewportTransform viewport, Action<SKCanvas> draw, SKMatrix? toDevice = null)
    {
        using var screen = SKSurface.Create(Info);
        var canvas = screen.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.SetMatrix(toDevice ?? SKMatrix.Identity);
        canvas.ClipRect(SKRect.Create(Width, Height));
        canvas.Translate((float)viewport.OffsetX, (float)viewport.OffsetY);
        canvas.Scale((float)viewport.Scale);
        canvas.ClipRect(SKRect.Create(doc.Width, doc.Height));
        draw(canvas);
        return Read(screen);
    }

    /// <summary>對照組：新的 renderer 直接把圖層畫在螢幕上，不經畫面快取、不分幾幀補。沒有棋盤格，只能跟底色不透明的文件比。</summary>
    public static uint[] Direct(EditorSession session, ViewportTransform viewport, SKMatrix? toDevice = null) =>
        OnScreen(session.Document, viewport, canvas =>
        {
            using var renderer = new GpuLayerRenderer();
            var scale = viewport.Scale * (toDevice?.ScaleX ?? 1);
            lock (session.Document.SyncRoot)
                Assert.True(renderer.TryDraw(canvas, session, session.Document.Bounds, scale), renderer.LastError);
        }, toDevice);

    /// <summary>兩個像素差最多的那個通道差多少。</summary>
    public static int Difference(uint a, uint b)
    {
        var worst = 0;
        for (var shift = 0; shift < 32; shift += 8)
            worst = Math.Max(worst, Math.Abs((int)((a >> shift) & 0xFF) - (int)((b >> shift) & 0xFF)));
        return worst;
    }

    /// <summary>逐像素比；<paramref name="where"/> 給了就只看那些。</summary>
    public static void Same(uint[] expected, uint[] actual, int tolerance = 0, Func<int, bool>? where = null)
    {
        int count = 0, first = 0, worst = 0;
        for (var i = 0; i < expected.Length; i++)
        {
            if (where != null && !where(i)) continue;
            var difference = Difference(expected[i], actual[i]);
            if (difference <= tolerance) continue;
            if (count++ == 0) first = i;
            worst = Math.Max(worst, difference);
        }
        Assert.True(count == 0, $"{count} 個像素不一樣（最多差 {worst}）；第一個在 ({first % Width},{first / Width})：" +
                                $"該是 {expected[first]:X8}，實際 {actual[first]:X8}");
    }

    /// <summary>另一條執行緒正握著文件鎖（合成、存檔、套效果都會）的時候做一件事。這件事要是等那個鎖，測試就會卡死。</summary>
    public static void WhileLocked(EditorSession session, Action action)
    {
        using var held = new ManualResetEventSlim();
        using var done = new ManualResetEventSlim();
        var holder = new Thread(() =>
        {
            lock (session.Document.SyncRoot)
            {
                held.Set();
                done.Wait();
            }
        }) { IsBackground = true };
        holder.Start();
        held.Wait();
        try
        {
            action();
        }
        finally
        {
            done.Set();
            holder.Join();
        }
    }

    private static uint[] Read(SKSurface surface)
    {
        surface.Canvas.Flush();
        var pixels = new uint[Width * Height];
        fixed (uint* p = pixels) Assert.True(surface.ReadPixels(Info, (IntPtr)p, Width * 4, 0, 0));
        return pixels;
    }

    public void Dispose()
    {
        Renderer.Dispose();
        _screen.Dispose();
    }
}
