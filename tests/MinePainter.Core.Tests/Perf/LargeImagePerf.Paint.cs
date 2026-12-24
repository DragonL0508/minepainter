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

        foreach (var radius in new[] { 4f, 60f, 500f })
        {
            s.Brush.Settings.Radius = radius;
            Stroke(s, $"筆刷半徑 {radius:0}", s.Brush);
        }

        s.Eraser.Settings.Radius = 60f;
        Stroke(s, "橡皮擦半徑 60", s.Eraser);
        Stroke(s, "鉛筆 1px", s.Pencil);
    }

    /// <summary>一筆從左上到右下橫跨全圖的斜線；每量完一筆就退回去，下一筆畫在同一張乾淨的圖上。</summary>
    private void Stroke(EditorSession s, string op, BrushTool tool)
    {
        Drag(s, op, tool, P(200, 200), P(7800, 4300), 300, Wait.Canvas, up: "放開（烙進圖層）");
        UndoRedo(s, op, restore: true);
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
