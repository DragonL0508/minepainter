using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using MinePainter.Core.Compositing;

namespace MinePainter.Core.Tiles;

/// <summary>
/// 每格 tile 的 1/2、1/4、1/8 縮小版：縮小檢視、圖層縮圖、效果預覽都看它。
/// 8000×4501 整張放進視窗時，要讀的從 144 MB 變成幾 MB。
///
/// 縮小版跟著 <see cref="Tile"/> 走、認內容版本號：拿寫入權就換號，下次要用才重算。
/// 復原放回來的格、跟別的圖層共用的格號碼沒變，縮小版直接沿用。
///
/// 呼叫條件跟讀像素一樣：握著 Document.SyncRoot，或對這格持有引用（共用中的格不會被改寫）。
/// </summary>
public static unsafe class TileMip
{
    /// <summary>最小的一階：1/8，一格剩 32×32。</summary>
    public const int MaxLevel = 3;

    internal const int BytesPerTile = (128 * 128 + 64 * 64 + 32 * 32) * 4;

    /// <summary>第 level 階一格的邊長（0 階是原格）。</summary>
    public static int Size(int level) => Tile.Size >> level;

    /// <summary>第 level 階的像素：BGRA premul，列距是 Size(level) × 4。內容換過會當場重算。</summary>
    public static IntPtr Get(Tile tile, int level) => level switch
    {
        0 => tile.Pixels,
        1 => tile.Mips(),
        2 => tile.Mips() + 128 * 128 * 4,
        MaxLevel => tile.Mips() + (128 * 128 + 64 * 64) * 4,
        _ => throw new ArgumentOutOfRangeException(nameof(level)),
    };

    /// <summary>一次備齊很多格（分給合成執行緒，握著文件鎖也能呼叫）。</summary>
    public static void EnsureMany(IReadOnlyList<Tile> tiles) => CompositeWorkers.Run(tiles.Count, i => tiles[i].Mips());

    /// <summary>
    /// 把第 level 階的一塊（2^level × 2^level 格，座標可為負）拼成 256×256 寫進 <paramref name="dst"/>，
    /// 沒有內容的格清成透明。整塊都沒有內容就回 false、不寫。
    /// </summary>
    public static bool AssembleBlock(TileSurface surface, int level, int blockX, int blockY, IntPtr dst)
    {
        var span = 1 << level;
        var size = Size(level);
        var any = false;
        for (var i = 0; i < span * span && !any; i++)
            any = surface.GetTileForRead(new TileIndex(blockX * span + i % span, blockY * span + i / span)) != null;
        if (!any) return false;

        for (var ty = 0; ty < span; ty++)
        for (var tx = 0; tx < span; tx++)
        {
            var tile = surface.GetTileForRead(new TileIndex(blockX * span + tx, blockY * span + ty));
            var from = tile == null ? null : (uint*)Get(tile, level);
            var to = (uint*)dst + ty * size * Tile.Size + tx * size;
            for (var y = 0; y < size; y++)
            {
                var row = new Span<uint>(to + y * Tile.Size, size);
                if (from == null) row.Clear();
                else new ReadOnlySpan<uint>(from + y * size, size).CopyTo(row);
            }
        }
        return true;
    }

    internal static void Build(uint* tile, uint* mips)
    {
        var quarter = mips + 128 * 128;
        Halve(tile, mips, 128, Avx2.IsSupported);
        Halve(mips, quarter, 64, Avx2.IsSupported);
        Halve(quarter, quarter + 64 * 64, 32, Avx2.IsSupported);
    }

    /// <summary>
    /// 2×2 平均（四捨五入），寫出 size×size。premul 逐通道平均仍是合法的 premul，純色進去出來還是同一個色。
    /// 一個像素拆成「紅藍」「透明綠」兩半，四個像素的和才裝得進各自的 16 位元。
    /// </summary>
    internal static void Halve(uint* src, uint* dst, int size, bool vectorized)
    {
        const uint Mask = 0x00FF00FF, Round = 0x00020002;
        var stride = size * 2;
        var mask = Vector256.Create(Mask);
        var round = Vector256.Create(Round);
        for (var y = 0; y < size; y++, dst += size, src += stride * 2)
        {
            var below = src + stride;
            var x = 0;
            for (; vectorized && x < size; x += 8) // size 一定是 8 的倍數
            {
                var left = Avx.LoadVector256(src + 2 * x);
                var right = Avx.LoadVector256(src + 2 * x + 8);
                var left2 = Avx.LoadVector256(below + 2 * x);
                var right2 = Avx.LoadVector256(below + 2 * x + 8);
                var rb = Quads((left & mask) + (left2 & mask), (right & mask) + (right2 & mask));
                var ag = Quads(((left >>> 8) & mask) + ((left2 >>> 8) & mask), ((right >>> 8) & mask) + ((right2 >>> 8) & mask));
                var mean = (((rb + round) >>> 2) & mask) | ((((ag + round) >>> 2) & mask) << 8);
                // 水平相加是兩個 128 位元各做各的，排回從左到右
                Avx.Store(dst + x, Avx2.Permute4x64(mean.AsUInt64(), 0b11_01_10_00).AsUInt32());
            }
            for (; x < size; x++)
            {
                uint a = src[2 * x], b = src[2 * x + 1], c = below[2 * x], d = below[2 * x + 1];
                var rb = (((a & Mask) + (b & Mask) + (c & Mask) + (d & Mask) + Round) >> 2) & Mask;
                var ag = ((((a >> 8) & Mask) + ((b >> 8) & Mask) + ((c >> 8) & Mask) + ((d >> 8) & Mask) + Round) >> 2) & Mask;
                dst[x] = rb | (ag << 8);
            }
        }
    }

    private static Vector256<uint> Quads(Vector256<uint> left, Vector256<uint> right) =>
        Avx2.HorizontalAdd(left.AsInt32(), right.AsInt32()).AsUInt32();
}
