using MinePainter.Core.History;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests.Perf;

public sealed partial class LargeImagePerf
{
    [Fact]
    public void SelectionOps() => Run("選取", () =>
    {
        Scene(WandOnPhoto);
        Scene(WandOnSolidColor);
        Scene(GeometricSelections);
    });

    /// <summary>照片上的魔術棒：選到的區域邊緣零碎，之後每個要重建輪廓的操作都跟著貴。</summary>
    private void WandOnPhoto()
    {
        using var s = PhotoSession();
        s.Tolerance = 40;
        s.ActiveTool = s.Wand;
        var seed = P(4000, 2200);

        Measure(s, "魔術棒（相片，容差 40）", () => s.Wand.OnPointerDown(Ev(seed), s));
        NoteSelection(s, "魔術棒（相片）選到");
        UndoRedo(s, "魔術棒（相片）");

        // 步數刻意少：每一步都是「整條輪廓重新柵格化＋重建輪廓」，量三步就看得出一步多貴
        HandleDrag(s, "拖把手縮放魔術棒選取", P(-150, -90), steps: 3);
        NoteSelection(s, "拖把手縮放魔術棒選取之後");
        UndoRedo(s, "拖把手縮放魔術棒選取", restore: true);

        // 留在畫布內的拖曳：輪廓只要跟著平移
        Drag(s, "移動選取範圍（魔術棒選取）", s.MoveSelection, seed, P(5000, 2700), 100);
        UndoRedo(s, "移動選取範圍（魔術棒選取）", restore: true);

        // 貼出畫布邊的那一步走的是另一條路：被裁掉一塊，輪廓不能只平移，得整張遮罩重掃
        s.MoveSelection.OnPointerDown(Ev(seed), s);
        Measure(s, "移動選取範圍：拖出畫布邊的一步", () => s.MoveSelection.OnPointerMove(Ev(P(7500, 2200)), s));
        NoteSelection(s, "拖出畫布邊之後");
        s.MoveSelection.OnPointerUp(Ev(P(7500, 2200)), s);
        s.Undo();

        Measure(s, "反轉選取（魔術棒選取）", () => EditCommands.InvertSelection(s));
        NoteSelection(s, "反轉魔術棒選取之後");
        UndoRedo(s, "反轉選取（魔術棒選取）");
    }

    /// <summary>整片同色：一下選到全部像素，量的是純掃描的量而不是輪廓的複雜度。</summary>
    private void WandOnSolidColor()
    {
        using var s = BlankSession();
        s.Tolerance = 40;
        s.ActiveTool = s.Wand;

        Measure(s, "魔術棒（純色整片）", () => s.Wand.OnPointerDown(Ev(P(4000, 2200)), s));
        NoteSelection(s, "魔術棒（純色）選到");
        UndoRedo(s, "魔術棒（純色整片）");
    }

    private void GeometricSelections()
    {
        using var s = PhotoSession();

        Measure(s, "全選", () => EditCommands.SelectAll(s));
        NoteSelection(s, "全選之後");
        UndoRedo(s, "全選");
        Measure(s, "取消選取", () => Deselect(s));
        UndoRedo(s, "取消選取");

        Drag(s, "矩形選取 6000×3000", s.RectSelect, P(1000, 750), P(7000, 3750), 200, up: "放開（柵格化）");
        NoteSelection(s, "矩形選取之後");
        UndoRedo(s, "矩形選取");
        Measure(s, "反轉選取（矩形選取）", () => EditCommands.InvertSelection(s));
        NoteSelection(s, "反轉矩形選取之後");
        UndoRedo(s, "反轉選取（矩形選取）", restore: true);
        HandleDrag(s, "拖把手縮放矩形選取", P(-2000, -1000), steps: 50);
        NoteSelection(s, "拖把手縮放矩形選取之後");
        UndoRedo(s, "拖把手縮放矩形選取");

        Drag(s, "橢圓選取 6000×3000", s.EllipseSelect, P(1000, 750), P(7000, 3750), 200, up: "放開（柵格化）");
        NoteSelection(s, "橢圓選取之後");
        UndoRedo(s, "橢圓選取");

        // 繞畫布一圈的橢圓軌跡，相鄰兩點約 7 px（工具會丟掉間距不到 2 px 的點）
        var center = P(4000, 2250);
        var radius = P(3000, 1500);
        Gesture(s, "套索 2000 點", s.Lasso, t =>
        {
            var angle = t * 2f * MathF.PI;
            return new SKPoint(center.X + MathF.Cos(angle) * radius.X, center.Y + MathF.Sin(angle) * radius.Y);
        }, 2000, up: "放開（柵格化）");
        NoteSelection(s, "套索之後");
        UndoRedo(s, "套索");
    }

    /// <summary>
    /// 選取類工具下拖選取框右下角的把手。這套把手不在工具裡：CanvasView 把事件交給工具之前
    /// 先問 HandleDragController，所以這裡也是直接驅動它（同一個類別、同一組呼叫）。
    /// </summary>
    private void HandleDrag(EditorSession s, string op, SKPoint delta, int steps)
    {
        var handles = new HandleDragController();
        var frame = s.SelectionHandles ?? throw new InvalidOperationException("沒有選取框可以拖");
        var from = new SKPoint(frame.Right, frame.Bottom);
        var to = new SKPoint(from.X + delta.X, from.Y + delta.Y);

        Measure(s, $"{op}：按下", () => Must(handles.TryBegin(s, from, HandleTolerance), "沒抓到角把手"), Wait.None);
        MeasureSteps($"{op}：每步", steps, i => handles.Continue(s, Lerp(from, to, (i + 1f) / steps), ToolModifiers.None));
        Measure(s, $"{op}：放開", () => handles.End(s));
    }
}
