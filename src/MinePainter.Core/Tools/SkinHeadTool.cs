using MinePainter.Core.Vectors;
using SkiaSharp;

namespace MinePainter.Core.Tools;

/// <summary>
/// 玩家頭像：拖出一個正方形，放開後把那個框交給 <see cref="Boxed"/>。
/// 問 Minecraft ID、連 Mojang 抓 skin 都是 App 的事（Core 不開對話框），這裡只負責框。
/// </summary>
public sealed class SkinHeadTool : ITool
{
    public string Name => "玩家頭像";

    /// <summary>框好了（文件座標、整像素、一定是正方形）。點一下沒拖出大小不會叫。</summary>
    public Action<SKRectI>? Boxed { get; set; }

    private SKPoint _anchor;
    private bool _dragging;

    public void OnPointerDown(ToolPointerEvent e, EditorSession session)
    {
        _anchor = e.DocPosition;
        _dragging = true;
        session.Preview = null;
    }

    public void OnPointerMove(ToolPointerEvent e, EditorSession session)
    {
        if (!_dragging) return;
        var r = Square(e.DocPosition);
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
        var r = Square(e.DocPosition);
        if (r.Width >= 1) Boxed?.Invoke(r);
    }

    /// <summary>永遠是正方形（同形狀工具按住 Shift 的約束），邊長與左上角取整。</summary>
    private SKRectI Square(SKPoint p)
    {
        var end = ShapeTool.Constrain(_anchor, p, shift: true, ShapeKind.Rectangle);
        var side = (int)MathF.Round(Math.Abs(end.X - _anchor.X));
        return SKRectI.Create(
            (int)MathF.Round(Math.Min(_anchor.X, end.X)), (int)MathF.Round(Math.Min(_anchor.Y, end.Y)),
            side, side);
    }
}
