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
    // ---- 影像 ----

    private async void OnCropToSelectionClicked(object? sender, RoutedEventArgs e) =>
        await ReshapeDocumentAsync("裁切至選取範圍", DocumentCommands.CropToSelection, keepPastedSelection: true);

    private void OnFlipHorizontalClicked(object? sender, RoutedEventArgs e) =>
        RunGeometry(GeometryOp.FlipHorizontal, "水平翻轉");

    private void OnFlipVerticalClicked(object? sender, RoutedEventArgs e) =>
        RunGeometry(GeometryOp.FlipVertical, "垂直翻轉");

    private void OnRotateCwClicked(object? sender, RoutedEventArgs e) =>
        RunGeometry(GeometryOp.Rotate90CW, "順時針旋轉 90°");

    private void OnRotateCcwClicked(object? sender, RoutedEventArgs e) =>
        RunGeometry(GeometryOp.Rotate90CCW, "逆時針旋轉 90°");

    private void OnRotate180Clicked(object? sender, RoutedEventArgs e) =>
        RunGeometry(GeometryOp.Rotate180, "旋轉 180°");

    private async void RunGeometry(GeometryOp op, string label)
    {
        if (await ReshapeDocumentAsync(label, s => DocumentCommands.ApplyGeometry(s, op, label))) Toasts.Show(label);
    }

    /// <summary>每一層都要動到的影像指令：圖層一多就不止一眨眼，放背景跑（介面不等、久了有進度），跑完重新置中。</summary>
    private async Task<bool> ReshapeDocumentAsync(string title, Action<EditorSession> change, bool keepPastedSelection = false)
    {
        var session = CommitPending(keepPastedSelection);
        if (session == null || !await RunWithProgressAsync(title, _ => change(session))) return false;
        AfterDocumentResized(session);
        _layersContent.Refresh();
        RefreshUiState();
        return true;
    }

    private async void OnFlattenClicked(object? sender, RoutedEventArgs e)
    {
        var session = CommitPending();
        if (session == null) return;

        // 平面化把合成結果寫進像素，效果一律重算全解析度 —— 大文件要跑一陣子
        var flattened = false;
        await RunWithProgressAsync("平面化影像",
            _ => flattened = LayerCommands.Flatten(session.Document, session.History));
        _layersContent.Refresh();
        RefreshUiState();
        if (flattened) Toasts.Show("已平面化");
    }

    /// <summary>
    /// 快速模式 →一般模式：把整份放大成專案的輸出解析度。
    /// 文字、形狀、效果以新尺寸重畫，筆刷畫上去的像素重新取樣（與輸出時同一套規則）。
    /// </summary>
    private async void OnToFullResolutionClicked(object? sender, RoutedEventArgs e)
    {
        var session = CommitPending();
        if (session == null) return;
        var doc = session.Document;
        if (!doc.IsFastMode)
        {
            Toasts.Show("這份專案已經是完整解析度");
            return;
        }

        var w = doc.OutputWidth;
        var h = doc.OutputHeight;
        try
        {
            await ProgressDialog.RunAsync(this, "轉成完整解析度",
                _ => ImageCommands.ResizeImage(session, w, h, "轉成完整解析度"));
            _layersContent.Refresh();
            RefreshUiState();
            DocSizeLabel.Text = DocSizeText(doc);
            Toasts.Show($"已轉成完整解析度（{w} × {h}）");
        }
        catch (Exception ex)
        {
            Toasts.Show($"轉換失敗：{ex.Message}");
            LogError("轉成完整解析度", ex);
        }
    }

    /// <summary>
    /// 一般模式 → 快速模式：畫布縮到代理級別（預設 1080p，可在設定改），輸出解析度記成現在的尺寸。
    /// 畫過的像素會變成代理解析度（可復原；存檔前建議另存新檔）。
    /// </summary>
    private async void OnToFastModeClicked(object? sender, RoutedEventArgs e)
    {
        var session = CommitPending();
        if (session == null) return;
        var doc = session.Document;
        if (doc.IsFastMode)
        {
            Toasts.Show("這份專案已經是快速模式");
            return;
        }
        if (!Core.Documents.FastMode.ShouldOffer(doc.Width, doc.Height))
        {
            Toasts.Show($"這份專案沒有比 {Core.Documents.FastMode.ProxyWidth} × "
                      + $"{Core.Documents.FastMode.ProxyHeight} 大，不需要快速模式");
            return;
        }

        var outW = doc.Width;
        var outH = doc.Height;
        var (proxyW, proxyH) = Core.Documents.FastMode.ProxySize(outW, outH);
        try
        {
            await ProgressDialog.RunAsync(this, "轉成快速模式",
                _ => ImageCommands.ResizeImage(session, proxyW, proxyH, "轉成快速模式",
                    outputWidth: outW, outputHeight: outH));
            _layersContent.Refresh();
            RefreshUiState();
            DocSizeLabel.Text = DocSizeText(doc);
            Toasts.Show($"快速模式：畫布 {proxyW} × {proxyH}，輸出 {outW} × {outH}（存檔前記得另存新檔）");
        }
        catch (Exception ex)
        {
            Toasts.Show($"轉換失敗：{ex.Message}");
            LogError("轉成快速模式", ex);
        }
    }

    // ---- 影像大小／畫布大小／圖層幾何（paint.net 的 Image / Layers 選單補齊） ----

    private async void OnResizeImageClicked(object? sender, RoutedEventArgs e)
    {
        var session = CommitPending();
        if (session == null) return;
        var doc = session.Document;
        var dialog = new ResizeImageDialog(doc.Width, doc.Height);
        await dialog.ShowDialog(this);
        if (!dialog.Confirmed) return;
        var w = dialog.NewWidth;
        var h = dialog.NewHeight;
        var resample = dialog.Resample; // 交給背景執行緒前先在 UI 執行緒讀完（不得懶讀控制項）
        try
        {
            await ProgressDialog.RunAsync(this, "調整影像大小", _ => ImageCommands.ResizeImage(session, w, h, resample: resample));
        }
        catch (Exception ex)
        {
            Toasts.Show($"調整影像大小失敗：{ex.Message}");
            return;
        }
        AfterDocumentResized(session);
        _layersContent.Refresh();
        RefreshUiState();
        Toasts.Show($"影像大小：{w} × {h}");
    }

    private async void OnCanvasSizeClicked(object? sender, RoutedEventArgs e)
    {
        var session = CommitPending();
        if (session == null) return;
        var doc = session.Document;
        var dialog = new CanvasSizeDialog(doc.Width, doc.Height);
        await dialog.ShowDialog(this);
        if (!dialog.Confirmed) return;
        ImageCommands.ResizeCanvas(session, dialog.NewWidth, dialog.NewHeight, dialog.AnchorX, dialog.AnchorY);
        AfterDocumentResized(session);
        _layersContent.Refresh();
        RefreshUiState();
        Toasts.Show($"畫布大小：{dialog.NewWidth} × {dialog.NewHeight}");
    }

    /// <summary>出血與安全框：設定送印規格，需要時把畫布改成含出血的尺寸（併成一步 undo）。</summary>
    private async void OnPrintSpecClicked(object? sender, RoutedEventArgs e)
    {
        var session = CommitPending();
        if (session == null) return;
        var doc = session.Document;
        var dialog = new PrintSpecDialog(doc);
        await dialog.ShowDialog(this);
        if (!dialog.Confirmed) return;

        var resized = dialog.CanvasWidth != doc.Width || dialog.CanvasHeight != doc.Height;
        DocumentCommands.ApplyPrintSpec(session, dialog.Spec, dialog.CanvasWidth, dialog.CanvasHeight, dialog.Dpi);
        if (resized) AfterDocumentResized(session);
        _layersContent.Refresh();
        RefreshUiState();

        if (dialog.Spec is { } spec)
        {
            var (mmW, mmH) = spec.TrimSizeMm(doc);
            Toasts.Show($"裁切後 {mmW:0.#} × {mmH:0.#} mm，出血 {spec.BleedMm:0.#} mm、安全距離 {spec.SafeMm:0.#} mm" +
                        (resized ? "（畫布已改成含出血的尺寸，內容置中）" : ""));
        }
        else
        {
            Toasts.Show("已移除出血與安全框");
        }
    }

    /// <summary>送印檢查：底圖有沒有鋪滿出血、圖文有沒有超出安全框（見 Core.Documents.PrintCheck）。</summary>
    private async void OnPrintCheckClicked(object? sender, RoutedEventArgs e)
    {
        var session = CommitPending();
        if (session == null) return;
        var doc = session.Document;
        if (doc.Print is not { } spec)
        {
            Toasts.Show("這份文件還沒有出血設定：影像 → 出血與安全框…");
            return;
        }

        Core.Documents.PrintCheckResult? result = null;
        // 要合成整張圖來看出血環，丟背景執行緒（PrintCheck 內部自己取 SyncRoot）
        await RunWithProgressAsync("送印檢查", _ => result = Core.Documents.PrintCheck.Run(doc));
        if (result == null) return;
        await new PrintCheckDialog(result, spec).ShowDialog(this);
    }

    private void OnFlipLayerHorizontalClicked(object? sender, RoutedEventArgs e) =>
        FlipActiveLayer(GeometryOp.FlipHorizontal, "水平翻轉圖層");

    private void OnFlipLayerVerticalClicked(object? sender, RoutedEventArgs e) =>
        FlipActiveLayer(GeometryOp.FlipVertical, "垂直翻轉圖層");

    private void FlipActiveLayer(GeometryOp op, string label) =>
        RunCommand(s =>
        {
            if (s.Document.ActiveLayer is not RasterLayer layer)
            {
                Toasts.Show("請先選擇一個點陣圖層");
                return;
            }
            ImageCommands.FlipLayer(s, layer, op, label);
            Toasts.Show(label);
        });

    private async void OnImportLayerClicked(object? sender, RoutedEventArgs e)
    {
        var session = CommitPending();
        if (session == null) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "從檔案匯入圖層",
            AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType("影像檔") { Patterns = ImageCodec.Patterns }],
        });
        var imported = 0;
        var oversized = false;
        foreach (var file in files)
        {
            if (file.TryGetLocalPath() is not { } path) continue;
            if (await ImportLayerFromFileAsync(session, path) is not { } size) continue;
            oversized |= size.Width > session.Document.Width || size.Height > session.Document.Height;
            imported++;
        }
        if (imported == 0) return;
        _layersContent.Refresh();
        RefreshUiState();
        Toasts.Show(oversized
            ? $"已匯入 {imported} 個圖層（影像比畫布大，超出部分看不到，可用「調整畫布大小」展開）"
            : $"已匯入 {imported} 個圖層");
    }

    /// <summary>圖層 → AI 去背（先平面化；一步 undo）。有選取範圍就只處理範圍內、範圍外清掉。</summary>
    private void OnRemoveBackgroundClicked(object? sender, RoutedEventArgs e) =>
        RunAi("AI 去背", SubjectModel.Local, "去背完成。少了哪裡，用橡皮擦按住 Alt 刷回來", (session, layer, _, ct) =>
            BackgroundRemovalCommand.Run(session, layer, SubjectModel.Segment, session.Selection, ct));

    /// <summary>圖層 → AI 修復畫質（一步 undo）。有選取範圍就只修範圍內、範圍外不動。</summary>
    private void OnRestoreQualityClicked(object? sender, RoutedEventArgs e) =>
        RunAi("AI 修復畫質", RestoreModel.Local, "畫質修復完成", (session, layer, progress, ct) =>
            ImageRestoreCommand.Run(session, layer, RestoreModel.Upscale, session.Selection, progress, ct));

    /// <summary>沒裝模型先跳安裝畫面，裝完直接開始。</summary>
    private async void RunAi(string title, LocalModel model, string done,
        Func<EditorSession, RasterLayer, IProgress<double>, CancellationToken, bool> work)
    {
        var session = CommitPending();
        if (session == null) return;
        if (session.Document.ActiveLayer is not RasterLayer layer)
        {
            Toasts.Show("請先選擇一個點陣圖層");
            return;
        }
        if (!model.IsInstalled)
        {
            var install = new ModelInstallWindow(title, model);
            await install.ShowDialog(this);
            if (!install.Confirmed) return;
        }
        session.SelectedElement = null; // 去背平面化後物件不存在，把手框不能還指著它
        var dialog = new AiProgressWindow(title, (progress, ct) => work(session, layer, progress, ct));
        await dialog.ShowDialog(this);
        if (dialog.Error != null) Toasts.Show($"{title}失敗：{dialog.Error}");
        else if (dialog.Applied) Toasts.Show(done);
        _layersContent.Refresh();
        RefreshUiState();
    }

    private void OnLayerPropertiesClicked(object? sender, RoutedEventArgs e)
    {
        var session = Canvas.Session;
        if (session?.Document.ActiveLayer is { } layer) _layersContent.OpenProperties(layer);
    }
}
