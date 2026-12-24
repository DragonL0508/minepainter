using MinePainter.Core.History;
using MinePainter.Core.Layers;
using MinePainter.Core.Selections;
using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.Tools;

/// <summary>油漆桶：flood fill 區域以前景色填入作用中圖層（受選取遮罩裁切）。</summary>
public sealed class FillTool : ITool
{
    public string Name => "油漆桶";

    public void OnPointerDown(ToolPointerEvent e, EditorSession session)
    {
        if (session.Document.ActiveLayer is not RasterLayer layer) return;
        // 輪廓物件沒有像素可倒：油漆桶點它＝換填色
        if (layer.HitTest(e.DocPosition) is Vectors.PathElement path)
        {
            VectorCommands.ReplaceElement(session.Document, session.History, layer, path,
                path with { Color = session.Foreground }, "路徑填色");
            return;
        }
        if (layer.IsTextLayer)
        {
            session.Notify("文字圖層不能直接繪製；要畫請先「圖層文字平面化」");
            return;
        }
        var doc = session.Document;
        var seed = new SKPointI((int)e.DocPosition.X, (int)e.DocPosition.Y);
        if (seed.X < 0 || seed.Y < 0 || seed.X >= doc.Width || seed.Y >= doc.Height) return;

        // 選取存在且點在選取外 → 不動作
        if (session.Selection != null && session.Selection.CoverageAt(seed.X, seed.Y) == 0) return;

        TileDeltaEntry? entry;
        SKRectI dirty;
        lock (doc.SyncRoot)
        {
            var region = FloodFiller.Fill(layer, seed, session.Tolerance, doc.Bounds);
            if (region.IsEmpty) return;

            // 與選取交集
            var mask = session.Selection != null
                ? SelectionMask.Combine(region, session.Selection, SelectionCombineMode.Intersect)!
                : region;

            using var before = layer.Surface.Snapshot();
            dirty = SKRectI.Intersect(mask.Mask.TileExtent, doc.Bounds);
            MaskPainter.Paint(layer, mask.Mask, dirty, session.Foreground, SKBlendMode.SrcOver);

            var affected = new SKRectI(
                dirty.Left - layer.Offset.X, dirty.Top - layer.Offset.Y,
                dirty.Right - layer.Offset.X, dirty.Bottom - layer.Offset.Y);
            entry = TileDeltaEntry.Capture(Name, layer, before, affected);
        }

        if (entry != null) session.History.Push(entry);
        layer.Invalidate(dirty);
    }

    public void OnPointerMove(ToolPointerEvent e, EditorSession session)
    {
    }

    public void OnPointerUp(ToolPointerEvent e, EditorSession session)
    {
    }
}
