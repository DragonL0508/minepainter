using MinePainter.Core.Documents;
using MinePainter.Core.History;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Selections;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>遮罩蓋進圖層的共用路徑（筆劃、油漆桶、填色、清除、提起）：捷徑的結果要跟逐像素算的一樣。</summary>
public class MaskPainterTests
{
    /// <summary>照定義逐像素算：DstOut／SrcOver，premul。</summary>
    private static uint Expected(uint dst, byte coverage, SKColor color, bool erase)
    {
        var a = color.Alpha * coverage / 255f / 255f;
        uint Channel(int shift, float src)
        {
            var d = dst >> shift & 255;
            return (uint)Math.Clamp(MathF.Round(erase ? d * (1 - a) : src * a + d * (1 - a)), 0, 255);
        }
        return Channel(24, 255) << 24 | Channel(16, color.Red) << 16 | Channel(8, color.Green) << 8 | Channel(0, color.Blue);
    }

    [Theory]
    [InlineData(false, 255)]
    [InlineData(false, 120)]
    [InlineData(true, 255)]
    [InlineData(true, 90)]
    public unsafe void 蓋上遮罩_捷徑與逐像素定義一致(bool erase, byte alpha)
    {
        using var layer = new RasterLayer { Offset = new SKPointI(-37, 21) }; // 圖層格線與遮罩格線錯開
        layer.Surface.Fill(new SKRectI(0, 0, 1500, 700), new SKColor(40, 90, 200));
        using var before = layer.Surface.Snapshot();

        // 中間一大塊全滿（走整格捷徑）、外圈是漸層覆蓋度、右下角完全沒有遮罩
        var mask = new MaskSurface();
        for (var y = 0; y < 800; y++)
        for (var x = 0; x < 1300; x++)
        {
            var edge = Math.Min(Math.Min(x, y), Math.Min(1299 - x, 799 - y));
            mask.GetForWrite(TileIndex.FromPixel(x, y)).Alpha[(y & 255) * 256 + (x & 255)] = (byte)Math.Min(255, edge * 6);
        }
        var clip = new SKRectI(10, 30, 1290, 760);
        var color = new SKColor(250, 30, 60, alpha);

        MaskPainter.Paint(layer, mask, clip, color, erase ? SKBlendMode.DstOut : SKBlendMode.SrcOver);

        for (var y = -20; y < 860; y += 3)
        for (var x = -60; x < 1500; x += 3)
        {
            int lx = x + 37, ly = y - 21;
            var idx = TileIndex.FromPixel(lx, ly);
            var at = (ly & 255) * 256 + (lx & 255);
            var old = before.GetTile(idx) is { } b ? ((uint*)b.Pixels)[at] : 0u;
            var now = layer.Surface.GetTileForRead(idx) is { } n ? ((uint*)n.Pixels)[at] : 0u;
            var coverage = clip.Contains(x, y) ? mask.GetForRead(TileIndex.FromPixel(x, y))?.Alpha[(y & 255) * 256 + (x & 255)] ?? 0 : 0;
            var want = Expected(old, (byte)coverage, color, erase);
            for (var shift = 0; shift < 32; shift += 8)
                Assert.True(Math.Abs((int)(now >> shift & 255) - (int)(want >> shift & 255)) <= 2,
                    $"({x},{y}) 覆蓋 {coverage}：得到 {now:X8}，應為 {want:X8}");
        }
    }

    [Fact]
    public void 沒碰到的格不複製也不進復原()
    {
        using var layer = new RasterLayer();
        layer.Surface.Fill(new SKRectI(0, 0, 2048, 2048), SKColors.Gray);
        using var before = layer.Surface.Snapshot();
        var mask = new MaskSurface();
        foreach (var idx in new[] { new TileIndex(0, 0), new TileIndex(7, 7) }) Array.Fill(mask.GetForWrite(idx).Alpha, (byte)200);

        MaskPainter.Paint(layer, mask, new SKRectI(0, 0, 2048, 2048), SKColors.Red, SKBlendMode.SrcOver);

        var entry = TileDeltaEntry.Capture("測試", layer, before, new SKRectI(0, 0, 2048, 2048));
        Assert.Equal(2 * 2 * Tile.BytesPerTile, entry!.MemoryCost); // 只有對角兩格，各前後一份
        entry.Dispose();
    }

    [Fact]
    public void 整張塗滿與清空_不留空格_復原回到原樣()
    {
        var doc = ImageCodec.CreateBlankDocument(2000, 1500, SKColors.CornflowerBlue);
        using var session = new EditorSession(doc);
        var layer = (RasterLayer)doc.ActiveLayer!;
        EditCommands.SelectAll(session);

        EditCommands.EraseSelection(session);
        Assert.Equal(0, layer.Surface.TileCount);

        session.Undo();
        using var image = OutputRender.Render(doc);
        using var pixels = image.PeekPixels();
        Assert.Equal(SKColors.CornflowerBlue, pixels.GetPixelColor(1999, 1499));
        Assert.Equal(SKColors.CornflowerBlue, pixels.GetPixelColor(1000, 700));
    }

    [Fact]
    public void 橢圓選取填色_最外圈的反鋸齒像素也要畫到()
    {
        var doc = ImageCodec.CreateBlankDocument(300, 300, SKColors.Transparent);
        using var session = new EditorSession(doc);
        using var path = new SKPath();
        path.AddOval(new SKRect(50.7f, 50.7f, 200.3f, 200.3f));
        var selection = SelectionMask.FromPath(path, doc.Bounds);
        session.Selection = selection;
        // 前提：頂端有一列覆蓋不到一半的像素落在 Bounds 之外
        Assert.True(selection.CoverageAt(125, selection.Bounds.Top - 1) is > 0 and < 128);

        session.Foreground = SKColors.Black;
        EditCommands.FillSelection(session);

        using var image = OutputRender.Render(doc);
        using var pixels = image.PeekPixels();
        Assert.True(pixels.GetPixelColor(125, selection.Bounds.Top - 1).Alpha > 0, "反鋸齒邊被 Bounds 切掉了");
    }
}
