using MinePainter.App.Rendering;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Selections;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.App.Tests;

/// <summary>
/// 螞蟻線、淡藍底、形狀預覽的裁切（離螢幕畫布）：線要落在選取邊界裡面那一圈像素，
/// 任何縮放倍率、手勢途中都要對；畫面沒變的時候不准重算 —— 以前每一幀都重描，零碎的選取留著就一直卡。
/// </summary>
public class SelectionOverlayTests
{
    private const int View = 200;

    /// <summary>底色：不是黑也不是白，才分得出哪些像素是線。</summary>
    private static readonly SKColor Paper = new(0x60, 0x80, 0x50);

    private readonly SelectionOverlay _overlay = new();

    private static EditorSession NewSession(int width, int height) =>
        new(ImageCodec.CreateBlankDocument(width, height, SKColors.White));

    private static SelectionMask Mask(EditorSession session, Action<SKPath> shape)
    {
        using var path = new SKPath();
        shape(path);
        return SelectionMask.FromPath(path, session.Document.Bounds);
    }

    private static void Select(EditorSession session, SKRect rect) =>
        SelectionCommands.SetSelection(session, Mask(session, p => p.AddRect(rect)), "選取");

    /// <summary>照 CanvasDrawOperation 的順序套變換：顯示比例 → 平移 → 縮放。phase＝條紋推了幾個螢幕像素。</summary>
    private SKBitmap Frame(EditorSession session, float scale, float x = 0, float y = 0, float phase = 0,
        bool highlight = false, float dpi = 1)
    {
        using var surface = SKSurface.Create(new SKImageInfo(View, View, SKColorType.Bgra8888, SKAlphaType.Premul));
        var canvas = surface.Canvas;
        canvas.Clear(Paper);
        canvas.Scale(dpi);
        canvas.Translate(x, y);
        canvas.Scale(scale);
        var visible = SKRect.Create(-x / scale, -y / scale, View / dpi / scale, View / dpi / scale);
        _overlay.Draw(canvas, session, visible, 1 / scale, phase / scale, highlight);
        using var image = surface.Snapshot();
        return SKBitmap.FromImage(image);
    }

    private static bool OnLine(SKBitmap frame, int x, int y)
    {
        var color = frame.GetPixel(x, y);
        return color == SKColors.Black || color == SKColors.White;
    }

    private static void AssertLine(SKBitmap frame, Func<int, int, bool> expected)
    {
        for (var y = 0; y < View; y++)
        for (var x = 0; x < View; x++)
        {
            if (OnLine(frame, x, y) != expected(x, y))
                Assert.Fail($"({x},{y}) {(expected(x, y) ? "應該" : "不該")}有線，得到 {frame.GetPixel(x, y)}");
            if (!expected(x, y) && frame.GetPixel(x, y) != Paper)
                Assert.Fail($"({x},{y}) 線以外的地方不該動，得到 {frame.GetPixel(x, y)}");
        }
    }

    /// <summary>矩形邊界裡面那一圈，<paramref name="width"/> 個像素寬。</summary>
    private static bool Ring(SKRectI r, int x, int y, int width = 1) =>
        r.Contains(x, y) && !SKRectI.Inflate(r, -width, -width).Contains(x, y);

    [Theory]
    [InlineData(0.1f, 200, 300, 1500, 1100, 5, 7)]
    [InlineData(1f, 20, 30, 150, 110, 5, 7)]
    [InlineData(8f, 13, 24, 30, 35, -100, -180)]
    public void 矩形_線落在邊界裡面那一圈像素(float scale, int left, int top, int right, int bottom, int x, int y)
    {
        using var session = NewSession(2000, 1500);
        Select(session, new SKRect(left, top, right, bottom));
        var ring = SKRectI.Round(new SKRect(left * scale + x, top * scale + y, right * scale + x, bottom * scale + y));

        using var frame = Frame(session, scale, x, y);
        AssertLine(frame, (px, py) => Ring(ring, px, py));
        Assert.Contains(Enumerable.Range(ring.Left, ring.Width), px => frame.GetPixel(px, ring.Top) == SKColors.Black);
        Assert.Contains(Enumerable.Range(ring.Left, ring.Width), px => frame.GetPixel(px, ring.Top) == SKColors.White);
    }

    /// <summary>200% 顯示比例：線是兩個實際像素寬，看起來才跟一般螢幕一樣粗。</summary>
    [Fact]
    public void 高解析度螢幕_線跟著變粗()
    {
        using var session = NewSession(300, 200);
        Select(session, new SKRect(20, 15, 80, 90));
        using var frame = Frame(session, 0.5f, 4, 6, dpi: 2);
        AssertLine(frame, (x, y) => Ring(new SKRectI(28, 27, 88, 102), x, y, width: 2));
    }

    [Fact]
    public void 圓_線跟著圓周走()
    {
        using var session = NewSession(200, 200);
        SelectionCommands.SetSelection(session, Mask(session, p => p.AddCircle(100, 100, 80)), "選取");
        using var frame = Frame(session, 1);

        for (var y = 0; y < View; y++)
        for (var x = 0; x < View; x++)
        {
            if (!OnLine(frame, x, y)) continue;
            var distance = Math.Sqrt((x + 0.5 - 100) * (x + 0.5 - 100) + (y + 0.5 - 100) * (y + 0.5 - 100));
            Assert.InRange(distance, 77.5, 80.5);
        }
        for (var degree = 0; degree < 360; degree++) // 整圈都要有，不能斷
        {
            var (sin, cos) = Math.SinCos(degree * Math.PI / 180);
            var found = false;
            for (var r = 77.0; r <= 81; r += 0.25)
                found |= OnLine(frame, (int)(100 + cos * r), (int)(100 + sin * r));
            Assert.True(found, $"{degree} 度的地方沒有線");
        }
    }

    /// <summary>
    /// 條紋是斜的：往「/」走的邊跟它平行，用同一個方向畫會整段同色、整段一起閃，白底上每秒有半秒看不見。
    /// 不管縮放幾倍、動到哪一格，線上每一點的附近都要同時有黑有白。
    /// </summary>
    [Theory]
    [InlineData(1f, 1f)]
    [InlineData(0.5f, 1f)]
    [InlineData(4f, 1f)] // 放大之後斜邊是一階一階的
    [InlineData(1f, 2f)] // 200% 顯示比例
    public void 斜邊_附近隨時都有黑有白(float scale, float dpi)
    {
        var size = (int)(View / (scale * dpi));
        float center = size / 2f, radius = size * 0.45f;
        var near = (int)(8 * dpi);
        using var session = NewSession(size, size);
        foreach (var shape in new Action<SKPath>[]
                 {
                     p => p.AddCircle(center, center, radius),
                     p => p.AddPoly([new SKPoint(center, center - radius), new SKPoint(center + radius, center),
                         new SKPoint(center, center + radius), new SKPoint(center - radius, center)]),
                 })
        {
            SelectionCommands.SetSelection(session, Mask(session, shape), "選取");
            for (var phase = 0; phase < 2 * SelectionOverlay.Dash; phase++)
            {
                using var frame = Frame(session, scale, phase: phase, dpi: dpi);
                var pixels = frame.Pixels;
                for (var i = 0; i < pixels.Length; i++)
                {
                    if (pixels[i] != SKColors.Black && pixels[i] != SKColors.White) continue;
                    var other = pixels[i] == SKColors.Black ? SKColors.White : SKColors.Black;
                    int x = i % View, y = i / View;
                    var found = false;
                    for (var v = Math.Max(0, y - near); v <= Math.Min(View - 1, y + near); v++)
                    for (var u = Math.Max(0, x - near); u <= Math.Min(View - 1, x + near); u++)
                        found |= pixels[v * View + u] == other;
                    Assert.True(found, $"相位 {phase}：({x},{y}) 附近整段都是 {pixels[i]}");
                }
            }
        }
    }

    /// <summary>橫、直的邊與矩形的角：六黑六白，每推一格就往右、往下走一格。</summary>
    [Fact]
    public void 矩形_四邊都是六黑六白往前走()
    {
        using var session = NewSession(View, View);
        var rect = new SKRectI(21, 34, 157, 113);
        Select(session, rect);
        for (var phase = 0; phase < 2; phase++)
        {
            using var frame = Frame(session, 1, phase: phase);
            for (var y = rect.Top; y < rect.Bottom; y++)
            for (var x = rect.Left; x < rect.Right; x++)
                if (Ring(rect, x, y))
                    Assert.Equal((x + y - phase) % 12 < 6 ? SKColors.Black : SKColors.White, frame.GetPixel(x, y));
        }
    }

    [Fact]
    public void 有洞的選取_洞的邊也有線()
    {
        using var session = NewSession(200, 200);
        var outer = new SKRectI(20, 30, 180, 170);
        var hole = new SKRectI(80, 90, 120, 100);
        SelectionCommands.SetSelection(session, Mask(session, p =>
        {
            p.FillType = SKPathFillType.EvenOdd;
            p.AddRect(outer);
            p.AddRect(hole);
        }), "選取");
        using var frame = Frame(session, 1);
        // 洞的線畫在選取那一側＝洞外面一圈
        AssertLine(frame, (x, y) => Ring(outer, x, y) || Ring(SKRectI.Inflate(hole, 1, 1), x, y));
    }

    [Fact]
    public void 貼著畫布邊的線整條看得到_畫面邊緣不會多出線()
    {
        using var session = NewSession(View, View);
        Select(session, new SKRect(0, 0, View, View));
        using (var whole = Frame(session, 1))
            AssertLine(whole, (x, y) => Ring(new SKRectI(0, 0, View, View), x, y));

        // 放大到四個邊都在畫面外：選取鋪滿畫面，但那不是它的邊
        using var middle = Frame(session, 2, -100, -100);
        AssertLine(middle, (_, _) => false);
    }

    [Fact]
    public void 沒有選取_什麼都不畫()
    {
        using var session = NewSession(View, View);
        using (var empty = Frame(session, 1, highlight: true)) AssertLine(empty, (_, _) => false);
        Select(session, new SKRect(20, 20, 60, 60));
        Frame(session, 1).Dispose();
        SelectionCommands.SetSelection(session, null, "取消選取");
        using var cleared = Frame(session, 1, highlight: true);
        AssertLine(cleared, (_, _) => false);
    }

    private static ToolPointerEvent At(float x, float y) => new(new SKPoint(x, y), 1f);

    private static void AssertSameFrame(SKBitmap expected, SKBitmap actual)
    {
        for (var y = 0; y < View; y++)
        for (var x = 0; x < View; x++)
            if (expected.GetPixel(x, y) != actual.GetPixel(x, y))
                Assert.Fail($"({x},{y}) 應為 {expected.GetPixel(x, y)}，得到 {actual.GetPixel(x, y)}");
    }

    /// <summary>拖曳中畫的是「手勢開始那份＋矩陣」，放開才有真正的遮罩：兩個畫面要一樣，放開才不會跳一下。</summary>
    [Theory]
    [InlineData(40, 25)]
    [InlineData(280, 0)]     // 右邊有一塊在畫布外
    [InlineData(-130, -100)] // 左上角剩一小塊
    public void 搬選取_拖曳中跟放開後畫面一樣(int dx, int dy)
    {
        using var session = NewSession(400, 300);
        SelectionCommands.SetSelection(session, Mask(session, p => p.AddOval(new SKRect(60.5f, 50, 200, 160.3f))), "選取");
        session.ActiveTool = session.MoveSelection;
        session.MoveSelection.OnPointerDown(At(100, 100), session);
        session.MoveSelection.OnPointerMove(At(100 + dx, 100 + dy), session);
        Assert.NotNull(session.SelectionPreview);
        using var dragging = Frame(session, 0.4f, 13, 21, highlight: true);
        session.MoveSelection.OnPointerUp(At(100 + dx, 100 + dy), session);
        Assert.Null(session.SelectionPreview);

        using var released = Frame(session, 0.4f, 13, 21, highlight: true);
        AssertSameFrame(released, dragging);
        Assert.Contains(Enumerable.Range(0, View * View), i => OnLine(dragging, i % View, i / View));
    }

    [Fact]
    public void 拉把手_拖曳中跟放開後畫面一樣()
    {
        using var session = NewSession(400, 300);
        Select(session, new SKRect(60, 50, 160, 110));
        var handles = new HandleDragController();
        Assert.True(handles.TryBegin(session, new SKPoint(160, 110), 5f));
        handles.Continue(session, new SKPoint(337, 281), ToolModifiers.None);
        using var dragging = Frame(session, 0.5f, 9, 11);
        handles.End(session);
        using var released = Frame(session, 0.5f, 9, 11);
        AssertSameFrame(released, dragging);
        AssertLine(released, (x, y) => Ring(new SKRectI(39, 36, 178, 152), x, y));
    }

    [Fact]
    public void 浮動內容_線跟著內容走_而且不填底色()
    {
        using var session = NewSession(300, 300);
        lock (session.Document.SyncRoot)
            ((RasterLayer)session.Document.ActiveLayer!).Surface.Fill(new SKRectI(20, 20, 60, 50), SKColors.Red);
        Select(session, new SKRect(20, 20, 60, 50));
        Assert.NotNull(session.LiftSelection());
        session.Floating!.TargetRect = new SKRect(70, 80, 150, 125);
        using var frame = Frame(session, 1, highlight: true);
        AssertLine(frame, (x, y) => Ring(new SKRectI(70, 80, 150, 125), x, y));
    }

    [Fact]
    public void 線會動_推半個週期黑白剛好對調()
    {
        using var session = NewSession(View, View);
        Select(session, new SKRect(20, 30, 150, 110));
        using var first = Frame(session, 1);
        using var half = Frame(session, 1, phase: SelectionOverlay.Dash);
        using var full = Frame(session, 1, phase: SelectionOverlay.Dash * 2);
        AssertSameFrame(first, full);
        for (var x = 20; x < 150; x++) Assert.NotEqual(first.GetPixel(x, 30), half.GetPixel(x, 30));
    }

    /// <summary>「會動」只是把條紋往前推；影像只有視埠或選取變了才重算。</summary>
    [Fact]
    public void 畫面沒變就不重算()
    {
        using var session = NewSession(View, View);
        Select(session, new SKRect(20, 30, 150, 110));
        for (var i = 0; i < 5; i++) Frame(session, 1, phase: i).Dispose();
        Assert.Equal(1, _overlay.Builds);

        Frame(session, 1, x: 3).Dispose();
        Assert.Equal(2, _overlay.Builds); // 平移
        Frame(session, 1.5f, x: 3).Dispose();
        Assert.Equal(3, _overlay.Builds); // 縮放
        Select(session, new SKRect(20, 30, 151, 110));
        Frame(session, 1.5f, x: 3).Dispose();
        Assert.Equal(4, _overlay.Builds); // 換了選取
        Frame(session, 1.5f, x: 3).Dispose();
        Assert.Equal(4, _overlay.Builds);
    }

    [Fact]
    public void 選取類工具_選取區填淡藍()
    {
        using var session = NewSession(View, View);
        Select(session, new SKRect(20, 30, 150, 110));
        using var frame = Frame(session, 1, highlight: true);
        for (var y = 0; y < View; y++)
        for (var x = 0; x < View; x++)
        {
            if (Ring(new SKRectI(20, 30, 150, 110), x, y)) continue; // 線蓋在底色上面
            var got = frame.GetPixel(x, y);
            if (!new SKRectI(21, 31, 149, 109).Contains(x, y))
            {
                Assert.Equal(Paper, got);
                continue;
            }
            // 0x33/255＝兩成的淡藍蓋在底色上
            Assert.InRange(got.Red, 0x60 + (0xB3 - 0x60) * 0.2 - 2, 0x60 + (0xB3 - 0x60) * 0.2 + 2);
            Assert.InRange(got.Green, 0x80 + (0xCC - 0x80) * 0.2 - 2, 0x80 + (0xCC - 0x80) * 0.2 + 2);
            Assert.InRange(got.Blue, 0x50 + (0xE6 - 0x50) * 0.2 - 2, 0x50 + (0xE6 - 0x50) * 0.2 + 2);
        }
    }

    /// <summary>形狀拖曳中的預覽：柔邊的選取裡照覆蓋度變淡，跟落筆之後（MaskPainter.Draw）一樣；沒選到的地方不沾色。</summary>
    [Fact]
    public void 形狀預覽_照選取的覆蓋度淡出()
    {
        var surface = new MaskSurface();
        for (var y = 40; y < 140; y++)
        for (var x = 0; x < 180; x++)
            surface.GetForWrite(TileIndex.FromPixel(x, y)).Alpha[(y & 255) * 256 + (x & 255)] = (byte)x;
        var mask = SelectionMask.FromMaskSurface(surface)!;

        using var target = SKSurface.Create(new SKImageInfo(View, View, SKColorType.Bgra8888, SKAlphaType.Premul));
        target.Canvas.Clear(Paper);
        using var red = new SKPaint { Color = SKColors.Red };
        SelectionOverlay.DrawInside(target.Canvas, mask, new SKRect(0, 0, View, View), c => c.DrawRect(10, 20, 150, 100, red));
        using var image = target.Snapshot();
        using var frame = SKBitmap.FromImage(image);

        for (var y = 0; y < View; y++)
        for (var x = 0; x < View; x++)
        {
            var coverage = new SKRectI(10, 20, 160, 120).Contains(x, y) ? mask.CoverageAt(x, y) / 255.0 : 0;
            var got = frame.GetPixel(x, y);
            Assert.InRange(got.Red, 0x60 + (0xFF - 0x60) * coverage - 2, 0x60 + (0xFF - 0x60) * coverage + 2);
            Assert.InRange(got.Green, 0x80 * (1 - coverage) - 2, 0x80 * (1 - coverage) + 2);
        }
    }
}
