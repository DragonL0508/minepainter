using MinePainter.Core.Compositing;
using SkiaSharp;

namespace MinePainter.Core.Tiles;

/// <summary>
/// 一張圖重取樣之後的一格格 tile，還沒裝進圖層：變形蓋章、浮動內容落地、開檔重建縮放結果共用這一條。
/// 沒有縮放的落地用 <see cref="Copy"/>；要重取樣的（<see cref="Render"/>）快在兩件事：
/// 1. 縮小時 Skia 會先替來源建一串 mip（約來源的 1/3 大）放進資源快取，而快取預設只有 32 MB。
///    放不下就每畫一格重建一次 —— 8000×4501 是 48 MB 乘上幾百格，蓋一次章 6.6 秒。
///    先把上限拉到放得下，再讓第一格把它建好，其餘各格沿用。
/// 2. 格與格互不相干，算的時候不碰圖層也不取鎖，可以分給所有核心；
///    圖層只在最後換指標（<see cref="LandOn"/>）那一下才需要 Document.SyncRoot。
/// </summary>
internal sealed class TileStamp : IDisposable
{
    /// <summary>一次最多幾格（26 萬像素見方）。再大只會是手滑，光是登記格子的陣列就能把記憶體吃光。</summary>
    private const long MaxCells = 1 << 20;

    private const string TooLarge = "記憶體不夠算這麼大的圖";

    private readonly TileIndex _first;
    private readonly int _columns;
    private readonly int _rows;
    private readonly Tile?[] _tiles; // 逐列；null＝這一格全透明

    private TileStamp(SKRectI rect)
    {
        _first = TileIndex.FromPixel(rect.Left, rect.Top);
        var last = TileIndex.FromPixel(rect.Right - 1, rect.Bottom - 1);
        _columns = last.X - _first.X + 1;
        _rows = last.Y - _first.Y + 1;
        if ((long)_columns * _rows > MaxCells) throw new InsufficientMemoryException(TooLarge);
        _tiles = new Tile?[_columns * _rows];
    }

    private TileIndex IndexOf(int cell) => new(_first.X + cell % _columns, _first.Y + cell / _columns);

    /// <summary>
    /// 算出 <paramref name="rect"/>（圖層座標，不可為空）碰到的每一格。
    /// **不要握著 Document.SyncRoot 呼叫**：這裡等的是 ThreadPool，池子裡若有人在等同一把鎖，整個行程就卡死。
    /// </summary>
    /// <param name="source">要取樣的圖（這裡只用它的大小決定快取要多大）。</param>
    /// <param name="draw">畫一格；canvas 已平移成圖層座標，多條執行緒會同時呼叫。</param>
    /// <param name="under">疊在哪些內容上面（浮動內容落地）；省略＝從透明開始。</param>
    /// <param name="budgetBytes">
    /// 算出來的格子最多佔多少，超過就丟 <see cref="InsufficientMemoryException"/>。手拉的大小沒有上限，一定要給；
    /// 開檔重建存好的內容不給 —— 記憶體吃緊頂多慢，不能讓整份檔案打不開。
    /// </param>
    public static TileStamp Render(SKImage source, SKRectI rect, Action<SKCanvas> draw,
        TileSnapshot? under = null, long budgetBytes = long.MaxValue, CancellationToken cancel = default)
    {
        // 上限只增不減（圖釋放時它的 mip 會跟著走）；多要的 16 MB 給字形遮罩、漸層這些本來就住在裡面的東西
        var need = (long)source.Width * source.Height * 4 / 3 + (16L << 20);
        if (SKGraphics.GetResourceCacheTotalByteLimit() < need) SKGraphics.SetResourceCacheTotalByteLimit(need);

        var stamp = new TileStamp(rect);
        try
        {
            // 正中央那格先單獨畫：它一定碰得到圖，mip 由它建好。一起開跑的話每條執行緒會各建一份 48 MB
            var center = stamp._rows / 2 * stamp._columns + stamp._columns / 2;
            stamp.RenderCell(center, draw, under);
            // 真的有東西的格子才佔記憶體。裝不下就停手：硬做的話整台電腦會一起慢到不能用，最後多半還是失敗
            var budget = budgetBytes / Tile.BytesPerTile;
            long kept = 0;
            Parallel.For(0, stamp._tiles.Length, BackgroundCores(cancel), (cell, loop) =>
            {
                if (cell == center) return;
                stamp.RenderCell(cell, draw, under);
                if (stamp._tiles[cell] != null && Interlocked.Increment(ref kept) > budget) loop.Stop();
            });
            if (kept > budget) throw new InsufficientMemoryException(TooLarge);
            return stamp;
        }
        catch
        {
            stamp.Dispose(); // Parallel.For 丟例外之前已經等所有執行緒收工，不會有人還在寫
            throw;
        }
    }

    /// <summary>
    /// 沒有縮放、對齊整數格的落地：不必取樣，像素抄過去就好。不透明的疊上去＝照抄、全透明的疊上去＝原樣，
    /// 都與 SrcOver 逐位元相同；只有半透明、底下又有東西的格才真的混合。不可握著 Document.SyncRoot 呼叫。
    /// </summary>
    /// <param name="source">premul BGRA。</param>
    /// <param name="at"><paramref name="source"/> 左上角的圖層座標。</param>
    /// <param name="draw">把同一張圖畫上去（要混合的格用），canvas 已平移成圖層座標，多條執行緒會同時呼叫。</param>
    public static TileStamp Copy(SKPixmap source, SKPointI at, TileSnapshot under, Action<SKCanvas> draw,
        CancellationToken cancel = default)
    {
        var rect = SKRectI.Create(at.X, at.Y, source.Width, source.Height);
        var pixels = source.GetPixels();
        var stride = source.RowBytes;
        var stamp = new TileStamp(rect);
        try
        {
            Parallel.For(0, stamp._tiles.Length, BackgroundCores(cancel),
                cell => stamp.CopyCell(cell, pixels, stride, rect, under, draw));
            return stamp;
        }
        catch
        {
            stamp.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 沒有握著文件鎖、把像素分給多個核心搬或算的工作都用這份設定：走 ThreadPool，合成執行緒（<see cref="CompositeWorkers"/>）
    /// 留給握著鎖、等不得的人；也留兩個核心給畫面與介面執行緒 —— 算得再快，畫面掉幀使用者照樣覺得卡。
    /// </summary>
    internal static ParallelOptions BackgroundCores(CancellationToken cancel = default) => new()
    {
        CancellationToken = cancel,
        MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 2),
    };

    private unsafe void CopyCell(int cell, IntPtr pixels, int stride, SKRectI rect, TileSnapshot under, Action<SKCanvas> draw)
    {
        var idx = IndexOf(cell);
        var tileRect = idx.ToPixelRect();
        var part = SKRectI.Intersect(tileRect, rect);
        var from = pixels + (nint)(part.Top - rect.Top) * stride + (part.Left - rect.Left) * 4;
        var below = under.GetTile(idx);
        if (below != null && !IsWithin(from, stride, part.Size, 0xFF000000u, uint.MaxValue)) // 有不是全滿的 alpha
        {
            if (IsWithin(from, stride, part.Size, 0, 0))
            {
                below.AddRef();
                _tiles[cell] = below; // 沒有東西疊上來：同一格放回去，不佔記憶體、不記進 undo
            }
            else RenderCell(cell, draw, under);
            return;
        }

        var tile = part == tileRect ? Tile.Rent(TilePool.Shared, zeroed: false)
            : below?.Clone(TilePool.Shared) ?? Tile.Rent(TilePool.Shared);
        _tiles[cell] = tile;
        var to = (uint*)tile.Pixels + (part.Top - tileRect.Top) * Tile.Size + (part.Left - tileRect.Left);
        for (var y = 0; y < part.Height; y++)
            new ReadOnlySpan<uint>((void*)(from + (nint)y * stride), part.Width).CopyTo(new Span<uint>(to + y * Tile.Size, part.Width));
        DropIfBlank(cell);
    }

    /// <summary>這一塊的每個像素值都落在 low～high 之間。</summary>
    private static unsafe bool IsWithin(IntPtr pixels, int stride, SKSizeI size, uint low, uint high)
    {
        for (var y = 0; y < size.Height; y++)
        {
            var row = new ReadOnlySpan<uint>((void*)(pixels + (nint)y * stride), size.Width);
            if (row.IndexOfAnyExceptInRange(low, high) >= 0) return false;
        }
        return true;
    }

    private void RenderCell(int cell, Action<SKCanvas> draw, TileSnapshot? under)
    {
        var idx = IndexOf(cell);
        var tile = under?.GetTile(idx)?.Clone(TilePool.Shared) ?? Tile.Rent(TilePool.Shared);
        _tiles[cell] = tile; // 先登記：畫到一半丟例外也還得回去
        using (var surface = SKSurface.Create(Tile.Info, tile.Pixels, Tile.RowBytes))
        {
            var rect = idx.ToPixelRect();
            surface.Canvas.Translate(-rect.Left, -rect.Top);
            draw(surface.Canvas);
            surface.Canvas.Flush();
        }
        DropIfBlank(cell);
    }

    private void DropIfBlank(int cell)
    {
        if (_tiles[cell] is not { } tile || !tile.IsBlank()) return;
        _tiles[cell] = null;
        tile.Release();
    }

    /// <summary>裝進圖層表面並交出引用；全透明的格子＝從表面移除。須在 Document.SyncRoot 內。</summary>
    public void LandOn(TileSurface surface)
    {
        for (var cell = 0; cell < _tiles.Length; cell++) surface.RestoreTile(IndexOf(cell), _tiles[cell]);
        Dispose();
    }

    public void Dispose()
    {
        for (var cell = 0; cell < _tiles.Length; cell++)
        {
            _tiles[cell]?.Release();
            _tiles[cell] = null;
        }
    }
}
