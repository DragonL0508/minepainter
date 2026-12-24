using MinePainter.Core.History;
using MinePainter.Core.IO;
using MinePainter.Core.Selections;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>
/// 選取的格子運算（填矩形、加減交集、反轉、平移、縮放）：
/// 整格共用、整格填值這些捷徑，結果要跟照定義逐像素算的一樣。
/// </summary>
public class SelectionMaskTests
{
    private static readonly SKRectI Canvas = new(0, 0, 700, 600);

    /// <summary>4×4 格都有內容的範圍，含負座標。</summary>
    private static readonly SKRectI Everywhere = new(-256, -256, 768, 768);

    /// <summary>每一格的樣子由 <paramref name="kind"/> 決定：0＝沒有格、1＝整格滿、2＝零碎硬邊、3＝任意覆蓋度。</summary>
    private static SelectionMask Mixed(Func<TileIndex, int> kind, int seed)
    {
        var random = new Random(seed);
        var surface = new MaskSurface();
        foreach (var idx in TileIndex.CoveringRect(Everywhere))
        {
            switch (kind(idx))
            {
                case 1:
                    surface.Set(idx, MaskTile.Solid);
                    break;
                case 2:
                    foreach (ref var a in surface.GetForWrite(idx).Alpha.AsSpan()) a = (byte)(random.Next(2) * 255);
                    break;
                case 3:
                    random.NextBytes(surface.GetForWrite(idx).Alpha);
                    break;
            }
        }
        return SelectionMask.FromMaskSurface(surface)!;
    }

    // 兩份互相轉置：四種格子兩兩相遇的十六種組合都有
    private static SelectionMask ByColumn() => Mixed(idx => idx.X + 1, 1);
    private static SelectionMask ByRow() => Mixed(idx => idx.Y + 1, 2);

    /// <summary>逐像素比（多看外面一圈），順便驗範圍收緊、沒有留下空格。</summary>
    private static void AssertCoverage(SelectionMask actual, Func<int, int, int> expected, int tolerance = 0)
    {
        for (var y = Everywhere.Top - 3; y < Everywhere.Bottom + 3; y++)
        for (var x = Everywhere.Left - 3; x < Everywhere.Right + 3; x++)
        {
            int got = actual.CoverageAt(x, y), want = expected(x, y);
            if (Math.Abs(got - want) > tolerance) Assert.Fail($"({x},{y}) 覆蓋度應為 {want}，得到 {got}");
        }

        Assert.All(actual.Mask.Tiles, t => Assert.True(t.Value.Alpha.AsSpan().ContainsAnyExcept((byte)0), $"{t.Key} 是空格"));
        var bounds = SKRectI.Empty;
        for (var y = Everywhere.Top; y < Everywhere.Bottom; y++)
        for (var x = Everywhere.Left; x < Everywhere.Right; x++)
        {
            if (actual.CoverageAt(x, y) < 128 || bounds.Contains(x, y)) continue;
            var pixel = SKRectI.Create(x, y, 1, 1);
            bounds = bounds.IsEmpty ? pixel : SKRectI.Union(bounds, pixel);
        }
        Assert.Equal(bounds, actual.Bounds);
    }

    [Theory]
    [InlineData(SelectionCombineMode.Add)]
    [InlineData(SelectionCombineMode.Subtract)]
    [InlineData(SelectionCombineMode.Intersect)]
    public void 加減交集_跟逐像素算的一樣(SelectionCombineMode mode)
    {
        SelectionMask a = ByColumn(), b = ByRow();
        AssertCoverage(SelectionMask.Combine(a, b, mode)!, (x, y) =>
        {
            int p = a.CoverageAt(x, y), q = b.CoverageAt(x, y);
            return mode switch
            {
                SelectionCombineMode.Add => Math.Max(p, q),
                SelectionCombineMode.Subtract => p * (255 - q) / 255,
                _ => Math.Min(p, q),
            };
        });
    }

    [Fact]
    public void 加選_沒動到的格直接共用()
    {
        SelectionMask a = ByColumn(), b = ByRow();
        var added = SelectionMask.Combine(a, b, SelectionCombineMode.Add)!;
        var untouched = new TileIndex(2, -1); // b 的第一列沒有格
        Assert.Same(a.Mask.GetForRead(untouched), added.Mask.GetForRead(untouched));
    }

    [Fact]
    public void 全部減掉_就是沒有選取()
    {
        var a = ByColumn();
        Assert.True(SelectionMask.Combine(a, Mixed(_ => 1, 0), SelectionCombineMode.Subtract)!.IsEmpty);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(13, -7)]
    [InlineData(-300, 5)]
    [InlineData(256, -256)] // 整格搬整格
    public void 平移_覆蓋度原樣搬過去_超出畫布的裁掉(int dx, int dy)
    {
        var mask = ByColumn();
        AssertCoverage(mask.Translated(dx, dy, Canvas),
            (x, y) => Canvas.Contains(x, y) ? mask.CoverageAt(x - dx, y - dy) : 0);
    }

    [Fact]
    public void 矩形_邊在像素上就是硬邊_整格滿的共用同一塊()
    {
        var rect = new SKRectI(-30, 17, 650, 540);
        using var path = new SKPath();
        path.AddRect(rect);
        var mask = SelectionMask.FromPath(path, Everywhere);
        AssertCoverage(mask, (x, y) => rect.Contains(x, y) ? 255 : 0);
        Assert.Same(MaskTile.Solid, mask.Mask.GetForRead(new TileIndex(1, 1)));
    }

    /// <summary>格與格平行畫，每一格要跟「整條路徑畫在一張大圖上」接得起來。</summary>
    [Fact]
    public void 不規則路徑_逐格畫跟整張畫一樣()
    {
        using var path = new SKPath { FillType = SKPathFillType.EvenOdd };
        path.AddOval(new SKRect(-80.3f, 30.6f, 620.4f, 711.1f));
        path.AddPoly([new SKPoint(10, 10), new SKPoint(690.5f, 300.2f), new SKPoint(100.7f, 590), new SKPoint(400, 5)]);

        using var whole = SKSurface.Create(new SKImageInfo(Canvas.Width, Canvas.Height, SKColorType.Alpha8));
        using var paint = new SKPaint { IsAntialias = true };
        whole.Canvas.DrawPath(path, paint);
        using var pixels = whole.PeekPixels();
        var expected = pixels.GetPixelSpan().ToArray();

        // Skia 把曲線切成線段、端點對齊四分之一像素；被格線切開之後切法不同，平緩的邊兩邊會差到半個像素。
        // 這裡要抓的是錯位、缺格與接縫，那些一差就是整個像素
        AssertCoverage(SelectionMask.FromPath(path, Canvas),
            (x, y) => Canvas.Contains(x, y) ? expected[y * pixels.RowBytes + x] : 0, tolerance: 160);
    }

    [Fact]
    public void 反轉選取_每個像素剛好是原本的補數()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(Canvas.Width, Canvas.Height, SKColors.White));
        var before = ByRow().Translated(0, 0, Canvas);
        session.Selection = before;

        EditCommands.InvertSelection(session);
        AssertCoverage(session.Selection!, (x, y) => Canvas.Contains(x, y) ? 255 - before.CoverageAt(x, y) : 0);

        session.Undo();
        Assert.Same(before, session.Selection);
    }

    /// <summary>格子在好幾份選取、效果遮罩、復原紀錄之間共用，又會在別的執行緒上不取鎖地讀：寫了就是毀掉別人的。</summary>
    [Fact]
    public void 建好的選取不能再寫()
    {
        var mask = ByColumn().Mask;
        Assert.Throws<InvalidOperationException>(() => { mask.GetForWrite(new TileIndex(0, 0)); });
        Assert.Throws<InvalidOperationException>(() => mask.StampMax(new byte[] { 255 }, 1, 1, SKPointI.Empty));
        Assert.Throws<InvalidOperationException>(() => mask.ExtendBounds(Canvas));
        Assert.Throws<InvalidOperationException>(() => mask.RemoveEmptyTiles());
        Assert.Throws<InvalidOperationException>(() => mask.Clear());
    }

    /// <summary>羽化過的圓：從圓心往外 40 px 淡出，跨在四格交界上。</summary>
    private static SelectionMask SoftCircle()
    {
        var surface = new MaskSurface();
        for (var y = 180; y < 340; y++)
        for (var x = 160; x < 380; x++)
        {
            var distance = Math.Sqrt((x - 270) * (x - 270) + (y - 258) * (y - 258));
            var coverage = Math.Clamp((70 - distance) / 40, 0, 1) * 255;
            surface.GetForWrite(TileIndex.FromPixel(x, y)).Alpha[(y & 255) * 256 + (x & 255)] = (byte)coverage;
        }
        return SelectionMask.FromMaskSurface(surface)!;
    }

    /// <summary>
    /// 用把手縮放羽化過的選取，柔邊要跟著縮放、不能變成硬邊（以前是從輪廓重畫，只剩 0／255）：
    /// 每個像素＝它蓋到的那一小塊來源的平均覆蓋度，包含 Bounds 以外、覆蓋不到一半的最外圈。
    /// </summary>
    [Theory]
    [InlineData(40, 30, 540, 419)]    // 放大
    [InlineData(100, 90, 141, 157)]   // 縮小，兩個方向不同倍率
    [InlineData(-120, 380, 260, 760)] // 有一部分拖出畫布
    public void 縮放_柔邊還是柔邊(int left, int top, int right, int bottom)
    {
        var source = SoftCircle();
        var from = source.Bounds;
        double sx = (right - left) / (double)from.Width, sy = (bottom - top) / (double)from.Height;

        var scaled = source.TransformedTo(new SKRect(left, top, right, bottom), Canvas)!;
        var soft = 0;
        for (var y = -2; y < Canvas.Bottom + 2; y++)
        for (var x = -2; x < Canvas.Right + 2; x++)
        {
            var expected = 0.0;
            if (Canvas.Contains(x, y))
            {
                double l = from.Left + (x - left) / sx, r = from.Left + (x + 1 - left) / sx;
                double t = from.Top + (y - top) / sy, b = from.Top + (y + 1 - top) / sy;
                for (var v = (int)Math.Floor(t); v < b; v++)
                for (var u = (int)Math.Floor(l); u < r; u++)
                    expected += source.CoverageAt(u, v) * (Math.Min(u + 1, r) - Math.Max(u, l)) * (Math.Min(v + 1, b) - Math.Max(v, t));
                expected /= (r - l) * (b - t);
            }
            int got = scaled.CoverageAt(x, y);
            if (got is > 0 and < 255) soft++;
            if (Math.Abs(got - expected) > 0.5001) Assert.Fail($"({x},{y}) 覆蓋度應為 {expected:F3}，得到 {got}");
        }
        Assert.True(soft > 500, $"柔邊不見了，只剩 {soft} 個半透明像素");
    }

    [Fact]
    public void 縮放矩形選取_邊還是俐落的硬邊()
    {
        using var path = new SKPath();
        path.AddRect(new SKRect(10, 20, 310, 280));
        var mask = SelectionMask.FromPath(path, Canvas);
        foreach (var target in new SKRectI[] { new(10, 20, 677, 591), new(33, 41, 74, 58), new(200, 100, 500, 101) })
            AssertCoverage(mask.TransformedTo(target, Canvas)!, (x, y) => target.Contains(x, y) ? 255 : 0);
    }
}
