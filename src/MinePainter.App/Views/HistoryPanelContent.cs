using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using MinePainter.Core.Tools;

namespace MinePainter.App.Views;

/// <summary>浮動歷史記錄面板：列出步驟、點擊跳轉（連續 undo/redo）。</summary>
public sealed class HistoryPanelContent : UserControl
{
    private readonly ListBox _list;
    private EditorSession? _session;
    private bool _suppress;

    public event Action? StateChanged;

    public HistoryPanelContent()
    {
        _list = new ListBox
        {
            Background = AppTheme.InnerBrush,
            MinHeight = 80, // 填滿面板（面板視窗可拉大小）；不隨步驟數變大
            FontSize = 12,
        };
        _list.SelectionChanged += OnSelectionChanged;
        Content = _list;
    }

    public void SetSession(EditorSession? session)
    {
        if (_session != null) _session.History.Changed -= OnHistoryChanged;
        _session = session;
        if (_session != null) _session.History.Changed += OnHistoryChanged;
        _suppress = true; // 清空也算換選取，那不是使用者要跳
        _list.Items.Clear();
        _suppress = false;
        Refresh();
    }

    private bool _refreshQueued;

    /// <summary>同 LayersPanel：Post 不去重，連續壓步時佇列會積滿同樣的更新。</summary>
    private void OnHistoryChanged()
    {
        if (_refreshQueued) return;
        _refreshQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _refreshQueued = false;
            Refresh();
        });
    }

    /// <summary>對上目前的步驟。只動不一樣的列：步數會一直長，每畫一筆就整份重建的話，愈做愈卡。</summary>
    public void Refresh()
    {
        if (_session is not { } session) return;
        var undo = session.History.UndoStack;
        var redo = session.History.RedoStack;
        var count = 0;
        _suppress = true;

        Put("◆ 起點", undone: false);
        foreach (var entry in undo) Put(entry.Label, undone: false);
        for (var i = redo.Count - 1; i >= 0; i--) Put(redo[i].Label, undone: true); // 最先可 redo 的在前
        while (_list.Items.Count > count) _list.Items.RemoveAt(_list.Items.Count - 1);

        _list.SelectedIndex = undo.Count; // 目前位置
        if (_list.SelectedItem is { } sel) Dispatcher.UIThread.Post(() => _list.ScrollIntoView(sel), DispatcherPriority.Loaded);
        _suppress = false;

        void Put(string label, bool undone)
        {
            if (count == _list.Items.Count) _list.Items.Add(new ListBoxItem { FontSize = 12 });
            var item = (ListBoxItem)_list.Items[count++]!;
            item.Content = label; // 跟原本一樣的話什麼都不會發生
            if (undone) item.Foreground = AppTheme.TextMutedBrush;
            else item.ClearValue(ForegroundProperty);
        }
    }

    private void OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppress || _session == null || _list.SelectedIndex < 0) return;
        if (ProgressDialog.IsRunning) // 背景作業還在改這份文件；進度視窗只擋主視窗，擋不到浮動面板
        {
            OnHistoryChanged(); // 沒有跳，把標示放回目前位置
            return;
        }
        _session.JumpTo(_list.SelectedIndex); // 內部會先落地浮動選取等進行中的編輯
        StateChanged?.Invoke();
    }
}
