using MinePainter.Core.Documents;
using MinePainter.Core.Selections;
using MinePainter.Core.Tools;
using SkiaSharp;

namespace MinePainter.Core.History;

/// <summary>
/// 內容與畫布一起換掉的一步（裁切、調整影像大小）。手上永遠是「不在文件上」的那一份，
/// 做、復原、重做都是同一個對調 —— 重做不必再重取樣一次。
/// </summary>
internal sealed class DocumentSwapEntry : IHistoryEntry
{
    private readonly EditorSession _session;
    private readonly ContentDraft _content;
    private SKSizeI _canvas;
    private SKSizeI? _output;
    private SelectionMask? _selection;

    private DocumentSwapEntry(EditorSession session, string label, ContentDraft content, SKSizeI canvas,
        SelectionMask? selection, SKSizeI? output)
    {
        _session = session;
        Label = label;
        _content = content;
        _canvas = canvas;
        _selection = selection;
        _output = output;
    }

    /// <summary>把改好的草稿換上文件並記進歷史（草稿從此歸這一步所有）。</summary>
    /// <param name="output">輸出解析度；省略＝照畫布的比例跟著變（見 <see cref="Document.SetSize"/>）。</param>
    public static void Commit(EditorSession session, string label, ContentDraft content, SKSizeI canvas,
        SelectionMask? selection, SKSizeI? output = null)
    {
        var entry = new DocumentSwapEntry(session, label, content, canvas, selection, output);
        entry.Swap(session.Document);
        session.History.Push(entry);
    }

    public string Label { get; }
    public SKRectI DirtyRect => SKRectI.Empty;
    public long MemoryCost => _content.Cost + (_selection?.Mask.MemoryCost ?? 0);

    public void Undo(Document doc) => Swap(doc);

    public void Redo(Document doc) => Swap(doc);

    private void Swap(Document doc)
    {
        lock (doc.SyncRoot)
        {
            var canvas = new SKSizeI(doc.Width, doc.Height);
            var output = new SKSizeI(doc.OutputWidth, doc.OutputHeight);
            var selection = _session.Selection;
            _content.Swap();
            DocumentCommands.Refresh(doc, _canvas);
            if (_output is { } size) doc.SetOutputSize(size.Width, size.Height);
            _session.ApplySelection(_selection); // 跟內容同一次換掉，才不會有一幀選取框對不上
            _canvas = canvas;
            _output = output;
            _selection = selection;
        }
    }

    public void Dispose() => _content.Dispose();
}
