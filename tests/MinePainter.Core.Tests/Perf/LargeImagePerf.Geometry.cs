using MinePainter.Core.History;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using Xunit;

namespace MinePainter.Core.Tests.Perf;

public sealed partial class LargeImagePerf
{
    [Fact]
    public void GeometryOps() => Run("幾何", () =>
    {
        Scene(FlipsAndRotations);
        Scene(ResizeImage);
        Scene(CanvasSizeAndCrop);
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
}
