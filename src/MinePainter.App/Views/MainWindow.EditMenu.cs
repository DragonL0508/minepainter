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
    // ---- 編輯 ----

    private void OnUndoClicked(object? sender, RoutedEventArgs e)
    {
        Canvas.Session?.Undo();
        RefreshUiState();
    }

    private void OnRedoClicked(object? sender, RoutedEventArgs e)
    {
        Canvas.Session?.Redo();
        RefreshUiState();
    }

    private void OnDeselectClicked(object? sender, RoutedEventArgs e)
    {
        if (Canvas.Session is { Selection: not null } s)
        {
            s.CommitFloating();
            SelectionCommands.SetSelection(s, null, "取消選取");
        }
        RefreshUiState();
    }

    /// <summary>
    /// 所有選單指令的共同前置：把畫到一半的手勢（按快捷鍵時滑鼠還沒放開）與進行中的編輯落地。
    /// Pinta 每一個 handler 開頭都做這件事，漏掉是這類功能最常見的 bug 來源。
    /// （undo/redo/歷史跳轉走 EditorSession.Undo/Redo/JumpTo，它們內部會做同一件事。）
    /// </summary>
    private EditorSession? CommitPending()
    {
        Canvas.FinishGestures();
        if (ProgressDialog.IsRunning) return null; // 背景作業還在改這份文件
        var session = Canvas.Session;
        if (session == null) return null;
        session.CommitPendingEdits();
        return session;
    }

    /// <summary>
    /// 跑一個背景作業並接住失敗：提示＋error.log。回傳有沒有跑完。
    /// 直接 await ProgressDialog.RunAsync 的 async void 處理函式一丟例外，
    /// 使用者只看到一句「未預期的錯誤」，後面的面板刷新也被跳過。
    /// </summary>
    private async Task<bool> RunWithProgressAsync(string title, Action<IProgress<double>> work)
    {
        try
        {
            await ProgressDialog.RunAsync(this, title, work);
            return true;
        }
        catch (Exception ex)
        {
            Toasts.Show($"{title}失敗：{ex.Message}");
            LogError(title, ex);
            return false;
        }
    }

    private void RunCommand(Action<EditorSession> command)
    {
        var session = CommitPending();
        if (session == null) return;
        command(session);
        _layersContent.Refresh();
        RefreshUiState();
    }

    // ---- 編輯：剪貼簿 ----

    /// <summary>
    /// 按下那一刻的內容已經在快照裡：畫成影像、放上系統剪貼簿都在背景，使用者可以馬上繼續改、馬上貼上，
    /// 所以呼叫端不必等它，直接說「已複製」；真的放不上去才另外講。接手 <paramref name="snapshot"/>。
    /// </summary>
    private async void PutOnClipboard(CopySnapshot snapshot)
    {
        try
        {
            await Platform.ClipboardImage.CopyAsync(snapshot);
        }
        catch (Exception ex)
        {
            Toasts.Show($"複製失敗：{ex.Message}");
            LogError("複製", ex);
        }
    }

    private void OnCopyClicked(object? sender, RoutedEventArgs e)
    {
        var session = CommitPending();
        if (session == null) return;

        if (CopySnapshot.OfActiveLayer(session) is not { } snapshot)
        {
            Toasts.Show("沒有可複製的內容");
            return;
        }
        Toasts.Show($"已複製 {snapshot.Size.Width} × {snapshot.Size.Height}");
        PutOnClipboard(snapshot);
    }

    private void OnCutClicked(object? sender, RoutedEventArgs e)
    {
        var session = CommitPending();
        if (session == null) return;

        if (CopySnapshot.OfActiveLayer(session) is not { } snapshot)
        {
            Toasts.Show("沒有可剪下的內容");
            return;
        }
        PutOnClipboard(snapshot);

        // 剪下 = 複製 + 挖掉。挖不掉的（文字圖層沒有像素、群組不是繪製對象）就只是複製，
        // 不能報「已剪下」—— 內容其實還在。
        if (session.Document.ActiveLayer is not RasterLayer { IsTextLayer: false })
        {
            Toasts.Show("已複製；這個圖層的內容不能剪下（文字要先平面化、群組要選裡面的圖層）");
            return;
        }
        var hadSelection = session.Selection is { IsEmpty: false };
        RunCommand(EditCommands.EraseSelection);
        Toasts.Show(hadSelection ? "已剪下選取範圍" : "已剪下整個圖層");
    }

    private async void OnPasteClicked(object? sender, RoutedEventArgs e)
    {
        var session = CommitPending();
        if (session == null) return;

        // 自己複製的直接拿留著的那份，不繞系統剪貼簿；別的程式放的先只看檔頭知道尺寸，解碼丟背景
        Platform.ClipboardImage.OwnCopy? own = null;
        (SKSizeI Size, SKPointI? Origin)? clip = null;
        if (!await RunWithProgressAsync("讀取剪貼簿", _ =>
            {
                own = Platform.ClipboardImage.Own();
                clip = own != null ? (own.Size, own.Origin) : Platform.ClipboardImage.Peek();
            })) return;
        SKImage? image = null;
        if (clip == null)
        {
            // 剪貼簿裡是檔案（檔案總管 Ctrl+C）：一個影像檔＝貼成浮動內容；多個＝各自成一層
            var files = Platform.ClipboardImage.TryGetFilePaths()
                .Where(p => File.Exists(p) && HasExtension(p, ImageExtensions)).ToList();
            if (files.Count == 0)
            {
                Toasts.Show("剪貼簿裡沒有影像或影像檔");
                return;
            }
            if (files.Count > 1)
            {
                var imported = 0;
                foreach (var file in files)
                {
                    if (await ImportLayerFromFileAsync(session, file) != null) imported++;
                }
                if (imported > 0) Toasts.Show($"已把 {imported} 個影像檔各自貼成一層");
                _layersContent.Refresh();
                RefreshUiState();
                return;
            }
            try
            {
                image = await InBackgroundAsync("貼上影像", () =>
                {
                    using var bitmap = ImageCodec.LoadBitmap(files[0]);
                    return SKImage.FromBitmap(bitmap);
                });
            }
            catch (Exception ex)
            {
                Toasts.Show($"無法讀取 {Path.GetFileName(files[0])}（{ex.Message}）");
                return;
            }
            if (image == null) return;
            if (Canvas.Session != session) // 讀檔的時候切到別的分頁了：位置、尺寸都對不上
            {
                image.Dispose();
                return;
            }
        }

        // 超出畫布：問要延展還是維持（paint.net 的行為）。快速模式下比的是縮到代理之後的尺寸。
        // 問的時候背景已經在解碼了
        var loading = image != null ? Task.FromResult<SKImage?>(image)
            : Task.Run(() => own != null ? own.Share() : Platform.ClipboardImage.TryGetImage());
        var doc = session.Document;
        var size = clip?.Size ?? new SKSizeI(image!.Width, image.Height);
        var (pastedW, pastedH) = session.PastedSize(size.Width, size.Height);
        var expand = false;
        if (pastedW > doc.Width || pastedH > doc.Height)
        {
            var dialog = new PasteSizeDialog(
                new SKSizeI(pastedW, pastedH), new SKSizeI(doc.Width, doc.Height));
            await dialog.ShowDialog(this);

            if (dialog.Result == PasteSizeDialog.Choice.Cancel)
            {
                _ = loading.ContinueWith(done =>
                {
                    if (done.Exception == null) done.Result?.Dispose();
                });
                return;
            }
            expand = dialog.Result == PasteSizeDialog.Choice.ExpandCanvas;
        }

        SKImage? shrunk = null;
        if (!await RunWithProgressAsync("貼上影像", _ =>
            {
                image = loading.GetAwaiter().GetResult();
                if (image != null) shrunk = session.ShrinkForPaste(image);
            })) return;
        if (image == null)
        {
            Toasts.Show("剪貼簿裡的影像讀不出來");
            return;
        }
        if (Canvas.Session != session) // 等的時候切到別的分頁了：位置、尺寸都對不上
        {
            image.Dispose();
            shrunk?.Dispose();
            return;
        }

        // 影像真的到手才動畫布：解不開的時候不會留下一步白白延展的歷史
        (pastedW, pastedH) = session.PastedSize(image.Width, image.Height);
        if (expand)
        {
            DocumentCommands.ResizeCanvas(session,
                Math.Max(doc.Width, pastedW), Math.Max(doc.Height, pastedH), "延展畫布（貼上）");
            Canvas.ZoomToFit();
        }

        var origin = clip is { } known && known.Size == new SKSizeI(pastedW, pastedH) ? known.Origin : null;
        if (session.PasteImage(image, PastePosition(session, origin, pastedW, pastedH), shrunk))
        {
            SelectTool("move"); // 貼上後直接可拖曳（paint.net 行為）
            Toasts.Show("已貼上（可拖曳移動，Enter 套用、Esc 取消）");
        }
        _layersContent.Refresh();
        RefreshUiState();
    }

    /// <summary>
    /// 貼上位置：本程式複製的內容貼回原座標（換圖層、換文件都一樣，位置不會被重置），
    /// 外來影像則放在目前可視範圍的左上角。兩者都夾到「整張影像盡量放得進畫布」的範圍。
    /// </summary>
    private SKPointI PastePosition(EditorSession session, SKPointI? origin, int width, int height)
    {
        var doc = session.Document;
        var topLeft = origin is { } copyOrigin
            ? new SKPoint(copyOrigin.X, copyOrigin.Y)
            : Canvas.ViewToDoc(new Point(0, 0));
        var x = Math.Clamp((int)Math.Round(topLeft.X), 0, Math.Max(0, doc.Width - width));
        var y = Math.Clamp((int)Math.Round(topLeft.Y), 0, Math.Max(0, doc.Height - height));
        return new SKPointI(x, y);
    }

    // ---- 編輯：選取 ----

    private void OnSelectAllClicked(object? sender, RoutedEventArgs e) =>
        RunCommand(EditCommands.SelectAll);

    private void OnInvertSelectionClicked(object? sender, RoutedEventArgs e) =>
        RunCommand(EditCommands.InvertSelection);

    private void OnEraseSelectionClicked(object? sender, RoutedEventArgs e) =>
        RunCommand(EditCommands.EraseSelection);

    private void OnFillSelectionClicked(object? sender, RoutedEventArgs e) =>
        RunCommand(EditCommands.FillSelection);
}
