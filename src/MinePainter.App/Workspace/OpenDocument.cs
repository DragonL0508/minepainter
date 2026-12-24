using MinePainter.Core.IO;
using MinePainter.Core.Tools;

namespace MinePainter.App.Workspace;

/// <summary>
/// 一份在 App 裡開啟中的文件：session、檔案身分、dirty 追蹤，以及這些訂閱的生命週期。
/// 這裡完全不知道視窗、分頁、Dispatcher 的存在 —— 事件可能在任何執行緒發出，
/// 要不要丟回 UI 執行緒是 MainWindow 的事（2026-09：ShortcutMap.Changed 假設在 UI 執行緒才炸過）。
/// </summary>
internal sealed class OpenDocument : IDisposable
{
    private readonly Action _historyChangedHandler;
    private readonly Action _sizeChangedHandler;

    // dirty 不是獨立旗標，而是「目前的 History.StateId ≠ 存檔時的 StateId」。
    // StateId 是文件狀態的身分（undo 回到存檔那步會拿回同一個編號），所以存檔後編輯再 Ctrl+Z
    // 會真的變回乾淨（paint.net／Pinta 都這樣）；單純數 History.Changed 次數做不到，
    // undo 也會讓計數增加，永遠回不去。背景存檔期間又畫了東西，StateId 已經不同，存完自然仍 dirty。
    private long _savedStateId;

    // History.Changed 可能在背景執行緒（平面化、調整大小、去背都是背景 Push），CompleteSave 在 UI 執行緒。
    // 「算 dirty → 跟上次通知比 → 記下來」要在同一把鎖裡做，不然兩邊交錯會漏掉一次翻轉，標題的 * 就卡住。
    private readonly object _gate = new();
    private bool _lastNotifiedDirty; // 上次通知 UI 時的 dirty；只在翻轉時再通知

    public EditorSession Session { get; }

    /// <summary>目前的 .mpp 路徑（null = 尚未存過）。</summary>
    public string? FilePath { get; private set; }

    /// <summary>匯入來源的檔名（.pdn／.psd／影像）；只用於標題與存檔預設名。</summary>
    public string? ImportedName { get; }

    public string Name => FilePath != null ? Path.GetFileName(FilePath) : ImportedName ?? "未命名";

    public bool IsDirty
    {
        get { lock (_gate) return Session.History.StateId != _savedStateId; }
    }

    /// <summary>
    /// 關檔前問「要不要存」用。拉到一半的變形、剛貼上還浮著的內容不在歷史裡，只看 <see cref="IsDirty"/>
    /// 會以為沒改過、不問就關掉，所以先落地（沒真的動過的不會多記一步）。
    /// </summary>
    public bool HasUnsavedChanges()
    {
        try
        {
            Session.CommitPendingEdits();
        }
        catch (Exception)
        {
            return true; // 落不了地（記憶體不夠）＝還有東西沒存。丟出去的話，視窗會連問都不問就關掉
        }
        return IsDirty;
    }

    /// <summary>
    /// 檔案路徑或 dirty 狀態變了。編輯只在 dirty 翻轉那一刻發（乾淨→dirty，或 undo 回存檔點），
    /// 不會每一筆都發（一筆筆刷可能發很多次 History.Changed）。不保證在 UI 執行緒。
    /// </summary>
    public event Action? StateChanged;

    /// <summary>文件尺寸變了（含 undo/redo）。不保證在 UI 執行緒。</summary>
    public event Action? DocumentSizeChanged;

    public OpenDocument(Core.Documents.Document document, string? filePath = null, string? importedName = null)
    {
        Session = new EditorSession(document);
        Session.Compositor.OnDemand = true; // 畫面走 GPU；第一幀畫完才知道畫不畫得出來，畫不出來由 CanvasDrawOperation 關掉
        FilePath = filePath;
        ImportedName = importedName;
        _savedStateId = Session.History.StateId; // 剛開啟＝與檔案一致

        _historyChangedHandler = OnHistoryChanged;
        _sizeChangedHandler = () => DocumentSizeChanged?.Invoke();
        Session.History.Changed += _historyChangedHandler;
        document.SizeChanged += _sizeChangedHandler;
    }

    private void OnHistoryChanged()
    {
        bool flipped;
        lock (_gate)
        {
            var dirty = Session.History.StateId != _savedStateId;
            flipped = dirty != _lastNotifiedDirty;
            _lastNotifiedDirty = dirty;
        }
        if (flipped) StateChanged?.Invoke();
    }

    private (string Path, long StateId) _writing;

    /// <summary>最近一次存檔（可能失敗）；沒有在寫就是已經完成的。</summary>
    public Task Saving { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// 存成 .mpp，不擋手：當場拍下現在的樣子就返回，寫檔在背景，途中照常可以改（改的不算在這次裡，存完仍是 dirty）。
    /// 上一次還沒寫完就排在它後面，同一個檔不能兩邊一起寫。進行中的編輯由呼叫端先落地。
    /// </summary>
    /// <param name="background">使用者會接著畫：只借少數核心。</param>
    public Task SaveAsync(string path, bool background = true)
    {
        var version = CaptureSaveVersion();
        // 正在寫的就是現在這個樣子，等它就好：按住 Ctrl+S 會一直重複送
        if (!Saving.IsCompleted && _writing == (path, version)) return Saving;
        var taken = new MppFormat.Capture(Session.Document); // 記憶體不夠會丟出去：先拍到手，才記下「正在寫這個」
        _writing = (path, version);
        return Saving = WriteAsync(taken, Saving);

        async Task WriteAsync(MppFormat.Capture capture, Task previous)
        {
            using (capture)
            {
                await Task.WhenAny(previous); // 它失敗了由等它的人處理，不影響這一次
                await Task.Run(() => capture.WriteTo(path, background: background));
            }
            CompleteSave(path, version);
        }
    }

    /// <summary>存檔開始時先拿狀態身分：存檔期間的編輯不會被這次存檔涵蓋。</summary>
    public long CaptureSaveVersion() => Session.History.StateId;

    /// <summary>存檔成功：記住路徑，並把 <paramref name="savedStateId"/> 當成已落地的狀態。</summary>
    public void CompleteSave(string path, long savedStateId)
    {
        FilePath = path;
        lock (_gate)
        {
            _savedStateId = savedStateId;
            _lastNotifiedDirty = Session.History.StateId != _savedStateId;
        }
        StateChanged?.Invoke(); // 路徑可能變了，不論 dirty 有沒有翻轉都要刷
    }

    /// <summary>
    /// 標成「與任何檔案都不一致」，直到下一次存檔成功（當機復原回來的文件用）。
    /// </summary>
    public void MarkUnsaved()
    {
        lock (_gate)
        {
            _savedStateId = -1; // StateId 從 0 起算，永遠對不上
            _lastNotifiedDirty = true;
        }
        StateChanged?.Invoke();
    }

    /// <summary>解除自己掛的訂閱再釋放 session；之後不再對外發任何事件。</summary>
    public void Dispose()
    {
        Session.History.Changed -= _historyChangedHandler;
        Session.Document.SizeChanged -= _sizeChangedHandler;
        Session.Dispose();
    }
}
