using SkiaSharp;

namespace MinePainter.Core.Selections;

/// <summary>
/// 搬選取範圍、拉選取框把手的途中：只有「來源＋變換」，真正的遮罩等放開才算一次。不可變，render thread 直接讀。
/// </summary>
/// <param name="Source">手勢開始時的選取；每一步都從它換算，不累積。</param>
/// <param name="Target">來源的 <see cref="SelectionMask.Bounds"/> 要被放到哪裡（doc 座標，可以超出畫布）。</param>
/// <param name="Matrix">來源 → 目前位置。</param>
/// <param name="Frame">放開之後選取的範圍（夾在畫布內），把手框用。</param>
/// <param name="Label">落地時的歷史標籤。</param>
public sealed record SelectionPreview(SelectionMask Source, SKRect Target, SKMatrix Matrix, SKRect Frame, string Label)
{
    /// <summary>放開之後什麼都選不到（太小、整個拖出畫布）就回 null。</summary>
    internal static SelectionPreview? Create(SelectionMask source, SKRect target, SKRectI canvas, string label)
    {
        var from = source.Bounds;
        if (from.Width <= 0 || from.Height <= 0 || target.Width < 1 || target.Height < 1) return null;
        float sx = target.Width / from.Width, sy = target.Height / from.Height;
        var matrix = SKMatrix.CreateScaleTranslation(sx, sy, target.Left - from.Left * sx, target.Top - from.Top * sy);

        var frame = target;
        if (!((SKRect)canvas).Contains(target))
        {
            // 有一部分在畫布外：選到的東西不一定鋪滿整個框，要看還在畫布內的到底是哪些
            var visible = SKRect.Intersect(target, canvas);
            if (visible.Width <= 0 || visible.Height <= 0) return null;
            var kept = source.Bits.BoundsIn(new SKRectI(
                (int)MathF.Floor(from.Left + (visible.Left - target.Left) / sx),
                (int)MathF.Floor(from.Top + (visible.Top - target.Top) / sy),
                (int)MathF.Ceiling(from.Left + (visible.Right - target.Left) / sx),
                (int)MathF.Ceiling(from.Top + (visible.Bottom - target.Top) / sy)));
            if (kept.IsEmpty) return null;
            frame = SKRect.Intersect(matrix.MapRect(kept), canvas);
        }
        return new SelectionPreview(source, target, matrix, frame, label);
    }
}
