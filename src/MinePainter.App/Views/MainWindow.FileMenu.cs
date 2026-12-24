using Avalonia;
using Avalonia.Controls;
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
    // ---- 檔案 ----

    private async void OnNewClicked(object? sender, RoutedEventArgs e)
    {
        var dialog = new NewDocumentWindow();
        // 剪貼簿有圖就先填它的尺寸（paint.net 的習慣：新增之後直接貼上剛好合身）
        if (Platform.ClipboardImage.TryGetImageSize() is { } clip)
            dialog.SuggestSize(clip.Width, clip.Height, "剪貼簿的影像");
        await dialog.ShowDialog(this);
        if (!dialog.Confirmed) return;

        if (dialog.FastMode)
        {
            // 快速模式：畫布是代理，文件記著真正的輸出解析度（見 Core.Documents.FastMode）
            var proxy = ImageCodec.CreateBlankDocument(dialog.ProxyWidth, dialog.ProxyHeight, dialog.DocBackground, dpi: dialog.Dpi);
            proxy.SetOutputSize(dialog.DocWidth, dialog.DocHeight);
            SetDocument(proxy);
            Toasts.Show($"快速模式：以 {dialog.ProxyWidth} × {dialog.ProxyHeight} 製作，" +
                        $"輸出 {dialog.DocWidth} × {dialog.DocHeight}");
            return;
        }

        var created = ImageCodec.CreateBlankDocument(dialog.DocWidth, dialog.DocHeight, dialog.DocBackground, dpi: dialog.Dpi);
        created.Print = dialog.Print; // 送印預設集：畫布已經是含出血的尺寸，開起來就有裁切線與安全框
        SetDocument(created);
        if (dialog.Print is { } spec)
        {
            var (mmW, mmH) = spec.TrimSizeMm(created);
            Toasts.Show($"送印文件：裁切後 {mmW:0.#} × {mmH:0.#} mm，出血 {spec.BleedMm:0.#} mm。底圖請鋪滿整張畫布。");
        }
    }

    /// <summary>存檔／匯出對話框的預設檔名：沿用目前檔案，或匯入來源（.pdn／影像）的名字。</summary>
    private string SuggestedName(string fallback) =>
        Path.GetFileNameWithoutExtension(_activeTab?.Document.FilePath ?? _activeTab?.Document.ImportedName) is { Length: > 0 } name
            ? name
            : fallback;

    private async void OnSaveClicked(object? sender, RoutedEventArgs e) => await SaveAsync(saveAs: false);

    private async void OnSaveAsClicked(object? sender, RoutedEventArgs e) => await SaveAsync(saveAs: true);

    /// <summary>
    /// 存一個分頁（沒指定＝目前作用中的）。回傳是否真的存了檔（false = 使用者取消或失敗）。
    /// 未存檔提示一定要指定分頁：提示開著時作用中的分頁可能被換掉（從檔案總管開另一個檔），
    /// 存到別份、原本那份沒存就關了。
    /// </summary>
    private async Task<bool> SaveAsync(bool saveAs, DocumentTabView? tab = null)
    {
        if (ProgressDialog.IsRunning) return false; // 上一個存檔／背景作業還沒完
        // 以分頁為單位：背景存檔期間就算切到別的分頁，寫檔與旗標更新仍作用在原本那份
        tab ??= _activeTab;
        if (tab == null) return false;
        var document = tab.Document;
        var session = document.Session;

        CommitCanvasTextEdit();       // 存檔前先把進行中的編輯落地
        session.CommitPendingEdits(); // 含變形框：開著存檔，存進去的是落地後的樣子

        var path = document.FilePath;
        if (saveAs || path == null)
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "儲存專案",
                DefaultExtension = "mpp",
                SuggestedFileName = SuggestedName("未命名"),
                FileTypeChoices = [new FilePickerFileType("MinePainter 專案") { Patterns = ["*.mpp"] }],
            });
            path = file?.TryGetLocalPath();
            if (path == null) return false;
        }

        try
        {
            // 寫檔丟背景執行緒（快照階段在 Save 內部鎖住文件，之後只讀不可變資料）。
            // 存檔期間使用者可能又畫了東西：先拿版本，存完交給 OpenDocument 判斷還 dirty 不 dirty
            //（快照一定在拿版本之後才拍，此判斷偏保守但安全）。
            var doc = session.Document;
            var saveVersion = document.CaptureSaveVersion();
            await ProgressDialog.RunAsync(this, "儲存專案", p => MppFormat.Save(doc, path, p));

            document.CompleteSave(path, saveVersion); // StateChanged 會刷新標題與分頁
            if (!document.IsDirty) DropBackup(tab);   // 檔案已經是最新的
            RememberRecentFile(path);
            return true;
        }
        catch (Exception ex)
        {
            Title = $"MinePainter — 儲存失敗：{ex.Message}";
            Toasts.Show($"儲存失敗：{ex.Message}");
            LogError("儲存", ex);
            return false;
        }
    }

    /// <summary>
    /// 匯出成別的編輯器的專案檔。.psd：圖層、群組、可編輯文字、圖層樣式、調整圖層盡量保留（見 PsdFormat.Save）；
    /// .pdn：合併成單一圖層（paint.net 沒有這些東西，見 PdnFormat.Save）。寫完把有損的地方講出來。
    /// </summary>
    private async void OnExportProjectClicked(object? sender, RoutedEventArgs e)
    {
        var session = Canvas.Session;
        if (session == null) return;

        CommitCanvasTextEdit();
        session.CommitPendingEdits();

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "匯出為 PSD／PDN",
            DefaultExtension = "psd",
            SuggestedFileName = SuggestedName("匯出"),
            FileTypeChoices =
            [
                new FilePickerFileType("Photoshop 文件") { Patterns = ["*.psd"] },
                new FilePickerFileType("paint.net 專案") { Patterns = ["*.pdn"] },
            ],
        });
        var path = file?.TryGetLocalPath();
        if (path == null) return;

        var isPdn = string.Equals(Path.GetExtension(path), ".pdn", StringComparison.OrdinalIgnoreCase);
        var label = isPdn ? "paint.net 專案" : "Photoshop 檔";
        try
        {
            var doc = session.Document;
            IReadOnlyList<string> warnings = [];
            await ProgressDialog.RunAsync(this, $"匯出{label}", p =>
            {
                if (isPdn) PdnFormat.Save(doc, path, p, out warnings);
                else PsdFormat.Save(doc, path, p, out warnings);
            });
            Toasts.Show(warnings.Count == 0 ? $"已匯出{label}" : $"已匯出{label}，部分內容已轉成像素");
            foreach (var warning in warnings.Take(2)) Toasts.Show(warning);
            if (warnings.Count > 2) Toasts.Show($"另有 {warnings.Count - 2} 處匯出時有調整");
        }
        catch (Exception ex)
        {
            Toasts.Show($"匯出失敗：{ex.Message}");
            LogError($"匯出{label}", ex);
        }
    }

    private async void OnExportClicked(object? sender, RoutedEventArgs e)
    {
        var session = Canvas.Session;
        if (session == null) return;

        CommitCanvasTextEdit();       // 匯出的是合成結果，先把進行中的編輯落地
        session.CommitPendingEdits(); // 浮動內容、變形框等所有進行中編輯一次涵蓋

        var dialog = new ExportWindow(session.Document.OutputWidth, session.Document.OutputHeight);
        await dialog.ShowDialog(this);
        if (!dialog.Confirmed) return;

        // 檔案類型跟著對話框選的格式走，避免「選了 JPEG 卻存成 .png」
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "匯出影像",
            DefaultExtension = dialog.IsJpeg ? "jpg" : "png",
            SuggestedFileName = SuggestedName("匯出"),
            FileTypeChoices = dialog.IsJpeg
                ? [new FilePickerFileType("JPEG") { Patterns = ["*.jpg", "*.jpeg"] }]
                : [new FilePickerFileType("PNG") { Patterns = ["*.png"] }],
        });
        if (file == null) return; // 使用者取消
        var path = file.TryGetLocalPath();
        if (path == null)
        {
            Toasts.Show("匯出失敗：無法取得檔案路徑");
            return;
        }

        try
        {
            var doc = session.Document;
            await ProgressDialog.RunAsync(this, "匯出影像",
                p => MppFormat.Export(doc, path, dialog.Quality, dialog.OutWidth, dialog.OutHeight, p));
            Toasts.Show($"已匯出 {Path.GetFileName(path)}（{dialog.OutWidth} × {dialog.OutHeight}）");
        }
        catch (Exception ex)
        {
            Title = $"MinePainter — 匯出失敗：{ex.Message}";
            Toasts.Show($"匯出失敗：{ex.Message}");
            LogError("匯出", ex);
        }
    }

    /// <summary>
    /// 「複製這張圖片」：把整張畫布的合成結果（＝匯出看到的那張）放進剪貼簿。
    /// 與「編輯 → 複製」不同 —— 那個複製的是選取範圍／作用中圖層。
    /// </summary>
    private async void OnCopyFlattenedClicked(object? sender, RoutedEventArgs e)
    {
        var session = CommitPending();
        if (session == null) return;

        var doc = session.Document;
        SKImage? image = null;
        byte[]? dib = null;
        if (!await RunWithProgressAsync("算出整張圖片", p =>
            {
                image = Core.Documents.OutputRender.Render(doc, p);
                if (image != null) dib = Platform.ClipboardImage.BuildDib(image);
            }))
        {
            image?.Dispose();
            return;
        }
        if (image == null)
        {
            Toasts.Show("沒有可複製的內容");
            return;
        }
        var size = $"{image.Width} × {image.Height}";
        Toasts.Show(Platform.ClipboardImage.TrySetImage(image, default, dib) // 接手 image
            ? $"已複製整張圖片 {size}"
            : "複製失敗：無法存取剪貼簿");
    }

    /// <summary>
    /// 小工具「YouTube 縮圖預覽」：把目前文件的合成結果塞進一份本機的假 YouTube 頁面，
    /// 用系統預設瀏覽器開起來看縮圖在真實版面裡的樣子（不連網、不上傳）。
    /// </summary>
    private async void OnYouTubePreviewClicked(object? sender, RoutedEventArgs e)
    {
        var session = Canvas.Session;
        if (session == null)
        {
            Toasts.Show("先開一份文件");
            return;
        }

        CommitCanvasTextEdit();       // 預覽的是合成結果，先把進行中的編輯落地
        session.CommitPendingEdits(); // 浮動內容、變形框等所有進行中編輯一次涵蓋

        var dialog = new YouTubePreviewWindow(SuggestedName("我的縮圖"));
        await dialog.ShowDialog(this);
        if (!dialog.Confirmed) return;

        var doc = session.Document;
        var options = dialog.Options;
        try
        {
            // 合成 + base64 內嵌對大圖不算便宜，丟背景執行緒免得視窗卡住
            var path = await Task.Run(() => Gadgets.YouTubeMockup.Render(doc, options));
            System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
            Toasts.Show("已在瀏覽器開啟 YouTube 縮圖預覽");
        }
        catch (Exception ex)
        {
            Toasts.Show("縮圖預覽失敗：" + ex.Message);
            LogError("YouTube 縮圖預覽", ex);
        }
    }

    /// <summary>
    /// 小工具「玩家頭像」：工具框好一個正方形後問 Minecraft ID，抓到 skin 就把臉填進那個框、
    /// ID 寫在頭上，整個放成一層新圖層（一步復原）。
    /// </summary>
    private async void OnSkinHeadBoxed(EditorSession session, SKRectI box)
    {
        if (Canvas.Session != session) return;
        var dialog = new TextPromptDialog("玩家頭像", "Minecraft ID");
        await dialog.ShowDialog(this);
        if (!dialog.Confirmed) return;

        try
        {
            // 快速模式的畫布是代理：照輸出解析度畫，匯入時會縮回代理並留著原圖（鐵律 5）
            var scale = session.Document.OutputScale;
            using var head = await Gadgets.MinecraftHead.FetchAsync(
                dialog.Text, (int)MathF.Round(box.Width * scale));
            if (Canvas.Session != session) return; // 等網路的時候分頁被關掉／切走了
            session.CommitPendingEdits();
            // 臉貼齊框：圖裡臉在底邊、水平置中，ID 往框的上方長出去
            var offset = new SKPointI(
                (int)MathF.Round(box.MidX - head.Width / scale / 2f),
                (int)MathF.Round(box.Bottom - head.Height / scale));
            ImageCommands.ImportImageLayer(session, head, dialog.Text, offset, "玩家頭像");
        }
        catch (Exception ex)
        {
            Toasts.Show("玩家頭像失敗：" + ex.Message);
            LogError("玩家頭像", ex);
        }
    }

    /// <summary>把例外完整寫進 %APPDATA%\MinePainter\error.log（回報問題用）。</summary>
    private static void LogError(string operation, Exception ex)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MinePainter");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "error.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {operation} 失敗{Environment.NewLine}{ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
        }
    }

    private void OnCloseTabClicked(object? sender, RoutedEventArgs e)
    {
        if (_activeTab is { } tab) _ = CloseTabAsync(tab);
    }

    private void OnExitClicked(object? sender, RoutedEventArgs e) => Close();

    // 未存檔提示
    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_forceClose || _tabs.All(t => !t.Document.HasUnsavedChanges()))
        {
            if (!_backupTask.IsCompleted)
            {
                // 備份寫到一半：等它寫完再關，不然關閉後才落地的備份下次啟動會被當成當機復原
                e.Cancel = true;
                await _backupTask;
                Close();
                return;
            }
            _backupTimer?.Stop();
            foreach (var tab in _tabs) DropBackup(tab); // 正常關閉：存或不存都問過了
            // 先掛上關閉旗標：子視窗的退場動畫會 Cancel 掉一次 Closing，
            // 那會連帶中止整個關閉流程（症狀＝要按兩次才關得掉）。
            Controls.WindowAnimator.IsShuttingDown = true;
            SavePanelLayout(withWindowState: true); // 面板還在才問得到位置
            foreach (var (panel, _) in PanelPairs()) panel.AllowClose();
            foreach (var owned in OwnedWindows.ToList()) owned.Close(); // 圖層屬性等臨時視窗
            if (_pendingUpdaterScript is { } script)
            {
                // 更新：程式結束後由 updater 覆蓋 exe 並重啟
                try { Services.UpdateService.Launch(script); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"updater launch failed: {ex.Message}"); }
                _pendingUpdaterScript = null;
            }
            return;
        }

        // 逐一問每個未儲存的分頁（先切過去讓使用者看見在問哪份）；任何一步取消就中止關閉。
        // 期間框架已經把浮窗真的關掉了 —— 自我修復（EnsurePanelsVisible）要先暫停，
        // 不然它會在對話框還開著時就把面板重建回來、搶走焦點。
        e.Cancel = true;
        _closingPrompt = true;
        try
        {
            foreach (var tab in _tabs.Where(t => t.Document.HasUnsavedChanges()).ToList())
            {
                ActivateTab(tab);
                var choice = await ShowUnsavedDialog(tab.Document.Name);
                if (choice == UnsavedChoice.Cancel ||
                    (choice == UnsavedChoice.Save && !await SaveAsync(saveAs: false, tab)))
                {
                    _closingPrompt = false;
                    RecreateFloatingPanels(); // 取消關閉：把框架已經關掉的浮窗接回來
                    return;
                }
                // Discard：略過這份，繼續問下一份
            }
        }
        finally
        {
            _closingPrompt = false;
        }
        _forceClose = true;
        Close();
    }

    private enum UnsavedChoice
    {
        Save,
        Discard,
        Cancel,
    }

    private async Task<UnsavedChoice> ShowUnsavedDialog(string? docName = null)
    {
        var result = UnsavedChoice.Cancel;
        var dialog = new Window
        {
            Title = "未儲存的變更",
            Width = 380,
            Height = 140,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
        };

        Button Make(string text, UnsavedChoice choice, bool primary = false)
        {
            var b = new Button { Content = text, Padding = new Thickness(14, 6) };
            if (primary) b.Classes.Add("accent");
            b.Click += (_, _) => { result = choice; dialog.Close(); };
            return b;
        }

        dialog.Content = new StackPanel
        {
            Margin = new Thickness(16),
            Spacing = 16,
            Children =
            {
                new TextBlock
                {
                    Text = docName != null ? $"「{docName}」有未儲存的變更，要儲存嗎？" : "文件有未儲存的變更，要儲存嗎？",
                    FontSize = 14,
                    TextWrapping = TextWrapping.Wrap,
                },
                new StackPanel
                {
                    Orientation = Avalonia.Layout.Orientation.Horizontal,
                    Spacing = 8,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                    Children = { Make("儲存", UnsavedChoice.Save, primary: true), Make("不儲存", UnsavedChoice.Discard), Make("取消", UnsavedChoice.Cancel) },
                },
            },
        };

        await dialog.ShowDialog(this);
        return result;
    }
}
