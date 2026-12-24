using MinePainter.App.Workspace;
using MinePainter.Core.Compositing;
using MinePainter.Core.History;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using SkiaSharp;
using Xunit;

namespace MinePainter.App.Tests;

/// <summary>
/// OpenDocument 的不變式：dirty 是「變更版本 ≠ 已存版本」的衍生狀態，
/// 存檔期間的編輯不能被存檔完成蓋掉；Dispose 之後不再對外發事件。
/// 這些以前散在 MainWindow 的旗標與 Volatile 讀寫裡，沒有守門。
/// </summary>
public class OpenDocumentTests
{
    private static OpenDocument NewDocument() =>
        new(ImageCodec.CreateBlankDocument(64, 64, SKColors.White));

    /// <summary>推一步什麼都不做的 undo 步驟，只為了讓 History.Changed 發出來。</summary>
    private static void Edit(OpenDocument doc) =>
        doc.Session.History.Push(new ActionHistoryEntry("測試", SKRectI.Empty, _ => { }, _ => { }));

    [Fact]
    public void 剛開啟不dirty_History一變就dirty()
    {
        using var doc = NewDocument();
        Assert.False(doc.IsDirty, "剛開啟的文件不該顯示未儲存");

        var notified = 0;
        doc.StateChanged += () => notified++;
        Edit(doc);
        Assert.True(doc.IsDirty, "History 變了卻沒有變成 dirty");
        Assert.Equal(1, notified);

        Edit(doc);
        Assert.Equal(1, notified); // 已經 dirty 就不用再吵 UI：每一筆都發會塞爆 UI 執行緒
    }

    [Fact]
    public void 拉到一半的變形也算沒存檔()
    {
        using var doc = NewDocument();
        doc.Session.ActiveTool = doc.Session.Move;
        doc.Session.BeginTransform();
        Assert.False(doc.HasUnsavedChanges(), "只是打開變形框、沒有動，不該問要不要存");

        var transform = doc.Session.BeginTransform()!;
        transform.TargetRect = SKRect.Create(0, 0, 32, 32);
        transform.Apply(preview: false);
        Assert.False(doc.IsDirty);
        Assert.True(doc.HasUnsavedChanges(), "變形還沒按 Enter 就關檔，會不問就丟掉");
    }

    private sealed class BrokenEdit : MinePainter.Core.Tools.IPendingEdit
    {
        public bool IsActive => true;
        public void Commit() => throw new InsufficientMemoryException("落不了地");
    }

    [Fact]
    public void 進行中的編輯落不了地_要當成沒存檔()
    {
        // 關視窗時才發現算不出來：例外丟出去的話，視窗會連問都不問就關掉，所有分頁沒存的都不見
        using var doc = NewDocument();
        doc.Session.RegisterPendingEdit(new BrokenEdit());
        Assert.True(doc.HasUnsavedChanges());
    }

    [Fact]
    public void 存檔成功後乾淨且記住路徑()
    {
        using var doc = NewDocument();
        Edit(doc);
        Edit(doc);

        var version = doc.CaptureSaveVersion();
        doc.CompleteSave(@"C:\x\a.mpp", version);

        Assert.False(doc.IsDirty, "存檔涵蓋了所有變更，卻仍顯示未儲存");
        Assert.Equal("a.mpp", doc.Name);
    }

    [Fact]
    public void 存檔期間又編輯_存完仍dirty()
    {
        using var doc = NewDocument();
        Edit(doc);
        var version = doc.CaptureSaveVersion(); // 背景存檔開始

        Edit(doc); // 使用者在存檔時又畫了一筆

        doc.CompleteSave(@"C:\x\a.mpp", version);
        Assert.True(doc.IsDirty, "存檔期間的編輯被存檔完成蓋掉了 —— 關視窗會不問就丟掉");
    }

    private static string TempFile() => Path.Combine(Path.GetTempPath(), $"minepainter-{Guid.NewGuid():N}.mpp");

    private static void Paint(OpenDocument doc, SKColor color)
    {
        var document = doc.Session.Document;
        lock (document.SyncRoot) ((RasterLayer)document.ActiveLayer!).Surface.Fill(document.Bounds, color);
        Edit(doc);
    }

    private static SKColor SavedColor(string path)
    {
        using var saved = MppFormat.Load(path);
        using var image = Compositor.RenderComposite(saved);
        using var bitmap = SKBitmap.FromImage(image);
        return bitmap.GetPixel(30, 30);
    }

    [Fact]
    public async Task 存檔途中照常可以改_檔案是按下那一刻的樣子()
    {
        using var doc = NewDocument();
        var path = TempFile();
        try
        {
            Paint(doc, SKColors.Red);
            var saving = doc.SaveAsync(path);
            Paint(doc, SKColors.Blue);
            await saving;

            Assert.Equal(SKColors.Red, SavedColor(path));
            Assert.Equal(path, doc.FilePath);
            Assert.True(doc.IsDirty, "途中改的不在檔案裡，關視窗卻不會問");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task 還沒寫完又存_同樣的內容不重寫_改過的排在後面()
    {
        using var doc = NewDocument();
        var path = TempFile();
        try
        {
            Paint(doc, SKColors.Red);
            Task first, repeated, later;
            using (new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) // 佔著檔案，第一次就寫不完
            {
                first = doc.SaveAsync(path);
                repeated = doc.SaveAsync(path); // 按住 Ctrl+S 會一直重複送
                Paint(doc, SKColors.Blue);
                later = doc.SaveAsync(path);
            }
            Assert.Same(first, repeated);
            Assert.NotSame(first, later);

            await later;
            Assert.True(first.IsCompletedSuccessfully);
            Assert.Equal(SKColors.Blue, SavedColor(path));
            Assert.False(doc.IsDirty);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task 上一次存檔失敗_排在後面的照樣存得成()
    {
        using var doc = NewDocument();
        var path = TempFile();
        try
        {
            Edit(doc);
            var failed = doc.SaveAsync(Path.Combine(path, "沒有這個資料夾.mpp"));
            var saved = doc.SaveAsync(path);
            await Assert.ThrowsAnyAsync<IOException>(() => failed);
            await saved;
            Assert.Equal(path, doc.FilePath);
            Assert.False(doc.IsDirty);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void 存檔後編輯再Undo回存檔點_變回乾淨()
    {
        using var doc = NewDocument();
        Edit(doc);
        doc.CompleteSave(@"C:\x\a.mpp", doc.CaptureSaveVersion());

        var notified = 0;
        doc.StateChanged += () => notified++;
        Edit(doc);
        Assert.True(doc.IsDirty);
        Assert.Equal(1, notified);

        doc.Session.Undo();
        Assert.False(doc.IsDirty, "內容已經回到存檔時的樣子，卻還顯示未儲存（關視窗會多問一次）");
        Assert.Equal(2, notified); // 標題的 * 要拿掉，UI 得收到通知

        doc.Session.Redo();
        Assert.True(doc.IsDirty);
    }

    [Fact]
    public void 存檔後Undo再分支_深度相同仍dirty()
    {
        using var doc = NewDocument();
        Edit(doc);
        Edit(doc);
        doc.CompleteSave(@"C:\x\a.mpp", doc.CaptureSaveVersion()); // 存在第二步

        doc.Session.Undo();
        Assert.True(doc.IsDirty);
        Edit(doc); // 從第一步分支出新的第二步：深度與存檔點一樣，內容不一樣
        Assert.True(doc.IsDirty, "分支後深度與存檔點相同就被當成乾淨 —— 改了卻不問就關");
    }

    [Fact]
    public void Dispose之後不再發事件()
    {
        var doc = NewDocument();
        var session = doc.Session;
        var document = session.Document;
        var state = 0;
        var size = 0;
        doc.StateChanged += () => state++;
        doc.DocumentSizeChanged += () => size++;

        DocumentCommands.ResizeCanvas(session, 32, 32);
        Assert.Equal(1, size);
        Assert.Equal(1, state);

        doc.Dispose();

        // HistoryManager.Push 沒有 dispose 守門，事件照發：OpenDocument 的訂閱必須已經解掉，
        // 不然關掉的分頁還會回頭刷新標題（而且拿的是已釋放的文件）
        Edit(doc);
        Assert.Equal(1, state);
    }

    [Fact]
    public void 當機復原回來的文件_存檔成功前一直是dirty()
    {
        using var doc = NewDocument();
        doc.MarkUnsaved();
        Assert.True(doc.IsDirty, "復原回來的文件要問存檔，不然一關就沒了");

        Edit(doc);
        Assert.True(doc.Session.Undo());
        Assert.True(doc.IsDirty, "undo 回開啟時的狀態也不算乾淨：它不對應任何檔案");

        doc.CompleteSave("x.mpp", doc.CaptureSaveVersion());
        Assert.False(doc.IsDirty);
    }

    [Fact]
    public void 備份檔名_拿得回原本的文件名稱()
    {
        Assert.Equal("我的-圖", Services.Recovery.DisplayName(@"C:\x\0123abcd-我的-圖.mpp"));
    }
}
