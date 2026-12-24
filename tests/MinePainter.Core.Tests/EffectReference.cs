using MinePainter.Core.Adjustments;
using MinePainter.Core.Effects;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using SkiaSharp;

namespace MinePainter.Core.Tests;

/// <summary>效果快取的標準答案：同樣的像素與堆疊放進一份全新的文件，整層從頭算一次。</summary>
internal static class EffectReference
{
    public static uint[] FromScratch(RasterLayer layer, SKRectI area)
    {
        var doc = layer.Document!;
        using var fresh = ImageCodec.CreateBlankDocument(doc.Width, doc.Height, SKColors.Transparent);
        var copy = (RasterLayer)fresh.ActiveLayer!;
        lock (fresh.SyncRoot)
        {
            foreach (var (idx, tile) in layer.Surface.Tiles) copy.Surface.RestoreTile(idx, tile);
            copy.Offset = layer.Offset;
            copy.SetEffects(layer.Effects);
        }
        LayerEffectRenderer.RenderLayerNow(fresh, copy);
        return LayerEffectRenderer.ReadPixels(copy.FxCache.Surface, area);
    }

    /// <summary>
    /// 只算一塊跟整層算可以差多少。最常用的幾個一個位元都不能差；其餘有的用浮點座標取樣，
    /// 換一塊算會捨入到隔壁那個值。
    /// </summary>
    public static int Tolerance(IEffect effect) => effect is AdjustmentEffect or GaussianBlurEffect
        or ObjectOutlineEffect or ObjectShadowEffect or ObjectGlowEffect ? 0 : 1;
}
