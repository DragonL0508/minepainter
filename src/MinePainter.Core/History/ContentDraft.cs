using MinePainter.Core.Documents;
using MinePainter.Core.Layers;

namespace MinePainter.Core.History;

/// <summary>
/// 一批圖層看得到的內容（像素、位移、物件、原始高清來源、效果、遮色片）的草稿。
/// 鎖內拍下來（tile 只加引用）→ 鎖外慢慢改（<see cref="Edit"/>）→ 鎖內一次跟圖層對調（<see cref="Swap"/>）。
/// 對調完手上剩的就是改之前的內容：要復原就留著再對調一次，不要就 <see cref="Dispose"/>。
/// </summary>
internal sealed class ContentDraft : IDisposable
{
    private readonly List<(LayerNode Live, LayerNode Draft)> _nodes = [];

    public ContentDraft(Document doc, IEnumerable<LayerNode> nodes)
    {
        lock (doc.SyncRoot)
        {
            foreach (var node in nodes) _nodes.Add((node, Copy(node)));
        }
    }

    /// <summary>逐一改草稿（還沒人看得到，不必在鎖內）。中途失敗就整份作廢，圖層原封不動。</summary>
    public void Edit(Action<LayerNode> change)
    {
        try
        {
            foreach (var (_, draft) in _nodes) change(draft);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>草稿與圖層對調。須在 Document.SyncRoot 內；失效通知由呼叫端發。</summary>
    public void Swap()
    {
        foreach (var (live, draft) in _nodes) live.SwapContent(draft);
    }

    /// <summary>複製一個節點看得到的內容（不含子節點），tile 共用、原圖只借用。須在 Document.SyncRoot 內。</summary>
    public static LayerNode Copy(LayerNode node)
    {
        LayerNode copy;
        switch (node)
        {
            case RasterLayer raster:
            {
                var layer = new RasterLayer { Offset = raster.Offset };
                foreach (var (idx, tile) in raster.Surface.Tiles) layer.Surface.RestoreTile(idx, tile);
                foreach (var element in raster.Elements) layer.AddElement(element);
                if (raster.ValidPixelSource is { } source) layer.SetPixelSource(source.Borrow(layer.Surface.Revision));
                copy = layer;
                break;
            }
            case GroupLayer group:
                copy = new GroupLayer { IsPassThrough = group.IsPassThrough };
                break;
            case AdjustmentLayer adjustment:
                copy = new AdjustmentLayer(adjustment.Adjustment); // 參數是不可變物件，共用同一份即可
                break;
            default:
                throw new NotSupportedException($"未知的圖層類型：{node.GetType().Name}");
        }

        copy.Name = node.Name;
        copy.IsVisible = node.IsVisible;
        copy.Opacity = node.Opacity;
        copy.BlendMode = node.BlendMode;
        copy.RestrictedChannels = node.RestrictedChannels;
        copy.Mask = node.Mask;
        copy.SetEffects(node.Effects);
        foreach (var (idx, tile) in node.FxCache.Surface.Tiles) copy.FxCache.Surface.RestoreTile(idx, tile);
        copy.FxCache.Rendered = node.FxCache.Rendered;
        return copy;
    }

    /// <summary>手上這份佔的記憶體。</summary>
    public long Cost => _nodes.Sum(n => CostOf(n.Draft, n.Live));

    /// <summary>一個節點連同子節點佔的記憶體（歷史步驟握著整個圖層時回報用）。</summary>
    /// <param name="live">草稿對應的圖層：沒改到的格、遮色片、原圖跟它是同一塊，那就不是這裡多佔的。</param>
    public static long CostOf(LayerNode node, LayerNode? live = null)
    {
        var cost = node.FxCache.Surface.CostBeyond(live?.FxCache.Surface);
        if (node.Mask is { } mask && !ReferenceEquals(mask.Alpha, live?.Mask?.Alpha)) cost += mask.Alpha.Length;
        if (node is GroupLayer group) cost += group.Children.Sum(child => CostOf(child));
        if (node is not RasterLayer raster) return cost;

        var liveRaster = live as RasterLayer;
        cost += raster.Surface.CostBeyond(liveRaster?.Surface);
        if (raster.PixelSource is { } source &&
            !ReferenceEquals(source.Pixels, liveRaster?.PixelSource?.Pixels)) cost += source.ByteCount;
        return cost;
    }

    public void Dispose()
    {
        foreach (var (live, draft) in _nodes)
        {
            (draft as RasterLayer)?.TakePixelSource()?.HandOver((live as RasterLayer)?.PixelSource);
            (draft as IDisposable)?.Dispose();
        }
        _nodes.Clear();
    }
}
