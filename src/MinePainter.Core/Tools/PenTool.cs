using MinePainter.Core.History;
using MinePainter.Core.Layers;
using MinePainter.Core.Selections;
using MinePainter.Core.Vectors;
using SkiaSharp;

namespace MinePainter.Core.Tools;

/// <summary>鋼筆游標旁的小記號：按下去會發生什麼（PS 的 +／−／○）。</summary>
public enum PenHint
{
    None,
    /// <summary>在線段上加錨點（拖曳＝彎這一段）。</summary>
    Insert,
    /// <summary>刪掉這個錨點（拖曳＝移動它）。</summary>
    Delete,
    /// <summary>封閉路徑。</summary>
    Close,
    /// <summary>Alt：平滑點↔角點。</summary>
    Convert,
}

/// <summary>
/// 鋼筆工具（Photoshop 式）：點一下＝角點、按住拖曳＝拉出對稱把手的平滑點；點回第一個錨點＝封閉。
/// 既有路徑上：點錨點＝刪除、拖錨點＝移動（Ctrl＋點＝只選取，看它的把手）；
/// 點線段＝加錨點、拖線段＝只彎那一段；Alt＋點錨點＝變角點、Alt＋拖錨點＝重拉把手；
/// 拖把手＝調曲線（平滑點對側跟著轉、保持自己的長度；Alt＝折斷，之後兩支各自獨立）；Shift＝方向吸 45°。
/// 路徑本身不畫進圖層 —— 之後「轉為選取」「描邊路徑」「填滿路徑」（見 <see cref="PenCommands"/>）。
/// Enter／Esc／Backspace 由 UI 轉呼叫 PenCommands（情境鍵）。
/// </summary>
public sealed class PenTool : ITool
{
    public string Name => "鋼筆";

    /// <summary>描邊路徑的線寬（工具列「大小」）。</summary>
    public float StrokeWidth { get; set; } = 4f;

    private enum Mode
    {
        None,
        /// <summary>剛加入錨點；拖過門檻就拉出對稱把手。</summary>
        NewAnchor,
        /// <summary>按在既有錨點上：拖＝移動，沒拖就放開＝刪除（<see cref="_deleteOnClick"/>）。</summary>
        Anchor,
        /// <summary>Alt 按在錨點上：拖＝重拉對稱把手，沒拖＝變角點。</summary>
        Convert,
        Handle,
        /// <summary>按在線段上：拖＝彎這一段，沒拖＝加錨點。</summary>
        Segment,
    }

    private Mode _mode;
    private int _index;
    private bool _outHandle;
    private bool _moved;
    private bool _deleteOnClick;
    private float _segmentT;
    private SKPoint _press;
    private PenAnchor _startAnchor = PenAnchor.Corner(SKPoint.Empty);
    private PenPath _startPath = PenPath.Empty;
    private PenPath? _before; // 按下那一刻的路徑：放開時整個手勢記成一步 undo
    private float _tolerance = 8f;

    /// <summary>命中容差（doc px）＝螢幕 8px。</summary>
    private static float ToleranceFor(float viewScale) => 8f / Math.Max(0.01f, viewScale);

    /// <summary>指標停在這裡按下去會做什麼（給游標旁的記號用；與 <see cref="OnPointerDown"/> 同一套判斷順序）。</summary>
    public PenHint HintAt(SKPoint p, float viewScale, ToolModifiers modifiers, PenPath? path)
    {
        if (path is not { IsEmpty: false }) return PenHint.None;
        var tolerance = ToleranceFor(viewScale);
        if (HitHandle(path, p, tolerance) != null) return PenHint.None;
        var hit = path.HitAnchor(p, tolerance);
        if (hit >= 0)
        {
            if (modifiers.HasFlag(ToolModifiers.Alt)) return PenHint.Convert;
            if (modifiers.HasFlag(ToolModifiers.Ctrl)) return PenHint.None;
            return hit == 0 && path.IsAppendable && path.Count >= 2 ? PenHint.Close : PenHint.Delete;
        }
        return path.HitSegment(p, tolerance, out _) >= 0 ? PenHint.Insert : PenHint.None;
    }

    private static (int Anchor, bool Out)? HitHandle(PenPath path, SKPoint p, float tolerance)
    {
        foreach (var (index, isOut) in path.VisibleHandles())
        {
            var h = isOut ? path.Anchors[index].HandleOut : path.Anchors[index].HandleIn;
            if (Math.Abs(p.X - h.X) <= tolerance && Math.Abs(p.Y - h.Y) <= tolerance) return (index, isOut);
        }
        return null;
    }

    public void OnPointerDown(ToolPointerEvent e, EditorSession session)
    {
        // 文字圖層拒收：路徑最後只有「轉為選取／描邊／填滿」三條出路，三條在文字圖層上都會被擋
        // （同不變式：有物件的圖層沒有像素）。讓人畫了半天路徑才發現不能用是最糟的。
        if (PenCommands.RefuseOnTextLayer(session)) return;

        var p = e.DocPosition;
        _tolerance = ToleranceFor(e.ViewScale);
        _press = p;
        _moved = false;
        _before = session.PenPath;
        var ctrl = e.Modifiers.HasFlag(ToolModifiers.Ctrl);
        var alt = e.Modifiers.HasFlag(ToolModifiers.Alt);
        var path = session.PenPath;

        if (path is { IsEmpty: false })
        {
            // 1) 看得到的把手
            if (HitHandle(path, p, _tolerance) is { } handle)
            {
                _mode = Mode.Handle;
                _index = handle.Anchor;
                _outHandle = handle.Out;
                _startAnchor = path.Anchors[_index];
                return;
            }

            // 2) 既有錨點：接著畫時點回起點＝封閉；否則拖＝移動、點＝刪除
            var hit = path.HitAnchor(p, _tolerance);
            if (hit >= 0)
            {
                if (hit == 0 && path.IsAppendable && path.Count >= 2 && !ctrl && !alt)
                {
                    session.PenPath = path.WithClosed();
                    _mode = Mode.None;
                    return;
                }
                _mode = alt ? Mode.Convert : Mode.Anchor;
                // 連點兩下的第二下落在剛加的錨點上，不能把它刪掉
                _deleteOnClick = !ctrl && e.ClickCount < 2;
                _index = hit;
                _startAnchor = path.Anchors[hit];
                session.PenPath = path.WithActive(hit);
                return;
            }

            // 3) 線段：拖＝彎這一段、點＝加錨點
            var segment = path.HitSegment(p, _tolerance, out _segmentT);
            if (segment >= 0)
            {
                _mode = Mode.Segment;
                _index = segment;
                _startPath = path.WithActive(segment); // 選起點那端：這一段的兩支把手都看得到
                return;
            }
        }

        // 4) 新錨點（封閉／已結束的路徑 → 從頭開一條新的，PS 也是這樣）
        if (path == null || !path.IsAppendable) path = PenPath.Empty;
        path = path.Append(PenAnchor.Corner(p));
        session.PenPath = path;
        _mode = Mode.NewAnchor;
        _index = path.Count - 1;
    }

    public void OnPointerMove(ToolPointerEvent e, EditorSession session)
    {
        if (_mode == Mode.None || session.PenPath is not { } path || _index < 0 || _index >= path.Count) return;
        var p = e.DocPosition;
        var shift = e.Modifiers.HasFlag(ToolModifiers.Shift);

        // 沒拖過門檻＝單純點一下（放開時才決定刪除／加點／變角點）
        if (!_moved && SKPoint.Distance(p, _press) < _tolerance * 0.5f) return;
        _moved = true;

        switch (_mode)
        {
            case Mode.NewAnchor:
            case Mode.Convert:
            {
                var anchor = PenAnchor.Corner(path.Anchors[_index].Point);
                var handle = shift ? Snap45(anchor.Point, p) : p;
                session.PenPath = path.Replace(_index, anchor.WithSymmetricOut(handle));
                break;
            }

            case Mode.Anchor:
            {
                var dx = p.X - _press.X;
                var dy = p.Y - _press.Y;
                if (shift)
                {
                    if (Math.Abs(dx) >= Math.Abs(dy)) dy = 0; else dx = 0;
                }
                session.PenPath = path.Replace(_index, _startAnchor.Translated(dx, dy));
                break;
            }

            case Mode.Handle:
            {
                var handle = shift ? Snap45(_startAnchor.Point, p) : p;
                session.PenPath = path.Replace(_index,
                    _startAnchor.WithHandle(_outHandle, handle, e.Modifiers.HasFlag(ToolModifiers.Alt)));
                break;
            }

            case Mode.Segment:
                session.PenPath = _startPath.BendSegment(_index, _segmentT,
                    new SKPoint(p.X - _press.X, p.Y - _press.Y));
                break;
        }
    }

    public void OnPointerUp(ToolPointerEvent e, EditorSession session)
    {
        var mode = _mode;
        _mode = Mode.None;
        if (!_moved && session.PenPath is { } path) ApplyClick(mode, path, session);
        PenCommands.Record(session, _before);
    }

    /// <summary>沒拖就放開：刪錨點／變角點／線段上加點。</summary>
    private void ApplyClick(Mode mode, PenPath path, EditorSession session)
    {
        switch (mode)
        {
            case Mode.Anchor when _deleteOnClick:
                var next = path.RemoveAt(_index);
                session.PenPath = next.IsEmpty ? null : next;
                break;
            case Mode.Convert:
                session.PenPath = path.Replace(_index, PenAnchor.Corner(_startAnchor.Point));
                break;
            case Mode.Segment:
                session.PenPath = path.InsertOnSegment(_index, _segmentT);
                break;
        }
    }

    /// <summary>把手方向吸附 45° 的倍數（Shift）。</summary>
    public static SKPoint Snap45(SKPoint center, SKPoint p)
    {
        var dx = p.X - center.X;
        var dy = p.Y - center.Y;
        var len = MathF.Sqrt(dx * dx + dy * dy);
        if (len < 1e-4f) return p;
        var step = MathF.PI / 4f;
        var angle = MathF.Round(MathF.Atan2(dy, dx) / step) * step;
        return new SKPoint(center.X + MathF.Cos(angle) * len, center.Y + MathF.Sin(angle) * len);
    }
}

/// <summary>鋼筆路徑的落地動作（工具列按鈕與 Enter／Esc／Backspace）。</summary>
public static class PenCommands
{
    /// <summary>Backspace／Delete：刪掉選中的錨點（接著畫的時候就是最後一個）；空了就清掉。</summary>
    /// <summary>
    /// 路徑從 <paramref name="before"/> 變成現在這樣，記一步 undo（Ctrl+Z 退回上一個路徑狀態）。
    /// 路徑不在文件裡，但走同一條 history 才能跟描邊／填滿照發生順序復原。
    /// </summary>
    public static void Record(EditorSession session, PenPath? before)
    {
        var after = session.PenPath;
        if (ReferenceEquals(before, after)) return;
        session.History.Push(new ActionHistoryEntry("鋼筆路徑", SKRectI.Empty,
            _ => session.PenPath = before, _ => session.PenPath = after));
    }

    public static void RemoveLast(EditorSession session)
    {
        if (session.PenPath is not { IsEmpty: false } path) return;
        var next = path.Active >= 0 && path.Active < path.Count - 1 ? path.RemoveAt(path.Active) : path.RemoveLast();
        session.PenPath = next.IsEmpty ? null : next;
        Record(session, path);
    }

    /// <summary>Esc：丟棄工作路徑。</summary>
    public static void Clear(EditorSession session)
    {
        var before = session.PenPath;
        session.PenPath = null;
        Record(session, before);
    }

    /// <summary>結束開放路徑（之後點擊開新路徑）。</summary>
    public static void Finish(EditorSession session)
    {
        if (session.PenPath is { IsEmpty: false } path && path.IsAppendable)
            session.PenPath = path.WithFinished();
    }

    /// <summary>路徑 → 選取範圍（開放路徑以直線封回；少於 3 點做不出面積）。路徑保留。</summary>
    public static bool MakeSelection(EditorSession session, SelectionCombineMode mode = SelectionCombineMode.Replace)
    {
        if (session.PenPath is not { } path || path.Count < 3)
        {
            session.Notify("至少要三個錨點才能轉成選取範圍");
            return false;
        }
        session.CommitPendingEdits();
        using var sk = path.ToSKPath(forceClose: true);
        var mask = SelectionMask.FromPath(sk, session.Document.Bounds);
        var combined = mode == SelectionCombineMode.Replace
            ? mask
            : SelectionMask.Combine(session.Selection, mask, mode);
        SelectionCommands.SetSelection(session, combined, "路徑轉選取");
        session.PenPath = path.WithFinished();
        return true;
    }

    /// <summary>沿路徑描邊（前景色、指定線寬）到作用中圖層；受選取範圍裁切。</summary>
    public static bool StrokePath(EditorSession session, float width)
    {
        if (session.PenPath is not { Count: >= 2 } path)
        {
            session.Notify("至少要兩個錨點才能描邊");
            return false;
        }
        using var sk = path.ToSKPath();
        using var paint = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            StrokeWidth = Math.Max(1f, width),
            Color = session.Foreground,
            IsAntialias = true,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
        };
        var bounds = sk.Bounds;
        bounds.Inflate(paint.StrokeWidth, paint.StrokeWidth);
        return Rasterize(session, "描邊路徑", bounds, canvas => canvas.DrawPath(sk, paint));
    }

    /// <summary>以前景色填滿路徑（開放路徑以直線封回）到作用中圖層；受選取範圍裁切。</summary>
    public static bool FillPath(EditorSession session)
    {
        if (session.PenPath is not { Count: >= 3 } path)
        {
            session.Notify("至少要三個錨點才能填滿");
            return false;
        }
        using var sk = path.ToSKPath(forceClose: true);
        using var paint = new SKPaint
        {
            Style = SKPaintStyle.Fill,
            Color = session.Foreground,
            IsAntialias = true,
        };
        return Rasterize(session, "填滿路徑", sk.Bounds, canvas => canvas.DrawPath(sk, paint));
    }

    /// <summary>
    /// 文字圖層上不給用鋼筆：路徑的三個出口（轉為選取／描邊／填滿）在文字圖層都會被拒絕。
    /// </summary>
    public static bool RefuseOnTextLayer(EditorSession session)
    {
        if (session.Document.ActiveLayer is not RasterLayer { IsTextLayer: true }) return false;
        session.Notify("文字圖層不能用鋼筆；要畫路徑請先「圖層文字平面化」或換一個圖層");
        return true;
    }

    /// <summary>把繪製動作烙進作用中圖層（doc 座標），記單一步 undo（同形狀工具）。</summary>
    private static bool Rasterize(EditorSession session, string label, SKRect docBoundsF, Action<SKCanvas> draw)
    {
        var doc = session.Document;
        if (doc.ActiveLayer is not RasterLayer layer)
        {
            session.Notify("請先選一個點陣圖層");
            return false;
        }
        if (layer.IsTextLayer)
        {
            session.Notify("文字圖層不能直接繪製；要畫請先「圖層文字平面化」");
            return false;
        }
        session.CommitPendingEdits();

        var docRect = SKRectI.Intersect(SKRectI.Ceiling(docBoundsF), doc.Bounds);
        docRect.Inflate(1, 1);
        docRect = SKRectI.Intersect(docRect, doc.Bounds);
        if (docRect.Width <= 0 || docRect.Height <= 0)
        {
            session.Notify("路徑不在畫布內");
            return false;
        }

        TileDeltaEntry? entry;
        var selectionClip = session.Selection?.OutlinePath;
        lock (doc.SyncRoot)
        {
            using var before = layer.Surface.Snapshot();
            var layerRect = new SKRectI(
                docRect.Left - layer.Offset.X, docRect.Top - layer.Offset.Y,
                docRect.Right - layer.Offset.X, docRect.Bottom - layer.Offset.Y);

            foreach (var idx in Tiles.TileIndex.CoveringRect(layerRect))
            {
                var tile = layer.Surface.GetTileForWrite(idx);
                using var surface = SKSurface.Create(Tiles.Tile.Info, tile.Pixels, Tiles.Tile.RowBytes);
                var canvas = surface.Canvas;
                var tileRect = idx.ToPixelRect();
                canvas.Translate(-tileRect.Left - layer.Offset.X, -tileRect.Top - layer.Offset.Y);
                canvas.ClipRect(SKRect.Create(doc.Bounds.Left, doc.Bounds.Top, doc.Bounds.Width, doc.Bounds.Height));
                if (selectionClip != null) canvas.ClipPath(selectionClip, antialias: true);
                draw(canvas);
                canvas.Flush();
            }
            entry = TileDeltaEntry.Capture(label, layer, before, layerRect);
        }

        if (entry != null) session.History.Push(entry);
        layer.Invalidate(docRect);
        return entry != null;
    }
}
