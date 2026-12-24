using MinePainter.Core.Documents;
using SkiaSharp;

namespace MinePainter.Core.History;

/// <summary>
/// 一步可復原的操作。Undo/Redo 由 HistoryManager 在 Document.SyncRoot 內呼叫（<see cref="Recomputes"/> 的除外）；
/// 實作最後應呼叫 doc.NotifyChanged 使受影響範圍重新合成。
/// Dispose 釋放持有的資源（tile 引用等）。
/// </summary>
public interface IHistoryEntry : IDisposable
{
    string Label { get; }
    SKRectI DirtyRect { get; }
    long MemoryCost { get; }

    /// <summary>
    /// 復原／重做要把內容重算一遍（翻轉、旋轉不存像素）：呼叫時不握著 Document.SyncRoot，
    /// 由它自己分段取鎖，介面才能放到背景跑（見 <see cref="Tools.EditorSession.BackgroundRunner"/>）。
    /// </summary>
    bool Recomputes => false;

    void Undo(Document doc);
    void Redo(Document doc);
}
