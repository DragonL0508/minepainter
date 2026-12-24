using MinePainter.Core.Selections;
using SkiaSharp;

namespace MinePainter.Core.Tools;

/// <summary>
/// 搬選取範圍、拉選取框把手的途中只發布「來源＋變換」，放開才算真正的遮罩：
/// 每一步都重算的話，大張相片上的魔術棒選取一步要 0.4 秒（2026-12-24）。
/// </summary>
public sealed partial class EditorSession
{
    private volatile SelectionPreview? _selectionPreview;

    /// <summary>手勢途中的選取（render thread 直接讀）；非 null 時畫面照它畫，<see cref="Selection"/> 還是手勢開始前那份。</summary>
    public SelectionPreview? SelectionPreview => _selectionPreview;

    /// <summary>
    /// 把目前的選取 <paramref name="source"/> 預覽成放到 <paramref name="target"/> 的樣子。
    /// 放開之後什麼都不剩的位置（太小、整個拖出畫布）不接受，停在上一步。
    /// </summary>
    internal void PreviewSelection(SelectionMask source, SKRect target, string label)
    {
        // 手勢途中選取被別人換掉（復原、取消選取）：這一趟就到此為止
        if (!ReferenceEquals(source, _selection) || target == _selectionPreview?.Target) return;
        if (SelectionPreview.Create(source, target, Document.Bounds, label) is not { } preview) return;
        _selectionPreview = preview;
        RefreshSelectionHandles();
    }

    /// <summary>放開（或手勢被打斷）：從手勢開始那份一次變形到位，復原是一步。</summary>
    internal void CommitSelectionPreview()
    {
        if (_selectionPreview is not { } preview) return;
        var source = preview.Source;
        // 拖回原位＝什麼都沒變，不留空的一步；邊緣只剩不到半個像素的也當成沒動
        var moved = preview.Target == source.Bounds ? null : source.TransformedTo(preview.Target, Document.Bounds);
        SelectionCommands.SetSelection(this, source, moved is { Bounds.IsEmpty: false } ? moved : source, preview.Label);
    }

    /// <summary>選取手勢的 <see cref="IPendingEdit"/> 包裝。</summary>
    private sealed class SelectionPreviewEdit(EditorSession session) : IPendingEdit
    {
        public bool IsActive => session.SelectionPreview != null;
        public void Commit() => session.CommitSelectionPreview();
    }
}
