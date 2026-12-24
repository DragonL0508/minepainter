using System.Collections.Concurrent;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.Compositing;

// 合成快取的記憶體：預算、淘汰、退役影像的延後釋放
public sealed partial class Compositor
{
    private readonly ConcurrentDictionary<TileIndex, SKImage?> _cache = new();

    /// <summary>每格最後被用到的時間戳（LRU 淘汰用；全透明的格不計，它們不佔像素記憶體）。</summary>
    private readonly ConcurrentDictionary<TileIndex, long> _touch = new();
    private long _touchClock;

    private readonly ConcurrentQueue<(long Gen, SKImage Image)> _retired = new();
    private long _collectGen;

    /// <summary>診斷：目前快取著的 tile 數（含全透明格 —— 那些不佔像素記憶體）。</summary>
    public int CachedTileCount => _cache.Count;

    /// <summary>診斷：合成快取實際佔的像素記憶體（bytes）。</summary>
    public long CachedBytes => (long)_imageTiles * Tile.BytesPerTile;

    private int _imageTiles; // 非透明（＝真的佔記憶體）的格數

    /// <summary>診斷：累計因為超出預算被淘汰的格數。</summary>
    public long EvictedTiles => Interlocked.Read(ref _evicted);

    private long _evicted;

    /// <summary>
    /// 合成快取的記憶體預算（bytes）。GEGL 的 tile-cache 預設吃一半的 RAM 並在超出時淘汰／落盤；
    /// 我們的快取是純加速結構（丟了就重算），所以只淘汰、不落盤。
    /// 超出時從「看不到的格」裡挑最久沒用到的丟（可見範圍永遠留著，否則畫面會自己閃）。
    /// </summary>
    public long CacheBudgetBytes
    {
        get => _cacheBudgetBytes;
        set
        {
            _cacheBudgetBytes = value;
            TrimCache(); // 調小了要立刻生效，不能等下一批合成（可能永遠不會再有）
        }
    }

    private long _cacheBudgetBytes = DefaultBudgetBytes;

    /// <summary>預設預算：實體記憶體的 1/8，夾在 64 MB ~ 512 MB 之間。</summary>
    public static long DefaultBudgetBytes { get; } = ComputeDefaultBudget();

    private static long ComputeDefaultBudget()
    {
        long total;
        try
        {
            total = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        }
        catch
        {
            total = 0;
        }
        if (total <= 0) total = 8L * 1024 * 1024 * 1024;
        return Math.Clamp(total / 8, 64L * 1024 * 1024, 512L * 1024 * 1024);
    }

    /// <summary>丟掉整份快取的影像；<paramref name="retire"/> 決定由誰延後釋放。</summary>
    private void DropImages(Action<SKImage> retire)
    {
        foreach (var key in _cache.Keys)
        {
            if (_cache.TryRemove(key, out var img) && img != null)
            {
                Interlocked.Decrement(ref _imageTiles);
                retire(img);
            }
        }
        _touch.Clear();
    }

    /// <summary>群組快取的像素也還回去（自行取 Document.SyncRoot）。</summary>
    private void ReleaseGroupCaches()
    {
        lock (_document.SyncRoot)
        {
            foreach (var group in _document.Descendants().OfType<GroupLayer>()) group.Cache.Release();
            _document.Root.Cache.Release();
        }
    }

    /// <summary>
    /// 交一張不再使用的影像給退役佇列延後釋放。
    /// render thread 這一幀可能還在畫它 —— 就地 Dispose 會撞上。
    /// </summary>
    public void Retire(SKImage image) => _retired.Enqueue((Volatile.Read(ref _collectGen), image));

    /// <summary>render thread 每幀呼叫：釋放退役超過兩代的影像。</summary>
    public void CollectRetired()
    {
        var gen = Interlocked.Increment(ref _collectGen);
        while (_retired.TryPeek(out var entry) && entry.Gen <= gen - 3)
        {
            if (_retired.TryDequeue(out entry)) entry.Image.Dispose();
        }
    }

    // ---- 全域退役佇列（背景分頁用）----
    //
    // 切到背景的分頁自己沒有幀，收不了自己的退役佇列；但它交出來的影像 render thread
    // 這一幀可能還在畫（切換的瞬間）。所以改交給全域佇列，由「目前正在畫的那個」畫布
    // 每幀順手收 —— 同樣是延後三代才真的 Dispose。

    private static readonly ConcurrentQueue<(long Gen, SKImage Image)> GlobalRetired = new();
    private static long _globalGen;

    private static void RetireGlobal(SKImage image) =>
        GlobalRetired.Enqueue((Interlocked.Read(ref _globalGen), image));

    /// <summary>render thread 每幀呼叫（與 <see cref="CollectRetired"/> 同一處）。</summary>
    public static void CollectGlobalRetired()
    {
        var gen = Interlocked.Increment(ref _globalGen);
        while (GlobalRetired.TryPeek(out var entry) && entry.Gen <= gen - 3)
        {
            if (GlobalRetired.TryDequeue(out entry)) entry.Image.Dispose();
        }
    }

    /// <summary>
    /// 超出預算就淘汰：從「這一刻看不到的格」裡挑最久沒被用到的丟掉，直到回到預算內。
    /// 可見範圍一律留著 —— 丟了它畫面下一幀就會缺格。
    /// 丟掉的格只是加速結構，之後有人要就重新排隊合成。
    /// </summary>
    private void TrimCache()
    {
        var budget = _cacheBudgetBytes;
        if (budget <= 0 || CachedBytes <= budget) return;

        var visible = _visibleTiles;
        var target = (long)(budget * 0.9); // 一次多丟一點，免得每合成一格就淘汰一次

        var candidates = new List<(long Touch, TileIndex Idx)>();
        foreach (var (idx, img) in _cache)
        {
            if (img == null) continue;
            if (idx.X >= visible.Left && idx.X <= visible.Right &&
                idx.Y >= visible.Top && idx.Y <= visible.Bottom) continue;
            candidates.Add((_touch.TryGetValue(idx, out var t) ? t : 0, idx));
        }
        if (candidates.Count == 0) return;

        candidates.Sort(static (a, b) => a.Touch.CompareTo(b.Touch));
        foreach (var (_, idx) in candidates)
        {
            if (CachedBytes <= target) break;
            if (!_cache.TryRemove(idx, out var img)) continue; // 別的 worker 剛換掉或丟掉這格：計數歸它減
            _touch.TryRemove(idx, out _);
            if (img == null) continue;
            Interlocked.Decrement(ref _imageTiles);
            Interlocked.Increment(ref _evicted);
            _retired.Enqueue((Volatile.Read(ref _collectGen), img));
        }
    }
}
