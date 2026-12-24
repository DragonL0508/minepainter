using MinePainter.Core.Effects;
using MinePainter.Core.History;
using MinePainter.Core.Layers;
using MinePainter.Core.Vectors;
using SkiaSharp;

namespace MinePainter.Core.Tools;

// 方向鍵微調（1px，Shift＝10px，Photoshop 慣例）
public sealed partial class MoveTool
{
    /// <summary>
    /// 有沒有東西可以微調（變形框／浮動內容／可提起的選取／選中的物件／作用中的圖層）。
    /// UI 用它決定要不要啟動按住滑行。
    /// </summary>
    public static bool HasNudgeTarget(EditorSession session) =>
        session.Transform != null || session.Floating != null || CanLiftForNudge(session) ||
        session.SelectedElement != null ||
        session.Document.ActiveLayer is RasterLayer or GroupLayer;

    /// <summary>
    /// 這一步微調會不會壓一筆 undo（物件／圖層會，變形框與浮動內容不會）。
    /// 按住滑行時 UI 靠它決定放開後要把幾步併回一步。
    /// </summary>
    public static bool NudgePushesHistory(EditorSession session) =>
        session.Transform == null && session.Floating == null && !CanLiftForNudge(session);

    /// <summary>有選取範圍、作用中是一般點陣圖層、也沒有選中的物件 → 方向鍵該提起選取的像素。</summary>
    private static bool CanLiftForNudge(EditorSession session) =>
        session.SelectedElement == null &&
        session.Selection is { IsEmpty: false } &&
        session.Document.ActiveLayer is RasterLayer { IsTextLayer: false };

    /// <summary>
    /// 選中的物件就是這一層的全部，這一層或包著它的群組又有效果：搬它走「搬整層」的路，效果原封不動地跟著走，
    /// 換掉物件的話每一步都要重算。會害別的東西一起動的（遮色片、只套在一塊的效果、選取）不行。
    /// </summary>
    internal static bool IsWholeLayer(EditorSession session, RasterLayer layer) =>
        layer is { Elements.Count: 1, Surface.TileCount: 0, Mask: null } &&
        (layer.HasActiveEffects || GroupMotion.IsInside(layer)) && ReferenceEquals(layer, session.Document.ActiveLayer) &&
        session.Selection is not { IsEmpty: false } && layer.Effects.All(e => e.Mask == null);

    /// <summary>
    /// 把「目前框住的東西」平移 delta：變形框 → 浮動內容 → 選中的文字物件 → 整個圖層／群組。
    /// 變形框與浮動內容在 session 裡動、不記步（落地時一起記）；物件與圖層各記一步。
    /// 回傳 false＝沒有可微調的東西。
    /// </summary>
    /// <param name="gliding">按著不放、一直在滑行：畫面照拖曳的方式畫。滑行結束要叫 <see cref="EditorSession.EndLayerDrag"/>。</param>
    public static bool Nudge(EditorSession session, int dx, int dy, bool gliding = false)
    {
        if (dx == 0 && dy == 0) return false;
        var doc = session.Document;

        if (session.Transform is { } transform)
        {
            if (transform.Warp is { } warp) transform.SetWarp(warp.Translated(dx, dy));
            else if (transform.Quad is { } quad) transform.SetQuad(QuadGeometry.Translated(quad, dx, dy));
            else
            {
                var r = transform.TargetRect;
                transform.TargetRect = new SKRect(r.Left + dx, r.Top + dy, r.Right + dx, r.Bottom + dy);
            }
            if (gliding) session.GlideLayers(transform.Layers);
            transform.Apply(preview: false);
            session.RefreshSelectionHandles();
            return true;
        }

        // 有選取範圍時，方向鍵動的是「選取的像素」（與拖曳同一套語意）：
        // 第一次按就把它提起來變成浮動內容，之後都在浮動內容上挪。
        // 文字圖層例外（內容是物件不是像素，提起只會挖到空白），走下面的物件／整層路徑。
        var target = session.Floating ?? (CanLiftForNudge(session) ? session.LiftSelection() : null);
        if (target is { } floating)
        {
            var before = floating.TargetBounds;
            var r = floating.TargetRect;
            floating.TargetRect = new SKRect(r.Left + dx, r.Top + dy, r.Right + dx, r.Bottom + dy);
            InvalidateFloating(session, floating, before);
            return true;
        }

        if (session.SelectedElement is { } sel)
        {
            RasterLayer? layer;
            VectorElement? element;
            lock (doc.SyncRoot)
            {
                layer = doc.FindLayer(sel.LayerId) as RasterLayer;
                element = layer?.FindElement(sel.ElementId);
            }
            if (layer != null && element != null && !IsWholeLayer(session, layer))
            {
                if (gliding) session.GlideLayers(layer);
                VectorCommands.ReplaceElement(doc, session.History, layer, element, element.Translated(dx, dy), "微調物件");
                lock (doc.SyncRoot) GroupMotion.Follow(doc, [layer]);
                session.RefreshSelectionHandles();
                return true;
            }
        }

        // 整個圖層／群組：Offset 與文字物件一起動（同 OnPointerUp 的 Layer 路徑，單一步 undo）
        var layers = new List<RasterLayer>();
        switch (doc.ActiveLayer)
        {
            case RasterLayer single: layers.Add(single); break;
            case GroupLayer group: layers.AddRange(History.DocumentCommands.RasterLayers(group)); break;
        }
        if (layers.Count == 0) return false;
        if (gliding) session.GlideLayers([.. layers]);

        var oldOffsets = layers.Select(l => l.Offset).ToArray();
        var newOffsets = oldOffsets.Select(o => new SKPointI(o.X + dx, o.Y + dy)).ToArray();
        var masks = SnapshotMasks(doc.ActiveLayer)
            .Select(p => (p.Layer, Old: p.Mask, New: p.Mask.Translated(dx, dy))).ToArray();
        VectorElement[][] oldElements;
        lock (doc.SyncRoot)
        {
            oldElements = layers.Select(l => l.HasElements ? l.Elements.ToArray() : Array.Empty<VectorElement>()).ToArray();
        }
        var oldSelection = session.Selection;
        var newSelection = oldSelection is { IsEmpty: false } s
            ? s.TransformedTo(SKRect.Create(s.Bounds.Left + dx, s.Bounds.Top + dy, s.Bounds.Width, s.Bounds.Height), doc.Bounds) ?? oldSelection
            : oldSelection;

        void Apply(SKPointI[] offsets, bool moved)
        {
            var by = moved ? new SKPointI(dx, dy) : new SKPointI(-dx, -dy);
            GroupMotion.Together(doc, [.. layers, .. masks.Select(m => m.Layer)], by, () =>
            {
                foreach (var (node, oldMask, newMask) in masks)
                {
                    node.Mask = moved ? newMask : oldMask;
                    node.InvalidateComposite(doc.Bounds);
                }
                for (var i = 0; i < layers.Count; i++)
                {
                    layers[i].MoveTo(offsets[i], moved ? [.. oldElements[i].Select(el => el.Translated(dx, dy))] : oldElements[i],
                        recomposite: true);
                }
            });
            session.RefreshSelectionHandles();
        }

        Apply(newOffsets, moved: true);
        if (!ReferenceEquals(newSelection, oldSelection)) session.ApplySelection(newSelection);
        var label = doc.ActiveLayer is GroupLayer ? "微調群組" : "微調圖層";
        session.History.Push(new ActionHistoryEntry(label, doc.Bounds,
            undo: _ =>
            {
                if (!ReferenceEquals(newSelection, oldSelection)) session.ApplySelection(oldSelection);
                Apply(oldOffsets, moved: false);
            },
            redo: _ =>
            {
                if (!ReferenceEquals(newSelection, oldSelection)) session.ApplySelection(newSelection);
                Apply(newOffsets, moved: true);
            }));
        return true;
    }
}
