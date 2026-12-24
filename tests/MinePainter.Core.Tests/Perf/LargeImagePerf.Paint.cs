using MinePainter.Core.Tools;
using MinePainter.Core.Vectors;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests.Perf;

public sealed partial class LargeImagePerf
{
    [Fact]
    public void PaintOps() => Run("繪畫", () =>
    {
        Scene(Strokes);
        Scene(PixelAwareErasers);
        Scene(CoalescedMoves);
        Scene(BucketOnPhoto);
        Scene(BucketOnSolidColor);
        Scene(ShapeRectangle);
        Scene(PaintInsideWand);
        // 漸層量不了：Core 沒有漸層「工具」，只有圖層效果的「漸層」（ObjectGradientEffect），那是效果領域的事
        Note("漸層工具不存在，沒有可量的入口");
    });

    private void Strokes()
    {
        using var s = PhotoSession();
        s.Foreground = new SKColor(220, 40, 40);

        foreach (var radius in new[] { 4f, 60f, 500f, 1000f })
        {
            s.Brush.Settings.Radius = radius;
            Stroke(s, $"筆刷半徑 {radius:0}", s.Brush);
        }

        s.Eraser.Settings.Radius = 60f;
        Stroke(s, "橡皮擦半徑 60", s.Eraser);
        Stroke(s, "鉛筆 1px", s.Pencil);
        s.Pencil.Settings.Radius = 500f;
        Stroke(s, "鉛筆半徑 500", s.Pencil);
    }

    /// <summary>一筆從左上到右下橫跨全圖的斜線；每量完一筆就退回去，下一筆畫在同一張乾淨的圖上。</summary>
    private void Stroke(EditorSession s, string op, ITool tool)
    {
        Drag(s, op, tool, P(200, 200), P(7800, 4300), 300, Wait.Canvas, up: "放開（烙進圖層）");
        UndoRedo(s, op, restore: true);
    }

    /// <summary>要看原本像素的橡皮擦：半徑 500 的一章有一百萬個像素要比對。</summary>
    private void PixelAwareErasers()
    {
        using var s = PhotoSession();
        s.BackgroundEraser.Settings.Radius = 500f;
        Stroke(s, "去背筆半徑 500", s.BackgroundEraser);
        // 容差小，相近色的邊界就落在圈內，照片雜訊把它切得零零碎碎 ——「連續」限制最貴的情況
        s.BackgroundEraser.Settings.Tolerance = 8;
        Stroke(s, "去背筆半徑 500、容差 8", s.BackgroundEraser);

        s.Eraser.Settings.Radius = 500f;
        Drag(s, "橡皮擦半徑 500", s.Eraser, P(200, 200), P(7800, 4300), 300, Wait.Canvas, up: "放開（烙進圖層）");

        // 剛擦掉的那一條，按住 Alt 沿原路刷回來
        const string op = "反向橡皮擦半徑 500";
        ToolPointerEvent At(float t) => Ev(Lerp(P(200, 200), P(7800, 4300), t)) with { Modifiers = ToolModifiers.Alt };
        Measure(s, $"{op}：按下", () => s.Eraser.OnPointerDown(At(0f), s), Wait.None);
        MeasureSteps($"{op}：每步", 300, i => s.Eraser.OnPointerMove(At((i + 1) / 300f), s));
        Measure(s, $"{op}：放開", () => s.Eraser.OnPointerUp(At(1f), s), Wait.Canvas);
        Must(s.History.UndoStack[^1].Label == "反向橡皮擦", "反向橡皮擦沒有刷回任何像素");
    }

    private void CoalescedMoves()
    {
        using var s = PhotoSession();
        s.Brush.Settings.Radius = 500f;
        Coalesced(s, "筆刷半徑 500（一個事件 16 點）", s.Brush, P(200, 200), P(7800, 4300));
        Coalesced(s, "矩形選取（一個事件 16 點）", s.RectSelect, P(200, 200), P(7800, 4300));
        SelectRect(s, P(1000, 750), P(5000, 3000));
        Coalesced(s, "移動選取範圍（一個事件 16 點）", s.MoveSelection, P(3000, 1500), P(5000, 2500)); // 整趟都在畫布內
    }

    /// <summary>
    /// 一個事件帶著 16 個被系統合併的中間點（介面卡過一下、或高回報率滑鼠），照 App 的做法餵給工具。
    /// </summary>
    private void Coalesced(EditorSession s, string op, ITool tool, SKPoint from, SKPoint to)
    {
        const int events = 60, points = 16;
        ToolPointerEvent At(int i) => Ev(Lerp(from, to, i / (float)(events * points)));
        s.ActiveTool = tool;
        tool.OnPointerDown(At(0), s);
        MeasureSteps($"{op}：每個事件", events, i =>
        {
            for (var k = 1; k <= points; k++) tool.OnPointerMove(At(i * points + k), s);
        });
        tool.OnPointerUp(At(events * points), s);
        s.Undo();
        WaitForCanvas(s);
    }

    private void BucketOnPhoto()
    {
        using var s = PhotoSession();
        s.Tolerance = 40;
        s.Foreground = new SKColor(40, 120, 220);
        s.ActiveTool = s.Fill;

        if (Measure(s, "油漆桶（相片，容差 40）", () => Bucket(s), Wait.Canvas)) UndoRedo(s, "油漆桶（相片）");
    }

    /// <summary>倒一桶，並確認真的倒了：什麼都沒填到的那一下不算數，時間再短也不能當成績。</summary>
    private void Bucket(EditorSession s)
    {
        s.Fill.OnPointerDown(Ev(P(4000, 2200)), s);
        Must(s.History.CanUndo, "油漆桶沒有填到任何像素");
    }

    private void BucketOnSolidColor()
    {
        using var s = BlankSession();
        s.Tolerance = 40;
        s.Foreground = new SKColor(40, 120, 220);
        s.ActiveTool = s.Fill;

        if (Measure(s, "油漆桶（純色整片）", () => Bucket(s), Wait.Canvas)) UndoRedo(s, "油漆桶（純色整片）");
    }

    private void ShapeRectangle()
    {
        using var s = PhotoSession();
        s.Foreground = new SKColor(40, 180, 90);
        s.Shape.Kind = ShapeKind.Rectangle;
        s.Shape.Filled = true;

        Drag(s, "形狀工具拖 6000×3000 實心矩形", s.Shape, P(1000, 750), P(7000, 3750), 200, Wait.Canvas,
            up: "放開（落地）");
        UndoRedo(s, "形狀（實心矩形）", restore: true);

        s.Shape.Kind = ShapeKind.Line;
        s.Shape.StrokeWidth = 8;
        Drag(s, "形狀工具拖一條全圖對角線", s.Shape, P(200, 200), P(7800, 4300), 200, Wait.Canvas, up: "放開（落地）");
        UndoRedo(s, "形狀（對角線）");
    }

    /// <summary>留著一份零碎的選取時畫東西：畫上去的內容要照選取的邊裁切。</summary>
    private void PaintInsideWand()
    {
        using var s = PhotoSession();
        s.Tolerance = 40;
        s.Foreground = new SKColor(40, 180, 90);
        s.ActiveTool = s.Wand;
        s.Wand.OnPointerDown(Ev(P(4000, 2200)), s);
        Must(s.Selection is { IsEmpty: false }, "魔術棒沒有選到東西");

        s.ActiveTool = s.Fill;
        if (Measure(s, "油漆桶（相片，魔術棒選取內）", () => Bucket(s), Wait.Canvas))
            UndoRedo(s, "油漆桶（相片，魔術棒選取內）", restore: true);

        s.Shape.Kind = ShapeKind.Ellipse;
        s.Shape.Filled = true;
        Drag(s, "形狀工具拖 1500×1000 實心橢圓（魔術棒選取內）", s.Shape, P(3300, 1700), P(4800, 2700), 20, Wait.Canvas,
            up: "放開（落地）");
        UndoRedo(s, "形狀（魔術棒選取內）");
    }
}
