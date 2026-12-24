using MinePainter.Core.Documents;
using MinePainter.Core.Layers;
using MinePainter.Core.Selections;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using SkiaSharp;

namespace MinePainter.Core.History;

/// <summary>
/// paint.net「影像」與「圖層」選單裡的幾何類指令：調整影像大小（重新取樣）、
/// 調整畫布大小（含錨點）、單一圖層翻轉、從檔案匯入圖層。
/// </summary>
/// <summary>調整影像大小的重新取樣方式（paint.net：最佳品質／雙線性／最接近像素）。</summary>
public enum ResampleMode
{
    /// <summary>雙三次（放大平滑、縮小走 mipmap）；照片與一般插畫的預設。</summary>
    Bicubic,
    /// <summary>雙線性：較軟、沒有雙三次的輕微過衝。</summary>
    Bilinear,
    /// <summary>最接近像素：不混色，像素圖／點陣風整數倍縮放用。</summary>
    Nearest,
    /// <summary>像素圖（Scale2x／3x）：放大時把樓梯削成斜線、不產生新顏色；縮小同雙三次。</summary>
    PixelArt,
}

public static class ImageCommands
{
    // ---- 調整影像大小 ----

    /// <summary>
    /// 所有圖層以高品質重新取樣到新尺寸；文字物件、效果、遮色片等比縮放；選取範圍丟棄。
    /// 重取樣在鎖外做（畫面照常更新），所以不要握著 SyncRoot 呼叫；新舊兩份都留著，復原與重做只是對調。
    /// </summary>
    /// <param name="outputWidth">
    /// 完成後的輸出解析度（快速模式用；0 = 跟著畫布）。與畫布尺寸一起進 undo，
    /// 「轉成快速模式／轉成完整解析度」因此是一步可復原的操作。
    /// </param>
    public static void ResizeImage(EditorSession session, int width, int height, string label = "調整影像大小",
        ResampleMode resample = ResampleMode.Bicubic, int outputWidth = 0, int outputHeight = 0)
    {
        var doc = session.Document;
        if (width < 1 || height < 1 || (width == doc.Width && height == doc.Height)) return;

        var sx = width / (float)doc.Width;
        var sy = height / (float)doc.Height;
        var canvas = new SKSizeI(width, height);
        var budget = new ScaleRules.Budget();
        var draft = new ContentDraft(doc, doc.Descendants());
        draft.Edit(node => ScaleRules.ScaleNode(node, sx, sy, resample, SKRectI.Create(canvas), budget));
        DocumentSwapEntry.Commit(session, label, draft, canvas, selection: null,
            output: new SKSizeI(outputWidth, outputHeight));
    }

    /// <summary>把表面某範圍（圖層座標）讀成 SKBitmap（premul BGRA）。</summary>
    public static SKBitmap ReadRegion(TileSurface surface, SKRectI rect)
    {
        var bitmap = new SKBitmap(new SKImageInfo(rect.Width, rect.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        surface.CopyTo(rect, bitmap.GetPixels(), bitmap.RowBytes);
        return bitmap;
    }

    // ---- 調整畫布大小（錨點） ----

    /// <summary>
    /// 改變畫布大小，anchorX/anchorY 為 0、0.5、1（左/中/右、上/中/下）決定原內容貼在哪一邊；
    /// 圖層像素不重取樣，只平移 Offset。
    /// </summary>
    public static void ResizeCanvas(EditorSession session, int width, int height, float anchorX, float anchorY,
        string label = "調整畫布大小")
    {
        var doc = session.Document;
        if (width < 1 || height < 1 || (width == doc.Width && height == doc.Height)) return;

        var dx = (int)Math.Round((width - doc.Width) * Math.Clamp(anchorX, 0f, 1f));
        var dy = (int)Math.Round((height - doc.Height) * Math.Clamp(anchorY, 0f, 1f));
        var oldSize = new SKSizeI(doc.Width, doc.Height);
        var newSize = new SKSizeI(width, height);
        var oldOutput = new SKSizeI(doc.OutputWidth, doc.OutputHeight);
        var before = session.Selection;
        var after = dx == 0 && dy == 0 ? before : null; // 原點沒動，選取就留著

        Shift(session, newSize, dx, dy, after);
        session.History.Push(new ActionHistoryEntry(label, SKRectI.Empty,
            undo: _ =>
            {
                Shift(session, oldSize, -dx, -dy, before);
                doc.SetOutputSize(oldOutput.Width, oldOutput.Height); // 照比例算回來會差一點
            },
            redo: _ => Shift(session, newSize, dx, dy, after),
            memoryCost: SelectionCommands.HeldMask(before, after)));
    }

    /// <summary>換畫布尺寸，內容整個平移。只改位移、不碰像素，所以復原就是搬回去，不必留一份。</summary>
    private static void Shift(EditorSession session, SKSizeI canvas, int dx, int dy, SelectionMask? selection)
    {
        var doc = session.Document;
        lock (doc.SyncRoot)
        {
            if (dx != 0 || dy != 0)
                foreach (var node in doc.Descendants()) DocumentCommands.Translate(node, dx, dy);
            DocumentCommands.Refresh(doc, canvas);
        }
        session.ApplySelection(selection);
    }

    // ---- 單一圖層翻轉 ----

    /// <summary>只翻轉一個圖層（以畫布為軸）；翻轉互為反操作，undo 不存像素。</summary>
    public static void FlipLayer(EditorSession session, RasterLayer layer, GeometryOp op, string label)
    {
        var doc = session.Document;
        Turn(doc, layer, op);
        session.History.Push(new ActionHistoryEntry(label, doc.Bounds,
            undo: d => Turn(d, layer, GeometryTransform.Inverse(op)),
            redo: d => Turn(d, layer, op)));
    }

    private static void Turn(Document doc, RasterLayer layer, GeometryOp op)
    {
        var canvas = new SKSizeI(doc.Width, doc.Height);
        using var draft = new ContentDraft(doc, [layer]);
        draft.Edit(node => DocumentCommands.Turn(node, op, canvas));
        lock (doc.SyncRoot)
        {
            draft.Swap();
            layer.InvalidateAll();
        }
    }

    // ---- 從檔案匯入圖層 ----

    /// <summary>把影像放進新圖層（插在作用中圖層上方）並設為作用中；可 undo。大圖改走 <see cref="BuildImageLayer"/>。</summary>
    public static RasterLayer ImportImageLayer(EditorSession session, SKBitmap bitmap, string name,
        SKPointI offset = default, string label = "匯入圖層")
    {
        var layer = BuildImageLayer(session.Document, bitmap, name, offset);
        AttachImageLayer(session, layer, label);
        return layer;
    }

    /// <summary>
    /// 把影像做成一層，還沒掛進文件：只看文件的尺寸比例、不取鎖，在背景執行緒做
    /// （8000×4501 抄像素、快速模式還要重取樣，都是幾百毫秒）。之後在介面執行緒 <see cref="AttachImageLayer"/>。
    /// <paramref name="offset"/> 是影像左上角在畫布上的位置（快速模式下是代理畫布的座標）。
    /// </summary>
    public static RasterLayer BuildImageLayer(Document doc, SKBitmap bitmap, string name, SKPointI offset = default)
    {
        var layer = new RasterLayer { Name = name, Offset = offset };

        // 快速模式：畫布是代理，放進來的圖也要照同樣比例縮，不然一張 4K 圖會塞爆 1080p 的畫布。
        // 原圖留成「原始高清來源」，輸出時直接從它重畫（見 Documents.OutputRender）。
        var scale = doc.IsFastMode ? 1f / doc.OutputScale : 1f;
        if (scale < 0.999f)
        {
            var w = Math.Max(1, (int)MathF.Round(bitmap.Width * scale));
            var h = Math.Max(1, (int)MathF.Round(bitmap.Height * scale));
            using var small = bitmap.Resize(
                new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul), SKFilterQuality.High);
            if (small != null)
            {
                using var smallPixels = small.PeekPixels();
                layer.Surface.CopyFrom(smallPixels, SKPointI.Empty);
                layer.SetPixelSource(new Layers.LayerPixelSource(
                    SKImage.FromBitmap(bitmap), // 會自己複製一份
                    new SKRectI(0, 0, bitmap.Width, bitmap.Height),
                    SKMatrix.CreateScale(scale, scale),
                    offset,
                    SKRect.Create(0, 0, w, h),
                    0f,
                    new SKSize(bitmap.Width, bitmap.Height),
                    layer.Surface.Revision));
            }
        }
        else
        {
            using var pixmap = bitmap.PeekPixels();
            layer.Surface.CopyFrom(pixmap, SKPointI.Empty);
        }
        return layer;
    }

    /// <summary>把做好的一層插在作用中圖層上方並設為作用中；一步 undo。</summary>
    public static void AttachImageLayer(EditorSession session, RasterLayer layer, string label = "匯入圖層")
    {
        var doc = session.Document;
        var active = doc.ActiveLayer;
        var parent = active?.Parent ?? doc.Root;
        var index = active?.Parent != null ? parent.IndexOf(active) + 1 : parent.Children.Count;
        LayerCommands.InsertLayer(doc, session.History, parent, index, layer, label);
        lock (doc.SyncRoot) doc.ActiveLayer = layer;
    }
}
