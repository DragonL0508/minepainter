using MinePainter.Core.History;
using MinePainter.Core.Layers;
using MinePainter.Core.Selections;
using MinePainter.Core.Vectors;
using SkiaSharp;

namespace MinePainter.Core.Tools;

public static class SelectionCommands
{
    /// <summary>套用新選取並推 undo entry。newSelection 為 null = 取消選取。</summary>
    public static void SetSelection(EditorSession session, SelectionMask? newSelection, string label) =>
        SetSelection(session, session.Selection, newSelection, label);

    /// <summary>
    /// 顯式指定 undo 要還原到的舊選取（工具在 pointer-down 就先清掉畫面上的選取時用）。
    /// </summary>
    public static void SetSelection(EditorSession session, SelectionMask? oldSelection,
        SelectionMask? newSelection, string label)
    {
        Apply(session, newSelection);
        if (ReferenceEquals(oldSelection, newSelection)) return;

        session.History.Push(new ActionHistoryEntry(label, SKRectI.Empty,
            undo: _ => Apply(session, oldSelection),
            redo: _ => Apply(session, newSelection),
            memoryCost: HeldMask(oldSelection, newSelection)));
    }

    /// <summary>換選取的步驟佔多少記憶體：只有「不是目前選取」的那一份遮罩（8000×4501 全選是 37 MB）。</summary>
    internal static Func<bool, long> HeldMask(SelectionMask? before, SelectionMask? after) =>
        undone => (undone ? after : before)?.Mask.MemoryCost ?? 0;

    /// <summary>
    /// 套用選取 —— 選取範圍與「可拖角的框」是同一個概念，
    /// 把手框由 EditorSession 自動推導，這裡不必（也不該）另外同步。
    /// </summary>
    private static void Apply(EditorSession session, SelectionMask? selection) =>
        session.ApplySelection(selection);

    /// <summary>
    /// 文字圖層拒收像素選取。不變式是「有物件的圖層沒有像素」（<see cref="RasterLayer.IsTextLayer"/>），
    /// 所以框出來的選取沒有任何操作會理它 —— 複製是空的、填滿/清除會被擋、移動改走整層平移，
    /// 只剩一圈螞蟻線留在畫面上。乾脆按下去就不做，跟「全選」的處理一致。
    /// </summary>
    internal static bool RefusePixelSelection(EditorSession session)
    {
        if (session.Document.ActiveLayer is not RasterLayer { IsTextLayer: true }) return false;
        session.Notify("文字圖層不能選取像素；要編輯像素請先「圖層文字平面化」");
        return true;
    }

    /// <summary>
    /// 修飾鍵 → 選取的合併方式。減選一律是「反向鍵」：Alt（Photoshop 的鍵，
    /// 與其他工具的 Alt＝反向一致）或 Ctrl（本來就有的鍵，留著不動）都算。
    /// 加選 Shift；兩個一起按＝交集。
    /// </summary>
    public static SelectionCombineMode ModeFrom(ToolModifiers mods)
    {
        var shift = mods.HasFlag(ToolModifiers.Shift);
        var subtract = mods.HasFlag(ToolModifiers.Ctrl) || mods.HasFlag(ToolModifiers.Alt);
        if (shift && subtract) return SelectionCombineMode.Intersect;
        if (shift) return SelectionCombineMode.Add;
        if (subtract) return SelectionCombineMode.Subtract;
        return SelectionCombineMode.Replace;
    }
}

/// <summary>
/// 移動選取範圍（paint.net 的 Move Selection）：拖曳只搬選取框，像素不動；Shift 鎖水平／垂直。
/// 拖曳中只換預覽（<see cref="EditorSession.SelectionPreview"/>），放開才真的搬遮罩。
/// 拉大小不在這裡 —— 選取框上的把手本來就由 <see cref="HandleDragController"/> 處理（選取類工具共用）。
/// </summary>
public sealed class MoveSelectionTool : ITool
{
    public string Name => "移動選取範圍";

    private SelectionMask? _start;
    private SKPoint _anchor;

    public void OnPointerDown(ToolPointerEvent e, EditorSession session)
    {
        if (session.Selection is not { IsEmpty: false } selection)
        {
            session.Notify("沒有選取範圍可以移動；先用選取工具框一塊");
            return;
        }
        _start = selection;
        _anchor = e.DocPosition;
    }

    public void OnPointerMove(ToolPointerEvent e, EditorSession session)
    {
        if (_start == null) return;
        var dx = MathF.Round(e.DocPosition.X - _anchor.X);
        var dy = MathF.Round(e.DocPosition.Y - _anchor.Y);
        if (e.Modifiers.HasFlag(ToolModifiers.Shift))
        {
            if (Math.Abs(dx) >= Math.Abs(dy)) dy = 0; else dx = 0;
        }
        // 每一步都從起點那份換算，不累積：中途拖出畫布被裁掉的部分，拖回來還在
        SKRect target = _start.Bounds;
        target.Offset(dx, dy);
        session.PreviewSelection(_start, target, Name);
    }

    public void OnPointerUp(ToolPointerEvent e, EditorSession session)
    {
        _start = null;
        session.CommitSelectionPreview();
    }
}

/// <summary>
/// 矩形選取：拖曳出矩形，Shift 加選 / Alt（或 Ctrl）減選 / 兩個一起按＝交集；拖曳中按著 Shift＝正方形。
/// 合併方式看按下那一刻，正方形看當下：按下就清掉的舊選取不會因為途中按 Shift 又跑回來，
/// 要加選一塊不是正方形的，開始拖之後放開 Shift 就好。橢圓、套索同一套。
/// </summary>
public sealed class RectangleSelectTool : ITool
{
    public string Name => "矩形選取";

    private SKPoint _anchor;
    private bool _dragging;
    private SelectionMask? _original;
    private SelectionCombineMode _combine;

    public void OnPointerDown(ToolPointerEvent e, EditorSession session)
    {
        if (SelectionCommands.RefusePixelSelection(session)) return;
        _anchor = e.DocPosition;
        _dragging = true;
        session.Preview = null;
        session.SelectionGestureActive = true; // 拖曳中不顯示把手框，放開才出現

        // 沒按修飾鍵 = Replace 模式：按下瞬間就清掉畫面上的舊選取（螞蟻線與把手一起；
        // undo 由放開時的 entry 還原）
        _original = session.Selection;
        _combine = SelectionCommands.ModeFrom(e.Modifiers);
        if (_combine == SelectionCombineMode.Replace) session.ApplySelection(null);
    }

    public void OnPointerMove(ToolPointerEvent e, EditorSession session)
    {
        if (!_dragging) return;
        var r = DragRect(_anchor, e.DocPosition, e.Modifiers);
        session.Preview = new OverlayPreview(
        [
            new SKPoint(r.Left, r.Top), new SKPoint(r.Right, r.Top),
            new SKPoint(r.Right, r.Bottom), new SKPoint(r.Left, r.Bottom),
        ], Closed: true);
    }

    public void OnPointerUp(ToolPointerEvent e, EditorSession session)
    {
        if (!_dragging) return;
        _dragging = false;
        session.Preview = null;
        session.SelectionGestureActive = false; // 選取區確定，把手可以出現了
        var original = _original;
        _original = null;

        var r = DragRect(_anchor, e.DocPosition, e.Modifiers);
        if (r.Width < 1 || r.Height < 1)
        {
            // 點一下 = 取消選取（paint.net 慣例）
            SelectionCommands.SetSelection(session, original, null, "取消選取");
            return;
        }

        using var path = new SKPath();
        path.AddRect(SelectionMask.SnapToPixels(r)); // 選取以整像素為單位，邊界才不會糊掉
        Apply(session, path, _combine, original, "矩形選取");
    }

    /// <summary>拖曳出來的矩形（橢圓選取是它的外接矩形）；按住 Shift 時邊長取較長的一軸＝正方形／正圓。</summary>
    internal static SKRect DragRect(SKPoint anchor, SKPoint p, ToolModifiers modifiers)
    {
        if (modifiers.HasFlag(ToolModifiers.Shift))
        {
            // 先對齊整數像素再約束：反過來的話兩軸各自進位，長寬會差 1px
            anchor = new SKPoint(MathF.Round(anchor.X), MathF.Round(anchor.Y));
            p = ShapeTool.Constrain(anchor, new SKPoint(MathF.Round(p.X), MathF.Round(p.Y)), true, ShapeKind.Rectangle);
        }
        return SKRect.Create(
            Math.Min(anchor.X, p.X), Math.Min(anchor.Y, p.Y),
            Math.Abs(p.X - anchor.X), Math.Abs(p.Y - anchor.Y));
    }

    internal static void Apply(EditorSession session, SKPath path, SelectionCombineMode combine,
        SelectionMask? original, string label)
    {
        var shape = SelectionMask.FromPath(path, session.Document.Bounds);
        if (!session.ObjectSelect || shape.IsEmpty || session.Document.ActiveLayer is not RasterLayer layer)
        {
            Finish(shape, label);
            return;
        }

        // 物件選取：圈出來的形狀只是初始範圍，真正的選取是圈內找到的主體
        SelectionMask? found = null;
        session.RunInBackground("物件選取", ct =>
        {
            // 讀的是算好的效果（見 ObjectSelector）：先確定它是最新的
            if (layer.HasActiveEffects) Effects.LayerEffectRenderer.RenderLayerNow(session.Document, layer);
            found = ObjectSelector.Select(layer, shape, session.Document.Bounds, ct);
        }, succeeded =>
        {
            if (succeeded && found != null)
            {
                Finish(found, "物件選取");
                return;
            }
            if (succeeded) session.Notify("圈選範圍內找不到物件");
            SelectionCommands.SetSelection(session, original, original, "取消選取");
        });

        // Replace 模式在 down 時已把 session.Selection 清掉，combine 以 original 為基準
        void Finish(SelectionMask incoming, string name)
        {
            var combined = SelectionMask.Combine(original, incoming, combine);
            SelectionCommands.SetSelection(session, original, combined is { IsEmpty: true } ? null : combined, name);
        }
    }
}

/// <summary>
/// 橢圓（圓形）選取：拖出外接矩形。Alt（或 Ctrl）減選 / 再加 Shift＝交集（與矩形選取同一套），
/// **Shift 拖出正圓**（與形狀工具同一個約束，見 <see cref="ShapeTool.Constrain"/>）——
/// 按下時就按著 Shift 的話同時也是「加選」：加一個正圓進選取範圍。
/// </summary>
public sealed class EllipseSelectTool : ITool
{
    public string Name => "橢圓選取";

    /// <summary>預覽用的取樣點數（畫面上的虛線橢圓；夠圓又不會太多點）。</summary>
    private const int PreviewSegments = 72;

    private SKPoint _anchor;
    private bool _dragging;
    private SelectionMask? _original;
    private SelectionCombineMode _combine;

    public void OnPointerDown(ToolPointerEvent e, EditorSession session)
    {
        if (SelectionCommands.RefusePixelSelection(session)) return;
        _anchor = e.DocPosition;
        _dragging = true;
        session.Preview = null;
        session.SelectionGestureActive = true; // 拖曳中不顯示把手框，放開才出現

        // 沒按修飾鍵 = Replace 模式：按下瞬間就清掉畫面上的舊選取（與矩形選取一致）
        _original = session.Selection;
        _combine = SelectionCommands.ModeFrom(e.Modifiers);
        if (_combine == SelectionCombineMode.Replace) session.ApplySelection(null);
    }

    public void OnPointerMove(ToolPointerEvent e, EditorSession session)
    {
        if (!_dragging) return;
        session.Preview = new OverlayPreview(OutlinePoints(RectangleSelectTool.DragRect(_anchor, e.DocPosition, e.Modifiers)), Closed: true);
    }

    public void OnPointerUp(ToolPointerEvent e, EditorSession session)
    {
        if (!_dragging) return;
        _dragging = false;
        session.Preview = null;
        session.SelectionGestureActive = false; // 選取區確定，把手可以出現了
        var original = _original;
        _original = null;

        var r = RectangleSelectTool.DragRect(_anchor, e.DocPosition, e.Modifiers);
        if (r.Width < 1 || r.Height < 1)
        {
            // 點一下 = 取消選取（與矩形選取一致）
            SelectionCommands.SetSelection(session, original, null, "取消選取");
            return;
        }

        using var path = new SKPath();
        path.AddOval(SelectionMask.SnapToPixels(r)); // 選取以整像素為單位，邊界才不會糊掉
        RectangleSelectTool.Apply(session, path, _combine, original, "橢圓選取");
    }

    /// <summary>橢圓的取樣折線（覆疊預覽畫的是折線，沒有曲線）。</summary>
    private static SKPoint[] OutlinePoints(SKRect r)
    {
        var cx = r.MidX;
        var cy = r.MidY;
        var rx = r.Width / 2f;
        var ry = r.Height / 2f;
        var points = new SKPoint[PreviewSegments];
        for (var i = 0; i < PreviewSegments; i++)
        {
            var a = i * 2f * MathF.PI / PreviewSegments;
            points[i] = new SKPoint(cx + MathF.Cos(a) * rx, cy + MathF.Sin(a) * ry);
        }
        return points;
    }
}

/// <summary>套索選取：自由圈選。</summary>
public sealed class LassoSelectTool : ITool
{
    public string Name => "套索選取";

    private readonly List<SKPoint> _points = new();
    private bool _dragging;
    private SelectionMask? _original;
    private SelectionCombineMode _combine;

    public void OnPointerDown(ToolPointerEvent e, EditorSession session)
    {
        if (SelectionCommands.RefusePixelSelection(session)) return;
        _points.Clear();
        _points.Add(e.DocPosition);
        _dragging = true;
        session.SelectionGestureActive = true; // 拖曳中不顯示把手框，放開才出現

        // Replace 模式：按下瞬間清掉畫面上的舊選取（螞蟻線與把手一起）
        _original = session.Selection;
        _combine = SelectionCommands.ModeFrom(e.Modifiers);
        if (_combine == SelectionCombineMode.Replace) session.ApplySelection(null);
    }

    public void OnPointerMove(ToolPointerEvent e, EditorSession session) => OnPointerMoves([e], session);

    /// <summary>輪廓就是軌跡本身，中間點一個都不能少；預覽的折線整批只重建一次。</summary>
    public void OnPointerMoves(ReadOnlySpan<ToolPointerEvent> points, EditorSession session)
    {
        if (!_dragging) return;
        var before = _points.Count;
        foreach (var e in points)
        {
            var last = _points[^1];
            var dx = e.DocPosition.X - last.X;
            var dy = e.DocPosition.Y - last.Y;
            if (dx * dx + dy * dy >= 4) _points.Add(e.DocPosition); // 最小取樣間距 2px
        }
        if (_points.Count > before) session.Preview = new OverlayPreview(_points.ToArray(), Closed: false);
    }

    public void OnPointerUp(ToolPointerEvent e, EditorSession session)
    {
        if (!_dragging) return;
        _dragging = false;
        session.Preview = null;
        session.SelectionGestureActive = false; // 選取區確定，把手可以出現了
        var original = _original;
        _original = null;

        if (_points.Count < 3)
        {
            SelectionCommands.SetSelection(session, original, null, "取消選取");
            return;
        }

        using var path = new SKPath();
        path.MoveTo(_points[0]);
        for (var i = 1; i < _points.Count; i++) path.LineTo(_points[i]);
        path.Close();
        RectangleSelectTool.Apply(session, path, _combine, original, "套索選取");
    }
}

/// <summary>魔術棒：在作用中圖層 flood fill 相近色成為選取。</summary>
public sealed class MagicWandTool : ITool
{
    public string Name => "魔術棒";

    public void OnPointerDown(ToolPointerEvent e, EditorSession session)
    {
        if (SelectionCommands.RefusePixelSelection(session)) return;
        if (session.Document.ActiveLayer is not RasterLayer layer) return;

        var incoming = new SelectionMask();
        // 選的是畫面上看到的樣子（含效果堆疊的變形／去色…），不是基底像素。那一份還沒算好的話，大圖要等上半秒以上
        if (layer.HasActiveEffects && !layer.FxCache.UpToDate) session.RunInBackground("魔術棒選取", Find, Finish);
        else
        {
            Find(default);
            Finish(true);
        }

        void Find(CancellationToken ct)
        {
            if (layer.HasActiveEffects) Effects.LayerEffectRenderer.RenderLayerNow(session.Document, layer);
            incoming = FloodFiller.Fill(layer, new SKPointI((int)e.DocPosition.X, (int)e.DocPosition.Y),
                session.Tolerance, session.Document.Bounds, rendered: true);
        }

        void Finish(bool succeeded)
        {
            if (!succeeded || incoming.IsEmpty) return;
            var combined = SelectionMask.Combine(session.Selection, incoming, SelectionCommands.ModeFrom(e.Modifiers));
            SelectionCommands.SetSelection(session, combined is { IsEmpty: true } ? null : combined, "魔術棒選取");
        }
    }

    public void OnPointerMove(ToolPointerEvent e, EditorSession session)
    {
    }

    public void OnPointerUp(ToolPointerEvent e, EditorSession session)
    {
    }
}
