using MinePainter.Core.Compositing;
using MinePainter.Core.Layers;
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
/// 要重算的理由分兩種記：**像素變了**（髒區）與**堆疊換了**（<see cref="Stack"/> 跟 <see cref="RenderedStack"/> 不一樣）。
/// 正式結果還沒跟上的那段時間（<see cref="IsBehind"/>）畫面先拿預覽頂著：<see cref="PendingAdjustment"/>
/// 由畫面自己套一道色彩濾鏡，其他的看 <see cref="Proxy"/>。正式結果寫回與收掉預覽在同一把鎖裡，
/// 不會有一幀套了兩次或沒套。
///
/// 像素存取一律在 Document.SyncRoot 內。髒區與「誰正在算」另有自己的小鎖：筆刷每一步都在文件鎖外
/// 標髒上層群組。取鎖順序是 SyncRoot → 這把，反過來不行。
/// </summary>
public sealed class LayerEffectCache : IDisposable
{
    public TileSurface Surface { get; internal set; } = new();

    /// <summary>
    /// 已至少完整算過一次（合成器才會拿快取而不是基底像素）。
    /// 關掉的人是要畫面別再看舊的樣子（內容搬走了），舊的預覽也一樣。
    /// </summary>
    public bool Rendered
    {
        get => _rendered;
        internal set
        {
            _rendered = value;
            if (!value) DropProxy();
        }
    }

    /// <summary>現在要的堆疊：開著的那幾條。</summary>
    internal IReadOnlyList<LayerEffect> Stack { get; private set; } = [];

    /// <summary><see cref="Surface"/> 是照哪一份堆疊算的；改回這一份（取消、復原）就不必重算。null＝還沒算過。</summary>
    internal IReadOnlyList<LayerEffect>? RenderedStack { get; private set; }

    /// <summary>正式結果跟上之前先頂著的那張。在 Document.SyncRoot 內讀。</summary>
    public EffectProxy? Proxy { get; private set; }

    /// <summary>正拿這一層試參數的對話框。</summary>
    internal LayerEffectPreview? Preview;

    /// <summary>這是群組的快取。</summary>
    internal bool IsGroup;

    /// <summary>還沒量過的堆疊先當它算一百萬像素要這麼久（毫秒）。</summary>
    private const double UnmeasuredMs = 15;

    /// <summary>這串效果上一次算一百萬像素花了幾毫秒、那次是第幾階。代理照它挑多清楚。</summary>
    internal (double MsPerMegapixel, int Level) Speed = (UnmeasuredMs, 0);

    internal bool DirtyAll = true;
    internal SKRectI Dirty = SKRectI.Empty;      // 圖層座標（原始髒區，不含效果外擴；外擴在取工作時依當時的堆疊算）
    internal SKRectI LastRegion = SKRectI.Empty; // 快取裡現在這份涵蓋的範圍（圖層座標）
    internal bool LastClipped;                   // 上次的範圍被畫布裁掉過（＝這份快取與畫布位置有關）
    internal SKRectI LastCanvas = SKRectI.Empty; // 上次計算時畫布在圖層座標的範圍（只有「位置相關」效果在乎）
    internal SKRectI SeenCanvas;                 // 上次來看時畫布在哪裡、從什麼時候起沒再動過：圖層停住了才照新位置算
    internal long SeenAt;
    internal SKPointI LastOffset;                // 上次計算時的圖層 Offset（物件是 doc 座標，Offset 變了物件在圖層座標就動了）
    internal bool HasLastOffset;

    /// <summary>堆疊連續在變（拖滑桿）時，要停這麼久（毫秒）才開工：途中那些參數沒有人要看結果。</summary>
    private const int QuietMs = 100;

    private readonly object _gate = new();
    private bool _rendered;
    private EffectJob? _running;  // 已領走、還沒寫回的那一份；同一層一次只有一份，不然寫回順序反過來就留下舊像素
    private EffectJob? _sharpening; // 正在補清楚的那張代理
    private bool _local = true;   // 之後的髒區能不能只補波及到的那幾格
    private bool _idle;           // 已經清乾淨、沒有效果要算；每次掃描都會再問一次，別每次都重清
    private bool _mixed;          // 換堆疊只換到一半：畫到一半又髒了的那幾格還是照舊的堆疊算的
    private int _edits;           // 像素變過幾次（也拿來當時戳，見 Mark）
    private int _proxySince;      // 比這個時戳舊的代理都不能看
    private long _due;            // 幾點可以開工（Environment.TickCount64）
    private long _changedAt;      // 上次換堆疊、或整份標髒的時間
    private long? _wrongSince;    // Surface（擺在 Shift）從什麼時候起跟現在的像素對不上；null＝還是對的
    private long _proxyWrongSince; // 手上的代理從什麼時候起跟不上

    /// <summary>
    /// 物件與圖層一起平移了同一個整數向量：物件在圖層座標裡沒動，快取內容沒變 ——
    /// 把基準位移一起帶過去，算繪器才不會誤判「Offset 變了而物件沒跟著動」而整批重算。
    /// 只加這一段，不是設成現在的位置：在這之前圖層自己搬走的那段還沒補算，不能一起蓋掉。
    /// 在 Document.SyncRoot 內呼叫。
    /// </summary>
    internal void FollowOffset(int dx, int dy) => LastOffset = new SKPointI(LastOffset.X + dx, LastOffset.Y + dy);

    /// <summary>還有東西等著算（正在算的那份不算在內）。</summary>
    public bool HasPending
    {
        get { lock (_gate) return PendingLocked; }
    }

    private bool PendingLocked => PixelsDirtyLocked || !Same(_running?.Effects ?? RenderedStack, Stack);

    private bool PixelsDirtyLocked => DirtyAll || !Dirty.IsEmpty;

    /// <summary>
    /// 群組：算好之後整組又搬了多遠（見 <see cref="GroupMotion"/>），重算好之前 <see cref="Surface"/> 要平移這麼多來畫。
    /// 搬完接著改了組裡的什麼，也還是照它擺。在 Document.SyncRoot 內讀。
    /// </summary>
    public SKPointI Shift { get; private set; }

    /// <summary>群組：組裡有一部分在動，算好的那份追不上手，畫面邊動邊看預覽。算到最新就歸零。</summary>
    public bool IsFollowed { get; internal set; }

    /// <summary><see cref="Surface"/> 擺在 <see cref="Shift"/> 就是現在的樣子。跟 <see cref="UpToDate"/> 差在整組剛搬過的也算。</summary>
    public bool IsRight
    {
        get { lock (_gate) return _rendered && _wrongSince == null && Same(RenderedStack, Stack); }
    }

    /// <summary>畫面能拿到的最新那張（預覽，或算好的那份）已經落後現在的像素幾毫秒。在 Document.SyncRoot 內讀。</summary>
    public long LagMs(long now)
    {
        lock (_gate)
            return now - (Proxy is { } proxy ? (proxy.Edits == _edits ? now : _proxyWrongSince) : _wrongSince ?? now);
    }

    /// <summary>
    /// 本來是對的（<see cref="IsRight"/>），整組剛搬了 <paramref name="by"/>、髒區也標好了：跟著平移就還是對的。
    /// 多半還會接著搬，隔一個冷卻才重算 —— 每一步都作廢的話白算。
    /// </summary>
    internal void ShiftBy(SKPointI by)
    {
        DropProxy();
        Shift += by;
        lock (_gate)
        {
            _wrongSince = null;
            _due = Environment.TickCount64 + Compositor.DirtyCoolDownMs;
        }
    }

    /// <summary>
    /// 現在的樣子另外佔住一份（跟這裡共用 tile，呼叫端 Dispose）：之後怎麼重算都影響不到它。
    /// null＝還沒算好、什麼都沒有，或 <paramref name="content"/>（圖層座標）有一截在畫布外沒算到，縮小、搬進來就缺一角。
    /// 在 Document.SyncRoot 內呼叫。
    /// </summary>
    internal TileSurface? Share(SKRectI content, int margin = 0)
    {
        var source = IsRight ? (!LastClipped || LastRegion.Contains(content) ? Surface : null)
            // 剛改完就拖，正式的還在算：原寸的預覽跟它一模一樣
            : HasCurrentProxy && Proxy is { Level: 0 } proxy && proxy.Window.Contains(Inflated(content, margin)) ? proxy.Surface
            : null;
        if (source is not { TileCount: > 0 }) return null;
        var shared = new TileSurface();
        foreach (var (idx, tile) in source.Tiles) shared.RestoreTile(idx, tile);
        return shared;
    }

    /// <summary>
    /// 快取現在就代表這一層的樣子（算過、沒有待處理、也沒有在飛的工作）。
    ///
    /// <see cref="Rendered"/> 只說「至少完整算過一次」，內容搬走之後它仍舊是 true，
    /// 但快取畫的是**舊的**位置。要判斷「畫面可以交還給合成器了嗎」必須用這個 ——
    /// 用 Rendered 的話，物件放開的瞬間會先看到舊的（或空的）那份，就是使用者說的「閃一下」。
    /// </summary>
    public bool UpToDate => Rendered && !Busy;

    /// <summary>
    /// 來源變了、還沒寫進 <see cref="Surface"/> 的範圍（圖層座標，不含效果外擴；正在算的也算在內）。
    /// null＝整份都對不上：沒算過、換了堆疊、像素整片換掉。空的＝都對。
    /// </summary>
    internal SKRectI? Stale
    {
        get
        {
            lock (_gate)
                return !_rendered || DirtyAll || _running is { TakenAll: true } || !Same(RenderedStack, Stack)
                    ? null
                    : Union(Dirty, _running?.Taken ?? SKRectI.Empty);
        }
    }

    /// <summary>
    /// 算好的那份跟不上現在的圖層，畫面該先看預覽了。跟 <see cref="Busy"/> 差在堆疊改回算好的那份時：
    /// 作廢的工作還沒收手，但畫面已經是對的。
    /// </summary>
    internal bool IsBehind => Stale is not { IsEmpty: true };

    /// <summary>還沒算到最新：有東西等著算，或正在算。</summary>
    internal bool Busy
    {
        get { lock (_gate) return _running != null || PendingLocked; }
    }

    /// <summary>有一份已被領走、正在鎖外算。</summary>
    internal bool InFlight
    {
        get { lock (_gate) return _running != null; }
    }

    // ---- 標髒 ----

    /// <summary>
    /// 這一塊的來源變了（圖層座標）。隔一個冷卻才算，跟合成器的 tile 一樣長，手一停兩邊一起補上。
    /// 只看鄰域的堆疊從「第一次變」起算：手不停地塗，效果也一段一段跟上。要整層重算的從「最後一次變」起算：
    /// 太早開工，每一份都是還沒算完就作廢。有代理頂著的時候也一樣：畫面已經跟上了，途中的正式結果沒有人要看。
    /// </summary>
    public void MarkDirty(SKRectI layerRect)
    {
        if (layerRect.Width <= 0 || layerRect.Height <= 0) return;
        lock (_gate)
        {
            if (!_local || !PendingLocked || Proxy != null) _due = Environment.TickCount64 + Compositor.DirtyCoolDownMs;
            if (!DirtyAll) Dirty = Union(Dirty, layerRect);
            Edited();
            if (_running is { } job && (job.Whole || Inflated(Dirty, job.Margin).Contains(job.Write))) job.Cancel();
        }
    }

    /// <summary>
    /// 整份都要重算（像素整片換掉）。單獨一次馬上開工，接連一直變就等它停下來；
    /// 正在算的那份已經沒人要了，當場叫停。
    /// </summary>
    public void MarkAllDirty()
    {
        lock (_gate)
        {
            Postpone();
            DirtyAll = true;
            Dirty = SKRectI.Empty;
            Edited();
            _running?.Cancel();
        }
    }

    /// <summary>像素變了：手上的兩份從現在起都跟不上（早就跟不上的不重新起算）。在 _gate 內呼叫。</summary>
    private void Edited()
    {
        var now = Environment.TickCount64;
        if (Proxy?.Edits == _edits) _proxyWrongSince = now;
        _wrongSince ??= now;
        _edits++;
    }

    /// <summary>
    /// 換堆疊（只給開著的那幾條）。改回已經算好的那份就什麼都不必算，預覽當場收掉；不然跟
    /// <see cref="MarkAllDirty"/> 一樣，一直在變就等它停下來。舊的代理留著，等新的來換。
    /// </summary>
    internal void StackChanged(IReadOnlyList<LayerEffect> stack)
    {
        lock (_gate)
        {
            if (Same(stack, Stack)) return; // 動到的是關著的那幾條
            Postpone();
            if (stack.Count != Stack.Count) Speed = (UnmeasuredMs, 0); // 多一道、少一道就不是同一回事了
            Stack = stack;
            _sharpening?.Cancel();
            if (_running is { } job && !Same(job.Effects, stack)) job.Cancel();
            if (stack.Count == 0) RenderedStack = null;
        }
        if (stack.Count == 0) Rendered = false;
        if (!IsBehind || PendingAdjustment != null) DropProxy();
    }

    private void Postpone()
    {
        var now = Environment.TickCount64;
        _due = now - _changedAt < QuietMs ? now + QuietMs : now;
        _changedAt = now;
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

    // ---- 預覽（都在 Document.SyncRoot 內）----

    /// <summary>
    /// 現在的堆疊只比畫面手上有的多一條整層的色彩調整：套一道色彩濾鏡就是最新的樣子，不必等算好。
    /// OnBase＝濾鏡套在底圖＋物件上；不然是套在算好的那份（前面那幾條的結果）上。null＝不是這種情況。
    /// 群組一律看代理：底圖要先把子層疊起來才有。
    /// </summary>
    public (LayerEffect Entry, bool OnBase)? PendingAdjustment
    {
        get
        {
            if (IsGroup || !IsBehind || Stack is not [.., { Mask: null, Effect: AdjustmentEffect { Adjustment.RequiresPixelPath: false } } last])
                return null;
            if (Stack.Count == 1) return (last, true);
            return Rendered && !_mixed && Same(RenderedStack, Stack.Take(Stack.Count - 1)) ? (last, false) : null;
        }
    }

    /// <summary>
    /// 對話框開著、差的只有堆疊：全解析度的等確定了再算。算好的那份連像素都過時了就照算，
    /// 落地的筆劃、變形的覆疊都在等它。
    /// </summary>
    internal bool IsHeld
    {
        get { lock (_gate) return Preview != null && (!Rendered || !PixelsDirtyLocked); }
    }

    /// <summary>剛換過堆疊的話，再等幾毫秒讓代理先畫：兩邊搶同一批核心，先看到的那張反而慢。</summary>
    internal int ProxyHeadStart(long now) => (int)Math.Clamp(_changedAt + QuietMs - now, 0, QuietMs);

    /// <summary>對話框關了：該算的全解析度馬上開工，不必等手停下來。</summary>
    internal void EndPreview(LayerEffectPreview preview)
    {
        if (Preview != preview) return;
        Preview = null;
        lock (_gate) _due = 0;
    }

    /// <summary>代理照這個數字記下自己畫的是哪一刻的像素。</summary>
    internal int Edits
    {
        get { lock (_gate) return _edits; }
    }

    /// <summary>手上的代理就是現在的像素、現在的堆疊。</summary>
    public bool HasCurrentProxy => Proxy is { } proxy && proxy.Edits == Edits && Same(proxy.Stack, Stack);

    /// <summary>
    /// 換上剛畫好的代理。畫的途中內容又變了照樣換：舊一點總比上一張新，只收最新的話，手不停就一張都看不到。
    /// 正式結果先到了、或裡面還有已經提走的東西（<see cref="Patch"/>）才不要，回傳 false。
    /// </summary>
    internal bool ShowProxy(EffectProxy proxy)
    {
        if (proxy.Edits < _proxySince || !IsBehind || PendingAdjustment != null) return false;
        Proxy?.Surface.Dispose();
        Proxy = proxy;
        lock (_gate) _proxyWrongSince = proxy.TakenAt; // 畫的途中又變了的話
        return true;
    }

    /// <summary>
    /// 蓋一個時戳：之後才讀像素的代理，裡面一定有這一刻之前放回圖層的東西（見 <see cref="ProxyHas"/>）。
    /// 跟放回去同一把鎖，先後都可以。
    /// </summary>
    internal int Mark()
    {
        lock (_gate) return ++_edits;
    }

    /// <summary>手上的代理是不是那個時戳之後畫的。</summary>
    internal bool ProxyHas(int mark) => Proxy is { } proxy && proxy.Edits >= mark;

    /// <summary>代理不能看了，正在畫的那張也是。</summary>
    internal void DropProxy()
    {
        _proxySince = Mark();
        Proxy?.Surface.Dispose();
        Proxy = null;
    }

    /// <summary>
    /// 有東西剛從這一層提走、或剛放回去，畫面正在看的那幾份還是之前的樣子：照遮罩先補上，正確的算好就換掉。
    /// 顏色照那一份套過的調色先調好。
    /// </summary>
    /// <param name="mark">提走、放回去那一刻的時戳。之後畫的代理已經是對的；之前就在畫的那張不要了。</param>
    /// <param name="mask">null＝<paramref name="clip"/> 整塊。</param>
    /// <param name="clip">只動這個範圍（跟遮罩一樣是文件座標）。</param>
    internal void Patch(int mark, SKPointI offset, MaskSurface? mask, SKRectI clip, SKColor color, SKBlendMode blend)
    {
        if (Rendered) MaskPainter.Paint(Surface, offset, mask, clip, LayerColors.Recolor(RenderedStack ?? [], color), blend);
        _proxySince = Math.Max(_proxySince, mark);
        if (Proxy is not { } proxy || proxy.Edits >= mark) return;
        var window = proxy.Window;
        window.Offset(offset.X, offset.Y);
        MaskPainter.Paint(proxy.Surface, offset, mask, SKRectI.Intersect(clip, window),
            LayerColors.Recolor(proxy.Stack, color), blend, proxy.Level);
    }

    /// <summary>
    /// 剛放回圖層的東西，算好的那份裡還沒有，也沒有覆疊頂著：算好之前先看沒套效果的像素，
    /// 寧可少一圈外框，也不要整塊不見。在 Document.SyncRoot 內呼叫。
    /// 只是換了堆疊的話內容都在，不能關：堆疊改回去就沒有東西記著還要算，從此沒有人再打開它。
    /// </summary>
    public void ShowPlain()
    {
        lock (_gate)
            if (!PixelsDirtyLocked && _running is null or { TakenAll: false, Taken.IsEmpty: true }) return;
        Rendered = false;
    }

    /// <summary>
    /// 用第 <paramref name="level"/> 階算這麼多像素（原寸的）大概要幾毫秒；再小的一塊也有固定的開銷。
    /// 比量到的那次清楚就往壞處估：半徑也跟著變大，有的效果一階慢十六倍 —— 估得太樂觀，拖滑桿時會一張清楚一張糊。
    /// </summary>
    internal double EstimateMs(double pixels, int level)
    {
        lock (_gate)
            return Speed.MsPerMegapixel * (pixels / (1 << 2 * level) / 1e6 + .1) * (1 << 2 * Math.Max(0, Speed.Level - level));
    }

    internal void Measured(SKRectI area, int level, TimeSpan took)
    {
        lock (_gate) Speed = (took.TotalMilliseconds / ((double)area.Width * area.Height / 1e6 + .1), level);
    }

    /// <summary>這份工作只是把粗的代理補清楚：參數再動就不值得算完，會被叫停。null＝補完了。</summary>
    internal void Sharpen(EffectJob? job)
    {
        lock (_gate) _sharpening = job;
    }

    // ---- 領走 → 對帳 → 結束／歸還（LayerEffectRenderer 專用，都在 Document.SyncRoot 內）----

    /// <summary>領走全部髒區。之後才標的髒區算下一份。</summary>
    internal void Take(EffectJob job)
    {
        lock (_gate)
        {
            (job.TakenAll, job.Taken) = (DirtyAll, Dirty);
            job.Restacked = !Same(RenderedStack, job.Effects);
            // 畫面正拿快取那份再套一道濾鏡、或整份平移著看：先換好的那幾格就會套到兩次、擺到兩處。其他時候換堆疊
            // 也是一格一格換 —— 接著畫的每一筆都把整份叫停的話，手不停就一直看不到新的效果，還每一筆都從頭算一次整層
            job.Whole = !job.Local || Shift != SKPointI.Empty || PendingAdjustment is { OnBase: false };
            DirtyAll = false;
            Dirty = SKRectI.Empty;
            _running = job;
            _local = !job.Whole;
            _idle = false;
        }
    }

    /// <summary>
    /// 寫回前對一次帳：算的這段期間堆疊又換了沒、又髒了哪裡。回傳 false＝整份都不能用（<see cref="EffectJob.Whole"/>
    /// 沒有「波及不到」這回事）。其餘的，<paramref name="stale"/> 以外的格照樣是對的；被波及的格在這份工作裡欠的範圍
    /// 一併留給下一份，不必整層重來。
    /// </summary>
    internal bool Reconcile(EffectJob job, out SKRectI stale)
    {
        stale = SKRectI.Empty;
        lock (_gate)
        {
            if (DirtyAll || !Same(job.Effects, Stack) || (job.Whole && !Dirty.IsEmpty)) return false;
            if (Dirty.IsEmpty) return true;
            stale = LayerEffectRenderer.SnapOutToTiles(Inflated(Dirty, job.Margin));
            Dirty = Union(Dirty, SKRectI.Intersect(Inflated(stale, job.Margin), job.Full ? job.Region : job.Taken));
            // 內容範圍縮了：被波及的格裡，舊範圍留下的外框也還沒清
            if (!job.Region.Contains(LastRegion)) Dirty = Union(Dirty, SKRectI.Intersect(stale, LastRegion));
            return true;
        }
    }

    /// <summary>
    /// 這份工作寫回了（沒寫回的走 <see cref="GiveBack"/>）。<paramref name="complete"/>＝一格都沒漏：
    /// 從這一刻起畫面看快取這份，預覽同時收掉。
    /// </summary>
    internal void End(EffectJob job, bool complete)
    {
        lock (_gate)
        {
            if (_running == job) _running = null;
            _local = job.Local;
            _mixed = !complete && (_mixed || job.Restacked);
            RenderedStack = job.Effects;
            if (complete && !PixelsDirtyLocked) _wrongSince = null; // 群組會在文件鎖外被標髒，可能剛好又變了
        }
        if (!complete) return;
        (Rendered, Shift, IsFollowed) = (true, SKPointI.Empty, false);
        DropProxy();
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
            DirtyAll |= job.TakenAll;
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
            RenderedStack = null;
            _running?.Cancel();
        }
        ClearTiles();
        Rendered = false;
        HasLastOffset = false;
    }

    /// <summary>拿別人算好的那份來用（tile 共用），連同它是照哪份堆疊算的。</summary>
    internal void CopyResultFrom(LayerEffectCache other)
    {
        foreach (var (idx, tile) in other.Surface.Tiles) Surface.RestoreTile(idx, tile);
        (_rendered, RenderedStack, Shift, _wrongSince) = (other._rendered, other.RenderedStack, other.Shift, other._wrongSince);
    }

    /// <summary>
    /// 跟草稿對調堆疊與算好的那份（見 <see cref="LayerNode.SwapContent"/>），兩者要一起走：畫面靠它們知道還差哪一條。
    /// </summary>
    internal void SwapWith(LayerEffectCache draft)
    {
        (Surface, draft.Surface) = (draft.Surface, Surface);
        (_rendered, draft._rendered) = (draft._rendered, _rendered);
        (RenderedStack, draft.RenderedStack) = (draft.RenderedStack, RenderedStack);
        (Stack, draft.Stack) = (draft.Stack, Stack);
        (Shift, draft.Shift) = (draft.Shift, Shift);
        MarkAllDirty();
        DropProxy(); // 換上來的那份比它新
    }

    /// <summary>丟掉整份像素。釋放上百 MB 要好幾毫秒，搬到別條執行緒做，不讓握著文件鎖的人等。</summary>
    internal void ClearTiles()
    {
        if (Surface.TileCount == 0) return;
        var old = Surface.Snapshot();
        foreach (var idx in old.Tiles.Keys) Surface.RemoveTile(idx);
        Task.Run(old.Dispose);
    }

    /// <summary>逐條比內容：取消、復原給的是另一份清單，參數一樣就是同一個堆疊。</summary>
    private static bool Same(IEnumerable<LayerEffect>? a, IEnumerable<LayerEffect>? b) =>
        ReferenceEquals(a, b) || (a ?? []).SequenceEqual(b ?? []);

    internal static SKRectI Inflated(SKRectI rect, int by)
    {
        rect.Inflate(by, by);
        return rect;
    }

    internal static SKRectI Union(SKRectI a, SKRectI b) =>
        a.Width <= 0 || a.Height <= 0 ? b : b.Width <= 0 || b.Height <= 0 ? a : SKRectI.Union(a, b);

    public void Dispose()
    {
        lock (_gate)
        {
            _running?.Cancel();
            _sharpening?.Cancel();
        }
        DropProxy();
        Surface.Dispose();
    }
}
