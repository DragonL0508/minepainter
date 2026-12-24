using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Material.Icons;
using Material.Icons.Avalonia;
using MinePainter.App.Controls;
using MinePainter.App.Services;
using MinePainter.App.Workspace;
using MinePainter.Core.Adjustments;
using MinePainter.Core.AI;
using MinePainter.Core.Effects;
using IEffect = MinePainter.Core.Effects.IEffect;
using MinePainter.Core.History;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using MinePainter.Core.Vectors;
using SkiaSharp;

namespace MinePainter.App.Views;

public partial class MainWindow
{
    // ---- 文件分頁（paint.net 的多文件模式）----

    /// <summary>
    /// 一份文件在這個視窗裡的呈現狀態：視口、分頁項、縮圖。
    /// 文件本身（session、路徑、dirty）在 <see cref="OpenDocument"/>，這裡只是 View。
    /// </summary>
    private sealed class DocumentTabView
    {
        public required OpenDocument Document { get; init; }
        public Rendering.ViewportTransform? Viewport; // 切到背景時保存，切回來還原
        public Border TabItem = null!;
        public TextBlock TabLabel = null!;
        public Image Thumb = null!;
        public int ThumbChangeVersion = -1; // 上次畫縮圖時的 ChangeVersion（-1 = 還沒畫過）
        public int ThumbSeenVersion = -1;   // 上次檢查時看到的 ChangeVersion（連續兩次相同＝變更停下來了）
        public string? RecoveryPath;        // 自動備份檔（null = 還沒備份過）
        public long BackupStateId = -1;     // 上次備份時的 History.StateId
    }

    private readonly List<DocumentTabView> _tabs = new();
    private DocumentTabView? _activeTab;

    // ---- 文件生命週期（分頁） ----

    /// <summary>開新文件 = 開新分頁並切換過去（多專案同時開啟）。</summary>
    private void SetDocument(
        MinePainter.Core.Documents.Document doc, string? mppPath = null, string? importedName = null)
    {
        var document = new OpenDocument(doc, mppPath, importedName);
        var session = document.Session;
        // 畫布內的文字編輯是 UI 端狀態，Core 不知道它的存在；
        // 註冊成 IPendingEdit，undo/redo/指令/存檔就都會自動先落地它
        session.RegisterPendingEdit(new CanvasTextPendingEdit(this));
        session.Notified += msg => Avalonia.Threading.Dispatcher.UIThread.Post(() => Toasts.Show(msg));
        session.BackgroundRunner = async (title, work, finish) =>
        {
            finish(await RunWithProgressAsync(title, _ => work()));
            RefreshUiState();
        };

        var tab = new DocumentTabView { Document = document };
        // OpenDocument 的事件不保證在 UI 執行緒，丟回來是這裡的責任
        document.StateChanged += () => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            UpdateTitle();
            UpdateTabVisuals();
        });
        // 畫布尺寸的唯一真相來源 —— 裁切/旋轉/調整大小「以及它們的 undo」都會走到這裡。
        // 只在各個 handler 裡更新標籤會漏掉 undo/redo。
        document.DocumentSizeChanged += () => OnDocumentSizeChanged(tab);

        _tabs.Add(tab);
        BuildTabItem(tab);
        ActivateTab(tab);
    }

    /// <summary>
    /// 立即切換作用中分頁（無動畫）：保存舊視口、接上所有面板。
    /// 程式流程（關分頁、關窗詢問、開新文件）走這個，之後的邏輯才能同步依賴 _activeTab。
    /// </summary>
    private void ActivateTab(DocumentTabView tab)
    {
        SnapCanvasOpacity();

        if (ReferenceEquals(tab, _activeTab)) return;

        if (_activeTab != null)
        {
            // 畫布內文字編輯是跨分頁的 UI overlay，切走前先落地；
            // 浮動選取內容屬於 session（IPendingEdit），留在背景分頁沒有問題。
            CommitCanvasTextEdit();
            _activeTab.Viewport = Canvas.SaveViewport();
            RefreshTabThumbnail(_activeTab);
        }

        var previous = _activeTab;
        _activeTab = tab;
        var session = tab.Document.Session;
        session.Compositor.Resume(); // 切回前景：重新排隊合成（切走時丟掉了）
        Canvas.SetSession(session, tab.Viewport);
        _layersContent.SetSession(session);
        _historyContent.SetSession(session);
        _paletteContent.SetColor(session.Foreground);
        ApplyBrushOptions();
        ApplyShapeOptions();
        ApplyTextOptions();
        ApplyMoveOptions();
        SelectTool(_currentToolKey);
        UpdateTitle();
        UpdateViewportStatus();
        DocSizeLabel.Text = DocSizeText(session.Document);
        RefreshUiState();
        UpdateTabVisuals();
        RefreshTabThumbnail(tab);
        Canvas.Focus();

        // 畫布已經切走，舊分頁的合成快取（整份文件，一格 256 KB）就是純浪費 —— 丟掉。
        // 要在 SetSession 之後才做，退役的影像也走全域佇列延後釋放，
        // 不然這一幀還在畫它的 render thread 會撞上。
        if (previous != null && !ReferenceEquals(previous, tab))
        {
            previous.Document.Session.Compositor.Suspend();
            TilePool.Shared.Trim(64); // 剛還回來一大批，留一點週轉就好
        }
    }

    // ---- 分頁切換動畫（立刻換內容 → Quick 淡入） ----
    // fade 由 CanvasView.ContentFade 在 draw op 裡自己套（外圍底色不動），
    // 不碰 Visual.Opacity —— Opacity=0 時 Avalonia 會剔除子樹，畫面會閃黑。

    /// <summary>
    /// 點分頁的切換：立刻換 session，新內容 Quick 淡入。
    /// 不先淡出舊內容 —— 那 100ms 使用者只是在等，連點分頁還要另外排隊。
    /// </summary>
    private void ActivateTabAnimated(DocumentTabView tab)
    {
        if (ReferenceEquals(tab, _activeTab)) return;
        ActivateTab(tab);
        // ActivateTab 會把 fade snap 回 1；這裡壓回 0 再淡入到 1
        Canvas.SnapContentFade(0);
        Canvas.BeginContentFade(1, (int)Motion.Quick.TotalMilliseconds);
    }

    /// <summary>不經動畫直接把畫布內容透明度復位（同步切換路徑用）。</summary>
    private void SnapCanvasOpacity() => Canvas.SnapContentFade(1);

    /// <summary>關閉分頁（dirty 先問存檔）。回傳 false = 使用者取消。</summary>
    private async Task<bool> CloseTabAsync(DocumentTabView tab)
    {
        if (ProgressDialog.IsRunning) return false; // 背景作業可能正在讀寫這份文件，不能這時候釋放
        // 打到一半的字先落地：不然編輯框會留在下一個分頁的畫布上，字也沒了（中鍵關分頁）
        if (ReferenceEquals(tab, _activeTab)) CommitCanvasTextEdit();
        if (tab.Document.HasUnsavedChanges())
        {
            ActivateTab(tab); // 讓使用者看見要存的是哪一份
            var choice = await ShowUnsavedDialog(tab.Document.Name);
            if (choice == UnsavedChoice.Cancel) return false;
            if (choice == UnsavedChoice.Save && !await SaveAsync(saveAs: false, tab)) return false;
        }

        var index = _tabs.IndexOf(tab);
        if (index < 0) return true; // 已被關掉（連點）
        _tabs.RemoveAt(index);
        await _backupTask; // 備份正在讀這份文件的話等它寫完，下面才釋放
        DropBackup(tab);   // 使用者已經決定存或不存，備份用不到了
        // 與新分頁的淡入對稱：縮小淡出後才從列上拿掉
        Motion.FadeOut(tab.TabItem, () => TabStrip.Children.Remove(tab.TabItem), "scale(1)");

        if (ReferenceEquals(tab, _activeTab))
        {
            _activeTab = null;
            if (_tabs.Count > 0)
            {
                ActivateTab(_tabs[Math.Min(index, _tabs.Count - 1)]);
            }
            else
            {
                // 最後一個分頁關掉：進入零文件狀態（畫布不渲染），直接跳「新增影像」讓使用者接著開新的
                CommitCanvasTextEdit(cancel: true);
                Canvas.ClearSession();
                _layersContent.SetSession(null);
                _historyContent.SetSession(null);
                UpdateTitle();
                DocSizeLabel.Text = "";
                CursorPosLabel.Text = "";
                UpdateTabVisuals();
                OnNewClicked(null, new RoutedEventArgs()); // 取消的話就停在零文件狀態
            }
        }
        else
        {
            UpdateTabVisuals();
        }

        tab.Document.Dispose(); // 畫布已切走，這裡才是唯一的釋放點；訂閱由它自己解
        TilePool.Shared.Trim(64); // 整份文件的 tile 剛還回池子，別讓它留著
        return true;
    }

    /// <summary>
    /// 切到別的程式：閒置的 tile 緩衝還給系統（可達幾百 MB）。點自己的面板、開對話框時主視窗也會失去焦點，
    /// 那不算離開 —— 要等新的視窗啟用完才問得出來，所以排到後面。
    /// </summary>
    private static void TrimWhenLeavingApp() => Dispatcher.UIThread.Post(() =>
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
            !desktop.Windows.Any(w => w.IsActive))
            Task.Run(() => TilePool.Shared.Trim(64));
    }, DispatcherPriority.Background);

    /// <summary>文件尺寸變了（含 undo/redo）：同步狀態列與捲動範圍。可能在非 UI 執行緒發出。</summary>
    private void OnDocumentSizeChanged(DocumentTabView tab) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(tab, _activeTab)) return;
            DocSizeLabel.Text = DocSizeText(tab.Document.Session.Document);
            UpdateViewportStatus();
            RefreshUiState();
        });

    private void UpdateTitle() =>
        Title = _activeTab is { } tab
            ? $"MinePainter — {tab.Document.Name}{(tab.Document.IsDirty ? " *" : "")}"
            : "MinePainter";

    // ---- 分頁條 UI ----

    private Button _newTabButton = null!;

    /// <summary>分頁條末端的「＋」（＝檔案 → 新增）。分頁項插在它前面。</summary>
    private void BuildTabStrip()
    {
        _newTabButton = new Button
        {
            Content = "＋",
            FontSize = 13,
            Width = 26,
            Height = 24,
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
        ToolTip.SetTip(_newTabButton, "新增影像");
        _newTabButton.Click += OnNewClicked;
        TabStrip.Children.Add(_newTabButton);
    }

    private void BuildTabItem(DocumentTabView tab)
    {
        // 縮圖預覽（棋盤感不需要，襯個內凹底色就好）
        tab.Thumb = new Image
        {
            Width = 46,
            Height = 34,
            Stretch = Stretch.Uniform,
        };
        var thumbFrame = new Border
        {
            Background = AppTheme.InnerBrush,
            BorderBrush = AppTheme.SeparatorBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Width = 50,
            Height = 38,
            Child = tab.Thumb,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };

        tab.TabLabel = new TextBlock
        {
            FontSize = 12,
            MaxWidth = 130,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };

        var closeButton = new Button
        {
            Content = "✕",
            FontSize = 9,
            Width = 18,
            Height = 18,
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
        closeButton.Click += async (_, _) => await CloseTabAsync(tab);

        tab.TabItem = new Border
        {
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(6, 4),
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
            Child = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal,
                Spacing = 7,
                Children = { thumbFrame, tab.TabLabel, closeButton },
            },
        };
        tab.TabItem.PointerPressed += (_, e) =>
        {
            // 按在 ✕ 上不要先切過去（不然關背景分頁會先閃一下）
            if ((e.Source as Avalonia.Visual)?.FindAncestorOfType<Button>(true) != null) return;
            if (e.GetCurrentPoint(tab.TabItem).Properties.IsMiddleButtonPressed)
            {
                _ = CloseTabAsync(tab); // 中鍵關閉（瀏覽器慣例）
                return;
            }
            ActivateTabAnimated(tab);
        };

        // 選中／未選中的底色平滑切換；新分頁從下方微微浮上來
        Motion.BrushTransition(tab.TabItem, Border.BackgroundProperty);
        TabStrip.Children.Insert(TabStrip.Children.Count - 1, tab.TabItem); // 「＋」永遠在最後
        Motion.FadeSlideIn(tab.TabItem, "translateY(4px)");
    }

    private void UpdateTabVisuals()
    {
        foreach (var tab in _tabs)
        {
            var doc = tab.Document;
            tab.TabLabel.Text = doc.IsDirty ? $"{doc.Name} •" : doc.Name;
            tab.TabItem.Background = ReferenceEquals(tab, _activeTab) ? AppTheme.HeaderBrush : Brushes.Transparent;
            ToolTip.SetTip(tab.TabItem, doc.FilePath ?? doc.Name);
        }
    }

    /// <summary>重畫分頁縮圖（有變更才畫；ChangeVersion 沒動就直接跳過）。</summary>
    private void RefreshTabThumbnail(DocumentTabView tab, bool settledOnly = false)
    {
        var version = tab.Document.ChangeVersion;
        if (version == tab.ThumbChangeVersion) return;
        // 拖曳／筆劃進行中每半秒重畫一次整份文件的縮圖（50 層的 PSD 要 25ms，在 UI 執行緒上）
        // 只會讓手勢一頓一頓；等變更停下來（連續兩次檢查版本沒動）再畫
        if (settledOnly && version != tab.ThumbSeenVersion)
        {
            tab.ThumbSeenVersion = version;
            return;
        }
        tab.ThumbChangeVersion = version;
        var doc = tab.Document.Session.Document;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        tab.Thumb.Source = Rendering.LayerThumbnail.Render(doc, doc.Root, 46, 34);
        DebugThumbMaxMs = Math.Max(DebugThumbMaxMs, clock.Elapsed.TotalMilliseconds);
    }

    /// <summary>診斷（MINEPAINTER_DEBUG_PERF_FRAMES）：分頁縮圖單次重畫最久的毫秒數。</summary>
    internal double DebugThumbMaxMs;

    private void UpdateViewportStatus()
    {
        _suppressZoomEvents = true;
        ZoomBar.Value = Canvas.ZoomPercent;
        _suppressZoomEvents = false;
    }

    private bool _suppressZoomEvents;

    /// <summary>狀態列的效能指示（取代先前蓋在畫布上的 debug overlay）。</summary>
    private long _perfLastFrame;

    private void StartPerfLabelTimer()
    {
        var timer = new Avalonia.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(500),
        };
        timer.Tick += (_, _) =>
        {
            // 畫布改成有變才重繪：閒置時沒有幀，fps 只在真的連續重繪（合成中／動畫／拖曳）時才有意義
            var stats = Canvas.Stats;
            var frames = stats.FrameIndex - _perfLastFrame;
            _perfLastFrame = stats.FrameIndex;
            PerfLabel.Text = stats.PendingTiles > 0
                ? $"{stats.Fps:F0} fps・合成中 {stats.PendingTiles}"
                : frames >= 10 ? $"{stats.Fps:F0} fps" : "閒置";

            // 順便讓作用中分頁的縮圖跟上編輯（ChangeVersion 沒變就是免費檢查）
            if (_activeTab is { } tab) RefreshTabThumbnail(tab, settledOnly: true);
            EnsurePanelsVisible(); // 開關亮著的面板一定看得到（自我修復）
        };
        timer.Start();
    }
}
