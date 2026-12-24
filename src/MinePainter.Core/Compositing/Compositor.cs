using MinePainter.Core.Documents;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using SkiaSharp;

namespace MinePainter.Core.Compositing;

/// <summary>
/// 背景合成器：把圖層樹合成為 root 層級的 tile 影像。
///
/// - UI thread 改文件 → Document.Changed → MarkDirty。
/// - render thread 每幀 TryGetTile；miss 的格自動排入佇列。
/// - worker thread 優先合成 viewport 內的 dirty tile，完成後發 TilesReady。
/// - 換下的舊 SKImage 進 retire 佇列，render thread 每幀 CollectRetired 延後釋放。
/// - 效果堆疊由另外的執行緒算（Compositor.Effects.cs），快取的記憶體在 Compositor.Cache.cs。
///
/// 兩種模式：平常把整份文件都合成好等著看；<see cref="OnDemand"/> 時只合成有人明確要的格。
/// </summary>
public sealed partial class Compositor : IDisposable
{
    private readonly Document _document;
    private readonly StrokeBuffer? _strokeBuffer;
    private readonly Func<Selections.FloatingSelection?>? _floatingProvider;

    /// <summary>拖曳中、已從合成結果拆下來改由畫面覆疊呈現的圖層（見 EditorSession.LayerOverlay）。</summary>
    private readonly Func<(Guid? Id, bool IncludesElements)>? _detachedProvider;

    private readonly Thread _worker;
    private readonly CancellationTokenSource _cts = new();

    private readonly object _dirtyGate = new();
    /// <summary>髒格 → 最後一次「內容改動」的時間戳（毫秒；0 ＝有人現在就要這格，不必等冷卻）。</summary>
    private readonly Dictionary<TileIndex, long> _dirty = new();

    /// <summary>
    /// 已經被 worker 領走、正在合成的格子。
    ///
    /// 「乾淨」對外的意思是**快取裡那格已經是最新的畫面**：覆疊／殘影就是靠它決定
    /// 什麼時候把手上那份交還給合成器（見 EditorSession.CollectOverlayGhost）。
    /// 領走但還沒畫完的期間快取裡還是舊圖，這時報乾淨，畫面就會閃一下「東西不見了」。
    /// </summary>
    private readonly HashSet<TileIndex> _inFlight = new();

    // tile 格座標範圍（含端點）；worker 優先處理。畫面還沒報過範圍前是空的
    // —— 預設值 (0,0,0,0) 會被當成「左上那一格看得到」，效果與 tile 都會被排錯優先序。
    private SKRectI _visibleTiles = new(0, 0, -1, -1);

    private long _tilesRendered;
    private long _renderTicks;

    /// <summary>一批 tile 合成完成（worker thread 上發出）。</summary>
    public event Action? TilesReady;

    /// <summary>診斷：累計已合成的 tile 數。</summary>
    public long TilesRendered => Interlocked.Read(ref _tilesRendered);

    /// <summary>診斷：累計合成耗時（worker thread 上的純合成時間）。</summary>
    public TimeSpan RenderTime => TimeSpan.FromSeconds(
        (double)Interlocked.Read(ref _renderTicks) / System.Diagnostics.Stopwatch.Frequency);

    /// <summary>診斷：還在排隊等合成的 tile 數（＝畫面落後多少）。<see cref="OnDemand"/> 時只算有人要的。</summary>
    public int DirtyCount
    {
        get
        {
            lock (_dirtyGate)
                return _inFlight.Count + (_onDemand ? _dirty.Values.Count(tick => tick == 0) : _dirty.Count);
        }
    }

    /// <summary>
    /// 此範圍的合成結果是否都已經是最新的（沒有格子在排隊）。
    /// 用來判斷「剛落地的內容，合成器追上了沒」。
    /// </summary>
    public bool IsRegionClean(SKRectI docRect)
    {
        lock (_dirtyGate)
        {
            foreach (var idx in TileIndex.CoveringRect(docRect))
            {
                if (_dirty.ContainsKey(idx) || _inFlight.Contains(idx)) return false;
            }
        }
        return true;
    }

    /// <summary>
    /// 這一格的合成結果是不是最新的。
    /// render thread 用它判斷「這格拿到的是新結果還是舊結果」——
    /// 覆疊路徑的接手／交還就是靠這個逐格切換，畫面才不會閃或疊兩次
    /// （見 EditorSession.LayerDragOverlay）。
    /// </summary>
    public bool IsTileClean(TileIndex idx)
    {
        lock (_dirtyGate) return !_dirty.ContainsKey(idx) && !_inFlight.Contains(idx);
    }

    private volatile bool _onDemand;

    /// <summary>
    /// 有人要才合成。畫面由 GPU 直接走圖層樹、沒有人在看合成結果時打開（見 CanvasDrawOperation）：
    /// 剩下滴管會看，卻要在每次改動後一批一批握著 Document.SyncRoot 重算整份文件，還佔著一整張圖的記憶體。
    ///
    /// 打開時把快取還給系統，改動只記帳；<see cref="TryGetTile"/> 要到的格才排隊，<see cref="SamplePixel"/> 當場合成。
    /// 沒合成過的格都算髒的，所以 <see cref="IsTileClean"/>／<see cref="IsRegionClean"/> 說的仍是實話；
    /// 關掉之後那些髒格照平常的規矩補上。
    /// </summary>
    public bool OnDemand
    {
        get => _onDemand;
        set
        {
            lock (_dirtyGate)
            {
                if (_onDemand == value) return;
                _onDemand = value;
                if (value) MarkCanvasDirtyLocked();
                Monitor.PulseAll(_dirtyGate);
            }
            if (!value) return;
            DropImages(Retire);
            ReleaseGroupCaches();
        }
    }

    /// <summary>整張畫布都標成「現在改的」。呼叫端須持 _dirtyGate。</summary>
    private void MarkCanvasDirtyLocked()
    {
        var now = Environment.TickCount64;
        _dirty.Clear();
        foreach (var idx in TileIndex.CoveringRect(_document.Bounds)) _dirty[idx] = now;
    }

    public Compositor(Document document, StrokeBuffer? strokeBuffer = null,
        Func<Selections.FloatingSelection?>? floatingProvider = null,
        Func<(Guid? Id, bool IncludesElements)>? detachedLayerProvider = null)
    {
        _document = document;
        _strokeBuffer = strokeBuffer;
        _floatingProvider = floatingProvider;
        _detachedProvider = detachedLayerProvider;
        _document.SizeChanged += OnDocumentSizeChanged;
        _document.Changed += MarkDirty;

        // 初始全域 dirty：所有涵蓋文件的 tile
        MarkDirty(document.Bounds);

        // 一條就夠：一批之內本來就攤在多核上（見 RenderBatch），多開幾條只是輪流搶同一把 Document.SyncRoot，
        // 介面執行緒更難插隊。
        _worker = StartThread(WorkerLoop, "MinePainter.Compositor");
        _effectThreads = new Thread[EffectThreadCount];
        for (var i = 0; i < _effectThreads.Length; i++)
            _effectThreads[i] = StartThread(EffectLoop, $"MinePainter.Effects.{i}");
    }

    private static Thread StartThread(ThreadStart body, string name)
    {
        var thread = new Thread(body) { Name = name, IsBackground = true };
        thread.Start();
        return thread;
    }

    public int TileCols => (_document.Width + Tile.Size - 1) / Tile.Size;
    public int TileRows => (_document.Height + Tile.Size - 1) / Tile.Size;

    /// <summary>render thread：目前可見的 tile 格範圍（含端點），供排程優先。</summary>
    public void SetVisibleTiles(SKRectI tileRange) => _visibleTiles = tileRange;

    private bool IsVisible(TileIndex idx)
    {
        var visible = _visibleTiles;
        return idx.X >= visible.Left && idx.X <= visible.Right && idx.Y >= visible.Top && idx.Y <= visible.Bottom;
    }

    /// <summary>目前可見範圍的 doc 座標（tile 對齊）。空的＝還沒有人report過畫面範圍。</summary>
    public SKRectI VisibleDocRect
    {
        get
        {
            var t = _visibleTiles;
            if (t.Right < t.Left || t.Bottom < t.Top) return SKRectI.Empty;
            return new SKRectI(t.Left * Tile.Size, t.Top * Tile.Size,
                (t.Right + 1) * Tile.Size, (t.Bottom + 1) * Tile.Size);
        }
    }

    /// <summary>
    /// render thread：取合成結果。回傳 (found, image)：
    /// found=true 且 image=null 代表該格全透明；found=false 代表尚未合成（已自動排隊）。
    /// </summary>
    public bool TryGetTile(TileIndex idx, out SKImage? image)
    {
        var found = _cache.TryGetValue(idx, out image);
        if (image != null) _touch[idx] = Interlocked.Increment(ref _touchClock);
        if (found && !_onDemand) return true; // dirty 但有舊圖：先給舊圖，新圖合成完會通知

        lock (_dirtyGate)
        {
            // 走到這裡的，不是手上沒有圖可以先給，就是 OnDemand（髒格要有人開口才算）：要了就馬上做。
            // 沒有圖還等冷卻的話，畫面上那一格就一直是棋盤格
            var ask = _dirty.TryGetValue(idx, out var since) ? since != 0 : !found;
            if (ask && !_inFlight.Contains(idx))
            {
                _dirty[idx] = 0;
                Monitor.PulseAll(_dirtyGate);
            }
        }
        return found;
    }

    /// <summary>畫布尺寸變了：舊的合成快取整批作廢（tile 網格範圍也不同了）。</summary>
    private void OnDocumentSizeChanged()
    {
        DropImages(Retire);
        lock (_dirtyGate) _dirty.Clear();
        MarkDirty(_document.Bounds);
    }

    private void MarkDirty(SKRectI docRect)
    {
        var any = false;
        var now = Environment.TickCount64;
        lock (_dirtyGate)
        {
            foreach (var idx in TileIndex.CoveringRect(docRect))
            {
                if (idx.X < 0 || idx.Y < 0 || idx.X >= TileCols || idx.Y >= TileRows) continue;
                var known = _dirty.TryGetValue(idx, out var since);
                any |= !known;
                if (known && since == 0 && _onDemand) continue; // 有人在等這一格，別把他的要求蓋掉
                _dirty[idx] = now; // 每改一次就重新計時：還在被拖的格子一直是「熱的」
            }
        }
        if (any && !_onDemand)
        {
            lock (_dirtyGate) Monitor.PulseAll(_dirtyGate);
        }
        // 換效果堆疊一定是整張失效：馬上叫醒。單筆編輯還要等冷卻，效果執行緒自己會看到
        if (docRect == _document.Bounds) WakeEffects();
    }

    /// <summary>暫停中（切到背景的分頁）：合成快取已經丟掉，worker 沒事做。</summary>
    public bool IsSuspended { get; private set; }

    /// <summary>
    /// 分頁切到背景：丟掉整份合成快取與群組快取，算到一半的效果也叫停。
    ///
    /// 合成快取涵蓋的是「整份文件」而不是只有看得到的部分（這樣拉動畫面才不會等），
    /// 一份 4000×3000 的文件就是 48 MB —— 開五個分頁，其中四個看不到的白白佔著。
    /// 這些都是純加速結構，切回來時 <see cref="Resume"/> 重新標髒，可見範圍會優先補上。
    /// </summary>
    public void Suspend()
    {
        if (IsSuspended) return;
        IsSuspended = true;
        CancelEffects();

        lock (_dirtyGate) _dirty.Clear();
        DropImages(RetireGlobal);
        while (_retired.TryDequeue(out var entry)) RetireGlobal(entry.Image);
        ReleaseGroupCaches();
    }

    /// <summary>分頁切回前景：整份重新排隊合成（可見的先），沒算完的效果接著算。</summary>
    public void Resume()
    {
        if (!IsSuspended) return;
        lock (_effectGate) _effectCts = new CancellationTokenSource();
        IsSuspended = false;
        MarkDirty(_document.Bounds); // 整張失效，效果執行緒也會被叫醒
        // 收起來之後才標髒的格（遲到的一幀來要、剛好算完的效果）不算新的，MarkDirty 不會為它們叫 worker；
        // 而 worker 那時看過一眼就睡下了，這裡不叫，切回來的分頁會一直是棋盤格
        lock (_dirtyGate) Monitor.PulseAll(_dirtyGate);
    }

    private void WorkerLoop()
    {
        var token = _cts.Token;
        while (!token.IsCancellationRequested)
        {
            lock (_dirtyGate)
            {
                // 沒有「冷了的」（OnDemand 時是「有人要的」）格子就睡著
                while (!token.IsCancellationRequested && NextReadyDelayLocked() is > 0 and var wait)
                    Monitor.Wait(_dirtyGate, wait);
            }

            var rendered = 0;
            var batch = new List<TileIndex>(BatchSize);
            var waitedForEffects = 0;
            while (!token.IsCancellationRequested)
            {
                // 效果還沒算完就先別合成：那樣合出來的是「效果還在舊位置／還沒套上」的樣子，
                // 而覆疊與殘影正是靠「合成器追上了沒」決定什麼時候交還畫面的。
                // 等太久就照樣合成：效果一直算不完（例如某個效果每次都出錯重排）的話，
                // 畫面停在舊 tile 上不會自己好，而合成出來的至少是最新的像素。
                if (waitedForEffects < 2000 && Effects.LayerEffectRenderer.HasPendingWork(_document))
                {
                    lock (_dirtyGate) Monitor.Wait(_dirtyGate, 10);
                    waitedForEffects += 10;
                    continue;
                }

                TakeDirtyBatch(batch, BatchSize);
                if (batch.Count == 0) break;
                waitedForEffects = 0;
                var done = RenderBatch(batch);
                rendered += done;

                // 每完成十幾格就通知一次，讓 viewport 邊合成邊顯示
                if (rendered % 16 < done)
                {
                    TrimCache();
                    TilesReady?.Invoke();
                }
            }
            if (rendered > 0)
            {
                TrimCache();
                TilesReady?.Invoke();
            }
        }
    }

    /// <summary>
    /// 一次取一批髒格：先是看得到又沒有圖的（畫面上是棋盤格），再來是看得到的，最後才是畫布其他地方（之後拉動畫面才不用等）。
    /// 一批只裝同一級的：急的混著不急的，得陪它們做完才輪得到下一批。
    /// 批次是為了讓一次取鎖攤在多核上（見 <see cref="RenderBatch"/>）：
    /// 逐格取鎖的話 UI thread 每格都要跟 worker 搶一次，反而更卡。
    /// </summary>
    private void TakeDirtyBatch(List<TileIndex> into, int max)
    {
        into.Clear();
        lock (_dirtyGate)
        {
            if (_dirty.Count == 0 || IsSuspended) return; // 收起來的分頁不留合成結果，髒格等切回來再做

            var ready = _onDemand ? 0 : Environment.TickCount64 - DirtyCoolDownMs; // OnDemand：有人開口的（0）才做
            for (var turn = 0; turn < 3 && into.Count == 0; turn++)
            {
                foreach (var (idx, tick) in _dirty)
                {
                    if (tick > ready) continue; // 還在被改：等它停下來再合成
                    if ((!IsVisible(idx) ? 2 : _cache.ContainsKey(idx) ? 1 : 0) != turn) continue;
                    into.Add(idx);
                    if (into.Count >= max) break;
                }
            }

            foreach (var idx in into)
            {
                _dirty.Remove(idx);
                _inFlight.Add(idx);
            }
        }
    }

    /// <summary>
    /// 「內容剛改過」的格子要冷卻多久才合成（毫秒）。
    ///
    /// 拖曳／筆劃進行中，同一批格子每一幀都會被標髒一次；照標照合成的話，合成器整趟都在算
    /// **下一幀就作廢**的東西，還一直握著 Document.SyncRoot —— UI thread 與 render thread
    /// 每幀都得排隊等它（實測 4K、11 個帶效果的圖層：拖曳中每次 pointer move 卡到 20–40 ms）。
    /// 而畫面根本不看這份結果：GPU 路徑是直接走圖層樹畫的。
    ///
    /// 所以「還在動的格子」先不碰，手一停就補上。有人明確要某一格時（TryGetTile，
    /// 例如退回 tile 路徑）時間戳是 0，不受冷卻影響。
    /// </summary>
    public static int DirtyCoolDownMs { get; set; } = 120;

    /// <summary>還要多久才有格子可以合成（毫秒）。int.MaxValue ＝ 沒有。呼叫端須持 _dirtyGate。</summary>
    private int NextReadyDelayLocked()
    {
        if (_dirty.Count == 0 || IsSuspended) return int.MaxValue;
        var now = Environment.TickCount64;
        var best = long.MaxValue;
        foreach (var tick in _dirty.Values)
        {
            if (_onDemand && tick != 0) continue;
            var wait = tick + DirtyCoolDownMs - now;
            if (wait <= 0) return 0;
            if (wait < best) best = wait;
        }
        return (int)Math.Min(best, int.MaxValue);
    }

    /// <summary>整批畫完了：這些格子的快取已經是最新的，可以報乾淨了。</summary>
    private void FinishBatch(List<TileIndex> batch)
    {
        lock (_dirtyGate)
        {
            foreach (var idx in batch) _inFlight.Remove(idx);
        }
    }

    /// <summary>
    /// 一批格子的合成：取一次 Document.SyncRoot，批次內分派到多個執行緒同時算。
    ///
    /// 合成本身是逐格獨立的（每格自己一張 SKSurface，寫進去的快取也是各自的格），
    /// 唯一的共用資源是「不能同時有人改文件」——所以鎖照舊由這裡整批持有，
    /// 批次內的執行緒一律不再取這把鎖（取了會等在自己這條 worker 手上的鎖，直接卡死）。
    /// GEGL 的做法也是同一個形狀：圖不變的期間逐 tile 分派執行緒。
    ///
    /// 握滿 <see cref="BatchMs"/> 就不再開新的格，沒輪到的排回去。回傳真的畫了幾格。
    /// </summary>
    private int RenderBatch(List<TileIndex> batch)
    {
        var rendered = 0;
        var held = 0L;
        try
        {
            lock (_document.SyncRoot)
            {
                var start = System.Diagnostics.Stopwatch.GetTimestamp();
                var pixelPath = _document.HasPixelAdjustment;
                ResolveOverlaysLocked();

                if (ParallelComposite && batch.Count > 1)
                {
                    CompositeWorkers.Run(batch, RenderOrPostpone);
                }
                else
                {
                    foreach (var idx in batch)
                    {
                        // 與並行路徑（CompositeWorkers.Drain）同一條規則：一格算壞維持舊圖，不拖垮整批。
                        // 這裡沒接的話例外直接衝出背景執行緒，整個程式結束
                        try { RenderOrPostpone(idx); }
                        catch (Exception) when (!_cts.IsCancellationRequested) { }
                    }
                }
                held = System.Diagnostics.Stopwatch.GetTimestamp() - start;

                void RenderOrPostpone(TileIndex idx)
                {
                    if (System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds < BatchMs)
                    {
                        // 3D LUT 一格要好幾毫秒，整張補滿要一秒多：看得到又沒有圖的格先拿近似的頂著，
                        // 不要一路露著棋盤格。近似的不算數（仍是髒的），排回去再合成一次準的
                        var draft = pixelPath && IsVisible(idx) && !_cache.ContainsKey(idx);
                        RenderTileLocked(idx, draft);
                        Interlocked.Increment(ref rendered);
                        if (!draft) return;
                    }
                    lock (_dirtyGate)
                    {
                        // 等鎖的時候分頁收起來了、畫布變小了，就不必再排
                        if (!IsSuspended && idx.X < TileCols && idx.Y < TileRows) _dirty.TryAdd(idx, 0);
                    }
                }
            }
        }
        finally
        {
            FinishBatch(batch); // 鎖外；丟例外也要收尾，不然這批格子永遠算「進行中」
        }
        var heldMs = held * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        if (heldMs > _maxBatchLockMs) _maxBatchLockMs = heldMs;
        Interlocked.Add(ref _renderTicks, held);
        TrimCache(); // 每批都看一眼（沒超出預算時只是比一個數字）
        Interlocked.Add(ref _tilesRendered, rendered);
        Thread.SpinWait(LockGapSpins);
        return rendered;
    }

    private double _maxBatchLockMs;

    /// <summary>診斷：自上次讀取以來，單一批次持有 Document.SyncRoot 最久的毫秒數（讀了就歸零）。UI 執行緒被合成器卡多久看這個。</summary>
    public double TakeMaxBatchLockMs()
    {
        var v = _maxBatchLockMs;
        _maxBatchLockMs = 0;
        return v;
    }

    /// <summary>
    /// 一段一段握鎖的工作，每段之間空這麼久（約 0.1 ms）：一放手就再搶的話，在等的執行緒醒來時鎖又不見了，
    /// 結果跟從頭握到尾一樣（Monitor 不排隊）。
    /// </summary>
    internal const int LockGapSpins = 3000;

    /// <summary>
    /// 一批握著文件鎖多久就收手（毫秒；做到一半的那格會做完）。用時間封頂而不是格數：一格有的 0.1 ms、有的 10 ms，
    /// 格數訂多了 UI 執行緒要等，訂少了時間都花在叫醒執行緒與放手的空檔上。
    /// </summary>
    private const int BatchMs = 1;

    /// <summary>一批最多領幾格：夠每條執行緒做滿 <see cref="BatchMs"/> 就好。</summary>
    private const int BatchSize = 64;

    /// <summary>批次內要不要分派到共用執行緒同時合成（見 <see cref="CompositeWorkers"/>）。</summary>
    public static bool ParallelComposite { get; set; } = true;

    // ---- 批次內的平行合成 ----
    //
    // 執行緒是全域共用的（見 CompositeWorkers）：一個分頁一份的話，開幾個分頁就是幾倍的
    // 執行緒，而它們大部分時間都在睡。
    //
    // 批次內的鐵則：**不准碰任何會取 Document.SyncRoot 的東西**（鎖在協調者這條執行緒手上，
    // 別條執行緒取不到，那是死鎖不是等待）。合成路徑上唯一會取鎖的是浮動內容／拆離圖層
    // 那兩個 provider，已經在 RenderBatch 開頭先解析掉。

    /// <summary>
    /// 合成結果影像的像素緩衝來自 <see cref="TilePool"/>，由 SKImage 的 release callback 歸還。
    /// （SKSurface.Create(info) 會自己 malloc 一塊 256KB 再被 Clear 清一次 ——
    /// 拖曳大片內容時每秒有數千格走這條路，配置與重複清零都是實打實的成本。）
    /// </summary>
    private static readonly SKImageRasterReleaseDelegate ReleaseTileBuffer =
        static (_, context) => ((Tile)context).Release();

    /// <summary>
    /// 合成一格。呼叫端須持有 Document.SyncRoot（見 <see cref="RenderBatch"/>）。
    /// <paramref name="draft"/> 見 <see cref="TileCompositing.CompositeGroup"/>；那一格要留在髒格裡，由呼叫端負責。
    /// </summary>
    private void RenderTileLocked(TileIndex idx, bool draft = false)
    {
        var tileRect = idx.ToPixelRect();

        var buffer = Tile.Rent(TilePool.Shared, zeroed: false); // 下面的 Clear 會清
        var released = false;
        try
        {
            using var surface = SKSurface.Create(Tile.Info, buffer.Pixels, Tile.RowBytes);
            if (surface == null) return;
            var canvas = surface.Canvas;
            canvas.Clear(SKColors.Transparent);

            // 合成一格用的狀態一律取自這一批開頭解析好的那份（見 ResolveOverlaysLocked）
            var hasContent = TileCompositing.CompositeGroup(_document.Root, surface, tileRect,
                _strokeBuffer, _batchFloating, _batchDetached, draft: draft);

            SKImage? image = null;
            if (hasContent)
            {
                canvas.Flush();
                using var pixmap = buffer.AsPixmap();
                image = SKImage.FromPixels(pixmap, ReleaseTileBuffer, buffer); // 零拷貝，接手緩衝
                released = image != null;
            }

            // TryRemove 而不是讀了再蓋：另一個 worker 的 TrimCache 可能同時丟同一格，
            // 兩邊都減計數、都退役同一張圖，快取就會慢慢超出預算
            if (_cache.TryRemove(idx, out var old) && old != null)
            {
                Interlocked.Decrement(ref _imageTiles);
                _retired.Enqueue((Volatile.Read(ref _collectGen), old));
            }
            _cache[idx] = image;
            if (image != null)
            {
                Interlocked.Increment(ref _imageTiles);
                _touch[idx] = Interlocked.Increment(ref _touchClock);
            }
            else
            {
                _touch.TryRemove(idx, out _);
            }
        }
        finally
        {
            if (!released) buffer.Release();
        }
    }

    /// <summary>同步合成整份文件（匯出／縮圖用），內部自行取得文件鎖。</summary>
    public static SKImage RenderComposite(Document doc) => TileCompositing.RenderComposite(doc);

    private Selections.FloatingSelection? _batchFloating;
    private (Guid? Id, bool IncludesElements) _batchDetached;

    /// <summary>
    /// 浮動內容與拆離圖層的狀態整批解析一次，**在持鎖的這條執行緒上**。
    /// 這兩個 provider 自己會取 Document.SyncRoot（EditorSession.FloatingOverlay），
    /// 在批次內的執行緒上呼叫就會撞上本執行緒手上的鎖 —— lock 是執行緒綁定的，
    /// 那是死鎖不是等待。順帶語意也更對：同一批格子看到的是同一份狀態。
    /// </summary>
    private void ResolveOverlaysLocked()
    {
        _batchFloating = _floatingProvider?.Invoke();
        _batchDetached = _detachedProvider?.Invoke() ?? (null, false);
    }

    /// <summary>
    /// 取合成結果的單一像素（滴管用）。那一格還沒合成、或之後又改過，就當場合成那一格 ——
    /// 拿到的永遠是現在的顏色，不是上一次合成的。畫布外回傳透明。
    /// </summary>
    public unsafe SKColor SamplePixel(int x, int y)
    {
        if (!_document.Bounds.Contains(x, y)) return SKColors.Empty;
        var idx = TileIndex.FromPixel(x, y);
        var info = new SKImageInfo(1, 1, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        Span<byte> pixel = stackalloc byte[4];
        lock (_document.SyncRoot)
        {
            if (!_cache.ContainsKey(idx) || !IsTileClean(idx))
            {
                ResolveOverlaysLocked();
                RenderTileLocked(idx);
                lock (_dirtyGate) _dirty.Remove(idx); // 握著文件鎖合成的：在這之前的改動都在裡面了
            }
            if (!_cache.TryGetValue(idx, out var img) || img == null) return SKColors.Empty;
            var tileRect = idx.ToPixelRect();
            fixed (byte* ptr = pixel)
                if (!img.ReadPixels(info, (IntPtr)ptr, 4, x - tileRect.Left, y - tileRect.Top)) return SKColors.Empty;
        }
        TrimCache();
        return new SKColor(pixel[2], pixel[1], pixel[0], pixel[3]);
    }

    private int _stopped;

    /// <summary>
    /// 停掉 worker 與效果執行緒，並等它們真的停下來（最多兩秒）。
    ///
    /// 關閉分頁時要**先**做這件事，才輪得到釋放那些「合成器正在畫的東西」——
    /// 浮動內容的影像、殘影、覆疊快照都是 worker 每格都會讀的，
    /// 一邊 Dispose 一邊還在畫就是踩到已釋放的記憶體（原生層直接當掉，攔不到）。
    /// 可重複呼叫。
    /// </summary>
    public void StopRendering()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
        _document.Changed -= MarkDirty;
        _document.SizeChanged -= OnDocumentSizeChanged;
        _cts.Cancel();
        lock (_dirtyGate) Monitor.PulseAll(_dirtyGate);
        CancelEffects();
        foreach (var worker in _effectThreads.Prepend(_worker))
        {
            if (!worker.Join(TimeSpan.FromSeconds(2)))
            {
                // background thread，程序結束時自然回收
            }
        }
    }

    public void Dispose()
    {
        StopRendering();

        // 不當場 Dispose：StopRendering 只停得了合成 worker，畫面執行緒手上的那一幀可能還在畫
        // 這些圖（關分頁時 session 才剛把殘影、覆疊圖退役進 _retired）。交給全域佇列延後三代。
        foreach (var img in _cache.Values)
            if (img != null) RetireGlobal(img);
        _cache.Clear();
        _touch.Clear();
        Interlocked.Exchange(ref _imageTiles, 0);
        while (_retired.TryDequeue(out var entry)) RetireGlobal(entry.Image);
        _cts.Dispose();
    }
}
