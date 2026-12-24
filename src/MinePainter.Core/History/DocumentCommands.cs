using MinePainter.Core.Compositing;
using MinePainter.Core.Documents;
using MinePainter.Core.Effects;
using MinePainter.Core.Layers;
using MinePainter.Core.Selections;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using MinePainter.Core.Vectors;
using SkiaSharp;

namespace MinePainter.Core.History;

/// <summary>畫布層級的操作：翻轉、旋轉、裁切、平面化。</summary>
public static class DocumentCommands
{
    /// <summary>
    /// 翻轉／旋轉整份文件。這些操作互為反操作，所以 undo 不必存任何像素 ——
    /// 直接套用反操作即可。
    /// </summary>
    public static void ApplyGeometry(EditorSession session, GeometryOp op, string label)
    {
        var doc = session.Document;
        var before = session.Selection;
        var after = before;
        if (before is { IsEmpty: false })
        {
            // 選取範圍跟著轉（Pinta 是直接丟棄；保留體驗更好）。前後兩份都留著，復原、重做不必重算
            after = SelectionMask.FromMaskSurface(
                GeometryTransform.TransformMask(before.Mask, op, new SKSizeI(doc.Width, doc.Height)));
        }

        Turn(session, op, after);
        session.History.Push(new ActionHistoryEntry(label, SKRectI.Empty,
            undo: _ => Turn(session, GeometryTransform.Inverse(op), before),
            redo: _ => Turn(session, op, after),
            memoryCost: SelectionCommands.HeldMask(before, after)) { Recomputes = true });
    }

    private static void Turn(EditorSession session, GeometryOp op, SelectionMask? selection)
    {
        var doc = session.Document;
        var canvas = new SKSizeI(doc.Width, doc.Height);
        // 平常在鎖外整份轉好再一次對調，畫面照常。新舊兩份放不下的話就握著鎖一層一層來：
        // 畫面會停一下，總比整台電腦開始換頁好
        using var draft = HasRoomForCopy(doc) ? new ContentDraft(doc, doc.Descendants()) : null;
        draft?.Edit(node => Turn(node, op, canvas));
        lock (doc.SyncRoot)
        {
            if (draft != null) draft.Swap();
            else TurnOneByOne(doc, op, canvas);
            Refresh(doc, GeometryTransform.ResultSize(op, canvas));
            session.ApplySelection(selection); // 跟內容同一次換掉，才不會有一幀選取框對不上
        }
    }

    /// <summary>整份像素再多放一份還撐得住嗎。共用的格轉完就各自一份，所以照格數算。</summary>
    private static bool HasRoomForCopy(Document doc)
    {
        lock (doc.SyncRoot)
        {
            var tiles = RasterLayers(doc.Root).Sum(l => (long)l.Surface.TileCount + l.FxCache.Surface.TileCount);
            return tiles * Tile.BytesPerTile <= AI.SystemMemory.SafeRequestBytes;
        }
    }

    /// <summary>
    /// 一層一層轉，同時只多佔一層。須在 SyncRoot 內：畫面不能看到只轉了一半的文件。
    /// 中途失敗就把轉過的轉回去 —— 這一步還沒進歷史，使用者自己救不回來。
    /// </summary>
    internal static void TurnOneByOne(Document doc, GeometryOp op, SKSizeI canvas)
    {
        var turned = new List<LayerNode>();
        try
        {
            foreach (var node in doc.Descendants())
            {
                TurnLive(node, op, canvas);
                turned.Add(node);
            }
        }
        catch
        {
            var size = GeometryTransform.ResultSize(op, canvas);
            foreach (var node in turned) TurnLive(node, GeometryTransform.Inverse(op), size);
            throw;
        }

        void TurnLive(LayerNode node, GeometryOp by, SKSizeI size)
        {
            using var draft = new ContentDraft(doc, [node]);
            draft.Edit(copy => Turn(copy, by, size));
            draft.Swap();
        }
    }

    /// <summary>一個節點（不含子節點）跟著整張畫布翻轉／旋轉。</summary>
    internal static void Turn(LayerNode node, GeometryOp op, SKSizeI canvas)
    {
        if (node.Mask is { } mask) node.Mask = GeometryTransform.Transform(mask, op, canvas);
        MapEffectMasks(node, fx => fx with
        {
            Mask = GeometryTransform.TransformMask(fx.Mask!, op, canvas),
            // 錨點是「圖層座標 → 遮罩座標」的差。圖層的位移照畫布映射；群組永遠沒有位移，差值只剩轉向
            MaskAnchor = fx.MaskAnchor is { } anchor
                ? GeometryTransform.MapPoint(op, anchor, node is RasterLayer ? canvas : SKSizeI.Empty)
                : null,
        });
        if (node is not RasterLayer layer)
        {
            node.FxCache.Rendered = false; // 群組的效果快取是文件座標，轉完對不上格線：等背景重算
            return;
        }

        var matrix = GeometryTransform.Matrix(op, canvas);
        var offset = GeometryTransform.MapPoint(op, layer.Offset, canvas);
        var source = layer.ValidPixelSource?.Rebased(matrix, layer.Offset, offset);
        layer.ReplaceSurface(GeometryTransform.Transform(layer.Surface, op));
        layer.Offset = offset;
        if (source != null)
        {
            source.Revision = layer.Surface.Revision;
            layer.SetPixelSource(source);
        }

        // 效果在背景重算之前先拿轉過的頂著，畫面才不會閃一下沒有效果的樣子。
        // 物件併在快取裡的話不行：文字只搬位置不轉
        if (layer.HasElements) layer.FxCache.Rendered = false;
        else if (layer.EffectsRendered)
        {
            var turned = GeometryTransform.Transform(layer.FxCache.Surface, op);
            layer.FxCache.Surface.Dispose();
            layer.FxCache.Surface = turned;
        }

        foreach (var element in layer.Elements.ToList())
        {
            // 輪廓是形狀不是字，整個跟著轉／翻；文字只搬位置，維持可讀
            if (element is PathElement path) layer.ReplaceElement(path.Mapped(matrix.MapPoint));
            else if (element is TextElement text) layer.ReplaceElement(text with { Position = matrix.MapPoint(text.Position) });
        }
    }

    /// <summary>一個節點（不含子節點）在文件上平移。像素與原始高清來源不動，只改位移。</summary>
    internal static void Translate(LayerNode node, int dx, int dy)
    {
        var layer = node as RasterLayer;
        node.Mask = node.Mask?.Translated(dx, dy);
        MapEffectMasks(node, fx =>
        {
            // 圖層：遮罩釘在圖層上，錨點不變（沒記的補記，不然會留在畫布原處）；群組沒有位移，由錨點記
            var anchor = fx.MaskAnchor ?? node.EffectOffset;
            return fx with { MaskAnchor = layer != null ? anchor : new SKPointI(anchor.X - dx, anchor.Y - dy) };
        });
        if (layer == null)
        {
            // 群組的效果快取是文件座標，搬完對不上：等背景重算
            node.FxCache.MarkAllDirty();
            node.FxCache.Rendered = false;
            return;
        }
        layer.Offset = new SKPointI(layer.Offset.X + dx, layer.Offset.Y + dy);
        // 物件與圖層搬的是同一段整數位移：在圖層座標裡沒有動，效果快取照樣能用
        foreach (var element in layer.Elements.ToList())
            layer.ReplaceElement(element.Translated(dx, dy), effectsUnchanged: true);
        layer.FxCache.FollowOffset(layer.Offset);
    }

    private static void MapEffectMasks(LayerNode node, Func<LayerEffect, LayerEffect> map)
    {
        var mapped = node.Effects.Select(fx => fx.Mask == null ? fx : map(fx)).ToArray();
        if (!mapped.SequenceEqual(node.Effects)) node.SetEffects(mapped); // 沒變就別碰：換清單會讓整串效果重算
    }

    /// <summary>
    /// 整份內容都換過（或搬過）之後：合成快取全部標髒、換上畫布尺寸，通知一次。須在 SyncRoot 內。
    /// 圖層自己的物件與效果快取由動內容的人標（<see cref="LayerNode.SwapContent"/>、<see cref="Translate"/>）。
    /// </summary>
    internal static void Refresh(Document doc, SKSizeI canvas)
    {
        doc.Root.Cache.MarkAllDirty();
        foreach (var node in doc.Descendants())
            if (node is GroupLayer group) group.Cache.MarkAllDirty();

        if (doc.Width == canvas.Width && doc.Height == canvas.Height) doc.NotifyChanged(doc.Bounds);
        else doc.SetSize(canvas.Width, canvas.Height); // 尺寸有變它自己會通知，不要再通知一次
    }

    /// <summary>
    /// 改變畫布大小（錨定左上，不動任何圖層像素 —— 圖層本來就可持有畫布外像素，
    /// 縮小只是看不到，放大就自然露出來）。貼上超出畫布時的「延展畫布」走這裡。
    /// </summary>
    public static void ResizeCanvas(EditorSession session, int width, int height, string label = "調整畫布大小") =>
        ImageCommands.ResizeCanvas(session, width, height, 0, 0, label);

    /// <summary>
    /// 設定／清除印刷的出血與安全框，需要時順便把畫布改成含出血的尺寸（置中）。
    /// 兩件事併成一步 undo —— 使用者按的是一個「套用」。
    /// </summary>
    /// <param name="canvasWidth">目標畫布尺寸；與現在相同就不動畫布。</param>
    public static void ApplyPrintSpec(EditorSession session, Documents.PrintSpec? spec,
        int canvasWidth, int canvasHeight, float dpi, string label = "出血與安全框")
    {
        var doc = session.Document;
        var resized = canvasWidth >= 1 && canvasHeight >= 1 &&
                      (canvasWidth != doc.Width || canvasHeight != doc.Height);
        var beforeSpec = doc.Print;
        var beforeDpi = doc.Dpi;
        // dpi 一起收進來：它決定「一公釐是幾個像素」，也就決定輔助線畫在哪，兩者是同一個設定
        var settingsChanged = !Equals(beforeSpec, spec) || Math.Abs(beforeDpi - dpi) > 1e-4f;
        if (!resized && !settingsChanged) return;

        if (resized) ImageCommands.ResizeCanvas(session, canvasWidth, canvasHeight, 0.5f, 0.5f, label);

        if (settingsChanged)
        {
            Assign(doc, spec, dpi);
            session.History.Push(new ActionHistoryEntry(label, SKRectI.Empty,
                undo: d => Assign(d, beforeSpec, beforeDpi),
                redo: d => Assign(d, spec, dpi)));
        }

        if (resized && settingsChanged) session.History.CollapseLast(2, label);
    }

    private static void Assign(Documents.Document doc, Documents.PrintSpec? spec, float dpi)
    {
        doc.Print = spec;
        doc.Dpi = dpi;
        // 輔助線是畫面上的東西，改了要重畫。整份標髒對送印尺寸的文件只有十幾格，
        // 不值得為它多做一條更細的訊號。
        doc.NotifyChanged(doc.Bounds);
    }

    /// <summary>裁切到選取範圍：文件縮成選取的外接矩形，範圍外的像素清掉。</summary>
    public static void CropToSelection(EditorSession session)
    {
        var doc = session.Document;
        if (session.Selection is not { IsEmpty: false } selection)
        {
            session.Notify("請先建立選取範圍");
            return;
        }

        var rect = SKRectI.Intersect(selection.Bounds, doc.Bounds);
        if (rect.Width <= 0 || rect.Height <= 0) return;

        var draft = new ContentDraft(doc, doc.Descendants());
        draft.Edit(node =>
        {
            if (node is RasterLayer layer) Crop(layer, rect, selection);
            Translate(node, -rect.Left, -rect.Top);
        });
        DocumentSwapEntry.Commit(session, "裁切至選取範圍", draft, rect.Size, selection: null);
    }

    /// <summary>
    /// 一層只留選取蓋到的部分，內容留在原地（搬到新原點是 <see cref="Translate"/> 改位移）。
    /// 整格都在選取裡的跟原本共用同一份，只有壓到邊界的格才複製出來改。
    /// 有原始高清來源的話原圖也去掉範圍外的，輸出大圖仍能從它重畫。
    /// </summary>
    private static unsafe void Crop(RasterLayer layer, SKRectI rect, SelectionMask selection)
    {
        var source = layer.ValidPixelSource; // 動像素之前先拿：動了就會被當成失效
        var offset = layer.Offset;
        var area = new SKRectI(rect.Left - offset.X, rect.Top - offset.Y, rect.Right - offset.X, rect.Bottom - offset.Y);
        var surface = layer.Surface;
        surface.ClearOutside(area);

        var cells = surface.Tiles.Keys.ToArray();
        CompositeWorkers.Run(cells.Length, i =>
        {
            var cell = cells[i].ToPixelRect();
            var part = SKRectI.Intersect(cell, area);
            var inDoc = part;
            inDoc.Offset(offset.X, offset.Y);
            if (selection.Mask.IsSolid(inDoc)) return;

            var coverage = new byte[part.Width * part.Height];
            selection.Mask.CopyTo(inDoc, coverage);
            if (coverage.AsSpan().IndexOfAnyExcept((byte)0) < 0)
            {
                surface.RemoveTile(cells[i]);
                return;
            }

            var tile = surface.GetTileForWrite(cells[i]);
            var pixels = (uint*)tile.Pixels + (part.Top - cell.Top) * Tile.Size + (part.Left - cell.Left);
            for (var y = 0; y < part.Height; y++)
            for (var x = 0; x < part.Width; x++)
            {
                var c = coverage[y * part.Width + x];
                if (c < 255) pixels[y * Tile.Size + x] = ScalePremultiplied(pixels[y * Tile.Size + x], c);
            }
            if (tile.IsBlank()) surface.RemoveTile(cells[i]);
        });

        if (source == null) return;
        var keep = new byte[area.Width * area.Height];
        selection.Mask.CopyTo(rect, keep);
        var masked = source.Masked(area, keep);
        masked.Revision = surface.Revision;
        layer.SetPixelSource(masked);
    }

    /// <summary>premultiplied BGRA 整體乘上覆蓋度（軟選取邊界）。</summary>
    private static uint ScalePremultiplied(uint premul, byte coverage)
    {
        var b = (premul & 0xFF) * coverage / 255;
        var g = ((premul >> 8) & 0xFF) * coverage / 255;
        var r = ((premul >> 16) & 0xFF) * coverage / 255;
        var a = ((premul >> 24) & 0xFF) * coverage / 255;
        return (a << 24) | (r << 16) | (g << 8) | b;
    }

    public static IEnumerable<RasterLayer> RasterLayers(GroupLayer group)
    {
        foreach (var child in group.Children)
        {
            if (child is RasterLayer raster) yield return raster;
            else if (child is GroupLayer nested)
            {
                foreach (var inner in RasterLayers(nested)) yield return inner;
            }
        }
    }
}
