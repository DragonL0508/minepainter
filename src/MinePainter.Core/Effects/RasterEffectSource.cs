using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using MinePainter.Core.Vectors;
using SkiaSharp;

namespace MinePainter.Core.Effects;

/// <summary>效果運算的不可變來源：鎖內只取得 COW tile 與物件引用，複製像素／點陣化在鎖外執行。</summary>
internal sealed class RasterEffectSource : IDisposable
{
    private readonly TileSnapshot _tiles;
    private readonly VectorElement[] _elements;
    private readonly SKRectI _region;
    private readonly SKPointI _offset;

    private RasterEffectSource(TileSnapshot tiles, VectorElement[] elements, SKRectI region, SKPointI offset)
        => (_tiles, _elements, _region, _offset) = (tiles, elements, region, offset);

    /// <summary>
    /// 呼叫端持有 Document.SyncRoot；隱藏狀態與位移必須與 tile 屬於同一份快照。
    /// <paramref name="tiles"/>：要讀的範圍以外，還有哪裡的底圖格要拿得到（<see cref="GetTile"/>）。
    /// </summary>
    public static RasterEffectSource Capture(RasterLayer layer, SKRectI region, SKRectI tiles = default)
    {
        var elements = layer.Elements.Where(e => !layer.IsElementHidden(e.Id)).ToArray();
        return new RasterEffectSource(layer.Surface.Snapshot(LayerEffectCache.Union(region, tiles)), elements, region, layer.Offset);
    }

    /// <summary>來源那一格的底圖（不含物件）；null＝全透明。</summary>
    public Tile? GetTile(TileIndex idx) => _tiles.GetTile(idx);

    /// <summary>
    /// 只讀取已固定的來源，不存取仍在編輯中的圖層。
    /// <paramref name="level"/>：縮小 2^level 倍讀，結果的範圍是 <see cref="LayerEffectRenderer.Shrink"/> 過的。
    /// </summary>
    public unsafe uint[] Read(CancellationToken ct, int level = 0)
    {
        ct.ThrowIfCancellationRequested();
        var rect = LayerEffectRenderer.Shrink(_region, level);
        var pixels = TileMip.Read(_tiles, level, rect, ct);
        if (_elements.Length == 0 || pixels.Length == 0) return pixels;
        fixed (uint* ptr = pixels)
        {
            var info = new SKImageInfo(rect.Width, rect.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(info, (IntPtr)ptr, info.RowBytes);
            if (surface == null) return pixels;
            var canvas = surface.Canvas;
            canvas.Translate(-rect.Left, -rect.Top);
            canvas.Scale(1f / (1 << level));
            canvas.Translate(-_offset.X, -_offset.Y); // 物件是 doc 座標
            var docRect = new SKRectI(_region.Left + _offset.X, _region.Top + _offset.Y,
                _region.Right + _offset.X, _region.Bottom + _offset.Y);
            foreach (var element in _elements)
            {
                ct.ThrowIfCancellationRequested();
                if (element.Bounds.IntersectsWith(docRect)) element.Render(canvas);
            }
            canvas.Flush();
        }
        return pixels;
    }

    public void Dispose() => _tiles.Dispose();
}
