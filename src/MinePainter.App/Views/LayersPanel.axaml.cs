using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Material.Icons;
using Material.Icons.Avalonia;
using MinePainter.App.Rendering;
using MinePainter.Core.Adjustments;
using MinePainter.Core.Effects;
using MinePainter.Core.History;
using MinePainter.Core.Layers;
using MinePainter.Core.Tools;

namespace MinePainter.App.Views;

public partial class LayersPanel : UserControl
{
    private const int ThumbWidth = 48;
    private const int ThumbHeight = 38;

    private readonly LayerDragController _drag;
    private EditorSession? _session;
    private bool _suppressUiEvents;
    private LayerPropertiesWindow? _propsWindow;

    /// <summary>圖層結構或選取變化後發出（讓 MainWindow 刷新 undo 選單等）。</summary>
    public event Action? StateChanged;

    /// <summary>面板要改圖層結構之前（視窗用它收掉畫布內的文字編輯）。</summary>
    public event Action? CommandStarting;

    /// <summary>
    /// 面板上每個改結構的操作第一件事：把進行中的編輯（浮動內容、變形框、文字編輯）落地。
    /// 選單版走 MainWindow.RunCommand 本來就會做；面板版以前是做完才收，
    /// 浮動內容落地時圖層已經不在了 —— 刪除再復原回來的是破洞（2026-12 審查）。
    /// </summary>
    internal void CommitPending()
    {
        CommandStarting?.Invoke();
        _session?.CommitPendingEdits();
    }

    private void RaiseStateChanged() => StateChanged?.Invoke();

    /// <summary>一列 = 一個節點；in-place 更新用（可見性/縮圖變了不重建列表，捲動位置才不會跳掉）。</summary>
    private sealed class Row
    {
        public required LayerNode Node;
        public required int Depth;
        public required ListBoxItem Item;
        public required CheckBox Check;
        public required Image Thumb;
        public required TextBlock NameText;
        public required TextBlock Badge;
    }

    private readonly List<Row> _rows = new();
    private LayerNode? _lastActiveNode;
    private bool _skipNextAnimation;

    /// <summary>收起的群組（UI 狀態，不進 Core/History；節點經 undo 回來時收合狀態也還在）。</summary>
    private readonly HashSet<LayerNode> _collapsed = new();

    /// <summary>剛被點開/收起的群組：重建列時箭頭要從舊角度轉過去，而不是直接跳到位。</summary>
    private LayerNode? _justToggledGroup;

    public LayersPanel()
    {
        InitializeComponent();
        _drag = new LayerDragController(this);
        BuildActionBar();

        // 效果堆疊在 worker 上算完 → 縮圖要跟著換（縮圖只在 history 變動時重畫，
        // 效果剛套上時快取多半還沒算好，不接這條會一直停在沒效果的樣子）
        LayerEffectRenderer.LayerRendered += OnLayerEffectsRendered;
        _thumbTimer.Tick += (_, _) =>
        {
            _thumbTimer.Stop();
            if (_session == null) return;
            LayerNode[] pending;
            lock (_thumbDirty)
            {
                pending = _thumbDirty.ToArray();
                _thumbDirty.Clear();
            }
            foreach (var node in pending)
            {
                var row = _rows.FirstOrDefault(r => ReferenceEquals(r.Node, node));
                if (row != null) row.Thumb.Source = LayerThumbnail.Render(_session.Document, node, ThumbWidth, ThumbHeight);
                // 祖先群組的縮圖也含這層
                for (var g = node.Parent; g != null; g = g.Parent)
                {
                    var groupRow = _rows.FirstOrDefault(r => ReferenceEquals(r.Node, g));
                    if (groupRow != null) groupRow.Thumb.Source = LayerThumbnail.Render(_session.Document, g, ThumbWidth, ThumbHeight);
                }
                if (_propsWindow is { } win && ReferenceEquals(win.Node, node)) win.RefreshPreview();
            }
        };

        // 拖曳排序：tunnel 才收得到列上（含 ListBoxItem 內部）的指標事件
        LayerList.AddHandler(PointerPressedEvent, _drag.OnListPointerPressed, RoutingStrategies.Tunnel);
        LayerList.AddHandler(PointerMovedEvent, _drag.OnListPointerMoved, RoutingStrategies.Tunnel);
        LayerList.AddHandler(PointerReleasedEvent, _drag.OnListPointerReleased, RoutingStrategies.Tunnel);
        LayerList.AddHandler(PointerCaptureLostEvent, (_, _) => _drag.CancelDrag(), RoutingStrategies.Tunnel);
    }

    public void SetSession(EditorSession? session)
    {
        if (_session != null) _session.History.Changed -= OnHistoryChanged;
        _session = session;
        if (_session != null) _session.History.Changed += OnHistoryChanged;
        _propsWindow?.Close();
        _skipNextAnimation = true; // 換文件是整份重建，不是圖層操作，不播動畫
        Refresh();
    }

    private bool _refreshQueued;

    /// <summary>
    /// 歷史一動就重建清單，但同一輪只排一次 —— Post 本身不會去重，
    /// 連續壓步（按住方向鍵滑行、連續繪畫）會讓佇列裡積滿重建工作，UI 執行緒直接被塞死。
    /// </summary>
    private void OnHistoryChanged()
    {
        if (_refreshQueued) return;
        _refreshQueued = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            // 排隊期間已經有人明確 Refresh() 過（RunCommand 等）＝列與縮圖都是新的，不必整份再畫一次
            //（50 層的文件光縮圖就二十幾毫秒）；屬性視窗照舊再同步一次，時序不變
            if (_refreshQueued) Refresh();
            else _propsWindow?.SyncFromModel();
        });
    }

    private readonly HashSet<LayerNode> _thumbDirty = new();
    private readonly Avalonia.Threading.DispatcherTimer _thumbTimer = new() { Interval = TimeSpan.FromMilliseconds(120) };

    /// <summary>worker 執行緒：記下哪層算完，UI 端節流 120ms 一次重畫縮圖（連續繪畫時每步都會觸發）。</summary>
    private void OnLayerEffectsRendered(LayerNode layer)
    {
        if (_session == null || layer.Document != _session.Document) return;
        lock (_thumbDirty) _thumbDirty.Add(layer);
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (!_thumbTimer.IsEnabled) _thumbTimer.Start();
        });
    }

    /// <summary>
    /// 刷新圖層列表（顯示順序：最上層在最前）。
    /// 結構沒變時 in-place 更新既有列（勾選/名稱/縮圖），不清空重建 —— 捲動位置不動。
    /// </summary>
    public void Refresh()
    {
        _refreshQueued = false; // 要在讀模型之前清：之後才發生的變動會重新排隊，不會漏刷
        var session = _session;
        _suppressUiEvents = true;

        var target = new List<(LayerNode Node, int Depth)>();
        if (session != null)
        {
            void Walk(GroupLayer group, int depth)
            {
                for (var i = group.Children.Count - 1; i >= 0; i--)
                {
                    var child = group.Children[i];
                    target.Add((child, depth));
                    if (child is GroupLayer g && !_collapsed.Contains(g)) Walk(g, depth + 1);
                }
            }
            lock (session.Document.SyncRoot) Walk(session.Document.Root, 0);
        }

        var sameStructure = target.Count == _rows.Count;
        if (sameStructure)
        {
            for (var i = 0; i < target.Count; i++)
            {
                if (!ReferenceEquals(target[i].Node, _rows[i].Node) || target[i].Depth != _rows[i].Depth)
                {
                    sameStructure = false;
                    break;
                }
            }
        }

        if (!sameStructure)
        {
            // FLIP 動畫：重建前記下每個節點的列位置，重建排版後讓列從舊位置滑到新位置。
            // 移動/拖曳＝滑動、刪除＝下面的列滑上來補位、新增＝淡入；undo/redo 走同一條路。
            var oldPositions = new Dictionary<LayerNode, Point>();
            var animate = _rows.Count > 0 && !_skipNextAnimation;
            if (animate)
            {
                foreach (var row in _rows)
                {
                    if (row.Item.TranslatePoint(default, LayerList) is { } pt)
                        oldPositions[row.Node] = pt;
                }
            }

            // 列是重建的，選取要照節點還原（群組化之後選取的那幾層還在，只是搬進群組裡了）
            var selectedBefore = new HashSet<LayerNode>(SelectedNodes);
            var offset = LayerList.Scroll?.Offset;
            _rows.Clear();
            LayerList.Items.Clear();
            foreach (var (node, depth) in target)
            {
                var row = BuildRow(node, depth);
                _rows.Add(row);
                LayerList.Items.Add(row.Item);
            }
            LayerList.SelectedItems?.Clear();
            foreach (var row in _rows)
                if (selectedBefore.Contains(row.Node)) LayerList.SelectedItems?.Add(row.Item);
            if (offset is { } o)
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (LayerList.Scroll is { } s) s.Offset = o;
                }, Avalonia.Threading.DispatcherPriority.Loaded);
            }

            if (animate)
            {
                // 排在捲動還原之後（同優先權 FIFO），位置才算對
                Avalonia.Threading.Dispatcher.UIThread.Post(
                    () => AnimateStructureChange(oldPositions),
                    Avalonia.Threading.DispatcherPriority.Loaded);
            }
        }
        _skipNextAnimation = false;

        if (session != null)
        {
            foreach (var row in _rows) UpdateRow(row, session);

            // 同步選取到 ActiveLayer：作用中圖層一定在選取裡；它在面板外被換掉（畫布點選、undo…）
            // 就只剩它一個被選，多選只在它沒動時保留
            var active = session.Document.ActiveLayer;
            var activeRow = _rows.FirstOrDefault(r => ReferenceEquals(r.Node, active));
            if (activeRow == null)
            {
                if (LayerList.SelectedItems is { Count: > 0 } items) items.Clear();
            }
            else if (LayerList.SelectedItems is { } items && !items.Contains(activeRow.Item))
            {
                items.Clear();
                items.Add(activeRow.Item);
            }

            if (activeRow != null && !ReferenceEquals(active, _lastActiveNode))
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(
                    () => LayerList.ScrollIntoView(activeRow.Item),
                    Avalonia.Threading.DispatcherPriority.Loaded);
            }
            _lastActiveNode = active;
        }
        else
        {
            _lastActiveNode = null;
        }

        _suppressUiEvents = false;
        _propsWindow?.SyncFromModel();
    }

    // ---- 結構變化動畫（FLIP） ----

    /// <summary>
    /// 重建後把每列從舊位置滑到新位置（Motion.Move）。
    /// 舊位置沒有的節點＝新出現（新增圖層、展開群組）→ 淡入；
    /// 被刪掉/收起的列直接消失，動畫由其他列滑動補位來呈現。
    /// </summary>
    private void AnimateStructureChange(Dictionary<LayerNode, Point> oldPositions)
    {
        foreach (var row in _rows)
        {
            // 虛擬化掉（不在畫面上）的列不用動畫
            if (row.Item.TranslatePoint(default, LayerList) is not { } now) continue;

            if (oldPositions.TryGetValue(row.Node, out var old))
            {
                var dx = old.X - now.X;
                var dy = old.Y - now.Y;
                if (Math.Abs(dx) > 0.5 || Math.Abs(dy) > 0.5) SlideIn(row.Item, dx, dy);
            }
            else
            {
                FadeIn(row.Item);
            }
        }
    }

    /// <summary>從 (dx,dy) 的偏移滑回原位（Motion.Move）。</summary>
    private static void SlideIn(ListBoxItem item, double dx, double dy) => Controls.Motion.Slide(item, dx, dy);

    /// <summary>新列：淡入 + 從上方 6px 滑入（Motion.Base）。</summary>
    private static void FadeIn(ListBoxItem item) => Controls.Motion.FadeSlideIn(item, "translateY(-6px)");

    /// <summary>底部操作列：icon-only 按鈕，尺寸與樣式比照工具面板。</summary>
    private void BuildActionBar()
    {
        ActionBar.Children.Add(IconButton(MaterialIconKind.PlusBoxOutline, "新增圖層", OnAddLayer));

        var adjustment = IconButton(MaterialIconKind.CircleHalfFull, "新增調整圖層", null);
        var menu = new Controls.AnimatedMenuFlyout();
        foreach (var entry in AdjustmentRegistry.All)
        {
            var e = entry;
            var item = new MenuItem { Header = e.DisplayName };
            item.Click += (_, _) => AddAdjustment(e.CreateDefault());
            menu.Items.Add(item);
        }
        adjustment.Flyout = menu;
        ActionBar.Children.Add(adjustment);

        ActionBar.Children.Add(IconButton(MaterialIconKind.ContentDuplicate, "複製圖層", OnDuplicateLayer));
        ActionBar.Children.Add(IconButton(MaterialIconKind.FolderPlusOutline, "群組化", OnGroupLayer));
        ActionBar.Children.Add(new Border { Width = 1, Margin = new Thickness(3, 5), Background = AppTheme.SeparatorBrush });
        ActionBar.Children.Add(IconButton(MaterialIconKind.ArrowUp, "上移", OnMoveUp));
        ActionBar.Children.Add(IconButton(MaterialIconKind.ArrowDown, "下移", OnMoveDown));
        ActionBar.Children.Add(new Border { Width = 1, Margin = new Thickness(3, 5), Background = AppTheme.SeparatorBrush });
        ActionBar.Children.Add(IconButton(MaterialIconKind.TrashCanOutline, "刪除", OnDeleteLayer));
    }

    private static Button IconButton(MaterialIconKind kind, string tip, EventHandler<RoutedEventArgs>? click)
    {
        var button = new Button
        {
            Content = new MaterialIcon { Kind = kind, Width = 18, Height = 18 },
            Width = 34,
            Height = 30,
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        if (click != null) button.Click += click;
        ToolTip.SetTip(button, tip);
        return button;
    }

    /// <summary>群組列的展開箭頭（其他列放等寬空位維持對齊）。點擊收合/展開，箭頭旋轉過去。</summary>
    private Control BuildExpander(LayerNode node)
    {
        const double slotWidth = 18;
        if (node is not GroupLayer group)
            return new Border { Width = slotWidth };

        var collapsed = _collapsed.Contains(group);
        var targetAngle = collapsed ? -90 : 0; // ▾ 展開、▸ 收起

        var rotate = new RotateTransform(targetAngle);
        rotate.Transitions =
        [
            new Avalonia.Animation.DoubleTransition
            {
                Property = RotateTransform.AngleProperty,
                Duration = Controls.Motion.Base,
                Easing = Controls.Motion.Enter,
            },
        ];
        var chevron = new MaterialIcon
        {
            Kind = MaterialIconKind.ChevronDown,
            Width = 16,
            Height = 16,
            RenderTransform = rotate,
        };

        // 剛被切換的群組：列是重建的，箭頭從舊角度轉到新角度才看得到旋轉
        if (ReferenceEquals(group, _justToggledGroup))
        {
            _justToggledGroup = null;
            rotate.Angle = collapsed ? 0 : -90;
            Avalonia.Threading.Dispatcher.UIThread.Post(
                () => rotate.Angle = targetAngle,
                Avalonia.Threading.DispatcherPriority.Loaded);
        }

        var button = new Button
        {
            Content = chevron,
            Width = slotWidth,
            Height = 20,
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(button, _collapsed.Contains(group) ? "展開群組" : "收起群組");
        button.Click += (_, e) =>
        {
            if (!_collapsed.Remove(group)) _collapsed.Add(group);
            _justToggledGroup = group;
            Refresh();
            e.Handled = true;
        };
        return button;
    }

    private Row BuildRow(LayerNode node, int depth)
    {
        var check = new CheckBox
        {
            MinWidth = 0,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        check.IsCheckedChanged += (_, _) =>
        {
            if (_suppressUiEvents || _session == null) return;
            LayerCommands.SetVisible(_session.Document, _session.History, node, check.IsChecked == true);
            StateChanged?.Invoke();
        };

        var thumb = new Image
        {
            Width = ThumbWidth,
            Height = ThumbHeight,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
        };

        var name = new TextBlock
        {
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        // 物件屬於圖層 —— 標出哪個圖層上有物件
        var badge = new TextBlock
        {
            FontSize = 11,
            Foreground = AppTheme.AccentBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 4, 0),
            IsVisible = false,
        };

        var expander = BuildExpander(node);
        DockPanel.SetDock(expander, Dock.Left);
        DockPanel.SetDock(check, Dock.Left);
        DockPanel.SetDock(thumb, Dock.Left);
        DockPanel.SetDock(badge, Dock.Right);
        var content = new DockPanel
        {
            Margin = new Thickness(depth * 16, 0, 0, 0),
            Children = { expander, check, thumb, badge, name },
        };

        var item = new ListBoxItem
        {
            Content = content,
            Tag = node,
            Padding = new Thickness(6, 4),
        };
        ToolTip.SetTip(item, "雙擊開啟圖層屬性");
        item.DoubleTapped += (_, e) =>
        {
            // 連點可見性勾選框/展開鈕只是快速切兩次，不該順便開屬性視窗
            if ((e.Source as Visual)?.FindAncestorOfType<CheckBox>(true) != null) return;
            if ((e.Source as Visual)?.FindAncestorOfType<Button>(true) != null) return;
            OpenProperties(node);
            e.Handled = true;
        };

        return new Row
        {
            Node = node,
            Depth = depth,
            Item = item,
            Check = check,
            Thumb = thumb,
            NameText = name,
            Badge = badge,
        };
    }

    /// <summary>把列的顯示內容同步到節點目前狀態（呼叫端已設 _suppressUiEvents）。</summary>
    private void UpdateRow(Row row, EditorSession session)
    {
        var node = row.Node;
        row.Check.IsChecked = node.IsVisible;
        row.NameText.Text = node switch
        {
            // 群組的箭頭改由展開鈕呈現，名稱不再帶「▸」前綴
            GroupLayer { HasEffects: true } g => _collapsed.Contains(g)
                ? $"{node.Name}（{g.Children.Count}）  ✦fx"
                : $"{node.Name}  ✦fx",
            GroupLayer g => _collapsed.Contains(g) ? $"{node.Name}（{g.Children.Count}）" : node.Name,
            AdjustmentLayer => $"◐ {node.Name}",
            RasterLayer { IsTextLayer: true, HasEffects: true } => $"T  {node.Name}  ✦fx",
            RasterLayer { IsTextLayer: true } => $"T  {node.Name}",
            RasterLayer { HasEffects: true } => $"{node.Name}  ✦fx",
            _ => node.Name,
        };
        row.NameText.FontWeight = node is GroupLayer ? FontWeight.Bold : FontWeight.Normal;

        if (node is RasterLayer { HasElements: true } withElements)
        {
            row.Badge.Text = $"T×{withElements.Elements.Count}";
            row.Badge.IsVisible = true;
        }
        else
        {
            row.Badge.IsVisible = false;
        }

        row.Thumb.Source = LayerThumbnail.Render(session.Document, node, ThumbWidth, ThumbHeight);
    }

    private LayerNode? SelectedNode => _session?.Document.ActiveLayer;

    /// <summary>目前選取的節點（面板由上到下的順序）。多選的操作都拿這份，Core 再正規化。</summary>
    internal IReadOnlyList<LayerNode> SelectedNodes
    {
        get
        {
            if (LayerList.SelectedItems is not { Count: > 0 } items) return [];
            var picked = new HashSet<ListBoxItem>(items.OfType<ListBoxItem>());
            var result = new List<LayerNode>(picked.Count);
            foreach (var row in _rows)
                if (picked.Contains(row.Item)) result.Add(row.Node);
            return result;
        }
    }

    /// <summary>測試／程式用：把選取設成這幾個節點（最後一個成為作用中圖層）。</summary>
    internal void SelectNodes(IEnumerable<LayerNode> nodes)
    {
        if (LayerList.SelectedItems is not { } items) return;
        var wanted = new HashSet<LayerNode>(nodes);
        _suppressUiEvents = true;
        items.Clear();
        LayerNode? last = null;
        foreach (var row in _rows)
        {
            if (!wanted.Contains(row.Node)) continue;
            items.Add(row.Item);
            last = row.Node;
        }
        _suppressUiEvents = false;
        if (last != null) ActivateNode(last);
        StateChanged?.Invoke();
    }

    /// <summary>換作用中圖層（會先落地上一層的變形框／浮動內容，並放掉物件選取）。</summary>
    private void ActivateNode(LayerNode node)
    {
        if (_session == null) return;
        _session.SetActiveLayer(node); // 上一層的變形框／浮動內容先落地（框才會跟著換層）
        _lastActiveNode = node;
        // 物件屬於圖層：換圖層就放掉前一層的物件選取（把手框會自動跟上）
        _session.SelectedElement = null;
    }

    // ---- 圖層屬性視窗（雙擊開啟；混合模式/不透明度/調整參數都在裡面） ----

    /// <summary>屬性視窗開著時同步（效果堆疊從選單改了要看得到）。</summary>
    public void SyncPropertiesWindow() => _propsWindow?.SyncFromModel();

    public void OpenProperties(LayerNode node)
    {
        if (_session == null) return;
        if (_propsWindow is { } open && ReferenceEquals(open.Node, node))
        {
            open.Activate();
            return;
        }
        _propsWindow?.Close();

        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        var win = new LayerPropertiesWindow(_session, node);
        win.StateChanged += () => StateChanged?.Invoke();
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(_propsWindow, win)) _propsWindow = null;
        };
        _propsWindow = win;
        win.Show(owner);
    }

    private void OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || _session == null) return;
        var selected = SelectedNodes;
        var active = _session.Document.ActiveLayer;

        if (selected.Count == 0)
        {
            // Ctrl 點掉最後一個：作用中圖層還是得選著（工具永遠有目標）
            var activeRow = _rows.FirstOrDefault(r => ReferenceEquals(r.Node, active));
            if (activeRow != null)
            {
                _suppressUiEvents = true;
                LayerList.SelectedItems?.Add(activeRow.Item);
                _suppressUiEvents = false;
            }
            StateChanged?.Invoke();
            return;
        }

        // 作用中圖層＝剛點的那一列（按下時記的）；沒有就是新加進來的；都沒有（點掉了作用中那層）就取最上面的
        LayerNode? primary = null;
        if (_drag.PressedNode != null && selected.Contains(_drag.PressedNode)) primary = _drag.PressedNode;
        else if (e.AddedItems.Count > 0 && (e.AddedItems[^1] as ListBoxItem)?.Tag is LayerNode added && selected.Contains(added)) primary = added;
        else if (active == null || !selected.Contains(active)) primary = selected[0];

        if (primary != null && !ReferenceEquals(primary, active)) ActivateNode(primary);
        StateChanged?.Invoke();
    }

    // ---- 結構操作 ----

    public void AddAdjustment(IAdjustment adjustment)
    {
        if (_session == null) return;
        CommitPending();
        var doc = _session.Document;
        var active = doc.ActiveLayer;

        var parent = active?.Parent ?? doc.Root;
        var index = active != null && active.Parent != null
            ? parent.IndexOf(active) + 1
            : parent.Children.Count;

        var layer = new AdjustmentLayer(adjustment);
        LayerCommands.InsertLayer(doc, _session.History, parent, index, layer, $"新增{adjustment.DisplayName}");
        lock (doc.SyncRoot) doc.ActiveLayer = layer;
        Refresh();
        StateChanged?.Invoke();
        OpenProperties(layer); // 調整參數在屬性視窗裡，直接開
    }

    private void OnAddLayer(object? sender, RoutedEventArgs e)
    {
        if (_session == null) return;
        CommitPending();
        var doc = _session.Document;
        var active = doc.ActiveLayer;

        var parent = active?.Parent ?? doc.Root;
        var index = active != null && active.Parent != null
            ? parent.IndexOf(active) + 1
            : parent.Children.Count;

        var layer = new RasterLayer { Name = $"圖層 {CountLayers(doc.Root) + 1}" };
        LayerCommands.InsertLayer(doc, _session.History, parent, index, layer);
        lock (doc.SyncRoot) doc.ActiveLayer = layer;
        Refresh();
        StateChanged?.Invoke();
    }

    private void OnDuplicateLayer(object? sender, RoutedEventArgs e)
    {
        if (_session == null) return;
        if (SelectedNode is not { Parent: not null } layer)
        {
            _session.Notify("請先選擇一個圖層或群組");
            return;
        }
        CommitPending();
        LayerCommands.DuplicateNode(_session.Document, _session.History, layer);
        Refresh();
        StateChanged?.Invoke();
    }

    /// <summary>群組化：選了幾層就一起進同一個群組（一步 undo），群組成為作用中圖層。</summary>
    internal void OnGroupLayer(object? sender, RoutedEventArgs e)
    {
        if (_session == null) return;
        var selected = SelectedNodes.Where(n => n.Parent != null).ToList();
        if (selected.Count == 0) return;

        CommitPending();
        var doc = _session.Document;
        var group = LayerCommands.GroupNodes(doc, _session.History, selected);
        if (group == null) return;
        lock (doc.SyncRoot) doc.ActiveLayer = group;
        Refresh();
        StateChanged?.Invoke();
    }

    /// <summary>刪除：選了幾層就一起刪（一步 undo），之後選作用中那層原本位置的鄰居。</summary>
    internal void OnDeleteLayer(object? sender, RoutedEventArgs e)
    {
        if (_session == null) return;
        var doc = _session.Document;
        var selected = LayerCommands.NormalizeSelection(doc, SelectedNodes);
        if (selected.Count == 0) return;

        CommitPending();
        var anchor = doc.ActiveLayer is { Parent: not null } active && selected.Contains(active) ? active : selected[^1];
        var parent = anchor.Parent!;
        var index = parent.IndexOf(anchor);
        if (LayerCommands.RemoveNodes(doc, _session.History, selected) == 0) return;

        // 選鄰近節點（父群組也可能一起被刪了，就往上找還在樹上的）
        lock (doc.SyncRoot)
        {
            while (parent.Document == null && parent.Parent != null) parent = parent.Parent;
            doc.ActiveLayer = parent.Children.Count > 0
                ? parent.Children[Math.Min(index, parent.Children.Count - 1)]
                : (parent == doc.Root ? null : parent);
        }
        Refresh();
        StateChanged?.Invoke();
    }

    private void OnMoveUp(object? sender, RoutedEventArgs e) => MoveSelected(+1);

    private void OnMoveDown(object? sender, RoutedEventArgs e) => MoveSelected(-1);

    /// <summary>direction：+1 = 視覺上移（children index +1），-1 = 下移。多選時整批一起挪。</summary>
    private void MoveSelected(int direction)
    {
        if (_session == null) return;
        CommitPending();
        if (!LayerCommands.ShiftNodes(_session.Document, _session.History, SelectedNodes, direction)) return;
        Refresh();
        StateChanged?.Invoke();
    }

    private static int CountLayers(GroupLayer group)
    {
        var count = 0;
        foreach (var child in group.Children)
        {
            count++;
            if (child is GroupLayer g) count += CountLayers(g);
        }
        return count;
    }
}
