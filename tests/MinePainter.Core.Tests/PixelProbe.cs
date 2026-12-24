using System.Runtime.InteropServices;
using MinePainter.Core.Compositing;
using MinePainter.Core.Documents;
using MinePainter.Core.Effects;
using MinePainter.Core.History;
using MinePainter.Core.Layers;
using MinePainter.Core.Selections;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>「新做法 vs 照定義逐點算」的共用工具：每一點都不一樣的圖樣、照文件座標讀寫圖層、整片比對。</summary>
internal static class PixelProbe
{
    /// <summary>premul 像素；方向、位置錯一點就對不上，另外混一些半透明與全透明。</summary>
    public static uint Pattern(int x, int y)
    {
        var a = ((x * 31 + y * 17) & 7) switch { 0 => 0u, 1 => 130u, _ => 255u };
        uint Channel(int value) => (uint)(value & 255) * a / 255;
        return a << 24 | Channel(x) << 16 | Channel(y) << 8 | Channel((x >> 8) * 40 + (y >> 8) * 90);
    }

    /// <summary>用圖樣填滿圖層的一塊（文件座標，可以超出畫布）。</summary>
    public static void Paint(RasterLayer layer, SKRectI rect)
    {
        var pixels = new uint[rect.Width * rect.Height];
        for (var y = 0; y < rect.Height; y++)
        for (var x = 0; x < rect.Width; x++)
            pixels[y * rect.Width + x] = Pattern(rect.Left + x, rect.Top + y);
        lock (layer.Document?.SyncRoot ?? layer)
            BackgroundRemovalCommand.WriteRegion(layer.Surface, OnLayer(layer, rect), pixels);
    }

    /// <summary>圖層的一塊（文件座標），一列接一列。</summary>
    public static uint[] Read(RasterLayer layer, SKRectI rect) =>
        BackgroundRemovalCommand.ReadRegion(layer.Surface, OnLayer(layer, rect));

    private static SKRectI OnLayer(RasterLayer layer, SKRectI rect)
    {
        rect.Offset(-layer.Offset.X, -layer.Offset.Y);
        return rect;
    }

    /// <summary>
    /// 原始像素釋放了沒。同一時間別的測試也可能在存檔、對位（借用的計數是整個行程共用的），
    /// 所以「放手就會釋放」要等得到全部放手的那一刻。
    /// </summary>
    public static bool FreedSoon(SKImage pixels) =>
        SpinWait.SpinUntil(() => pixels.Handle == IntPtr.Zero, TimeSpan.FromSeconds(60));

    public static uint[] Composite(Document doc)
    {
        using var image = Compositor.RenderComposite(doc);
        return Read(image);
    }

    public static uint[] Read(SKImage image)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(image.Width, image.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.True(image.ReadPixels(bitmap.Info, bitmap.GetPixels(), bitmap.RowBytes, 0, 0));
        return MemoryMarshal.Cast<byte, uint>(bitmap.GetPixelSpan()).ToArray();
    }

    /// <summary>整片比對，每個通道各容許差 <paramref name="tolerance"/>。</summary>
    public static void Equal(uint[] expected, uint[] actual, int tolerance = 0)
    {
        Assert.Equal(expected.Length, actual.Length);
        var wrong = 0;
        var first = -1;
        for (var i = 0; i < expected.Length; i++)
        {
            if (Near(expected[i], actual[i], tolerance)) continue;
            if (wrong++ == 0) first = i;
        }
        Assert.True(wrong == 0, wrong == 0 ? "" :
            $"{expected.Length} 點裡有 {wrong} 點不同；第一個在 {first}：應為 {expected[first]:X8}，得到 {actual[first]:X8}");
    }

    /// <summary>平均每個通道差多少。</summary>
    public static double Distance(uint[] a, uint[] b)
    {
        long sum = 0;
        for (var i = 0; i < a.Length; i++)
            for (var shift = 0; shift < 32; shift += 8)
                sum += Math.Abs((int)(a[i] >> shift & 255) - (int)(b[i] >> shift & 255));
        return sum / 4.0 / a.Length;
    }

    private static bool Near(uint a, uint b, int tolerance)
    {
        if (a == b) return true;
        for (var shift = 0; shift < 32; shift += 8)
            if (Math.Abs((int)(a >> shift & 255) - (int)(b >> shift & 255)) > tolerance) return false;
        return true;
    }

    public static SelectionMask Circle(SKRectI canvas, float x, float y, float radius)
    {
        using var path = new SKPath();
        path.AddCircle(x, y, radius);
        return SelectionMask.FromPath(path, canvas);
    }

    /// <summary>
    /// 把整份文件搬動時容易漏掉的東西湊在一份裡：超出畫布的內容、圖層與群組的遮色片、
    /// 帶遮罩的效果（一個套完之後圖層又搬過，一個在群組上）。效果用負片：一點對一點，沒有方向性。
    /// </summary>
    public static void AddMaskedScene(Document doc)
    {
        var bounds = doc.Bounds;
        LayerEffect Negative(float x, float y, float radius) => LayerEffect.Create(
            new AdjustmentEffect(new Adjustments.InvertAdjustment()), Circle(bounds, x, y, radius).Mask);

        var moved = (RasterLayer)doc.ActiveLayer!;
        Paint(moved, new SKRectI(-120, -90, bounds.Width + 60, bounds.Height + 130));
        var inner = new RasterLayer { Name = "群組裡", Offset = new SKPointI(33, -45) };
        Paint(inner, new SKRectI(60, 20, bounds.Width - 90, bounds.Height - 30));
        var group = new GroupLayer { Name = "群組", Opacity = 0.6f };
        var alpha = new byte[300 * 200];
        for (var i = 0; i < alpha.Length; i++) alpha[i] = (byte)(i % 300 + i / 300);

        lock (doc.SyncRoot)
        {
            moved.SetEffects([Negative(230, 180, 140) with { MaskAnchor = moved.Offset }]);
            moved.Offset = new SKPointI(moved.Offset.X + 41, moved.Offset.Y - 19);
            moved.Mask = new LayerMask(SKRectI.Create(90, 70, 300, 200), alpha, 220);
            inner.SetEffects([Negative(300, 160, 110) with { MaskAnchor = inner.Offset }]);
            group.Add(inner);
            group.SetEffects([Negative(150, 260, 120) with { MaskAnchor = SKPointI.Empty }]);
            group.Mask = new LayerMask(SKRectI.Create(140, 40, 200, 300), alpha, 128);
            doc.Root.Add(group);
        }
    }
}
