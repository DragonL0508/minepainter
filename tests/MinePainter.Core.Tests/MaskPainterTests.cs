using MinePainter.Core.Documents;
using MinePainter.Core.Effects;
using MinePainter.Core.History;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Selections;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using MinePainter.Core.Vectors;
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

    /// <summary>1300×800，中間一大塊全滿（走整格捷徑）、外圈是漸層覆蓋度、右下角完全沒有遮罩。</summary>
    private static MaskSurface SoftMask()
    {
        var mask = new MaskSurface();
        for (var y = 0; y < 800; y++)
        for (var x = 0; x < 1300; x++)
        {
            var edge = Math.Min(Math.Min(x, y), Math.Min(1299 - x, 799 - y));
            mask.GetForWrite(TileIndex.FromPixel(x, y)).Alpha[(y & 255) * 256 + (x & 255)] = (byte)Math.Min(255, edge * 6);
        }
        return mask;
    }

    [Theory]
    [InlineData(false, 255, 1290)]
    [InlineData(false, 255, 1000)] // 範圍的右邊切在全滿的地方：那幾格只塗一部分
    [InlineData(false, 120, 1290)]
    [InlineData(true, 255, 1290)]
    [InlineData(true, 255, 1000)]
    [InlineData(true, 90, 1290)]
    public unsafe void 蓋上遮罩_捷徑與逐像素定義一致(bool erase, byte alpha, int right)
    {
        using var layer = new RasterLayer { Offset = new SKPointI(-37, 21) }; // 圖層格線與遮罩格線錯開
        layer.Surface.Fill(new SKRectI(0, 0, 1500, 700), new SKColor(40, 90, 200));
        using var before = layer.Surface.Snapshot();

        var mask = SoftMask();
        var clip = new SKRectI(10, 30, right, 760);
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

    /// <summary>效果的預覽有時是縮小的：直接蓋進去，看起來要跟原寸蓋完再縮小一樣。</summary>
    [Theory]
    [InlineData(false, 255)]
    [InlineData(false, 120)]
    [InlineData(true, 255)]
    public void 蓋進縮小的表面_跟蓋完再縮小一樣(bool erase, byte alpha)
    {
        const int level = 2;
        var small = SKRectI.Create(1536 >> level, 768 >> level);
        var background = new SKColor(40, 90, 200);
        using var layer = new RasterLayer { Offset = new SKPointI(-36, 24) }; // 圖層格線與遮罩格線錯開
        layer.Surface.Fill(SKRectI.Create(1536, 768), background);
        using var shrunk = new TileSurface();
        shrunk.Fill(small, background);

        var mask = SoftMask();
        var clip = new SKRectI(12, 32, 1292, 760);
        var color = new SKColor(250, 30, 60, alpha);
        var blend = erase ? SKBlendMode.DstOut : SKBlendMode.SrcOver;
        MaskPainter.Paint(layer, mask, clip, color, blend);
        MaskPainter.Paint(shrunk, layer.Offset, mask, clip, color, blend, level);

        using var painted = layer.Surface.Snapshot();
        PixelProbe.Equal(TileMip.Read(painted, level, small), LayerEffectRenderer.ReadPixels(shrunk, small), 6); // 差一個像素就差 24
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

        using var entry = TileDeltaEntry.Capture("測試", layer, before, new SKRectI(0, 0, 2048, 2048));
        Assert.NotNull(entry);
        // 只有對角兩格換了一份，其餘 62 格還是原來那一格（復原握著的也就只有這兩格）
        Assert.Equal(new TileIndex[] { new(0, 0), new(7, 7) }, layer.Surface.Tiles
            .Where(t => !ReferenceEquals(t.Value, before.GetTile(t.Key)))
            .Select(t => t.Key).OrderBy(idx => idx.X));
    }

    /// <summary>整張倒滿不必把 144 MB 各填一份；之後畫到哪一格，才輪到那一格分家。</summary>
    [Fact]
    public void 蓋滿的格共用同一個tile_再畫只動到那一格()
    {
        using var layer = new RasterLayer();
        MaskPainter.Paint(layer, null, new SKRectI(0, 0, 1024, 512), SKColors.Red, SKBlendMode.SrcOver);
        var shared = layer.Surface.GetTileForRead(new TileIndex(0, 0))!;
        Assert.Equal(8, layer.Surface.TileCount);
        Assert.All(layer.Surface.Tiles.Values, tile => Assert.Same(shared, tile));

        MaskPainter.Paint(layer, null, new SKRectI(10, 10, 20, 20), SKColors.Blue, SKBlendMode.SrcOver);
        SKColor At(int x, int y)
        {
            using var pixels = layer.Surface.GetTileForRead(TileIndex.FromPixel(x, y))!.AsPixmap();
            return pixels.GetPixelColor(x & 255, y & 255);
        }
        Assert.Equal(SKColors.Blue, At(15, 15));
        Assert.Equal(SKColors.Red, At(5, 5));
        Assert.Equal(SKColors.Red, At(256 + 15, 15));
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

    private static void DragShape(EditorSession session, SKPoint from, SKPoint to)
    {
        session.Shape.OnPointerDown(new ToolPointerEvent(from, 1f), session);
        session.Shape.OnPointerMove(new ToolPointerEvent(to, 1f), session);
        session.Shape.OnPointerUp(new ToolPointerEvent(to, 1f), session);
    }

    /// <summary>
    /// 形狀與鋼筆以前拿選取的輪廓來裁：輪廓只分「有選到／沒選到」，羽化過的選取裡畫出來就是硬邊。
    /// 不透明的內容蓋滿整個選取時，圖層上留下的不透明度要剛好等於選取的覆蓋度。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public unsafe void 柔邊選取裡畫形狀與鋼筆路徑_濃淡照覆蓋度(bool pen)
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(900, 600, SKColors.Transparent));
        var layer = (RasterLayer)session.Document.ActiveLayer!;
        layer.Offset = new SKPointI(-37, 21); // 圖層格線與選取的格線錯開
        var mask = new MaskSurface();
        for (var y = 100; y < 500; y++)
        for (var x = 200; x < 700; x++) // 左右兩邊淡出，中間有整格滿的
            mask.GetForWrite(TileIndex.FromPixel(x, y)).Alpha[(y & 255) * 256 + (x & 255)] = (byte)Math.Min(255, Math.Min(x - 199, 700 - x) * 4);
        var selection = SelectionMask.FromMaskSurface(mask)!;
        session.Selection = selection;
        session.Foreground = SKColors.Black;

        if (pen)
        {
            session.ActiveTool = session.Pen;
            foreach (var p in new SKPoint[] { new(50, 50), new(850, 50), new(850, 550), new(50, 550) })
            {
                session.Pen.OnPointerDown(new ToolPointerEvent(p, 1f), session);
                session.Pen.OnPointerUp(new ToolPointerEvent(p, 1f), session);
            }
            Assert.True(PenCommands.FillPath(session));
        }
        else
        {
            session.Shape.Kind = ShapeKind.Rectangle;
            session.Shape.Filled = true;
            DragShape(session, new SKPoint(50, 50), new SKPoint(850, 550));
        }

        for (var y = 0; y < 600; y++)
        for (var x = 0; x < 900; x++)
        {
            int lx = x + 37, ly = y - 21;
            var tile = layer.Surface.GetTileForRead(TileIndex.FromPixel(lx, ly));
            var alpha = tile == null ? 0 : ((byte*)tile.Pixels)[((ly & 255) * Tile.Size + (lx & 255)) * 4 + 3];
            Assert.True(Math.Abs(alpha - selection.CoverageAt(x, y)) <= 1, $"({x},{y}) 覆蓋 {selection.CoverageAt(x, y)}，得到 {alpha}");
        }
    }

    /// <summary>大圖上拉一條對角線只碰到幾十格；其餘幾百格不能跟著複製一份、佔進復原。</summary>
    [Theory]
    [InlineData(ShapeKind.Line, false, 255)]
    [InlineData(ShapeKind.Rectangle, false, 255)]
    [InlineData(ShapeKind.Rectangle, true, 255)]
    [InlineData(ShapeKind.Ellipse, true, 130)]
    public void 形狀落地_跟直接畫在圖層上逐位元相同_沒畫到的格不動(ShapeKind kind, bool filled, byte alpha)
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(1500, 1100, SKColors.Transparent));
        var bounds = session.Document.Bounds;
        var layer = (RasterLayer)session.Document.ActiveLayer!;
        layer.Offset = new SKPointI(-37, 21); // 圖層格線與畫布錯開
        layer.Surface.Fill(new SKRectI(0, 0, 1600, 600), new SKColor(40, 90, 200, 160)); // 下半部是空的
        using var before = layer.Surface.Snapshot();
        session.Foreground = new SKColor(250, 30, 60, alpha);
        (session.Shape.Kind, session.Shape.Filled, session.Shape.StrokeWidth) = (kind, filled, 5);
        SKPoint from = new(60, 45), to = new(1430, 1020);

        DragShape(session, from, to);

        var shape = session.Shape.BuildShape(from, to, session.Foreground);
        Tile DrawnOn(Tile? old, TileIndex idx) // 照定義：整個形狀直接畫在這一格上
        {
            var result = old?.Clone(TilePool.Shared) ?? Tile.Rent(TilePool.Shared);
            using var target = SKSurface.Create(Tile.Info, result.Pixels, Tile.RowBytes);
            var cell = idx.ToPixelRect();
            target.Canvas.Translate(-cell.Left - layer.Offset.X, -cell.Top - layer.Offset.Y);
            target.Canvas.ClipRect(bounds);
            shape.Render(target.Canvas);
            target.Canvas.Flush();
            return result;
        }

        var (inked, untouched) = (0, 0);
        foreach (var idx in TileIndex.CoveringRect(new SKRectI(-256, -256, 1792, 1280)))
        {
            Tile? old = before.GetTile(idx), now = layer.Surface.GetTileForRead(idx);
            var ink = DrawnOn(null, idx);
            var blank = ink.IsBlank();
            ink.Release();
            if (blank)
            {
                Assert.True(ReferenceEquals(old, now), $"{idx} 沒畫到東西卻換了一份");
                untouched++;
                continue;
            }
            var expected = DrawnOn(old, idx);
            Assert.True(now != null && expected.PixelSpan.SequenceEqual(now.PixelSpan), $"{idx} 跟直接畫上去的不一樣");
            expected.Release();
            inked++;
        }
        Assert.True(inked > 0 && untouched > 0, $"前置：兩種格都要有（畫到 {inked}、沒畫到 {untouched}）");
    }

    [Fact]
    public void 形狀畫在選取裡_選取外的格不複製()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(2048, 1024, SKColors.White));
        var surface = ((RasterLayer)session.Document.ActiveLayer!).Surface;
        using var path = new SKPath();
        path.AddRect(new SKRect(10, 10, 200, 200));
        session.Selection = SelectionMask.FromPath(path, session.Document.Bounds);
        TileIndex near = new(0, 0), far = new(5, 2);
        Tile nearTile = surface.GetTileForRead(near)!, farTile = surface.GetTileForRead(far)!;

        session.Shape.Kind = ShapeKind.Ellipse;
        session.Shape.Filled = true;
        DragShape(session, new SKPoint(0, 0), new SKPoint(2000, 1000));
        session.Shape.Kind = ShapeKind.Rectangle;
        DragShape(session, new SKPoint(0, 0), new SKPoint(2000, 1000));

        Assert.NotSame(nearTile, surface.GetTileForRead(near));
        Assert.Same(farTile, surface.GetTileForRead(far));
        Assert.True(session.Undo());
    }
}
