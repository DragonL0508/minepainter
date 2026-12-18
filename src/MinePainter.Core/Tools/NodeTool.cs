using MinePainter.Core.History;
using MinePainter.Core.Layers;
using MinePainter.Core.Vectors;
using SkiaSharp;

namespace MinePainter.Core.Tools;

/// <summary>
/// 節點工具的畫面狀態（render thread 直接讀；immutable，每次改動換新實例）。
/// Selected＝被選中的錨點（輪廓索引、錨點索引）；Active＝最後點到的那個（畫它的把手）；Marquee＝框選中的矩形。
/// </summary>
public sealed record NodeEdit(
    Guid LayerId,
    PathElement Element,
    IReadOnlySet<(int Contour, int Anchor)> Selected,
    (int Contour, int Anchor)? Active = null,
    SKRect? Marquee = null);

/// <summary>
/// 節點工具：直接拉輪廓物件（<see cref="PathElement"/>，來自「文字轉為路徑」）的錨點。
/// 點錨點＝選它（Shift＝加選／取消）；空白處拖曳＝框選；拖選中的錨點＝一起移動（Shift＝鎖水平／垂直）；
/// 拖把手＝調曲線（對側跟著轉，Alt＝只動這一側）。拖曳中即時改物件，放開才記一步 undo。
/// </summary>
public sealed class NodeTool : ITool
{
    public string Name => "節點";

    private enum Mode
    {
        None,
        Anchors,
        Handle,
        Marquee,
    }

    private Mode _mode;
    private SKPoint _press;
    private RasterLayer? _layer;
    private PathElement? _start; // 手勢開始時的物件：undo 的「之前」，拖曳一律從它換算（不累積誤差）
    private bool _outHandle;
    private IReadOnlySet<(int, int)> _marqueeBase = new HashSet<(int, int)>();

    /// <summary>
    /// 把畫面狀態對上作用中圖層此刻的輪廓物件（切到本工具、換圖層、undo／redo 之後物件已是另一個實例）。
    /// 輪廓結構變了就放掉選取 —— 舊索引指的已經不是同一個點。
    /// </summary>
    public NodeEdit? Sync(EditorSession session)
    {
        var doc = session.Document;
        NodeEdit? next = null;
        lock (doc.SyncRoot)
        {
            _layer = doc.ActiveLayer as RasterLayer;
            if (_layer is { IsVisible: true } &&
                _layer.Elements.OfType<PathElement>().LastOrDefault() is { } element)
            {
                next = session.NodeEdit is { } old && old.Element.Id == element.Id && SameShape(old.Element, element)
                    ? old with { LayerId = _layer.Id, Element = element }
                    : new NodeEdit(_layer.Id, element, new HashSet<(int, int)>());
            }
        }
        session.NodeEdit = next;
        return next;
    }

    private static bool SameShape(PathElement a, PathElement b) =>
        a.Contours.Length == b.Contours.Length &&
        a.Contours.Zip(b.Contours).All(pair => pair.First.Count == pair.Second.Count);

    public void OnPointerDown(ToolPointerEvent e, EditorSession session)
    {
        _mode = Mode.None;
        if (Sync(session) is not { } edit)
        {
            session.Notify(_layer is { IsTextLayer: true }
                ? "這是文字：先用「圖層 → 文字轉為路徑」轉成輪廓，才拉得動節點"
                : "這個圖層沒有路徑可以編輯");
            return;
        }

        var p = e.DocPosition;
        var tolerance = 8f / Math.Max(0.01f, e.ViewScale); // 螢幕 8px
        var shift = e.Modifiers.HasFlag(ToolModifiers.Shift);
        _press = p;
        _start = edit.Element;

        // 1) 作用中錨點的把手
        if (edit.Active is { } active)
        {
            var a = edit.Element.Contours[active.Contour].Anchors[active.Anchor];
            var onOut = a.HasHandleOut && Near(p, a.HandleOut, tolerance);
            if (onOut || (a.HasHandleIn && Near(p, a.HandleIn, tolerance)))
            {
                _mode = Mode.Handle;
                _outHandle = onOut;
                return;
            }
        }

        // 2) 錨點：沒選到的點一下＝只選它；已選中的直接拖＝整批一起動
        for (var c = 0; c < edit.Element.Contours.Length; c++)
        {
            var hit = edit.Element.Contours[c].HitAnchor(p, tolerance);
            if (hit < 0) continue;

            var key = (c, hit);
            var selected = new HashSet<(int, int)>(edit.Selected);
            if (shift)
            {
                if (!selected.Add(key)) selected.Remove(key);
            }
            else if (!selected.Contains(key))
            {
                selected.Clear();
                selected.Add(key);
            }
            var stillSelected = selected.Contains(key);
            session.NodeEdit = edit with { Selected = selected, Active = stillSelected ? key : null };
            if (stillSelected) _mode = Mode.Anchors;
            return;
        }

        // 3) 空白處：框選（沒拖就放開＝取消選取）
        _mode = Mode.Marquee;
        _marqueeBase = shift ? edit.Selected : new HashSet<(int, int)>();
        session.NodeEdit = edit with { Selected = _marqueeBase, Active = null };
    }

    public void OnPointerMove(ToolPointerEvent e, EditorSession session)
    {
        if (_mode == Mode.None || _start is not { } start || session.NodeEdit is not { } edit) return;
        var p = e.DocPosition;
        var shift = e.Modifiers.HasFlag(ToolModifiers.Shift);

        switch (_mode)
        {
            case Mode.Anchors:
            {
                var dx = p.X - _press.X;
                var dy = p.Y - _press.Y;
                if (shift)
                {
                    if (Math.Abs(dx) >= Math.Abs(dy)) dy = 0; else dx = 0;
                }
                Apply(session, edit, WithAnchors(start, edit.Selected, a => a.Translated(dx, dy)));
                break;
            }

            case Mode.Handle when edit.Active is { } active:
            {
                // 同鋼筆：對側把手跟著轉、保持自己的長度；Alt＝只動這一側（折成尖角）
                var keepOpposite = e.Modifiers.HasFlag(ToolModifiers.Alt);
                Apply(session, edit, WithAnchors(start, new HashSet<(int, int)> { active }, a =>
                {
                    var handle = shift ? PenTool.Snap45(a.Point, p) : p;
                    if (_outHandle)
                    {
                        var next = a with { HandleOut = handle };
                        return keepOpposite || !a.HasHandleIn
                            ? next
                            : next with { HandleIn = PenTool.Mirror(a.Point, handle, SKPoint.Distance(a.Point, a.HandleIn)) };
                    }
                    else
                    {
                        var next = a with { HandleIn = handle };
                        return keepOpposite || !a.HasHandleOut
                            ? next
                            : next with { HandleOut = PenTool.Mirror(a.Point, handle, SKPoint.Distance(a.Point, a.HandleOut)) };
                    }
                }));
                break;
            }

            case Mode.Marquee:
            {
                var rect = new SKRect(Math.Min(_press.X, p.X), Math.Min(_press.Y, p.Y),
                    Math.Max(_press.X, p.X), Math.Max(_press.Y, p.Y));
                var selected = new HashSet<(int, int)>(_marqueeBase);
                for (var c = 0; c < edit.Element.Contours.Length; c++)
                {
                    var anchors = edit.Element.Contours[c].Anchors;
                    for (var i = 0; i < anchors.Length; i++)
                    {
                        var q = anchors[i].Point;
                        if (q.X >= rect.Left && q.X <= rect.Right && q.Y >= rect.Top && q.Y <= rect.Bottom)
                            selected.Add((c, i));
                    }
                }
                session.NodeEdit = edit with { Selected = selected, Marquee = rect };
                break;
            }
        }
    }

    public void OnPointerUp(ToolPointerEvent e, EditorSession session)
    {
        var mode = _mode;
        var start = _start;
        _mode = Mode.None;
        _start = null;
        if (session.NodeEdit is not { } edit) return;

        if (mode == Mode.Marquee)
        {
            session.NodeEdit = edit with { Marquee = null };
            return;
        }
        if (mode != Mode.None && _layer != null && start != null && !ReferenceEquals(edit.Element, start))
            VectorCommands.ReplaceElement(session.Document, session.History, _layer, start, edit.Element, "編輯節點");
    }

    /// <summary>拖曳中即時換上新外形（不進 history；放開時 <see cref="OnPointerUp"/> 才補一步）。</summary>
    private void Apply(EditorSession session, NodeEdit edit, PathElement updated)
    {
        if (_layer == null) return;
        lock (session.Document.SyncRoot)
        {
            if (_layer.FindElement(updated.Id) == null) return; // 拖到一半物件被別的操作拿掉了
            _layer.ReplaceElement(updated);
        }
        session.NodeEdit = edit with { Element = updated };
    }

    private static PathElement WithAnchors(PathElement element, IReadOnlySet<(int Contour, int Anchor)> which,
        Func<PenAnchor, PenAnchor> change)
    {
        var contours = (PenPath[])element.Contours.Clone();
        foreach (var group in which.GroupBy(k => k.Contour))
        {
            var anchors = (PenAnchor[])contours[group.Key].Anchors.Clone();
            foreach (var (_, index) in group) anchors[index] = change(anchors[index]);
            contours[group.Key] = contours[group.Key] with { Anchors = anchors };
        }
        return element with { Contours = contours };
    }

    private static bool Near(SKPoint a, SKPoint b, float tolerance) =>
        Math.Abs(a.X - b.X) <= tolerance && Math.Abs(a.Y - b.Y) <= tolerance;
}
