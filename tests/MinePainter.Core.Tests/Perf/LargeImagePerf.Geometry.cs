using System.Diagnostics;
using MinePainter.Core.History;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests.Perf;

public sealed partial class LargeImagePerf
{
    [Fact]
    public void GeometryOps() => Run("幾何", () =>
    {
        Scene(FlipsAndRotations);
        Scene(TurnWithSelection);
        Scene(TurnManyLayers);
        Scene(ResizeImage);
        Scene(CanvasSizeAndCrop);
        Scene(EraseWithOriginal);
    });

    private void FlipsAndRotations()
    {
        using var s = PhotoSession();
        var layer = (RasterLayer)s.Document.ActiveLayer!;

        Command(s, "水平翻轉圖層", () => ImageCommands.FlipLayer(s, layer, GeometryOp.FlipHorizontal, "水平翻轉圖層"));
        Command(s, "影像水平翻轉", () => DocumentCommands.ApplyGeometry(s, GeometryOp.FlipHorizontal, "水平翻轉"));
        Command(s, "影像旋轉 90°", () => DocumentCommands.ApplyGeometry(s, GeometryOp.Rotate90CW, "順時針旋轉 90°"));
        Command(s, "影像旋轉 180°", () => DocumentCommands.ApplyGeometry(s, GeometryOp.Rotate180, "旋轉 180°"));
    }

    private void TurnWithSelection()
    {
        using var s = PhotoSession();
        SelectRect(s, P(1000, 750), P(7000, 3750));
        Command(s, "影像水平翻轉（有選取）", () => DocumentCommands.ApplyGeometry(s, GeometryOp.FlipHorizontal, "水平翻轉"));
        Command(s, "影像旋轉 90°（有選取）", () => DocumentCommands.ApplyGeometry(s, GeometryOp.Rotate90CW, "順時針旋轉 90°"));
    }

    private void TurnManyLayers()
    {
        var doc = PhotoDocument();
        using (var pixmap = Photo.PeekPixels())
        {
            for (var i = 2; i <= 8; i++)
            {
                var layer = new RasterLayer { Name = $"相片 {i}" };
                layer.Surface.CopyFrom(pixmap, SKPointI.Empty); // 各自一份像素：用複製圖層的話格子是共用的
                lock (doc.SyncRoot) doc.Root.Add(layer);
            }
        }

        using var s = OpenSession(doc);
        InBackground(s, "影像旋轉 90°（8 層）", () => DocumentCommands.ApplyGeometry(s, GeometryOp.Rotate90CW, "順時針旋轉 90°"));
        InBackground(s, "影像旋轉 90°（8 層）：復原", () => Must(s.Undo(), "沒有可復原的步驟"));
        InBackground(s, "影像旋轉 90°（8 層）：重做", () => Must(s.Redo(), "沒有可重做的步驟"));
    }

    /// <summary>
    /// 工作放背景跑，這條執行緒學畫面一直去拿文件鎖。工作再久都還能轉進度，
    /// 鎖被握住多久，整個視窗（連進度條）就停多久。
    /// </summary>
    private void InBackground(EditorSession s, string op, Action action)
    {
        var worst = 0.0;
        if (!Measure(s, op, () =>
            {
                var job = Task.Run(action);
                while (!job.IsCompleted)
                {
                    var asked = Stopwatch.GetTimestamp();
                    lock (s.Document.SyncRoot) { }
                    worst = Math.Max(worst, Stopwatch.GetElapsedTime(asked).TotalMilliseconds);
                    Thread.Sleep(1);
                }
                job.GetAwaiter().GetResult();
            })) return;
        Write($"{op} →期間畫面最久停多久", Ms(worst));
    }

    private void ResizeImage()
    {
        using var s = PhotoSession();
        Command(s, "調整影像大小 50%", () => ImageCommands.ResizeImage(s, _w / 2, _h / 2));
        Command(s, "調整影像大小 200%", () => ImageCommands.ResizeImage(s, _w * 2, _h * 2));
    }

    private void CanvasSizeAndCrop()
    {
        using var s = PhotoSession();

        // 影像選單的「畫布大小」對話框走帶錨點的這一支；這裡是四邊各加大、內容置中
        var wider = (int)P(10000, 0).X;
        var taller = (int)P(0, 5501).Y;
        Command(s, "畫布大小（8000×4501→10000×5501，置中）", () => ImageCommands.ResizeCanvas(s, wider, taller, 0.5f, 0.5f));

        SelectRect(s, P(1000, 750), P(7000, 3750));
        Command(s, "裁切至選取（6000×3000）", () => DocumentCommands.CropToSelection(s));
    }

    /// <summary>縮小過的圖層還帶著原本 3600 萬像素的那張：清除選取要連原圖一起挖掉同一塊。</summary>
    private void EraseWithOriginal()
    {
        using var s = PhotoSession();
        ImageCommands.ResizeImage(s, _w / 2, _h / 2);
        WaitForCanvas(s);
        SelectRect(s, P(500, 375), P(3500, 1875));
        Command(s, "清除選取（圖層帶著原圖）", () => EditCommands.EraseSelection(s));
    }
}
