using SkiaSharp;

namespace MinePainter.Core.Tiles;

/// <summary>8-bit 單通道 tile（筆劃覆蓋度 / 選取遮罩用）。</summary>
public sealed class MaskTile
{
    public const int Size = 256;
    private static long _versionSeed;

    /// <summary>整格 255 的共用格：全選、反轉、魔術棒選到整片底色時幾百格都是它。不可寫。</summary>
    internal static readonly MaskTile Solid = new(Enumerable.Repeat((byte)255, Size * Size).ToArray());

    /// <summary>把一格包成 Skia 影像／表面時的格式。</summary>
    internal static readonly SKImageInfo Info = new(Size, Size, SKColorType.Alpha8, SKAlphaType.Premul);

    public readonly byte[] Alpha;

    /// <summary>內容版本：每次有人取得寫入權就換號，取自全域種子（理由同 <see cref="Tile.Version"/>）。</summary>
    public long Version { get; private set; }

    public MaskTile() : this(new byte[Size * Size]) { }

    private MaskTile(byte[] alpha)
    {
        Alpha = alpha;
        BumpVersion();
    }

    internal void BumpVersion() => Version = Interlocked.Increment(ref _versionSeed);

    /// <summary>算好的一格收成最省的樣子：沒有任何覆蓋＝null（不留空格）、整格滿＝共用的 <see cref="Solid"/>。</summary>
    internal static MaskTile? Compact(byte[] alpha)
    {
        if (alpha[0] is not (0 or 255) || alpha.AsSpan().IndexOfAnyExcept(alpha[0]) >= 0) return new MaskTile(alpha);
        return alpha[0] == 0 ? null : Solid;
    }
}

/// <summary>
/// 稀疏 8-bit 遮罩面：筆劃覆蓋度緩衝（M2）與選取遮罩（M4）共用。
/// 還在寫的（筆劃）非執行緒安全，與 TileSurface 相同，由 Document.SyncRoot 保護；
/// 選取的遮罩一建好就 <see cref="Freeze"/>，之後任何執行緒不取鎖就能讀、格子也能在多份選取之間共用。
/// </summary>
public sealed class MaskSurface
{
    private readonly Dictionary<TileIndex, MaskTile> _tiles = new();
    private SKRectI _bounds = SKRectI.Empty;
    private bool _frozen;

    public int TileCount => _tiles.Count;

    /// <summary>累計被寫入過的像素範圍（doc 座標）。</summary>
    public SKRectI Bounds => _bounds;

    public MaskTile? GetForRead(TileIndex idx) => _tiles.GetValueOrDefault(idx);

    /// <summary>直接放進一格（可以是別面遮罩的格，共用不複製）。</summary>
    internal void Set(TileIndex idx, MaskTile tile)
    {
        ThrowIfFrozen();
        _tiles[idx] = tile;
    }

    public MaskTile GetForWrite(TileIndex idx)
    {
        ThrowIfFrozen();
        if (!_tiles.TryGetValue(idx, out var tile))
        {
            tile = new MaskTile();
            _tiles[idx] = tile;
        }
        tile.BumpVersion();
        return tile;
    }

    public IReadOnlyDictionary<TileIndex, MaskTile> Tiles => _tiles;

    /// <summary>佔的記憶體（歷史記帳用）；整格滿的是大家共用的那一格，不算。</summary>
    public long MemoryCost => (long)_tiles.Values.Count(tile => tile != MaskTile.Solid) * MaskTile.Size * MaskTile.Size;

    /// <summary>
    /// 與矩形（doc 座標）相交的遮罩格。把遮罩蓋到某一格圖層 tile 上時用這個，不要掃 <see cref="Tiles"/>：
    /// 一格 256×256 最多跨 4 格遮罩，全掃的話「圖層格數 × 遮罩格數」在 4K 全選是六萬多次建圖。
    /// </summary>
    public IEnumerable<KeyValuePair<TileIndex, MaskTile>> TilesIn(SKRectI rect)
    {
        foreach (var idx in TileIndex.CoveringRect(rect))
        {
            if (_tiles.TryGetValue(idx, out var tile)) yield return new(idx, tile);
        }
    }

    /// <summary>
    /// 有格子的範圍（tile 對齊）。要涵蓋「有任何覆蓋」的像素時用這個，不是 <see cref="Bounds"/> ——
    /// 選取的 Bounds 只框 ≥128 的部分，反鋸齒邊最外圈不在裡面。
    /// </summary>
    public SKRectI TileExtent
    {
        get
        {
            var extent = SKRectI.Empty;
            foreach (var idx in _tiles.Keys)
                extent = extent.IsEmpty ? idx.ToPixelRect() : SKRectI.Union(extent, idx.ToPixelRect());
            return extent;
        }
    }

    /// <summary>範圍內是不是每個像素都是滿的（255）。整格清掉、整格蓋滿的捷徑靠它分辨。</summary>
    public bool IsSolid(SKRectI rect)
    {
        foreach (var idx in TileIndex.CoveringRect(rect))
        {
            if (!_tiles.TryGetValue(idx, out var tile)) return false;
            if (tile == MaskTile.Solid) continue;
            var tileRect = idx.ToPixelRect();
            var part = SKRectI.Intersect(tileRect, rect);
            for (var y = part.Top; y < part.Bottom; y++)
            {
                var row = tile.Alpha.AsSpan((y - tileRect.Top) * MaskTile.Size + (part.Left - tileRect.Left), part.Width);
                if (row.IndexOfAnyExcept((byte)255) >= 0) return false;
            }
        }
        return true;
    }

    /// <summary>把範圍內的覆蓋度抄成一整塊連續的陣列；沒有格子的地方寫 0。</summary>
    public void CopyTo(SKRectI rect, Span<byte> destination)
    {
        foreach (var idx in TileIndex.CoveringRect(rect))
        {
            var tile = _tiles.GetValueOrDefault(idx);
            var tileRect = idx.ToPixelRect();
            var part = SKRectI.Intersect(tileRect, rect);
            for (var y = part.Top; y < part.Bottom; y++)
            {
                var row = destination.Slice((y - rect.Top) * rect.Width + (part.Left - rect.Left), part.Width);
                if (tile == null) row.Clear();
                else tile.Alpha.AsSpan((y - tileRect.Top) * MaskTile.Size + (part.Left - tileRect.Left), part.Width).CopyTo(row);
            }
        }
    }

    /// <summary>
    /// 以「取大值」把 dab 遮罩蓋上（wash 語意：同筆劃重疊不會加深）。
    /// dab 為 dabW×dabH 的 8-bit 覆蓋度，左上角放在 topLeft（doc 座標）。
    /// clip 非 null 時逐像素乘上其覆蓋度（選取遮罩裁切）。
    /// </summary>
    public void StampMax(ReadOnlySpan<byte> dab, int dabW, int dabH, SKPointI topLeft,
        MaskSurface? clip = null, SKRectI? bounds = null)
    {
        var dabRect = SKRectI.Create(topLeft.X, topLeft.Y, dabW, dabH);
        if (bounds is { } limit)
        {
            dabRect = SKRectI.Intersect(dabRect, limit);
            if (dabRect.Width <= 0 || dabRect.Height <= 0) return;
        }
        Span<byte> clipped = dabW <= 1024 ? stackalloc byte[Math.Max(1, dabW)] : new byte[dabW];

        foreach (var idx in TileIndex.CoveringRect(dabRect))
        {
            var tileRect = idx.ToPixelRect();
            var inter = SKRectI.Intersect(tileRect, dabRect);
            if (inter.Width <= 0 || inter.Height <= 0) continue;

            MaskTile? clipTile = null;
            if (clip != null)
            {
                clipTile = clip.GetForRead(idx);
                if (clipTile == null) continue; // 選取外 → 全部裁掉
            }

            var tile = GetForWrite(idx);
            for (var y = inter.Top; y < inter.Bottom; y++)
            {
                var srcRow = dab.Slice((y - topLeft.Y) * dabW + (inter.Left - topLeft.X), inter.Width);
                var dstRow = tile.Alpha.AsSpan((y - tileRect.Top) * MaskTile.Size + (inter.Left - tileRect.Left), inter.Width);

                if (clipTile != null)
                {
                    var clipRow = clipTile.Alpha.AsSpan((y - tileRect.Top) * MaskTile.Size + (inter.Left - tileRect.Left), inter.Width);
                    var tmp = clipped[..inter.Width];
                    for (var i = 0; i < inter.Width; i++)
                        tmp[i] = (byte)(srcRow[i] * clipRow[i] / 255);
                    MaxBlend(tmp, dstRow);
                }
                else
                {
                    MaxBlend(srcRow, dstRow);
                }
            }
        }

        _bounds = _bounds.IsEmpty ? dabRect : SKRectI.Union(_bounds, dabRect);
    }

    private static void MaxBlend(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        var i = 0;
        if (System.Numerics.Vector.IsHardwareAccelerated)
        {
            var w = System.Numerics.Vector<byte>.Count;
            for (; i + w <= src.Length; i += w)
            {
                var s = new System.Numerics.Vector<byte>(src.Slice(i, w));
                var d = new System.Numerics.Vector<byte>(dst.Slice(i, w));
                System.Numerics.Vector.Max(s, d).CopyTo(dst.Slice(i, w));
            }
        }
        for (; i < src.Length; i++)
            if (src[i] > dst[i]) dst[i] = src[i];
    }

    /// <summary>
    /// 丟掉覆蓋度全為 0 的格。
    /// 縮放、裁切後必須做這件事，否則會留下「有 tile 但全空」的遮罩：
    /// IsEmpty 會誤判為 false，工具就會以為有選取卻什麼都畫不出來。
    /// </summary>
    public void RemoveEmptyTiles()
    {
        ThrowIfFrozen();
        List<TileIndex>? empty = null;
        foreach (var (idx, tile) in _tiles)
        {
            var blank = true;
            foreach (var a in tile.Alpha)
            {
                if (a == 0) continue;
                blank = false;
                break;
            }
            if (blank) (empty ??= []).Add(idx);
        }

        if (empty == null) return;
        foreach (var idx in empty) _tiles.Remove(idx);
        if (_tiles.Count == 0) _bounds = SKRectI.Empty;
    }

    /// <summary>直接寫入 tile 後補記 bounds（幾何變換、讀檔等不經 StampMax 的路徑用）。</summary>
    public void ExtendBounds(SKRectI rect)
    {
        ThrowIfFrozen();
        if (rect.Width <= 0 || rect.Height <= 0) return;
        _bounds = _bounds.IsEmpty ? rect : SKRectI.Union(_bounds, rect);
    }

    /// <summary>
    /// 寫完了：記下實際覆蓋的範圍（柵格化後才知道，比累計寫入過的範圍小；直接用後者，放大檢視時框會對不齊），
    /// 從此不准再寫 —— 會改到別人正在讀、或跟別份選取共用的格。
    /// </summary>
    internal void Freeze(SKRectI bounds)
    {
        _bounds = bounds;
        _frozen = true;
    }

    private void ThrowIfFrozen()
    {
        if (_frozen) throw new InvalidOperationException("選取的遮罩建好之後不能再改。");
    }

    public void Clear()
    {
        ThrowIfFrozen();
        _tiles.Clear();
        _bounds = SKRectI.Empty;
    }
}
