using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.Selections;

/// <summary>
/// 選取遮罩的 1 bit／像素版（覆蓋度 ≥ 128 為 1）。建好之後不可變，任何執行緒都能讀。
/// 緊外接矩形與輪廓都從這裡來：以前靠 <see cref="SKRegion"/>，它建區域要「高度 × 橫條數」的工作區，
/// 超過 int32 就回傳空區域、不丟例外 —— 8000×4096 以上的全選會變成「有遮罩、沒有範圍」（2026-12-24）。
/// </summary>
internal sealed class CoverageBits
{
    private const int WordsPerTile = MaskTile.Size / 64;

    /// <summary>超過這個格數才平行：小選取排工作的成本比算的還高。</summary>
    private const int ParallelTileThreshold = 32;

    public static readonly CoverageBits Empty = new(0, 0, 2, 2, new ulong[4], SKRectI.Empty);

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

    private CoverageBits(int originX, int originY, int stride, int rows, ulong[] words, SKRectI bounds)
    {
        OriginX = originX;
        OriginY = originY;
        Stride = stride;
        Rows = rows;
        Words = words;
        Bounds = bounds;
    }

    public static CoverageBits FromMask(MaskSurface mask)
    {
        if (mask.TileCount == 0) return Empty;

        int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
        foreach (var idx in mask.Tiles.Keys)
        {
            minX = Math.Min(minX, idx.X);
            maxX = Math.Max(maxX, idx.X);
            minY = Math.Min(minY, idx.Y);
            maxY = Math.Max(maxY, idx.Y);
        }

        var originX = minX * MaskTile.Size - 64;
        var originY = minY * MaskTile.Size - 1;
        var stride = (maxX - minX + 1) * WordsPerTile + 2;
        var rows = (maxY - minY + 1) * MaskTile.Size + 2;
        var words = new ulong[checked(stride * rows)];

        // 每格寫的 word 互不重疊，可以直接平行
        void Pack(KeyValuePair<TileIndex, MaskTile> entry)
        {
            ref var alpha = ref MemoryMarshal.GetArrayDataReference(entry.Value.Alpha);
            var at = ((entry.Key.Y - minY) * MaskTile.Size + 1) * stride + (entry.Key.X - minX) * WordsPerTile + 1;
            for (var y = 0; y < MaskTile.Size; y++, at += stride)
            {
                for (var k = 0; k < WordsPerTile; k++)
                {
                    // ≥ 128 就是位元組的最高位元，一次取 32 個像素
                    var from = (nuint)(y * MaskTile.Size + k * 64);
                    var low = Vector256.LoadUnsafe(ref alpha, from).ExtractMostSignificantBits();
                    var high = Vector256.LoadUnsafe(ref alpha, from + 32).ExtractMostSignificantBits();
                    words[at + k] = low | ((ulong)high << 32);
                }
            }
        }

        if (mask.TileCount >= ParallelTileThreshold) Parallel.ForEach(mask.Tiles, Pack);
        else foreach (var entry in mask.Tiles) Pack(entry);

        return new CoverageBits(originX, originY, stride, rows, words, TightBounds(words, stride, rows, originX, originY));
    }

    private static SKRectI TightBounds(ulong[] words, int stride, int rows, int originX, int originY)
    {
        var first = words.AsSpan().IndexOfAnyExcept(0UL);
        if (first < 0) return SKRectI.Empty;
        var top = first / stride;
        var bottom = words.AsSpan().LastIndexOfAnyExcept(0UL) / stride;

        var columns = new ulong[stride];
        for (var y = top; y <= bottom; y++)
        {
            var row = words.AsSpan(y * stride, stride);
            for (var i = 0; i < row.Length; i++) columns[i] |= row[i];
        }
        var l = columns.AsSpan().IndexOfAnyExcept(0UL);
        var r = columns.AsSpan().LastIndexOfAnyExcept(0UL);
        return new SKRectI(
            originX + l * 64 + BitOperations.TrailingZeroCount(columns[l]),
            originY + top,
            originX + r * 64 + 64 - BitOperations.LeadingZeroCount(columns[r]),
            originY + bottom + 1);
    }
}
