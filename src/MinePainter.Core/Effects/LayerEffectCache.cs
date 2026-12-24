using MinePainter.Core.Compositing;
using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.Effects;

/// <summary>
/// 圖層效果堆疊的快取：堆疊套用後的像素＋髒區＋什麼時候輪到它算。
///
/// **座標系＝圖層座標，範圍＝圖層內容（含效果外擴），與畫布無關。**
/// 這是「移動圖層時效果跟不上／殘留」的根本解法：Offset 只是合成時的平移，
/// 快取本身在圖層座標裡完全不變 —— 平移一層不需要重算任何效果，
/// 拖曳覆疊也能直接拿快取的快照畫（外框、陰影、漸層在拖曳中都看得到）。
///
/// 像素存取一律在 Document.SyncRoot 內。髒區與「誰正在算」另有自己的小鎖：筆刷每一步都在文件鎖外
/// 標髒上層群組。取鎖順序是 SyncRoot → 這把，反過來不行。
/// </summary>
public sealed class LayerEffectCache : IDisposable
{
    public TileSurface Surface { get; internal set; } = new();

    /// <summary>已至少完整算過一次（合成器才會拿快取而不是基底像素）。</summary>
    public bool Rendered { get; internal set; }

    internal bool DirtyAll = true;
    internal SKRectI Dirty = SKRectI.Empty;      // 圖層座標（原始髒區，不含效果外擴；外擴在取工作時依當時的堆疊算）
    internal SKRectI LastRegion = SKRectI.Empty; // 快取裡現在這份涵蓋的範圍（圖層座標）
    internal bool LastClipped;                   // 上次的範圍被畫布裁掉過（＝這份快取與畫布位置有關）
    internal SKRectI LastCanvas = SKRectI.Empty; // 上次計算時畫布在圖層座標的範圍（只有「位置相關」效果在乎）
    internal SKPointI LastOffset;                // 上次計算時的圖層 Offset（物件是 doc 座標，Offset 變了物件在圖層座標就動了）
    internal bool HasLastOffset;

    /// <summary>堆疊連續在變（拖滑桿）時，要停這麼久（毫秒）才開工：途中那些參數沒有人要看結果。</summary>
    private const int QuietMs = 100;

    private readonly object _gate = new();
    private EffectJob? _running;  // 已領走、還沒寫回的那一份；同一層一次只有一份，不然寫回順序反過來就留下舊像素
    private bool _local = true;   // 上次領工作時，堆疊是不是只看鄰域（見 EffectJob.Local）
    private bool _idle;           // 已經清乾淨、沒有效果要算；每次掃描都會再問一次，別每次都重清
    private long _due;            // 幾點可以開工（Environment.TickCount64）
    private long _changedAt;      // 上次整份標髒的時間

    /// <summary>
    /// 物件與圖層一起平移了同一個整數向量：物件在圖層座標裡沒動，快取內容沒變 ——
    /// 把基準位移一起帶過去，算繪器才不會誤判「Offset 變了而物件沒跟著動」而整批重算。
    /// 在 Document.SyncRoot 內呼叫。
    /// </summary>
    internal void FollowOffset(SKPointI offset)
    {
        if (!HasLastOffset) return;
        LastOffset = offset;
    }

    /// <summary>還有範圍等著算（正在算的那份不算在內）。</summary>
    public bool HasPending
    {
        get { lock (_gate) return PendingLocked; }
    }

    private bool PendingLocked => DirtyAll || !Dirty.IsEmpty;

    /// <summary>
    /// 快取現在就代表這一層的樣子（算過、沒有待處理、也沒有在飛的工作）。
    ///
    /// <see cref="Rendered"/> 只說「至少完整算過一次」，內容搬走之後它仍舊是 true，
    /// 但快取畫的是**舊的**位置。要判斷「畫面可以交還給合成器了嗎」必須用這個 ——
    /// 用 Rendered 的話，物件放開的瞬間會先看到舊的（或空的）那份，就是使用者說的「閃一下」。
    /// </summary>
    public bool UpToDate => Rendered && !Busy;

    /// <summary>還沒算到最新：有範圍等著算，或正在算。</summary>
    internal bool Busy
    {
        get { lock (_gate) return _running != null || PendingLocked; }
    }

    /// <summary>有一份已被領走、正在鎖外算。</summary>
    internal bool InFlight
    {
        get { lock (_gate) return _running != null; }
    }

    /// <summary>
    /// 這一塊的來源變了（圖層座標）。隔一個冷卻才算，跟合成器的 tile 一樣長，手一停兩邊一起補上。
    /// 只看鄰域的堆疊從「第一次變」起算：手不停地塗，效果也一段一段跟上。要整層重算的從「最後一次變」起算：
    /// 太早開工，每一份都是還沒算完就作廢。
    /// </summary>
    public void MarkDirty(SKRectI layerRect)
    {
        if (layerRect.Width <= 0 || layerRect.Height <= 0) return;
        lock (_gate)
        {
            if (!_local || !PendingLocked) _due = Environment.TickCount64 + Compositor.DirtyCoolDownMs;
            if (!DirtyAll) Dirty = Union(Dirty, layerRect);
            if (_running is { } job && (!job.Local || Inflated(Dirty, job.Margin).Contains(job.Write))) job.Cancel();
        }
    }

    /// <summary>
    /// 整份都要重算（堆疊換過、像素整片換掉）。單獨一次馬上開工，接連一直變就等它停下來；
    /// 正在算的那份已經沒人要了，當場叫停。
    /// </summary>
    public void MarkAllDirty()
    {
        lock (_gate)
        {
            var now = Environment.TickCount64;
            _due = now - _changedAt < QuietMs ? now + QuietMs : now;
            _changedAt = now;
            DirtyAll = true;
            Dirty = SKRectI.Empty;
            _running?.Cancel();
        }
    }

    /// <summary>還要幾毫秒才輪得到這一層（0＝現在就能領；int.MaxValue＝沒有事，或有人正在算）。</summary>
    internal int DueIn(long now)
    {
        lock (_gate)
        {
            if (_running != null || !PendingLocked) return int.MaxValue;
            return (int)Math.Clamp(_due - now, 0, int.MaxValue);
        }
    }

    // ---- 領走 → 對帳 → 結束／歸還（LayerEffectRenderer 專用，都在 Document.SyncRoot 內）----

    /// <summary>領走全部髒區。之後才標的髒區算下一份。</summary>
    internal void Take(EffectJob job)
    {
        lock (_gate)
        {
            (job.TakenAll, job.Taken) = (DirtyAll, Dirty);
            DirtyAll = false;
            Dirty = SKRectI.Empty;
            _running = job;
            _local = job.Local;
            _idle = false;
        }
    }

    /// <summary>
    /// 寫回前對一次帳：算的這段期間又髒了哪裡。回傳 false＝整份都不能用（要看整層的堆疊沒有「波及不到」這回事）。
    /// 只看鄰域的堆疊，<paramref name="stale"/> 以外的格照樣是對的；被波及的格在這份工作裡欠的範圍一併留給下一份，
    /// 不必整層重來。
    /// </summary>
    internal bool Reconcile(EffectJob job, out SKRectI stale)
    {
        stale = SKRectI.Empty;
        lock (_gate)
        {
            if (DirtyAll || (!job.Local && !Dirty.IsEmpty)) return false;
            if (Dirty.IsEmpty) return true;
            stale = LayerEffectRenderer.SnapOutToTiles(Inflated(Dirty, job.Margin));
            Dirty = Union(Dirty, SKRectI.Intersect(Inflated(stale, job.Margin), job.Full ? job.Region : job.Taken));
            // 內容範圍縮了：被波及的格裡，舊範圍留下的外框也還沒清
            if (!job.Region.Contains(LastRegion)) Dirty = Union(Dirty, SKRectI.Intersect(stale, LastRegion));
            return true;
        }
    }

    /// <summary>這份工作結束了（寫回之後呼叫；沒寫回的走 <see cref="GiveBack"/>）。</summary>
    internal void End(EffectJob job)
    {
        lock (_gate) if (_running == job) _running = null;
    }

    /// <summary>
    /// 沒寫回：領走的範圍還回去，不然那一塊永遠沒有人算。已經結束的工作不受影響。
    /// <paramref name="delayMs"/>：算壞了的隔一陣子再試，免得同一個錯一直重來。
    /// </summary>
    internal void GiveBack(EffectJob job, int delayMs = 0)
    {
        lock (_gate)
        {
            if (_running != job) return;
            _running = null;
            DirtyAll |= job.Full;
            Dirty = DirtyAll ? SKRectI.Empty : Union(Dirty, job.Taken);
            if (delayMs > 0) _due = Environment.TickCount64 + delayMs;
        }
    }

    /// <summary>沒有作用中的效果：快取沒意義，之後再開時整層重算。</summary>
    internal void Reset()
    {
        lock (_gate)
        {
            if (_idle) return;
            _idle = true;
            DirtyAll = true;
            Dirty = SKRectI.Empty;
            _running?.Cancel();
        }
        ClearTiles();
        Rendered = false;
        HasLastOffset = false;
    }

    /// <summary>丟掉整份像素。釋放上百 MB 要好幾毫秒，搬到別條執行緒做，不讓握著文件鎖的人等。</summary>
    internal void ClearTiles()
    {
        if (Surface.TileCount == 0) return;
        var old = Surface.Snapshot();
        foreach (var idx in old.Tiles.Keys) Surface.RemoveTile(idx);
        Task.Run(old.Dispose);
    }

    private static SKRectI Inflated(SKRectI rect, int by)
    {
        rect.Inflate(by, by);
        return rect;
    }

    internal static SKRectI Union(SKRectI a, SKRectI b) =>
        a.Width <= 0 || a.Height <= 0 ? b : b.Width <= 0 || b.Height <= 0 ? a : SKRectI.Union(a, b);

    public void Dispose()
    {
        lock (_gate) _running?.Cancel();
        Surface.Dispose();
    }
}
