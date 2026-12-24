using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using MinePainter.Core.Compositing;
using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.Selections;

/// <summary>
/// 選取遮罩的 1 bit／像素版（覆蓋度 ≥ 128 為 1）。建好之後不可變，任何執行緒都能讀。
/// 緊外接矩形與螞蟻線（<see cref="SelectionRaster"/>）都從這裡來：以前靠 <see cref="SKRegion"/>，
/// 它建區域要「高度 × 橫條數」的工作區，超過 int32 就回傳空區域、不丟例外 ——
/// 8000×4096 以上的全選會變成「有遮罩、沒有範圍」（2026-12-24）。
/// </summary>
internal sealed class CoverageBits
{
    private const int WordsPerTile = MaskTile.Size / 64;

    public static readonly CoverageBits Empty = new(0, 0, 2, 2, new ulong[4]);

    /// <summary>每列第 0 個 word 的 bit 0 對應的 doc x（最左格再往左 64：整個 word 是全 0 的護欄）。</summary>
    public readonly int OriginX;

    /// <summary>第 0 列對應的 doc y（最上格再往上 1：整列是全 0 的護欄）。</summary>
    public readonly int OriginY;

    /// <summary>每列幾個 word，左右各含一個護欄。</summary>
    public readonly int Stride;

    /// <summary>列數，上下各含一列護欄。</summary>
    public readonly int Rows;

    public readonly ulong[] Words;

    /// <summary>有 bit 的緊外接矩形（doc 座標）；全空＝Empty。</summary>
    public readonly SKRectI Bounds;

    private CoverageBits(int originX, int originY, int stride, int rows, ulong[] words)
    {
        OriginX = originX;
        OriginY = originY;
        Stride = stride;
        Rows = rows;
        Words = words;
        Bounds = BoundsIn(new SKRectI(originX, originY, originX + stride * 64, originY + rows));
    }

    public static CoverageBits FromMask(MaskSurface mask)
    {
        if (mask.TileCount == 0) return Empty;

        var extent = mask.TileExtent;
        var stride = extent.Width / 64 + 2;
        var rows = extent.Height + 2;
        var words = new ulong[checked(stride * rows)];

        var cells = mask.Tiles.ToArray();
        CompositeWorkers.Run(cells.Length, i => // 每格寫的 word 互不重疊
        {
            var (idx, tile) = cells[i];
            var cell = idx.ToPixelRect();
            var at = (cell.Top - extent.Top + 1) * stride + (cell.Left - extent.Left) / 64 + 1;
            ref var alpha = ref MemoryMarshal.GetArrayDataReference(tile.Alpha);
            for (var y = 0; y < MaskTile.Size; y++, at += stride)
            {
                if (tile == MaskTile.Solid)
                {
                    words.AsSpan(at, WordsPerTile).Fill(~0UL);
                    continue;
                }
                for (var k = 0; k < WordsPerTile; k++)
                {
                    // ≥ 128 就是位元組的最高位元，一次取 32 個像素
                    var from = (nuint)(y * MaskTile.Size + k * 64);
                    var low = Vector256.LoadUnsafe(ref alpha, from).ExtractMostSignificantBits();
                    var high = Vector256.LoadUnsafe(ref alpha, from + 32).ExtractMostSignificantBits();
                    words[at + k] = low | ((ulong)high << 32);
                }
            }
        });

        return new CoverageBits(extent.Left - 64, extent.Top - 1, stride, rows, words);
    }

    /// <summary>一個 word 裡 [from, to) 的 bit；超出 0..64 的部分夾掉。</summary>
    public static ulong Range(int from, int to)
    {
        from = Math.Max(from, 0);
        to = Math.Min(to, 64);
        return from >= to ? 0 : ~0UL >> (64 - (to - from)) << from;
    }

    /// <summary>最低的 8 個 bit 攤成 8 個位元組：1 變 255、0 變 0。</summary>
    public static ulong ToBytes(ulong bits)
    {
        // 每個 bit 各自挑到一個位元組裡，再把非零的位元組變成 255
        var picked = ((bits & 0xFF) * 0x0101010101010101UL) & 0x8040201008040201UL;
        return (((picked + 0x7F7F7F7F7F7F7F7FUL) & 0x8080808080808080UL) >> 7) * 255;
    }

    /// <summary>只看 <paramref name="area"/>（doc 座標）裡面的 bit 時的緊外接矩形；一個都沒有＝Empty。</summary>
    public SKRectI BoundsIn(SKRectI area)
    {
        var left = Math.Max(area.Left - OriginX, 0);
        var right = Math.Min(area.Right - OriginX, Stride * 64);
        var top = Math.Max(area.Top - OriginY, 0);
        var bottom = Math.Min(area.Bottom - OriginY, Rows);
        if (left >= right || top >= bottom) return SKRectI.Empty;

        // 左右兩端的 word 可能只有一部分在範圍內
        var firstWord = left >> 6;
        var keep = new ulong[((right - 1) >> 6) - firstWord + 1];
        Array.Fill(keep, ~0UL);
        keep[0] &= ~0UL << (left & 63);
        keep[^1] &= ~0UL >> (63 - ((right - 1) & 63));

        var columns = new ulong[keep.Length];
        int firstRow = -1, lastRow = -1;
        for (var y = top; y < bottom; y++)
        {
            var row = Words.AsSpan(y * Stride + firstWord, keep.Length);
            var any = 0UL;
            for (var i = 0; i < row.Length; i++)
            {
                var word = row[i] & keep[i];
                columns[i] |= word;
                any |= word;
            }
            if (any == 0) continue;
            if (firstRow < 0) firstRow = y;
            lastRow = y;
        }
        if (firstRow < 0) return SKRectI.Empty;

        var l = columns.AsSpan().IndexOfAnyExcept(0UL);
        var r = columns.AsSpan().LastIndexOfAnyExcept(0UL);
        var originX = OriginX + firstWord * 64;
        return new SKRectI(
            originX + l * 64 + BitOperations.TrailingZeroCount(columns[l]),
            OriginY + firstRow,
            originX + r * 64 + 64 - BitOperations.LeadingZeroCount(columns[r]),
            OriginY + lastRow + 1);
    }
}
