using MinePainter.Core.Adjustments;
using SkiaSharp;

namespace MinePainter.Core.Effects;

/// <summary>
/// 一串效果裡的調色。畫面上還沒套過效果的東西（提起的選取、畫到一半的筆劃、大字的拖曳快照）先補上這些：
/// 外框、模糊可以晚點來，顏色一拖就跳回原本的卻很醒目。
/// </summary>
public static class LayerColors
{
    /// <summary>開著的調色，先套的在前。只套在選取裡的不算。</summary>
    public static IEnumerable<(Guid Id, IAdjustment Adjustment)> Of(IEnumerable<LayerEffect> effects)
    {
        foreach (var entry in effects)
            if (entry is { Enabled: true, Mask: null, Effect: AdjustmentEffect { Adjustment: var adjustment } })
                yield return (entry.Id, adjustment);
    }

    /// <summary>合成一道濾鏡，呼叫端 Dispose；null＝沒有。濾鏡表達不了的（3D LUT）不算。</summary>
    internal static SKColorFilter? FilterOf(IEnumerable<LayerEffect> effects)
    {
        SKColorFilter? all = null;
        foreach (var (_, adjustment) in Of(effects))
        {
            if (adjustment.RequiresPixelPath) continue;
            var next = adjustment.CreateColorFilter();
            if (all == null)
            {
                all = next;
                continue;
            }
            using var before = all;
            using (next) all = SKColorFilter.CreateCompose(next, before);
        }
        return all;
    }

    /// <summary>這個顏色套過這些調色會變成什麼；不透明度不變。</summary>
    internal static SKColor Recolor(IEnumerable<LayerEffect> effects, SKColor color)
    {
        using var filter = FilterOf(effects);
        if (filter == null) return color;
        using var pixel = new SKBitmap(new SKImageInfo(1, 1, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(pixel);
        using var paint = new SKPaint { Color = color.WithAlpha(255), ColorFilter = filter, BlendMode = SKBlendMode.Src };
        canvas.DrawPaint(paint);
        canvas.Flush();
        return pixel.GetPixel(0, 0).WithAlpha(color.Alpha);
    }
}
