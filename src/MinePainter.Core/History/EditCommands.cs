using MinePainter.Core.Compositing;
using MinePainter.Core.Layers;
using MinePainter.Core.Selections;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using SkiaSharp;

namespace MinePainter.Core.History;

/// <summary>選取範圍相關的編輯指令（全選／反轉／清除／填滿）。</summary>
public static class EditCommands
{
    public static void SelectAll(EditorSession session)
    {
        var doc = session.Document;
        // 文字圖層沒有可選的像素（要畫得先平面化），選了只會讓「移動選取內容」提起一塊空白
        if (doc.ActiveLayer is RasterLayer { IsTextLayer: true })
        {
            session.Notify("文字圖層不能選取像素；要編輯像素請先「圖層文字平面化」");
            return;
        }
        using var path = new SKPath();
        path.AddRect(SKRect.Create(0, 0, doc.Width, doc.Height));
        SelectionCommands.SetSelection(session, SelectionMask.FromPath(path, doc.Bounds), "全選");
    }

    /// <summary>反轉選取；沒有選取時等同全選。</summary>
    public static void InvertSelection(EditorSession session)
    {
        var doc = session.Document;
        if (session.Selection is not { IsEmpty: false } selection)
        {
            SelectAll(session);
            return;
        }

        using var full = new SKPath();
        full.AddRect(SKRect.Create(0, 0, doc.Width, doc.Height));
        var everything = SelectionMask.FromPath(full, doc.Bounds);
        var inverted = SelectionMask.Combine(everything, selection, SelectionCombineMode.Subtract);
        SelectionCommands.SetSelection(session, inverted is { IsEmpty: true } ? null : inverted, "反轉選取");
    }

    /// <summary>清除選取範圍內的像素（沒有選取時清空整個圖層）。</summary>
    public static void EraseSelection(EditorSession session) =>
        PaintSelection(session, null, "清除選取範圍");

    /// <summary>以前景色填滿選取範圍（沒有選取時填滿整個圖層）。</summary>
    public static void FillSelection(EditorSession session) =>
        PaintSelection(session, session.Foreground, "填滿選取範圍");

    /// <summary>color 為 null = 清除；否則以該色填入。兩者只差一個 blend mode。</summary>
    private static void PaintSelection(EditorSession session, SKColor? color, string label)
    {
        var doc = session.Document;
        if (doc.ActiveLayer is not RasterLayer layer)
        {
            session.Notify("請先選擇一個圖層");
            return;
        }
        if (layer.IsTextLayer)
        {
            session.Notify("文字圖層不能直接繪製；要畫請先「圖層文字平面化」");
            return;
        }

        session.CommitFloating(keepPastedSelection: true); // 剛貼上就填色，填的是那一塊，不是整層

        var selection = session.Selection is { IsEmpty: false } active ? active : null;
        // 用有格子的範圍而不是選取的 Bounds：後者只框 ≥128，反鋸齒邊最外圈會畫不到、也不進 undo
        var docRect = SKRectI.Intersect(selection?.Mask.TileExtent ?? doc.Bounds, doc.Bounds);
        if (docRect.Width <= 0 || docRect.Height <= 0) return;

        var layerRect = new SKRectI(
            docRect.Left - layer.Offset.X, docRect.Top - layer.Offset.Y,
            docRect.Right - layer.Offset.X, docRect.Bottom - layer.Offset.Y);

        IHistoryEntry? entry;
        var touchedRect = layerRect; // 圖層座標：undo 與失效的範圍
        lock (doc.SyncRoot)
        {
            using var before = layer.Surface.Snapshot();

            // 清除要延伸到畫布外（見 ReadCoverageRow）；填色照舊只畫在畫布內
            if (!color.HasValue)
            {
                var content = layer.Surface.ExactContentBounds();
                if (content.Width > 0 && content.Height > 0) touchedRect = SKRectI.Union(layerRect, content);
            }

            // 清除：原始高清來源也把同一塊挖掉（快速模式輸出時才不會拿代理放大）；填色就只能作廢
            var sourceBefore = color.HasValue ? null : layer.ValidPixelSource;
            LayerPixelSource? sourceAfter = null;
            if (sourceBefore != null)
            {
                sourceAfter = selection == null
                    ? sourceBefore.Masked(SKRectI.Empty, []) // 整層清掉：原圖也一點不留
                    : EraseFromSource(sourceBefore, selection, doc.Bounds, docRect, touchedRect, layer.Offset);
                layer.TakePixelSource(); // 舊的留給 undo
            }

            if (selection == null && !color.HasValue) layer.Surface.ClearOutside(SKRectI.Empty); // 整層清掉：一格格拿走就好
            else
            {
                // 用遮罩的覆蓋度當筆刷，軟邊界自然保留
                MaskPainter.Paint(layer, selection?.Mask, docRect, color ?? SKColors.White,
                    color.HasValue ? SKBlendMode.SrcOver : SKBlendMode.DstOut);
                if (selection != null && !color.HasValue) EraseBeyondCanvas(layer, selection, doc.Bounds, touchedRect);
            }
            entry = TileDeltaEntry.Capture(label, layer, before, touchedRect);
            if (sourceAfter != null)
            {
                sourceAfter.Revision = layer.Surface.Revision;
                layer.SetPixelSource(sourceAfter);
                if (entry != null) entry = new PixelSourceSwapEntry(entry, layer, sourceBefore, sourceAfter);
            }
        }

        if (entry != null) session.History.Push(entry);
        layer.Invalidate(new SKRectI(
            touchedRect.Left + layer.Offset.X, touchedRect.Top + layer.Offset.Y,
            touchedRect.Right + layer.Offset.X, touchedRect.Bottom + layer.Offset.Y));
    }

    /// <summary>
    /// 清除用的選取覆蓋度，一次讀一列（文件座標，從 (docX, docY) 往右），定義域延伸到畫布外：
    /// 畫布外的點取「夾回畫布後最近那一格」的覆蓋度。選取範圍本身永遠夾在畫布內，但圖層可以持有畫布外的像素
    /// （放大、平移出去的部分）；不延伸的話那些像素永遠選不到也清不掉，卻照樣被外框／光暈算進去
    /// （2026-09-17 使用者回報「放大後去背，畫布外沒清掉的會留著影響外框，用 delete 還清不掉」）。
    /// 語意＝選取貼到畫布哪一邊，那一邊外面的東西就一起清。
    /// </summary>
    private static void ReadCoverageRow(SelectionMask selection, SKRectI canvas, int docX, int docY, Span<byte> row)
    {
        var y = Math.Clamp(docY, canvas.Top, canvas.Bottom - 1);
        var left = Math.Clamp(canvas.Left - docX, 0, row.Length);
        var right = Math.Clamp(canvas.Right - docX, 0, row.Length);
        row[..left].Fill(selection.CoverageAt(canvas.Left, y));
        row[right..].Fill(selection.CoverageAt(canvas.Right - 1, y));
        if (right > left) selection.Mask.CopyTo(new SKRectI(docX + left, y, docX + right, y + 1), row[left..right]);
    }

    /// <summary>原始高清來源挖掉選取蓋到的部分。須在 SyncRoot 內呼叫。</summary>
    /// <param name="painted">選取有覆蓋的範圍（文件座標，畫布內）。</param>
    /// <param name="touched">這次清除會碰到的範圍（圖層座標，含畫布外的內容）。</param>
    private static LayerPixelSource EraseFromSource(LayerPixelSource source, SelectionMask selection, SKRectI canvas,
        SKRectI painted, SKRectI touched, SKPointI offset)
    {
        touched.Offset(offset.X, offset.Y);
        // 選取貼到哪一邊才往那一邊延伸；其餘地方的覆蓋度是 0，不必問
        var area = new SKRectI(
            painted.Left == canvas.Left ? touched.Left : painted.Left,
            painted.Top == canvas.Top ? touched.Top : painted.Top,
            painted.Right == canvas.Right ? touched.Right : painted.Right,
            painted.Bottom == canvas.Bottom ? touched.Bottom : painted.Bottom);
        var keep = new byte[area.Width * area.Height];
        CompositeWorkers.Run(area.Height, y =>
        {
            var row = keep.AsSpan(y * area.Width, area.Width);
            ReadCoverageRow(selection, canvas, area.Left, area.Top + y, row);
            foreach (ref var value in row) value = (byte)(255 - value);
        });
        area.Offset(-offset.X, -offset.Y);
        return source.Masked(area, keep, outside: 255);
    }

    /// <summary>把 <paramref name="rect"/>（圖層座標）裡落在畫布外的像素依延伸覆蓋度清掉。須在 SyncRoot 內呼叫。</summary>
    private static unsafe void EraseBeyondCanvas(RasterLayer layer, SelectionMask selection, SKRectI canvas, SKRectI rect)
    {
        // 選取沒貼到畫布任何一邊：畫布外的延伸覆蓋度全是 0，不必掃
        var b = selection.Bounds;
        if (b.Left > canvas.Left && b.Top > canvas.Top && b.Right < canvas.Right && b.Bottom < canvas.Bottom) return;

        var surface = layer.Surface;
        var offset = layer.Offset;
        var cells = TileIndex.CoveringRect(rect).ToArray();
        CompositeWorkers.Run(cells.Length, i =>
        {
            var tile = surface.GetTileForRead(cells[i]);
            var cell = cells[i].ToPixelRect();
            cell.Offset(offset.X, offset.Y); // 這一格在文件上的位置
            if (tile == null || canvas.Contains(cell)) return; // 整格都在畫布內的，前一趟處理過了

            var px = (uint*)tile.Pixels;
            var writing = false; // 真的有像素要改才取寫入權：清不到東西的格不要白白複製，也不進 undo
            Span<byte> coverage = stackalloc byte[Tile.Size];
            for (var y = 0; y < Tile.Size; y++)
            {
                ReadCoverageRow(selection, canvas, cell.Left, cell.Top + y, coverage);
                for (var x = 0; x < Tile.Size; x++)
                {
                    var at = y * Tile.Size + x;
                    if (coverage[x] == 0 || px[at] == 0 || canvas.Contains(cell.Left + x, cell.Top + y)) continue;
                    if (!writing)
                    {
                        tile = surface.GetTileForWrite(cells[i]);
                        px = (uint*)tile.Pixels;
                        writing = true;
                    }
                    px[at] = LayerPixelSource.ScalePremul(px[at], (byte)(255 - coverage[x]));
                }
            }
            if (writing && tile.IsBlank()) surface.RemoveTile(cells[i]);
        });
    }
}
