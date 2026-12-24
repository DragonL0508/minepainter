using MinePainter.Core.Selections;
using MinePainter.Core.Tiles;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>螞蟻線與淡藍底的影像：以整個 word 算出來的，要跟逐像素照定義找的一模一樣，不管縮放幾倍、停在半個像素上。</summary>
public class SelectionRasterTests
{
    private const double Sliver = 1e-3;

    /// <summary>零碎的選取：跨格、含負座標（貼上比畫布大的影像時選取會超出畫布），有整片滿的、有洞、有散點。</summary>
    private static SelectionMask Speckled()
    {
        var random = new Random(7);
        var surface = new MaskSurface();
        for (var y = -40; y < 290; y++)
        for (var x = -70; x < 330; x++)
        {
            // 左上整片滿、右邊一半一半、下面零星的洞
            var hole = x < 90 && y < 60 ? 0 : x > 200 ? 0.5 : 0.04;
            if (random.NextDouble() < hole) continue;
            surface.GetForWrite(TileIndex.FromPixel(x, y)).Alpha[(y & 255) * 256 + (x & 255)] = (byte)random.Next(128, 256);
        }
        return SelectionMask.FromMaskSurface(surface)!;
    }

    private static SelectionMask Rect(int left, int top, int right, int bottom)
    {
        using var path = new SKPath();
        path.AddRect(new SKRect(left, top, right, bottom));
        return SelectionMask.FromPath(path, new SKRectI(-1000, -1000, 5000, 5000));
    }

    /// <summary>一個裝置像素在一個方向上蓋到遮罩的 [first, last]；cut＝有一部分在裁切範圍外。</summary>
    private static (int First, int Last, bool Cut) Covered(int pixel, float scale, float translate, float? from, float? to)
    {
        double low = from ?? double.NegativeInfinity, high = to ?? double.PositiveInfinity;
        if (pixel + 1 <= low + Sliver || pixel >= high - Sliver) return (0, -1, true);
        return ((int)Math.Floor((Math.Max(pixel, low) + Sliver - translate) / scale),
            (int)Math.Ceiling((Math.Min(pixel + 1, high) - Sliver - translate) / scale) - 1,
            pixel < low - Sliver || pixel + 1 > high + Sliver);
    }

    /// <summary>
    /// 照定義逐像素找。沾到＝蓋到的範圍裡有選到的；滿＝全部選到、而且沒被裁到。
    /// 線以內＝滿，而且線寬以內的鄰居都沾到；線＝沾到但不在線以內。
    /// </summary>
    private static unsafe void AssertMatchesDefinition(SelectionMask mask, SKMatrix toDevice, SKRectI device,
        int thickness, SKRect? clip = null)
    {
        var padded = SKRectI.Inflate(device, thickness, thickness);
        var touched = new bool[padded.Width, padded.Height];
        var full = new bool[padded.Width, padded.Height];
        for (var y = 0; y < padded.Height; y++)
        {
            var (top, bottom, cutY) = Covered(padded.Top + y, toDevice.ScaleY, toDevice.TransY, clip?.Top, clip?.Bottom);
            for (var x = 0; x < padded.Width; x++)
            {
                var (left, right, cutX) = Covered(padded.Left + x, toDevice.ScaleX, toDevice.TransX, clip?.Left, clip?.Right);
                bool some = false, every = left <= right && top <= bottom && !cutX && !cutY;
                for (var v = top; v <= bottom; v++)
                for (var u = left; u <= right; u++)
                {
                    var selected = mask.CoverageAt(u, v) >= 128;
                    some |= selected;
                    every &= selected;
                }
                (touched[x, y], full[x, y]) = (some, every);
            }
        }

        // 先填別的值、尾巴多留一段：每個像素都要寫到，又一個位元組都不能寫出界。
        // Skia 的點陣圖最後一列沒有補白，多寫的那幾個位元組弄壞的是別人的記憶體（2026-12-24 測試行程整個當掉）
        const byte untouched = 1;
        var size = device.Width * device.Height;
        var images = new[] { new byte[size + 64], new byte[size + 64], new byte[size + 64] };
        foreach (var image in images) Array.Fill(image, untouched);
        var (edge, slash, inside) = (images[0], images[1], images[2]);
        bool slanted;
        fixed (byte* edgePixels = edge, slashPixels = slash, insidePixels = inside)
            slanted = SelectionRaster.Edges(mask, toDevice, device, thickness, clip,
                (IntPtr)edgePixels, (IntPtr)slashPixels, (IntPtr)insidePixels);
        Assert.DoesNotContain(images, image => image.AsSpan(size).ContainsAnyExcept(untouched)); // 寫出界
        Assert.Equal(slash.AsSpan(0, size).ContainsAnyExcept((byte)0), slanted);

        for (var y = 0; y < device.Height; y++)
        for (var x = 0; x < device.Width; x++)
        {
            var core = full[x + thickness, y + thickness];
            for (var dy = 0; dy <= 2 * thickness; dy++)
            for (var dx = 0; dx <= 2 * thickness; dx++)
                core &= touched[x + dx, y + dy];
            var want = (touched[x + thickness, y + thickness] && !core ? 255 : 0, core ? 255 : 0);
            var at = y * device.Width + x;
            var got = (edge[at] + slash[at], (int)inside[at]); // 一個像素的線只在其中一張
            if (want != got) Assert.Fail($"裝置像素 ({device.Left + x},{device.Top + y}) 的（線, 線以內）應為 {want}，得到 {got}");
        }
    }

    [Theory]
    [InlineData(1f, 0f, 0f, 1)]
    [InlineData(1f, 13.4f, -7.7f, 1)]   // 停在半個像素上
    [InlineData(1f, 5f, 3f, 2)]         // 高解析度螢幕：線寬兩個實際像素
    [InlineData(0.1f, 30.3f, 20.6f, 1)]
    [InlineData(0.37f, 11.9f, 8.2f, 1)]
    [InlineData(0.73f, -20.5f, 9.1f, 2)]
    [InlineData(1.5f, -31.2f, 17.9f, 1)]
    [InlineData(3.3f, -400.4f, -60.6f, 2)]
    [InlineData(8f, -900f, -300f, 1)]
    [InlineData(40f, -3600.7f, -2350.2f, 2)]
    public void 邊線跟逐像素照定義找的一樣(float scale, float x, float y, int thickness)
    {
        // 視窗故意不對齊、寬度不是 64 的倍數，選取有一部分在視窗外
        AssertMatchesDefinition(Speckled(), SKMatrix.CreateScaleTranslation(scale, scale, x, y),
            new SKRectI(-5, -9, 208, 137), thickness);
    }

    /// <summary>拖曳中的選取：兩個方向的倍率不同，而且只剩畫布內那一塊。</summary>
    [Theory]
    [InlineData(1f, 1f, 20f, 10f, 30f, 25f, 150f, 120f)]
    [InlineData(0.6f, 1.7f, 12.3f, -30.2f, 10.4f, 5.5f, 140.7f, 99.3f)]
    [InlineData(5f, 2.5f, -200f, -90f, -40.5f, 0f, 170.5f, 200f)]
    public void 手勢途中_套上矩陣並裁到畫布(float sx, float sy, float x, float y, float left, float top, float right, float bottom)
    {
        AssertMatchesDefinition(Speckled(), SKMatrix.CreateScaleTranslation(sx, sy, x, y),
            new SKRectI(0, 0, 193, 130), 1, new SKRect(left, top, right, bottom));
    }

    /// <summary>8 倍檢視下，選取 [10,30) 的線要正好是裝置像素 80 與 239 那兩欄：貼著邊界、在選取裡面、一個像素寬。</summary>
    [Fact]
    public unsafe void 矩形的線貼著選取邊界的裡面()
    {
        var device = new SKRectI(0, 0, 320, 320);
        var edge = new byte[320 * 320];
        fixed (byte* pixels = edge, slash = new byte[edge.Length])
            SelectionRaster.Edges(Rect(10, 12, 30, 25), SKMatrix.CreateScale(8, 8), device, 1, null,
                (IntPtr)pixels, (IntPtr)slash, IntPtr.Zero);

        for (var y = 0; y < 320; y++)
        for (var x = 0; x < 320; x++)
        {
            var onLine = x is >= 80 and <= 239 && y is >= 96 and <= 199 && (x is 80 or 239 || y is 96 or 199);
            Assert.True(edge[y * 320 + x] == (onLine ? 255 : 0), $"({x},{y})");
        }
    }

    /// <summary>
    /// 往「/」走的邊另放一張，讓畫面端換一個方向的條紋畫；「\」、橫、直的邊與矩形的角都不換。
    /// 矩形的邊與角落在格子裡的每一個位置都要試：換了的話，拉選取框時螞蟻線會一格一格地跳。
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public unsafe void 只有往右上走的斜邊另放一張(int thickness)
    {
        bool AnySlash(SelectionMask mask, int left, int top)
        {
            fixed (byte* edge = new byte[64 * 64], slash = new byte[64 * 64])
                return SelectionRaster.Edges(mask, SKMatrix.CreateScale(1, 1), SKRectI.Create(left, top, 64, 64), thickness, null,
                    (IntPtr)edge, (IntPtr)slash, IntPtr.Zero);
        }

        static SelectionMask Triangle(SKPoint a, SKPoint b, SKPoint c)
        {
            using var path = new SKPath();
            path.AddPoly([a, b, c]);
            return SelectionMask.FromPath(path, new SKRectI(0, 0, 100, 100));
        }

        foreach (var rect in new[] { Rect(0, 0, 37, 21), Rect(0, 0, 9, 5) })
            for (var y = 0; y < SelectionRaster.Cell; y++)
            for (var x = 0; x < SelectionRaster.Cell; x++)
                Assert.False(AnySlash(rect, -x, -y), $"矩形 {rect.Bounds} 放在 ({x},{y})");
        Assert.True(AnySlash(Triangle(new SKPoint(5, 55), new SKPoint(55, 5), new SKPoint(55, 55)), 0, 0));
        Assert.False(AnySlash(Triangle(new SKPoint(5, 5), new SKPoint(55, 55), new SKPoint(5, 55)), 0, 0));
    }

    /// <summary>縮小到一個像素裡好幾格都是洞：線會連成一片，但選取外面不能沾到，也不能漏掉只有一個像素的選取。</summary>
    [Fact]
    public unsafe void 縮小很多_孤立的一個像素也看得到()
    {
        var single = Rect(503, 207, 504, 208);
        var device = new SKRectI(0, 0, 100, 100);
        var edge = new byte[100 * 100];
        fixed (byte* pixels = edge, slash = new byte[edge.Length])
            SelectionRaster.Edges(single, SKMatrix.CreateScale(0.1f, 0.1f), device, 1, null,
                (IntPtr)pixels, (IntPtr)slash, IntPtr.Zero);
        Assert.Equal(20 * 100 + 50, Assert.Single(Enumerable.Range(0, edge.Length), i => edge[i] != 0));
    }

    [Theory]
    [InlineData(1f, 0f, 0f)]
    [InlineData(0.31f, 12.6f, 7.3f)]
    [InlineData(6.4f, -500.2f, -80.9f)]
    public unsafe void 覆蓋度取裝置像素中心那一格(float scale, float x, float y)
    {
        var mask = Speckled();
        var device = new SKRectI(-7, 3, 180, 121);
        var coverage = new byte[device.Width * device.Height];
        fixed (byte* pixels = coverage)
            SelectionRaster.Coverage(mask, SKMatrix.CreateScaleTranslation(scale, scale, x, y), device, (IntPtr)pixels);

        for (var row = 0; row < device.Height; row++)
        for (var column = 0; column < device.Width; column++)
        {
            var expected = mask.CoverageAt(
                (int)Math.Floor((device.Left + column + 0.5 - x) / scale), (int)Math.Floor((device.Top + row + 0.5 - y) / scale));
            Assert.True(expected == coverage[row * device.Width + column], $"({column},{row}) 應為 {expected}");
        }
    }
}
