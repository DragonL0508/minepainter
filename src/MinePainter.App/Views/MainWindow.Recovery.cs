using Avalonia.Threading;
using MinePainter.App.Services;
using MinePainter.Core.IO;

namespace MinePainter.App.Views;

/// <summary>自動備份與當機復原（存放規則見 <see cref="Recovery"/>）。</summary>
public partial class MainWindow
{
    private static readonly TimeSpan BackupInterval = TimeSpan.FromMinutes(3);
    private DispatcherTimer? _backupTimer;
    private Task _backupTask = Task.CompletedTask;

    private void InitRecovery()
    {
        if (!Recovery.Enabled) return;
        _backupTimer = new DispatcherTimer { Interval = BackupInterval };
        _backupTimer.Tick += (_, _) =>
        {
            if (_backupTask.IsCompleted) _backupTask = BackupDirtyTabsAsync();
        };
        _backupTimer.Start();
        WindowStartup.WhenShown(this, RestoreRecoveredDocuments);
    }

    /// <summary>
    /// 把「上次備份之後又變過」的文件各存一份。只存已落地的狀態 —— 不去動使用者進行中的編輯。
    /// 寫檔在背景執行緒（與一般存檔同一條路：鎖內拍快照、鎖外編碼），只借少數核心，不擋介面。
    /// </summary>
    private async Task BackupDirtyTabsAsync()
    {
        if (ProgressDialog.IsRunning) return; // 背景作業正在改文件，下一輪再說
        foreach (var tab in _tabs.ToList())
        {
            var document = tab.Document;
            if (!document.IsDirty)
            {
                DropBackup(tab); // 已存檔或 undo 回存檔點：檔案本身就是最新的
                continue;
            }
            var stateId = document.Session.History.StateId;
            if (stateId == tab.BackupStateId || !document.Saving.IsCompleted) continue; // 備份過了，或正在存檔
            // 把手拖到一半：不走 GPU 的文件，那一層的像素此刻是拿掉的，存了就是一張空圖層。下一輪再存
            if (document.Session.Transform is { GestureActive: true }) continue;

            var path = tab.RecoveryPath ??= Recovery.NewPath(document.Name);
            var doc = document.Session.Document;
            try
            {
                await Task.Run(() => MppFormat.Save(doc, path, background: true));
                if (tab.RecoveryPath == path) tab.BackupStateId = stateId;
                else Recovery.Delete(path); // 途中存好檔了：留著的話，下次啟動會被當成當機復原
            }
            catch (Exception ex)
            {
                LogError("自動備份", ex); // 不打擾使用者：下一輪會再試
            }
            if (!_tabs.Contains(tab)) DropBackup(tab); // 備份途中分頁被關了
        }
    }

    private static void DropBackup(DocumentTabView tab)
    {
        Recovery.Delete(tab.RecoveryPath);
        tab.RecoveryPath = null;
        tab.BackupStateId = -1;
    }

    /// <summary>啟動時還有備份檔＝上次沒有正常關閉：開回來並標成未存檔。</summary>
    private async void RestoreRecoveredDocuments()
    {
        var restored = 0;
        await _openGate.WaitAsync(); // 使用者點開的檔案排在後面：開完停在他要的那一份
        try
        {
            foreach (var path in Recovery.Pending())
            {
                try
                {
                    var doc = await InBackgroundAsync("復原上次的文件", () => MppFormat.Load(path));
                    SetDocument(doc, importedName: $"{Recovery.DisplayName(path)}（復原）");
                    if (_activeTab is not { } tab) continue;
                    tab.Document.MarkUnsaved(); // 關掉時要問存檔，不然復原回來的東西一關就沒了
                    tab.RecoveryPath = path;    // 沿用同一個備份檔，直到存檔或關閉
                    tab.BackupStateId = tab.Document.Session.History.StateId;
                    restored++;
                }
                catch (Exception ex)
                {
                    if (!IsVisible) return; // 還在讀視窗就關了，不是檔案壞掉：留給下次啟動
                    LogError("復原備份", ex);
                    try { File.Move(path, path + ".bad", overwrite: true); } // 壞掉的不要每次啟動都再試
                    catch (Exception moveEx) when (moveEx is IOException or UnauthorizedAccessException) { }
                }
            }
        }
        finally
        {
            _openGate.Release();
        }
        if (restored > 0) Toasts.Show($"上次沒有正常關閉，已復原 {restored} 份文件（尚未存檔）");
    }
}
