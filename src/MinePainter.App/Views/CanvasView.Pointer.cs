using Avalonia.Input;
using MinePainter.Core.Tools;

namespace MinePainter.App.Views;

/// <summary>
/// 拖曳中的指標移動：先攢著，每幀交給手勢一次。
/// 高回報率的滑鼠一秒給上千個點，一幀只看得到最後的結果。來一個處理一個的話，介面卡過一下之後
/// 積下來的事件會讓它繼續卡下去，放開滑鼠了還在追。
/// </summary>
public sealed partial class CanvasView
{
    private readonly List<ToolPointerEvent> _pendingMoves = [];

    /// <summary>把這個事件的點（含系統合併掉的中間點）留到下一幀。</summary>
    private void QueueMoves(PointerEventArgs e)
    {
        foreach (var point in e.GetIntermediatePoints(this)) _pendingMoves.Add(ToToolEvent(point));
    }

    /// <summary>
    /// 把攢著的移動交給進行中的手勢，回傳有沒有東西要交。手勢放開或中斷之前也要先呼叫，不然會少掉最後一段。
    /// 工具自己決定要吃每一點還是只看最後位置（<see cref="ITool.OnPointerMoves"/>）；把手與旋轉只看最後位置。
    /// </summary>
    private bool FlushMoves()
    {
        if (_pendingMoves.Count == 0) return false;
        var moves = _pendingMoves.ToArray();
        _pendingMoves.Clear();
        if (_session is not { } session) return false;

        var last = moves[^1];
        if (_elementRotating) _elementRotate.ContinueRotate(session, last.DocPosition, last.Modifiers);
        else if (_transformRotating) session.Move.ContinueRotate(session, last.DocPosition, last.Modifiers);
        else if (_handleDragging) _handles.Continue(session, last.DocPosition, last.Modifiers);
        else if (_toolActive) session.ActiveTool.OnPointerMoves(moves, session);
        return true;
    }
}
