using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MinePainter.Core.History;
using MinePainter.Core.IO;
using MinePainter.Core.Tools;
using SkiaSharp;

namespace MinePainter.App.Views;

/// <summary>開檔與匯入：讀檔、解碼都在背景（超過 150 ms 顯示進度），介面執行緒只把做好的結果掛上去。</summary>
public partial class MainWindow
{
    private enum FileKind
    {
        Project,
        PaintDotNet,
        Photoshop,
        Image,
    }

    /// <summary>
    /// 一次開一個：一口氣拖進來好幾個、另一個程序又送檔案過來、啟動時還在復原備份，都照順序排隊 ——
    /// 同時開的話，進度視窗與「要不要用快速模式」的詢問會疊在一起。
    /// </summary>
    private readonly SemaphoreSlim _openGate = new(1, 1);

    /// <summary>在背景做出一個結果；失敗照樣丟出來給呼叫端。</summary>
    private async Task<T> InBackgroundAsync<T>(string title, Func<T> work)
    {
        T result = default!;
        await ProgressDialog.RunAsync(this, title, _ => result = work());
        return result;
    }

    private async void OnOpenClicked(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "開啟",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("支援的檔案") { Patterns = ["*.mpp", "*.pdn", "*.psd", "*.psb", .. ImageCodec.Patterns] },
                new FilePickerFileType("MinePainter 專案") { Patterns = ["*.mpp"] },
                new FilePickerFileType("paint.net 專案") { Patterns = ["*.pdn"] },
                new FilePickerFileType("Photoshop 文件") { Patterns = ["*.psd", "*.psb"] },
                new FilePickerFileType("影像檔") { Patterns = ImageCodec.Patterns },
                new FilePickerFileType("所有檔案") { Patterns = ["*"] }, // 副檔名不在清單上的也能試，認格式看內容
            ],
        });

        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (path != null) await OpenFileAsync(path);
    }

    /// <summary>
    /// 把影像檔匯入成一層（插在作用中圖層上方）：解碼、做成圖層都在背景，這裡只掛上去。
    /// 失敗以 toast 回報並回 null，成功回影像的尺寸。
    /// </summary>
    private async Task<SKSizeI?> ImportLayerFromFileAsync(EditorSession session, string path)
    {
        try
        {
            var (layer, size) = await InBackgroundAsync("匯入圖層", () =>
            {
                using var bitmap = ImageCodec.LoadBitmap(path);
                var name = Path.GetFileNameWithoutExtension(path);
                return (ImageCommands.BuildImageLayer(session.Document, bitmap, name), new SKSizeI(bitmap.Width, bitmap.Height));
            });
            session.CommitPendingEdits(); // 一次匯入好幾個時，兩個檔之間的空檔可能又動了什麼
            ImageCommands.AttachImageLayer(session, layer);
            return size;
        }
        catch (Exception ex)
        {
            Toasts.Show($"匯入失敗：{Path.GetFileName(path)}（{ex.Message}）");
            return null;
        }
    }

    /// <summary>開一個檔成為新分頁。失敗以 toast 回報、不丟例外，呼叫端可以不等它。</summary>
    /// <param name="loading">已經先開始讀了的話，等它就好。</param>
    private async Task OpenFileAsync(string path, Task<LoadedFile>? loading = null)
    {
        await _openGate.WaitAsync();
        try
        {
            var name = Path.GetFileName(path);
            var (loaded, kind, warnings) = await InBackgroundAsync("開啟檔案",
                () => loading != null ? loading.GetAwaiter().GetResult() : LoadDocument(path));
            var doc = kind switch
            {
                FileKind.Project => await AskFastModeOnOpen(loaded, "這份專案"),
                // Photoshop 檔常常很大，和開影像一樣先問要不要走快速模式
                FileKind.Photoshop => await AskFastModeOnOpen(loaded, "這份 Photoshop 文件"),
                FileKind.Image => await AskFastModeOnOpen(loaded, "這張圖"),
                _ => loaded,
            };

            // 只有自己的專案檔能直接存回去，其餘當成匯入，第一次存檔走另存新檔。開檔時才轉成快速模式的專案也是：
            // 太大的圖層不留原圖（ScaleRules 的上限），Ctrl+S 會把原檔裡那些圖層永久換成代理解析度。
            if (kind == FileKind.Project && (ReferenceEquals(doc, loaded) || !doc.IsFastMode)) SetDocument(doc, path);
            else SetDocument(doc, importedName: name);

            if (kind is FileKind.PaintDotNet or FileKind.Photoshop)
            {
                Toasts.Show($"已匯入 {(kind == FileKind.Photoshop ? "Photoshop 文件" : "paint.net 專案")}（儲存時會存成 .mpp）");
                foreach (var warning in warnings.Take(2)) Toasts.Show(warning); // 匯入時有損的地方最多講兩則
                if (kind == FileKind.Photoshop && warnings.Count > 2) Toasts.Show($"另有 {warnings.Count - 2} 處匯入時有調整");
            }
            if (kind != FileKind.Image) WarnAboutMissingFonts(doc, name);
            RememberRecentFile(path); // 開成功才記：壞檔不該排到最近開啟的第一個
        }
        catch (Exception ex)
        {
            Toasts.Show($"開啟失敗：{Path.GetFileName(path)}（{ex.Message}）");
            LogError("開啟", ex);
        }
        finally
        {
            _openGate.Release();
        }
    }

    private sealed record LoadedFile(Core.Documents.Document Doc, FileKind Kind, IReadOnlyList<string> Warnings);

    /// <summary>認格式也在背景做：雲端資料夾裡還沒下載的檔案，光是打開就要等它下載完。</summary>
    private static LoadedFile LoadDocument(string path)
    {
        if (HasExtension(path, [".mpp"])) return new(MppFormat.Load(path), FileKind.Project, []);
        if (PdnFormat.IsPdnFile(path)) return new(PdnFormat.Load(path, out var fromPdn), FileKind.PaintDotNet, fromPdn);
        if (PsdFormat.IsPsdFile(path)) return new(PsdFormat.Load(path, out var fromPsd), FileKind.Photoshop, fromPsd);
        return new(ImageCodec.LoadAsDocument(path), FileKind.Image, []);
    }

    /// <summary>
    /// 開檔時問一次要用哪種解析度模式（兩個方向都問）：
    /// 　• 已經是快速模式的專案 → 繼續用代理畫布，或這次以完整解析度開啟
    /// 　• 一般的大專案／大圖 → 照常開，或改用快速模式（畫布縮到代理級別、輸出仍是原尺寸）
    /// 回傳實際要用的文件（換掉的話舊的會被釋放）。
    /// </summary>
    private async Task<Core.Documents.Document> AskFastModeOnOpen(Core.Documents.Document doc, string what)
    {
        // MINEPAINTER_DEBUG_OPEN_MODE=full／fast：離螢幕驗證時沒有人能按對話框，直接替使用者選
        var debugMode = Environment.GetEnvironmentVariable("MINEPAINTER_DEBUG_OPEN_MODE");
        if (doc.IsFastMode)
        {
            var dialog = FastModeOpenDialog.ForFastProject(doc.Width, doc.Height, doc.OutputWidth, doc.OutputHeight);
            if (debugMode is not ("full" or "fast")) await dialog.ShowDialog(this);
            if (dialog.Result == FastModeOpenDialog.Choice.Fast || debugMode == "fast") return doc;

            var width = doc.OutputWidth;
            var height = doc.OutputHeight;
            var full = await ScaleDocumentAsync(doc, width, height, 0, 0, "轉成完整解析度");
            Toasts.Show($"已以完整解析度開啟（{width} × {height}）");
            return full;
        }

        if (!Core.Documents.FastMode.ShouldOffer(doc.Width, doc.Height)) return doc;

        var (proxyW, proxyH) = Core.Documents.FastMode.ProxySize(doc.Width, doc.Height);
        var ask = FastModeOpenDialog.ForLargeDocument(what, doc.Width, doc.Height, proxyW, proxyH);
        if (debugMode == "full") return doc;
        if (debugMode != "fast") await ask.ShowDialog(this);
        if (ask.Result != FastModeOpenDialog.Choice.Fast && debugMode != "fast") return doc;

        var outW = doc.Width;
        var outH = doc.Height;
        var proxy = await ScaleDocumentAsync(doc, proxyW, proxyH, outW, outH, "轉成快速模式");
        Toasts.Show($"快速模式：畫布 {proxyW} × {proxyH}，輸出 {outW} × {outH}（存檔會另存新檔，不動原檔）");
        return proxy;
    }

    /// <summary>把整份文件縮放成另一個尺寸（新文件；舊的釋放）。開檔時的模式切換用。</summary>
    private async Task<Core.Documents.Document> ScaleDocumentAsync(Core.Documents.Document doc,
        int width, int height, int outputWidth, int outputHeight, string title)
    {
        Core.Documents.Document? result = null;
        await ProgressDialog.RunAsync(this, title,
            p => result = Core.Documents.OutputRender.CloneScaled(doc, width, height, progress: p));
        result!.SetOutputSize(outputWidth, outputHeight);
        doc.Dispose();
        return result;
    }

    // ---- 最近使用的檔案 ----

    /// <summary>清單長度上限（paint.net 也是 10 個左右）。</summary>
    private const int MaxRecentFiles = 10;

    /// <summary>
    /// 把一個檔案記進「最近使用」（最新在最前面、去重、去掉不存在的）。
    /// 開啟與儲存都會走到這裡 —— 另存新檔之後那個新路徑才是使用者下次要找的。
    /// </summary>
    private void RememberRecentFile(string path)
    {
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch
        {
            return; // 路徑怪到 GetFullPath 都不行：不值得為了這個擋住開檔
        }

        var settings = Services.AppSettings.Instance;
        settings.RecentFiles.RemoveAll(p => string.Equals(p, full, StringComparison.OrdinalIgnoreCase));
        settings.RecentFiles.Insert(0, full);
        if (settings.RecentFiles.Count > MaxRecentFiles)
            settings.RecentFiles.RemoveRange(MaxRecentFiles, settings.RecentFiles.Count - MaxRecentFiles);
        settings.Save();
        RefreshRecentFilesMenu();
    }

    /// <summary>
    /// 重建「最近使用的檔案」子選單。檔案被搬走／刪掉就從清單移除 ——
    /// 點下去才發現開不了是最沒用的回饋。
    /// </summary>
    private void RefreshRecentFilesMenu()
    {
        var settings = Services.AppSettings.Instance;
        var alive = settings.RecentFiles.Where(File.Exists).ToList();
        if (alive.Count != settings.RecentFiles.Count)
        {
            settings.RecentFiles = alive;
            settings.Save();
        }

        RecentFilesMenu.Items.Clear();
        RecentFilesMenu.IsEnabled = alive.Count > 0;
        if (alive.Count == 0)
        {
            RecentFilesMenu.Items.Add(new MenuItem { Header = "（沒有記錄）", IsEnabled = false });
            return;
        }

        for (var i = 0; i < alive.Count; i++)
        {
            var path = alive[i];
            // 前 9 個給數字快捷鍵（_1…_9），跟 Windows 的檔案選單一樣好按
            var prefix = i < 9 ? $"_{i + 1}  " : "     ";
            var item = new MenuItem { Header = prefix + Path.GetFileName(path) };
            ToolTip.SetTip(item, path);
            item.Click += (_, _) =>
            {
                if (!File.Exists(path))
                {
                    Toasts.Show($"找不到 {Path.GetFileName(path)}（已從清單移除）");
                    RefreshRecentFilesMenu();
                    return;
                }
                _ = OpenFileAsync(path);
            };
            RecentFilesMenu.Items.Add(item);
        }

        RecentFilesMenu.Items.Add(new Separator());
        var clear = new MenuItem { Header = "清除清單(_C)" };
        clear.Click += (_, _) =>
        {
            settings.RecentFiles.Clear();
            settings.Save();
            RefreshRecentFilesMenu();
        };
        RecentFilesMenu.Items.Add(clear);
    }

    /// <summary>
    /// 專案檔用到的字型這台機器沒裝就跳視窗說明。檔案只記家族名，換一台機器沒裝那支，
    /// Skia 會安靜地換一支畫出來 —— 排版跑掉卻沒有任何提示，所以要主動講。
    /// 對話框在文件已經開好、畫面看得到之後才彈（使用者可以一邊看著那份文件一邊讀）。
    /// </summary>
    private void WarnAboutMissingFonts(MinePainter.Core.Documents.Document doc, string fileName)
    {
        IReadOnlyList<MinePainter.Core.Vectors.MissingFont> missing;
        lock (doc.SyncRoot) missing = MinePainter.Core.Vectors.FontAvailability.MissingIn(doc);
        if (missing.Count == 0) return;

        var projectName = Path.GetFileNameWithoutExtension(fileName);
        Dispatcher.UIThread.Post(async () =>
        {
            if (!IsVisible) return;
            var dialog = new MissingFontsDialog(projectName, missing);
            await dialog.ShowDialog(this);
            if (!dialog.Confirmed || dialog.Replacements.Count == 0) return;

            // 找回那份文件所屬的分頁：對話框開著的時候使用者可能已經切走了
            var tab = _tabs.FirstOrDefault(t => ReferenceEquals(t.Document.Session.Document, doc));
            if (tab == null) return;
            var replaced = VectorCommands.ReplaceFontFamilies(
                doc, tab.Document.Session.History, dialog.Replacements, "替換缺少的字型");
            if (replaced == 0) return;

            doc.NotifyChanged(doc.Bounds);
            _layersContent.Refresh();
            RefreshUiState();
            Toasts.Show($"已替換 {dialog.Replacements.Count} 種字型（{replaced} 段文字）");
        }, DispatcherPriority.Background);
    }
}
