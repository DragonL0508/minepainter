using System.Collections.Concurrent;
using MinePainter.Core.Compositing;
using SkiaSharp;

namespace MinePainter.Core.Tiles;

/// <summary>
/// 稀疏 tile 圖：只有非透明區域佔記憶體。
///
/// 內容的讀寫由 Document.SyncRoot 保護（Snapshot 也須在鎖內取）；容器本身是
/// ConcurrentDictionary，因為合成器持著 SyncRoot 時會分派多個執行緒同時合成不同的格
/// （見 Compositor.RenderBatch）——「不同的格」彼此不重疊，容器不炸就夠了。
/// </summary>
public sealed class TileSurface : IDisposable
{
    private readonly TilePool _pool;
    private readonly ConcurrentDictionary<TileIndex, Tile> _tiles = new();
    private readonly object _exactGate = new();

    // ExactContentBounds 的快取鍵：任何取得寫入權的操作都會 +1。
    // 注意這追蹤的是「取得寫入權」而非實際寫入 —— 持有 GetTileForWrite 回傳的 tile
    // 之後再改像素不會再 +1；實務上每一批寫入都會重新走 GetTileForWrite（COW 檢查需要）。
    private int _revision;
    private (int Revision, SKRectI Bounds) _exactCache = (-1, SKRectI.Empty);

    public TileSurface(TilePool? pool = null) => _pool = pool ?? TilePool.Shared;

    public int TileCount => _tiles.Count;
    public IReadOnlyDictionary<TileIndex, Tile> Tiles => _tiles;

    /// <summary>
    /// 這張表面多佔的記憶體：<paramref name="live"/>（圖層上那張）同一格是同一塊的不算，其餘照持有人數平分
    /// （見 <see cref="Tile.CostShare"/>）。
    /// </summary>
    public long CostBeyond(TileSurface? live)
    {
        long total = 0;
        foreach (var (idx, tile) in _tiles)
            if (!ReferenceEquals(tile, live?.GetTileForRead(idx))) total += tile.CostShare;
        return total;
    }

    /// <summary>
    /// 寫入版本號。<see cref="Layers.LayerPixelSource"/> 靠它判斷「這層像素從那次變形之後
    /// 有沒有被別的編輯改過」—— 變了就代表原始高清那份對不上目前的圖層，該作廢。
    /// </summary>
    public int Revision => Volatile.Read(ref _revision);

    /// <summary>tile 粒度的內容邊界（文件像素座標）；無內容回傳 Empty。</summary>
    public SKRectI ContentBounds
    {
        get
        {
            if (_tiles.Count == 0) return SKRectI.Empty;
            int l = int.MaxValue, t = int.MaxValue, r = int.MinValue, b = int.MinValue;
            foreach (var idx in _tiles.Keys)
            {
                l = Math.Min(l, idx.X * Tile.Size);
                t = Math.Min(t, idx.Y * Tile.Size);
                r = Math.Max(r, (idx.X + 1) * Tile.Size);
                b = Math.Max(b, (idx.Y + 1) * Tile.Size);
            }
            return new SKRectI(l, t, r, b);
        }
    }

    /// <summary>
    /// 逐像素掃出的精確內容邊界（文件像素座標）；無內容回傳 Empty。
    /// <see cref="ContentBounds"/> 是 tile 對齊的保守外擴，夠用於失效與重繪；
    /// 要顯示給使用者（圖層內容框）或做「裁切至內容」時才用這個。
    /// 結果按寫入版本快取 —— 內容沒變時重複呼叫是 O(1)，移動工具每次重算把手框都會經過這裡。
    /// </summary>
    public unsafe SKRectI ExactContentBounds()
    {
        var revision = Volatile.Read(ref _revision);
        lock (_exactGate)
        {
            if (_exactCache.Revision == revision) return _exactCache.Bounds;
        }

        int l = int.MaxValue, t = int.MaxValue, r = int.MinValue, b = int.MinValue;

        foreach (var (idx, tile) in _tiles)
        {
            var origin = idx.ToPixelRect();
            var p = (uint*)tile.Pixels;

            for (var y = 0; y < Tile.Size; y++)
            {
                var row = new ReadOnlySpan<uint>(p + y * Tile.Size, Tile.Size);
                var rowLeft = row.IndexOfAnyExcept(0u); // premultiplied：全零 = 全透明
                if (rowLeft < 0) continue;
                var rowRight = row.LastIndexOfAnyExcept(0u);

                l = Math.Min(l, origin.Left + rowLeft);
                r = Math.Max(r, origin.Left + rowRight + 1);
                t = Math.Min(t, origin.Top + y);
                b = Math.Max(b, origin.Top + y + 1);
            }
        }

        var result = l == int.MaxValue ? SKRectI.Empty : new SKRectI(l, t, r, b);
        lock (_exactGate) _exactCache = (revision, result);
        return result;
    }

    /// <summary>讀取用；null = 該格全透明。</summary>
    public Tile? GetTileForRead(TileIndex idx) => _tiles.GetValueOrDefault(idx);

    /// <summary>寫入用：缺格就建零 tile；共享中（快照持有）就先 Clone —— COW 核心。</summary>
    public Tile GetTileForWrite(TileIndex idx)
    {
        Interlocked.Increment(ref _revision);
        if (!_tiles.TryGetValue(idx, out var tile))
        {
            tile = Tile.Rent(_pool);
            _tiles[idx] = tile;
        }
        else if (tile.IsShared)
        {
            var clone = tile.Clone(_pool);
            tile.Release();
            _tiles[idx] = clone;
            tile = clone;
        }
        tile.BumpVersion(); // 顯示端的 GPU 貼圖快取靠這個知道要不要重傳
        return tile;
    }

    /// <summary>
    /// 整格都會被寫滿時用：不清零，共享中也不複製舊內容（那 256 KB 馬上就被蓋掉）。
    /// 呼叫端必須寫滿 65,536 個像素 —— 漏寫的地方會露出池子裡上一個使用者的像素。
    /// </summary>
    public Tile GetTileForOverwrite(TileIndex idx)
    {
        Interlocked.Increment(ref _revision);
        if (_tiles.TryGetValue(idx, out var tile) && !tile.IsShared)
        {
            tile.BumpVersion();
            return tile;
        }
        var fresh = Tile.Rent(_pool, zeroed: false); // 新的 tile 自帶新版本號
        _tiles[idx] = fresh;
        tile?.Release();
        return fresh;
    }

    /// <summary>移除並釋放一格（例如 commit 後發現全透明）。</summary>
    public void RemoveTile(TileIndex idx)
    {
        if (_tiles.TryRemove(idx, out var tile))
        {
            Interlocked.Increment(ref _revision);
            tile.Release();
        }
    }

    /// <summary>把 <paramref name="keep"/> 以外的像素清成透明；整格都在外面的直接移除，整格在裡面的不碰。</summary>
    public unsafe void ClearOutside(SKRectI keep)
    {
        foreach (var idx in _tiles.Keys)
        {
            var tileRect = idx.ToPixelRect();
            var inter = SKRectI.Intersect(tileRect, keep);
            if (inter.Width <= 0 || inter.Height <= 0)
            {
                RemoveTile(idx);
                continue;
            }
            if (inter == tileRect) continue;
            var tile = GetTileForWrite(idx);
            var px = (uint*)tile.Pixels;
            for (var y = tileRect.Top; y < tileRect.Bottom; y++)
            {
                var row = new Span<uint>(px + (y - tileRect.Top) * Tile.Size, Tile.Size);
                if (y < inter.Top || y >= inter.Bottom)
                {
                    row.Clear();
                    continue;
                }
                row[..(inter.Left - tileRect.Left)].Clear();
                row[(inter.Right - tileRect.Left)..].Clear();
            }
            if (tile.IsBlank()) RemoveTile(idx);
        }
    }

    /// <summary>對所有 tile AddRef 的 O(tile 數) 快照。呼叫者用畢須 Dispose。</summary>
    public TileSnapshot Snapshot()
    {
        var dict = new Dictionary<TileIndex, Tile>(_tiles.Count);
        foreach (var (idx, tile) in _tiles)
        {
            tile.AddRef();
            dict[idx] = tile;
        }
        return new TileSnapshot(dict);
    }

    /// <summary>只快照與 rect 相交的格。</summary>
    public TileSnapshot Snapshot(SKRectI rect)
    {
        var dict = new Dictionary<TileIndex, Tile>();
        foreach (var idx in TileIndex.CoveringRect(rect))
        {
            if (_tiles.TryGetValue(idx, out var tile))
            {
                tile.AddRef();
                dict[idx] = tile;
            }
        }
        return new TileSnapshot(dict);
    }

    /// <summary>
    /// 讓這一格指向既有的 tile（undo／redo 裝回快照、複製圖層共用像素）：不複製，誰先寫誰才複製。
    ///
    /// 不換版本號：號碼全域唯一、共享中的 tile 又不可能被就地改寫，同一個號碼一定是同一份內容。
    /// 換了反而害到別人 —— 純色底的每一格是同一個 tile，還原其中一格會讓整張圖的貼圖全部重傳。
    /// </summary>
    public void RestoreTile(TileIndex idx, Tile? tile)
    {
        Interlocked.Increment(ref _revision);
        tile?.AddRef(); // 先佔住再放舊的：兩者可能是同一格
        if (_tiles.TryRemove(idx, out var old)) old.Release();
        if (tile != null) _tiles[idx] = tile;
    }

    /// <summary>
    /// 對範圍碰到的每一格做一件事，格數多就分給合成執行緒（單執行緒搬 144 MB 要 40 ms 以上）。
    /// 呼叫端握著 Document.SyncRoot，所以 body 絕不能取鎖；格與格不重疊，容器可以同時寫。
    /// </summary>
    private static void ForEachCell(SKRectI rect, Action<TileIndex> body)
    {
        if (rect.Width <= 0 || rect.Height <= 0) return;
        var first = TileIndex.FromPixel(rect.Left, rect.Top);
        var last = TileIndex.FromPixel(rect.Right - 1, rect.Bottom - 1);
        var columns = last.X - first.X + 1;
        CompositeWorkers.Run(columns * (last.Y - first.Y + 1),
            i => body(new TileIndex(first.X + i % columns, first.Y + i / columns)));
    }

    /// <summary>把範圍內的像素抄到一塊連續的緩衝（premul BGRA），沒有 tile 的地方寫 0。</summary>
    public unsafe void CopyTo(SKRectI rect, IntPtr destination, int rowBytes) => ForEachCell(rect, idx =>
    {
        var tileRect = idx.ToPixelRect();
        var inter = SKRectI.Intersect(tileRect, rect);
        var tile = GetTileForRead(idx);
        for (var y = inter.Top; y < inter.Bottom; y++)
        {
            var dst = new Span<uint>(
                (byte*)destination + (long)(y - rect.Top) * rowBytes + (inter.Left - rect.Left) * 4L, inter.Width);
            if (tile == null) dst.Clear();
            else new ReadOnlySpan<uint>((uint*)tile.Pixels + (y - tileRect.Top) * Tile.Size + (inter.Left - tileRect.Left), inter.Width)
                .CopyTo(dst);
        }
    });

    /// <summary>把範圍內的像素做成一張影像。點陣圖標成不可變，影像直接接手那塊記憶體，不再複製一次。</summary>
    public SKImage ToImage(SKRectI rect)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(rect.Width, rect.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        CopyTo(rect, bitmap.GetPixels(), bitmap.RowBytes);
        bitmap.SetImmutable();
        return SKImage.FromBitmap(bitmap);
    }

    /// <summary>
    /// 從 SKPixmap 匯入像素，寫到 destPos 起（BGRA、RGBA 都收，非 premul 的順便轉）。
    /// 來源整塊透明的格子不留 tile：稀疏圖層存檔再打開、匯入透明底的大圖，都不該多佔記憶體。
    /// </summary>
    public void CopyFrom(SKPixmap src, SKPointI destPos)
    {
        if (src.ColorType is not (SKColorType.Bgra8888 or SKColorType.Rgba8888))
            throw new ArgumentException($"來源必須是 Bgra8888 或 Rgba8888，實際為 {src.ColorType}");

        var destRect = SKRectI.Create(destPos.X, destPos.Y, src.Width, src.Height);
        ForEachCell(destRect, idx =>
        {
            var tileRect = idx.ToPixelRect();
            var inter = SKRectI.Intersect(tileRect, destRect);
            var from = new SKPointI(inter.Left - destPos.X, inter.Top - destPos.Y);
            if ((inter == tileRect || !_tiles.ContainsKey(idx)) && IsBlank(src, from, inter.Size))
            {
                RemoveTile(idx);
                return;
            }

            var tile = inter == tileRect ? GetTileForOverwrite(idx) : GetTileForWrite(idx);
            var to = tile.Pixels + (inter.Top - tileRect.Top) * Tile.RowBytes + (inter.Left - tileRect.Left) * 4;
            if (!src.ReadPixels(Tile.Info.WithSize(inter.Size), to, Tile.RowBytes, from.X, from.Y))
                throw new InvalidOperationException("像素格式轉換失敗");
        });
    }

    private static unsafe bool IsBlank(SKPixmap src, SKPointI from, SKSizeI size)
    {
        var first = (byte*)src.GetPixels() + from.X * 4L;
        for (var y = from.Y; y < from.Y + size.Height; y++)
            if (new ReadOnlySpan<uint>(first + (long)y * src.RowBytes, size.Width).ContainsAnyExcept(0u)) return false;
        return true;
    }

    /// <summary>以純色填滿矩形（premul 寫入）。整格填滿的那些共用同一個 tile：3600 萬像素的底色只佔 256 KB，畫到哪格才分家。</summary>
    public void Fill(SKRectI rect, SKColor color)
    {
        var premul = SKPreMultipliedColor(color);
        Tile? solid = null;
        foreach (var idx in TileIndex.CoveringRect(rect))
        {
            var tileRect = idx.ToPixelRect();
            var inter = SKRectI.Intersect(tileRect, rect);
            if (inter.Width <= 0 || inter.Height <= 0) continue;

            if (inter == tileRect)
            {
                if (solid == null)
                {
                    solid = Tile.Rent(_pool, zeroed: false);
                    unsafe { new Span<uint>((void*)solid.Pixels, Tile.Size * Tile.Size).Fill(premul); }
                }
                RestoreTile(idx, solid);
                continue;
            }

            var tile = GetTileForWrite(idx);
            unsafe
            {
                var basePtr = (uint*)tile.Pixels;
                for (var y = inter.Top; y < inter.Bottom; y++)
                {
                    var row = basePtr + (y - tileRect.Top) * Tile.Size + (inter.Left - tileRect.Left);
                    new Span<uint>(row, inter.Width).Fill(premul);
                }
            }
        }
        solid?.Release(); // 各格各握一份，這裡放掉自己那份
    }

    private static uint SKPreMultipliedColor(SKColor c)
    {
        uint a = c.Alpha;
        uint r = (uint)(c.Red * a / 255);
        uint g = (uint)(c.Green * a / 255);
        uint b = (uint)(c.Blue * a / 255);
        return (a << 24) | (r << 16) | (g << 8) | b; // BGRA 記憶體序 = ARGB little-endian
    }

    public void Dispose()
    {
        foreach (var tile in _tiles.Values) tile.Release();
        _tiles.Clear();
    }
}

/// <summary>TileSurface 的引用式快照；Dispose 釋放所有引用。</summary>
public sealed class TileSnapshot : IDisposable
{
    private readonly Dictionary<TileIndex, Tile> _tiles;
    private bool _disposed;

    internal TileSnapshot(Dictionary<TileIndex, Tile> tiles) => _tiles = tiles;

    public IReadOnlyDictionary<TileIndex, Tile> Tiles => _tiles;

    public Tile? GetTile(TileIndex idx) => _tiles.GetValueOrDefault(idx);

    /// <summary>估算持有的記憶體（未去重共享）。</summary>
    public long MemoryCost => (long)_tiles.Count * Tile.BytesPerTile;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var tile in _tiles.Values) tile.Release();
        _tiles.Clear();
    }
}
