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
        Refresh();
    }

    private bool _refreshQueued;

    /// <summary>
    /// 同 LayersPanel：Post 不去重，連續壓步時佇列會積滿整份清單重建。
    /// 這裡更貴 —— 清單長度就是步數本身，愈積愈慢。
    /// </summary>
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

    public void Refresh()
    {
        var session = _session;
        _suppress = true;
        _list.Items.Clear();

        if (session != null)
        {
            var undo = session.History.UndoStack;
            var redo = session.History.RedoStack;
            _list.Items.Add(new ListBoxItem { Content = "◆ 起點", FontSize = 12 });

            foreach (var entry in undo)
                _list.Items.Add(new ListBoxItem { Content = entry.Label, FontSize = 12 });

            // redo 端（灰色，最先可 redo 的在前）
            for (var i = redo.Count - 1; i >= 0; i--)
            {
                _list.Items.Add(new ListBoxItem
                {
                    Content = redo[i].Label,
                    FontSize = 12,
                    Foreground = AppTheme.TextMutedBrush,
                });
            }

            _list.SelectedIndex = undo.Count; // 目前位置

            if (_list.SelectedItem is { } sel) Dispatcher.UIThread.Post(() => _list.ScrollIntoView(sel), DispatcherPriority.Loaded);
        }

        _suppress = false;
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
