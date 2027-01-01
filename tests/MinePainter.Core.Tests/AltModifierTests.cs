using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Selections;
using MinePainter.Core.Tools;
using MinePainter.Core.Vectors;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>
/// 「Alt＝反向」的共同約定（使用者 2026-09-05 明示，對標 Photoshop）：
/// 選取工具 Alt＝減選、筆刷 Alt＝擦除、橡皮擦 Alt＝把擦掉的還原回來。
/// 另外：文字圖層不給用鋼筆（路徑的三個出口在文字圖層都會被擋）。
/// </summary>
public class AltModifierTests
{
    [Theory]
    [InlineData(ToolModifiers.None, SelectionCombineMode.Replace)]
    [InlineData(ToolModifiers.Shift, SelectionCombineMode.Add)]
    [InlineData(ToolModifiers.Alt, SelectionCombineMode.Subtract)]
    [InlineData(ToolModifiers.Ctrl, SelectionCombineMode.Subtract)]          // 原本的減選鍵留著
    [InlineData(ToolModifiers.Shift | ToolModifiers.Alt, SelectionCombineMode.Intersect)]
    [InlineData(ToolModifiers.Shift | ToolModifiers.Ctrl, SelectionCombineMode.Intersect)]
    public void 選取工具的修飾鍵(ToolModifiers mods, SelectionCombineMode expected)
        => Assert.Equal(expected, SelectionCommands.ModeFrom(mods));

    [Fact]
    public void Alt_拖矩形選取是減選()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(100, 100, SKColors.White));
        var tool = new RectangleSelectTool();

        Drag(tool, session, new SKPoint(10, 10), new SKPoint(90, 90), ToolModifiers.None);
        var before = session.Selection;
        Assert.NotNull(before);

        // 從中間挖掉一塊
        Drag(tool, session, new SKPoint(40, 40), new SKPoint(60, 60), ToolModifiers.Alt);

        Assert.NotNull(session.Selection);
        Assert.True(session.Selection!.CoverageAt(20, 20) > 0, "外圈應該還在選取範圍內");
        Assert.Equal(0, session.Selection.CoverageAt(50, 50));
    }

    [Theory]
    [InlineData(40.4f, 30.6f, 90.7f, 50.2f)]
    [InlineData(140.6f, 30.4f, 120.1f, 90.9f)] // 往左下拖
    public void Shift_拖矩形選取是正方形(float x0, float y0, float x1, float y1)
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(200, 200, SKColors.White));
        Drag(session.RectSelect, session, new SKPoint(x0, y0), new SKPoint(x1, y1), ToolModifiers.Shift);

        var bounds = session.Selection!.Bounds;
        Assert.Equal(bounds.Width, bounds.Height);
        Assert.True(bounds.Width > 49, $"邊長要取較長的一軸，實得 {bounds.Width}");
    }

    [Fact]
    public void 合併方式看按下那一刻_途中按放Shift只影響正方形()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(200, 200, SKColors.White));
        var tool = session.RectSelect;
        Drag(tool, session, new SKPoint(0, 0), new SKPoint(20, 20), ToolModifiers.None);

        // 按下後才按 Shift：舊選取在按下時就清掉了，不能又跑回來
        tool.OnPointerDown(new ToolPointerEvent(new SKPoint(100, 100), 1f), session);
        tool.OnPointerUp(new ToolPointerEvent(new SKPoint(150, 120), 1f, ToolModifiers.Shift), session);
        Assert.Equal(new SKRectI(100, 100, 150, 150), session.Selection!.Bounds);

        // 按著 Shift 開始拖、途中放開：加選一塊自由比例的
        tool.OnPointerDown(new ToolPointerEvent(new SKPoint(0, 0), 1f, ToolModifiers.Shift), session);
        tool.OnPointerUp(new ToolPointerEvent(new SKPoint(40, 10), 1f), session);
        Assert.Equal(new SKRectI(0, 0, 150, 150), session.Selection!.Bounds);
        Assert.Equal(0, session.Selection.CoverageAt(20, 20));
    }

    private static void Drag(ITool tool, EditorSession session, SKPoint from, SKPoint to, ToolModifiers mods)
    {
        tool.OnPointerDown(new ToolPointerEvent(from, 1f, mods), session);
        tool.OnPointerMove(new ToolPointerEvent(to, 1f, mods), session);
        tool.OnPointerUp(new ToolPointerEvent(to, 1f, mods), session);
    }

    [Fact]
    public void 文字圖層不給用鋼筆()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(200, 200, SKColors.White));
        var doc = session.Document;
        var layer = (RasterLayer)doc.ActiveLayer!;
        lock (doc.SyncRoot)
        {
            layer.AddElement(new TextElement
            {
                Text = "字",
                FontSize = 48,
                Color = SKColors.Black,
                Position = new SKPoint(20, 60),
            });
        }
        Assert.True(layer.IsTextLayer);

        string? message = null;
        session.Notified += m => message = m;

        new PenTool().OnPointerDown(new ToolPointerEvent(new SKPoint(50, 50), 1f), session);

        Assert.Null(session.PenPath);
        Assert.Contains("鋼筆", message ?? "");
    }

    [Fact]
    public void 一般圖層照樣可以用鋼筆()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(200, 200, SKColors.White));
        new PenTool().OnPointerDown(new ToolPointerEvent(new SKPoint(50, 50), 1f), session);
        Assert.NotNull(session.PenPath);
    }

    // ---- 反向橡皮擦（Alt）----

    /// <summary>圖層在 doc 座標 (x, y) 的 alpha。</summary>
    private static byte AlphaAt(RasterLayer layer, int x, int y)
    {
        var lx = x - layer.Offset.X;
        var ly = y - layer.Offset.Y;
        var idx = MinePainter.Core.Tiles.TileIndex.FromPixel(lx, ly);
        var tile = layer.Surface.GetTileForRead(idx);
        if (tile == null) return 0;
        var rect = idx.ToPixelRect();
        using var pm = tile.AsPixmap();
        return pm.GetPixelColor(lx - rect.Left, ly - rect.Top).Alpha;
    }

    private static EditorSession NewSession()
    {
        var session = new EditorSession(ImageCodec.CreateBlankDocument(64, 64, SKColors.White));
        session.Brush.Settings.Radius = 8f;
        session.Brush.Settings.Hardness = 1f;
        session.Brush.Settings.Smoothing = 0f;
        session.Eraser.Settings.Radius = 8f;
        session.Eraser.Settings.Hardness = 1f;
        session.Eraser.Settings.Smoothing = 0f;
        return session;
    }

    private static void Stroke(ITool tool, EditorSession session, SKPoint from, SKPoint to, ToolModifiers mods)
    {
        tool.OnPointerDown(new ToolPointerEvent(from, 1f, mods), session);
        tool.OnPointerMove(new ToolPointerEvent(to, 1f, mods), session);
        tool.OnPointerUp(new ToolPointerEvent(to, 1f, mods), session);
    }

    [Fact]
    public void 橡皮擦按_Alt_把剛擦掉的擦回來()
    {
        using var session = NewSession();
        var layer = (RasterLayer)session.Document.ActiveLayer!;

        Stroke(session.Eraser, session, new SKPoint(20, 32), new SKPoint(44, 32), ToolModifiers.None);
        Assert.Equal(0, AlphaAt(layer, 32, 32));

        Stroke(session.Eraser, session, new SKPoint(20, 32), new SKPoint(44, 32), ToolModifiers.Alt);
        Assert.True(AlphaAt(layer, 32, 32) > 250, "擦掉的白底應該被還原回來");
    }

    [Fact]
    public void 還原是一步_undo()
    {
        using var session = NewSession();
        var layer = (RasterLayer)session.Document.ActiveLayer!;

        Stroke(session.Eraser, session, new SKPoint(20, 32), new SKPoint(44, 32), ToolModifiers.None);
        Stroke(session.Eraser, session, new SKPoint(20, 32), new SKPoint(44, 32), ToolModifiers.Alt);
        Assert.True(AlphaAt(layer, 32, 32) > 250);

        session.Undo();
        Assert.Equal(0, AlphaAt(layer, 32, 32)); // 回到「擦掉」的狀態
    }

    [Fact]
    public void 擦完又畫過別的_還是刷得回擦之前的樣子()
    {
        using var session = NewSession();
        var layer = (RasterLayer)session.Document.ActiveLayer!;

        Stroke(session.Eraser, session, new SKPoint(20, 32), new SKPoint(44, 32), ToolModifiers.None);
        // 插隊：在別的地方畫一筆
        session.Foreground = SKColors.Red;
        Stroke(session.Brush, session, new SKPoint(5, 5), new SKPoint(10, 10), ToolModifiers.None);

        Stroke(session.Eraser, session, new SKPoint(20, 32), new SKPoint(44, 32), ToolModifiers.Alt);
        Assert.True(AlphaAt(layer, 32, 32) > 250);

        // 再擦就是新的一輪：剛畫的被擦掉，刷回來的是剛畫的，不是更早的白底
        Stroke(session.Eraser, session, new SKPoint(5, 5), new SKPoint(10, 10), ToolModifiers.None);
        Assert.Equal(0, AlphaAt(layer, 7, 7));
        Stroke(session.Eraser, session, new SKPoint(5, 5), new SKPoint(10, 10), ToolModifiers.Alt);
        var pixel = MinePainter.Core.History.BackgroundRemovalCommand.ReadRegion(layer.Surface, new SKRectI(7, 7, 8, 8))[0];
        Assert.True((pixel & 0xFF) < 40, $"{pixel:X8} 應該是紅色");
    }

    [Fact]
    public void 擦完把畫布加大置中_像素沒動_還是同一輪()
    {
        using var session = NewSession();
        var layer = (RasterLayer)session.Document.ActiveLayer!;

        Stroke(session.Eraser, session, new SKPoint(20, 32), new SKPoint(44, 32), ToolModifiers.None);
        MinePainter.Core.History.ImageCommands.ResizeCanvas(session, 84, 84, 0.5f, 0.5f); // 內容往右下搬 10
        Stroke(session.Eraser, session, new SKPoint(20, 66), new SKPoint(44, 66), ToolModifiers.None);

        Stroke(session.Eraser, session, new SKPoint(30, 42), new SKPoint(54, 42), ToolModifiers.Alt);
        Assert.True(AlphaAt(layer, 42, 42) > 250);
    }

    [Fact]
    public void 筆刷按_Alt_變成擦除()
    {
        using var session = NewSession();
        var layer = (RasterLayer)session.Document.ActiveLayer!;

        Stroke(session.Brush, session, new SKPoint(20, 32), new SKPoint(44, 32), ToolModifiers.Alt);

        Assert.Equal(0, AlphaAt(layer, 32, 32));
    }
}
