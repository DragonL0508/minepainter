using MinePainter.Core.Documents;
using SkiaSharp;

namespace MinePainter.Core.History;

/// <summary>
/// 以閉包表達的 undo 步驟：圖層屬性變更、樹結構變更（insert/remove/move）都用它。
/// 閉包在 Document.SyncRoot 內執行（<see cref="Recomputes"/> 的除外），結尾自行 NotifyChanged/Invalidate。
/// </summary>
public sealed class ActionHistoryEntry : IHistoryEntry
{
    private readonly Action<Document> _undo;
    private readonly Action<Document> _redo;
    private readonly Func<bool, long>? _memoryCost;
    private readonly Action<bool>? _onDispose;
    private bool _undone;

    public string Label { get; }
    public SKRectI DirtyRect { get; }
    public long MemoryCost => _memoryCost?.Invoke(_undone) ?? 0;
    public bool Recomputes { get; init; }

    /// <param name="memoryCost">
    /// 這一步握著、不在文件上的東西佔多少；參數＝是不是「已復原」的狀態（兩種狀態握著的東西相反，見 <see cref="Dispose"/>）。
    /// </param>
    public ActionHistoryEntry(string label, SKRectI dirtyRect,
        Action<Document> undo, Action<Document> redo,
        Func<bool, long>? memoryCost = null, Action<bool>? onDispose = null)
    {
        Label = label;
        DirtyRect = dirtyRect;
        _undo = undo;
        _redo = redo;
        _memoryCost = memoryCost;
        _onDispose = onDispose;
    }

    public void Undo(Document doc)
    {
        _undo(doc);
        _undone = true;
    }

    public void Redo(Document doc)
    {
        _redo(doc);
        _undone = false;
    }

    /// <summary>
    /// onDispose 的參數＝這一步被丟掉時是不是「已復原」的狀態。兩種丟法擁有的東西相反：
    /// 已復原（redo 被清掉）時，這一步「做出來的」東西再也回不來，可以釋放；
    /// 未復原（太舊被淘汰）時，做出來的東西還在文件裡、或被後面的步驟握著等 undo 放回去，不能動 ——
    /// 只看 <c>layer.Document == null</c> 分不出後者（新增圖層 → 刪除圖層 → 新增那步被淘汰，
    /// 就把刪除那步還要放回去的圖層釋放了，復原回來是空的）。
    /// </summary>
    public void Dispose() => _onDispose?.Invoke(_undone);
}
