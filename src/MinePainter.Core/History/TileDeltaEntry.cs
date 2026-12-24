using MinePainter.Core.Documents;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.History;

/// <summary>
/// 點陣編輯的 undo：每個受影響的格握著「不在圖層上」的那一份 tile（COW 保證不被後續編輯汙染）——
/// 做完時是改之前的，復原後是改之後的，所以復原與重做是同一個對調。
/// </summary>
public sealed class TileDeltaEntry : IHistoryEntry
{
    private readonly Guid _layerId;
    private readonly (TileIndex Index, Tile? Kept)[] _cells; // null = 該格當時不存在（透明）
    // 圖層座標。DirtyRect 是擷取當下的 doc 座標，只給外面看；還原時要用「當時的」Offset 重新換算 ——
    // 同一步裡 Offset 也變了的話（變形：拉大小再拖走），拿舊的 doc 範圍去標髒會整個偏掉，
    // 效果快取該重算的地方沒重算（使用者 2026-12-23：加了邊框的物件亂拉後 Ctrl+Z，「物件消失或被切掉」）
    private readonly SKRectI _layerRect;
    private bool _disposed;

    public string Label { get; }
    public SKRectI DirtyRect { get; }
    public long MemoryCost => _disposed ? 0 : _cells.Sum(cell => cell.Kept?.CostShare ?? 0);

    private TileDeltaEntry(string label, Guid layerId,
        (TileIndex, Tile?)[] cells, SKRectI dirtyRect, SKRectI layerRect)
    {
        _layerRect = layerRect;
        Label = label;
        _layerId = layerId;
        _cells = cells;
        DirtyRect = dirtyRect;
    }

    /// <summary>
    /// 從「編輯前快照 vs 目前表面」擷取受影響格的差異。須在 Document.SyncRoot 內呼叫。
    /// affectedRect 為圖層座標。
    /// </summary>
    public static TileDeltaEntry? Capture(string label, RasterLayer layer,
        TileSnapshot before, SKRectI affectedRect)
    {
        var cells = new List<(TileIndex, Tile?)>();
        foreach (var idx in TileIndex.CoveringRect(affectedRect))
        {
            var b = before.GetTile(idx);
            if (ReferenceEquals(b, layer.Surface.GetTileForRead(idx))) continue; // 沒動到（COW：動過的一定換了實體）

            b?.AddRef();
            cells.Add((idx, b));
        }

        if (cells.Count == 0) return null;

        var dirtyDoc = new SKRectI(
            affectedRect.Left + layer.Offset.X, affectedRect.Top + layer.Offset.Y,
            affectedRect.Right + layer.Offset.X, affectedRect.Bottom + layer.Offset.Y);
        return new TileDeltaEntry(label, layer.Id, cells.ToArray(), dirtyDoc, affectedRect);
    }

    public void Undo(Document doc) => Swap(doc);

    public void Redo(Document doc) => Swap(doc);

    private void Swap(Document doc)
    {
        if (doc.FindLayer(_layerId) is not RasterLayer layer)
            throw new InvalidOperationException("undo 目標圖層不存在。");

        for (var i = 0; i < _cells.Length; i++)
        {
            var (idx, kept) = _cells[i];
            var live = layer.Surface.GetTileForRead(idx);
            live?.AddRef(); // 先佔住：換上去的那一刻圖層就放手了
            layer.Surface.RestoreTile(idx, kept);
            kept?.Release();
            _cells[i].Kept = live;
        }

        var dirty = _layerRect;
        dirty.Offset(layer.Offset.X, layer.Offset.Y);
        layer.Invalidate(dirty); // 含祖先群組快取標髒
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var (_, kept) in _cells) kept?.Release();
    }
}
