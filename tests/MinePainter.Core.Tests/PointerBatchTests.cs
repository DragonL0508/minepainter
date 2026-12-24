using MinePainter.Core.IO;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>
/// 攢在一起的移動（系統合併的中間點、介面卡住時積下來的）一次交給工具：畫軌跡的每一點都要吃，
/// 其他的只看最後位置 —— 框選重播 16 個中間點，就是把同一件事白做 15 遍。
/// </summary>
public class PointerBatchTests
{
    private static EditorSession NewSession() => new(ImageCodec.CreateBlankDocument(400, 300, SKColors.White));

    private static ToolPointerEvent[] Moves(params (float X, float Y)[] points) =>
        points.Select(p => new ToolPointerEvent(new SKPoint(p.X, p.Y), 1f)).ToArray();

    private sealed class Recorder : ITool
    {
        public readonly List<SKPoint> Moves = [];
        public string Name => "記錄";
        public void OnPointerDown(ToolPointerEvent e, EditorSession session) { }
        public void OnPointerMove(ToolPointerEvent e, EditorSession session) => Moves.Add(e.DocPosition);
        public void OnPointerUp(ToolPointerEvent e, EditorSession session) { }
    }

    [Fact]
    public void 一般工具只收到最後一點()
    {
        using var session = NewSession();
        var recorder = new Recorder();

        ((ITool)recorder).OnPointerMoves(Moves((10, 10), (20, 15), (30, 40)), session);

        Assert.Equal(new SKPoint(30, 40), Assert.Single(recorder.Moves));
    }

    [Fact]
    public void 套索_中間點都在輪廓上_一批只換一次預覽()
    {
        using var session = NewSession();
        var corners = Moves((50, 50), (250, 60), (240, 200), (60, 210));
        session.Lasso.OnPointerDown(corners[0], session);

        session.Lasso.OnPointerMoves(corners.AsSpan(1), session);
        Assert.Equal(4, session.Preview!.Points.Count);
        session.Lasso.OnPointerUp(corners[^1], session);

        Assert.True(session.Selection!.CoverageAt(200, 150) == 255, "中間點被丟掉，圈出來的形狀少了一角");
    }

    [Fact]
    public void 筆刷_中間點都畫得到_一批只標一次髒()
    {
        using var session = NewSession();
        session.Brush.Settings.Radius = 6f;
        session.Brush.Settings.Smoothing = 0f;
        // 折角在中間點上：只看最後位置的話，畫出來會是一條沒有折角的直線
        var path = Moves((50, 50), (150, 200), (250, 50), (350, 200));
        session.Brush.OnPointerDown(path[0], session);
        var notified = 0;
        session.Document.Changed += _ => notified++;

        session.Brush.OnPointerMoves(path.AsSpan(1), session);
        Assert.Equal(1, notified);
        session.Brush.OnPointerUp(path[^1], session);

        var layer = (Layers.RasterLayer)session.Document.ActiveLayer!;
        foreach (var corner in path)
        {
            var pixel = new SKRectI((int)corner.DocPosition.X, (int)corner.DocPosition.Y,
                (int)corner.DocPosition.X + 1, (int)corner.DocPosition.Y + 1);
            Assert.True((Effects.LayerEffectRenderer.ReadPixels(layer.Surface, pixel)[0] & 255) < 128,
                $"筆跡沒有經過 {corner.DocPosition}");
        }
    }
}
