using MinePainter.Core.History;
using MinePainter.Core.Layers;
using MinePainter.Core.Selections;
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
        Scene(ObjectSelection);
    });

    /// <summary>照片上的魔術棒：選到的區域邊緣零碎、裡面滿是小洞，之後每個動到選取的操作都要扛這份零碎。</summary>
    private void WandOnPhoto()
    {
        using var s = PhotoSession();
        s.Tolerance = 40;
        s.ActiveTool = s.Wand;
        var seed = P(4000, 2200);

        Measure(s, "魔術棒（相片，容差 40）", () => s.Wand.OnPointerDown(Ev(seed), s));
        NoteSelection(s, "魔術棒（相片）選到");
        Ants(s, "魔術棒選取");
        UndoRedo(s, "魔術棒（相片）");

        CombineRect(s, "加選矩形（魔術棒選取）", ToolModifiers.Shift);
        CombineRect(s, "減去矩形（魔術棒選取）", ToolModifiers.Alt);
        CombineRect(s, "交集矩形（魔術棒選取）", ToolModifiers.Shift | ToolModifiers.Alt);

        HandleDrag(s, "拖把手縮放魔術棒選取", P(-150, -90), steps: 50);
        NoteSelection(s, "拖把手縮放魔術棒選取之後");
        UndoRedo(s, "拖把手縮放魔術棒選取", restore: true);

        Drag(s, "移動選取範圍（魔術棒選取）", s.MoveSelection, seed, P(5000, 2700), 100);
        UndoRedo(s, "移動選取範圍（魔術棒選取）", restore: true);

        // 有一部分在畫布外：放開後要裁掉，拖曳中就得知道畫布內還剩哪些
        s.MoveSelection.OnPointerDown(Ev(seed), s);
        Measure(s, "移動選取範圍：拖出畫布邊的一步", () => s.MoveSelection.OnPointerMove(Ev(P(7500, 2200)), s));
        Measure(s, "移動選取範圍：拖出畫布邊後放開", () => s.MoveSelection.OnPointerUp(Ev(P(7500, 2200)), s));
        NoteSelection(s, "拖出畫布邊之後");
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
        Ants(s, "矩形選取");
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

    /// <summary>照片上圈一塊、找圈內的主體。</summary>
    private void ObjectSelection()
    {
        using var s = PhotoSession();
        SKPoint from = P(3200, 1700), to = P(4800, 2900);
        lock (s.Document.SyncRoot) // 圈住的東西要跟周圍不一樣才算得上主體
            ((RasterLayer)s.Document.ActiveLayer!).Surface.Fill(
                new SKRectI((int)from.X, (int)from.Y, (int)to.X, (int)to.Y), new SKColor(20, 40, 230));
        s.ObjectSelect = true;
        // 照 App 的做法在背景算（MainWindow 接的是進度視窗），這條執行緒＝介面執行緒
        Action finish = () => { };
        s.BackgroundRunner = (_, work, done) =>
        {
            var task = Task.Run(work);
            finish = () =>
            {
                task.Wait();
                done(true);
            };
        };
        Drag(s, "物件選取 2400×1800", s.RectSelect, P(2800, 1400), P(5200, 3200), 20);
        Measure(s, "物件選取 2400×1800：背景找到主體、換上選取", () => finish());
        NoteSelection(s, "物件選取之後");
    }

    /// <summary>拿一塊矩形跟現有的選取加、減、交集；量完退回原本的選取。</summary>
    private void CombineRect(EditorSession s, string op, ToolModifiers modifiers)
    {
        ToolPointerEvent At(float x, float y) => Ev(P(x, y)) with { Modifiers = modifiers };
        s.RectSelect.OnPointerDown(At(3000, 1500), s);
        s.RectSelect.OnPointerMove(At(5500, 3500), s);
        Measure(s, op, () => s.RectSelect.OnPointerUp(At(5500, 3500), s));
        NoteSelection(s, op);
        s.Undo();
    }

    /// <summary>
    /// 選取留在畫面上時，每一幀畫螞蟻線要多久（整張圖縮在 1600 px 寬的視窗裡）。
    /// 這裡是 CPU 畫布；真正走 GPU 的那份在 tools/PerfBench 的 RenderBench。
    /// </summary>
    private void Ants(EditorSession s, string what)
    {
        var view = new SKImageInfo((int)(_w * ViewScale), (int)(_h * ViewScale), SKColorType.Alpha8, SKAlphaType.Premul);
        using var surface = SKSurface.Create(view.WithColorType(SKColorType.Bgra8888));
        using var edge = new SKBitmap(view);
        using var slash = new SKBitmap(view);
        var slanted = false;
        // 一秒份的幀：只量幾幀，量到的是 JIT 還沒最佳化的程式碼，每一輪差好幾倍（發佈版是預先編譯好的）
        const int frames = 120;

        void Draw()
        {
            foreach (var line in slanted ? new[] { edge, slash } : new[] { edge })
            {
                using var pixmap = line.PeekPixels();
                using var image = SKImage.FromPixels(pixmap);
                surface.Canvas.DrawImage(image, 0, 0);
            }
        }

        MeasureSteps($"螞蟻線（{what}）：視埠或選取剛變的一幀", frames, _ =>
        {
            slanted = SelectionRaster.Edges(s.Selection!, SKMatrix.CreateScale(ViewScale, ViewScale), view.Rect, 1, null,
                edge.GetPixels(), slash.GetPixels(), IntPtr.Zero);
            Draw();
        });
        MeasureSteps($"螞蟻線（{what}）：之後的每一幀", frames, _ => Draw());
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
