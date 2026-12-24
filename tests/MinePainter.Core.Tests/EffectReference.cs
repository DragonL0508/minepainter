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
}
