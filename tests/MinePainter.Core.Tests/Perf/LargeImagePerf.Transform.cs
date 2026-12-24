using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests.Perf;

public sealed partial class LargeImagePerf
{
    [Fact]
    public void TransformOps() => Run("變形", () =>
    {
        Scene(MoveWholeLayer);
        Scene(ScaleRotateCommit);
        Scene(NudgeScaleUpCancel);
    });

    /// <summary>移動工具、沒有選取：拖的是整個圖層（第一步把圖層從合成結果拆下來當覆疊，之後只改位移）。</summary>
    private void MoveWholeLayer()
    {
        using var s = PhotoSession();
        Drag(s, "移動工具拖整層", s.Move, P(4000, 2250), P(5000, 2750), 100, Wait.Canvas);
        UndoRedo(s, "移動圖層");
    }

    /// <summary>
    /// 拖圖層內容框的角＝開始變形：拖曳中只換覆疊的矩陣，放開才用高品質重取樣把整張蓋回圖層 ——
    /// 所以「放開」那一行才是變形真正的成本。
    /// </summary>
    private void ScaleRotateCommit()
    {
        using var s = PhotoSession();
        s.ActiveTool = s.Move;
        var frame = s.SelectionHandles ?? throw new InvalidOperationException("移動工具下沒有圖層內容框");
        var corner = new SKPoint(frame.Right, frame.Bottom);

        Drag(s, "拖角縮放整層到 75%", s.Move, corner, P(6000, 3376), 100, Wait.Canvas,
            down: "按下（開始變形）", up: "放開（高品質蓋章）");

        // 右鍵拖曳＝旋轉（CanvasView 直接呼叫 MoveTool 的這三個方法）
        var transform = s.Transform ?? throw new InvalidOperationException("變形 session 不見了");
        var pivot = new SKPoint(transform.TargetRect.MidX, transform.TargetRect.MidY);
        var arm = transform.TargetRect.Width / 2f;
        SKPoint At(float degrees)
        {
            var radians = degrees * MathF.PI / 180f;
            return new SKPoint(pivot.X + MathF.Cos(radians) * arm, pivot.Y + MathF.Sin(radians) * arm);
        }

        Measure(s, "旋轉到 30°：按下", () => Must(s.Move.BeginRotate(s, At(0f)), "開始不了旋轉"), Wait.None);
        MeasureSteps("旋轉到 30°：每步", 100, i => s.Move.ContinueRotate(s, At(30f * (i + 1) / 100f), ToolModifiers.None));
        Measure(s, "旋轉到 30°：放開（高品質蓋章）", () => s.Move.EndRotate(s), Wait.Canvas);

        Measure(s, "CommitTransform", s.CommitTransform, Wait.Canvas);
        UndoRedo(s, "變形圖層");
    }

    /// <summary>不靠拖曳的變形入口（BeginTransform、方向鍵微調），再放大一次、最後取消。</summary>
    private void NudgeScaleUpCancel()
    {
        using var s = PhotoSession();
        s.ActiveTool = s.Move;

        Measure(s, "BeginTransform", () => Must(s.BeginTransform() != null, "開始不了變形"), Wait.Canvas);
        // 方向鍵是純平移：不重取樣，位移記在圖層的 Offset 上 —— 但沒有手勢覆疊頂著，整張畫布要重新合成
        Measure(s, "變形中方向鍵微調 1px（第一下）", () => Must(MoveTool.Nudge(s, 1, 0), "沒有東西可微調"), Wait.Canvas);
        Measure(s, "變形中方向鍵微調 1px（第二下）", () => Must(MoveTool.Nudge(s, 1, 0), "沒有東西可微調"), Wait.Canvas);

        var transform = s.Transform ?? throw new InvalidOperationException("變形 session 不見了");
        var corner = new SKPoint(transform.TargetRect.Right, transform.TargetRect.Bottom);
        Drag(s, "拖角放大整層到 112%", s.Move, corner, P(9000, 5064), 30, Wait.Canvas,
            down: "按下", up: "放開（高品質蓋章）");

        Measure(s, "CancelTransform", s.CancelTransform, Wait.Canvas);
    }
}
