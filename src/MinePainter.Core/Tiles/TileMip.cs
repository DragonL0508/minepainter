using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using MinePainter.Core.Compositing;
using SkiaSharp;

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

    /// <summary>縮小 2^level 倍之後要蓋到同一塊的範圍（往外取整）。</summary>
    internal static SKRectI Shrink(SKRectI rect, int level) =>
        new(rect.Left >> level, rect.Top >> level, -(-rect.Right >> level), -(-rect.Bottom >> level));

    /// <summary><see cref="Shrink"/> 的反向：縮小版的這一塊蓋住原寸的哪裡。</summary>
    internal static SKRectI Grow(SKRectI rect, int level) =>
        new(rect.Left << level, rect.Top << level, rect.Right << level, rect.Bottom << level);

    /// <summary>第 level 階的像素：BGRA premul，列距是 Size(level) × 4。內容換過會當場重算。</summary>
    public static IntPtr Get(Tile tile, int level) => level switch
    {
        0 => tile.Pixels,
        1 => tile.Mips(),
        2 => tile.Mips() + 128 * 128 * 4,
        MaxLevel => tile.Mips() + (128 * 128 + 64 * 64) * 4,
        _ => throw new ArgumentOutOfRangeException(nameof(level)),
    };

    /// <summary>一次備齊很多格（分給合成執行緒，握著文件鎖也能呼叫），回傳重算了幾格。都是現成的就不叫醒別人。</summary>
    public static int EnsureMany(IReadOnlyList<Tile> tiles)
    {
        var stale = new List<Tile>();
        foreach (var tile in tiles)
            if (!tile.MipsReady) stale.Add(tile);
        CompositeWorkers.Run(stale.Count, i => stale[i].Mips());
        return stale.Count;
    }

    /// <summary>
    /// 把第 level 階的一塊（2^level × 2^level 格，座標可為負）拼成 256×256 寫進 <paramref name="dst"/>，
    /// 沒有內容的格清成透明。整塊都沒有內容就回 false、不寫。
    /// </summary>
    public static bool AssembleBlock(TileSurface surface, int level, int blockX, int blockY, IntPtr dst)
    {
        var span = 1 << level;
        var tiles = new Tile?[span * span];
        var any = false;
        for (var i = 0; i < tiles.Length; i++)
        {
            tiles[i] = surface.GetTileForRead(new TileIndex(blockX * span + i % span, blockY * span + i / span));
            any |= tiles[i] != null;
        }
        if (any) AssembleBlock(tiles, level, dst);
        return any;
    }

    /// <summary>同一件事，來源格已經收好了（左上起一列接一列，null＝沒有內容）：鎖內收、鎖外拼。</summary>
    public static void AssembleBlock(ReadOnlySpan<Tile?> tiles, int level, IntPtr dst)
    {
        var span = 1 << level;
        var size = Size(level);
        for (var i = 0; i < span * span; i++)
        {
            var from = tiles[i] is { } tile ? (uint*)Get(tile, level) : null;
            var to = (uint*)dst + i / span * size * Tile.Size + i % span * size;
            for (var y = 0; y < size; y++)
            {
                var row = new Span<uint>(to + y * Tile.Size, size);
                if (from == null) row.Clear();
                else new ReadOnlySpan<uint>(from + y * size, size).CopyTo(row);
            }
        }
    }

    /// <summary>
    /// 同一件事，來源是一張連續的影像（BGRA，premul 或不透明；塊從影像的左上角起算）：
    /// 浮動內容、變形預覽的圖沒有 tile 可以共用。影像外面重複最外圈的像素，邊緣才不會混進透明。
    /// </summary>
    public static void AssembleBlock(SKPixmap image, int level, int blockX, int blockY, IntPtr dst)
    {
        var span = 1 << level;
        var size = Size(level);
        int width = image.Width, height = image.Height, stride = image.RowBytes / 4;
        var pixels = (uint*)image.GetPixels();
        // 一格做完再換下一格：中間結果留在 CPU 快取裡，比整塊縮完一階再縮下一階快
        var scratch = (uint*)NativeMemory.Alloc(Tile.BytesPerTile + BytesPerTile);
        for (var i = 0; i < span * span; i++)
        {
            var left = (blockX * span + i % span) * Tile.Size;
            var top = (blockY * span + i / span) * Tile.Size;
            var from = pixels + (long)top * stride + left;
            var fromStride = stride;
            if (left + Tile.Size > width || top + Tile.Size > height)
            {
                var inside = Math.Clamp(width - left, 0, Tile.Size);
                for (var y = 0; y < Tile.Size; y++)
                {
                    var row = pixels + (long)Math.Min(top + y, height - 1) * stride;
                    var padded = new Span<uint>(scratch + y * Tile.Size, Tile.Size);
                    new ReadOnlySpan<uint>(row + left, inside).CopyTo(padded);
                    padded[inside..].Fill(row[width - 1]);
                }
                from = scratch;
                fromStride = Tile.Size;
            }
            var half = scratch + Tile.Size * Tile.Size;
            for (var step = 1; step <= level; step++)
            {
                Halve(from, half, Size(step), Avx2.IsSupported, fromStride);
                from = half;
                fromStride = Size(step);
                half += fromStride * fromStride;
            }
            var to = (uint*)dst + i / span * size * Tile.Size + i % span * size;
            for (var y = 0; y < size; y++)
                new ReadOnlySpan<uint>(from + (long)y * fromStride, size).CopyTo(new Span<uint>(to + y * Tile.Size, size));
        }
        NativeMemory.Free(scratch);
    }

    /// <summary>
    /// 把一塊讀成連續的陣列，<paramref name="rect"/> 是縮小 2^level 倍之後的座標，沒有內容的地方是透明。
    /// 逐列格分給背景執行緒，不可以握著 Document.SyncRoot 呼叫（有快照就夠了）。
    /// </summary>
    public static uint[] Read(TileSnapshot tiles, int level, SKRectI rect, CancellationToken ct = default)
    {
        if (rect.Width <= 0 || rect.Height <= 0) return [];
        var pixels = ScratchArrays.Rent<uint>(rect.Width * rect.Height);
        var size = Size(level);
        var shift = 8 - level;
        Parallel.For(rect.Top >> shift, ((rect.Bottom - 1) >> shift) + 1, BackgroundCores.Options(ct), row =>
        {
            for (var column = rect.Left >> shift; column <= (rect.Right - 1) >> shift; column++)
            {
                var cell = SKRectI.Create(column << shift, row << shift, size, size);
                var part = SKRectI.Intersect(cell, rect);
                var from = tiles.GetTile(new TileIndex(column, row)) is { } tile ? (uint*)Get(tile, level) : null;
                for (var y = part.Top; y < part.Bottom; y++)
                {
                    var to = pixels.AsSpan((y - rect.Top) * rect.Width + part.Left - rect.Left, part.Width);
                    if (from == null) to.Clear();
                    else new ReadOnlySpan<uint>(from + (y - cell.Top) * size + part.Left - cell.Left, part.Width).CopyTo(to);
                }
            }
        });
        return pixels;
    }

    /// <summary>
    /// 把一張連續的像素縮小 2^<paramref name="by"/> 倍（長寬都要除得盡；0＝照抄），從 <paramref name="to"/> 的第
    /// <paramref name="start"/> 個寫起。平均的方式同 <see cref="Halve"/>。不可以握著 Document.SyncRoot 呼叫。
    /// </summary>
    internal static void Shrink(uint[] from, int width, int by, uint[] to, int start = 0)
    {
        const uint Mask = 0x00FF00FF;
        var size = 1 << by;
        var round = (uint)(size * size / 2) * 0x00010001;
        Parallel.For(0, from.Length / width >> by, BackgroundCores.Options(), y =>
        {
            var row = to.AsSpan(start + y * (width >> by), width >> by);
            for (var x = 0; x < row.Length; x++)
            {
                uint rb = round, ag = round; // 最多 64 個 255 相加，兩個通道擠在一起也不會溢位
                for (var line = 0; line < size; line++)
                    foreach (var pixel in from.AsSpan(((y << by) + line) * width + (x << by), size))
                    {
                        rb += pixel & Mask;
                        ag += (pixel >> 8) & Mask;
                    }
                row[x] = ((rb >> 2 * by) & Mask) | (((ag >> 2 * by) & Mask) << 8);
            }
        });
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
    /// <paramref name="stride"/>：來源一列幾個像素，省略＝剛好 size × 2。
    /// </summary>
    internal static void Halve(uint* src, uint* dst, int size, bool vectorized, int stride = 0)
    {
        const uint Mask = 0x00FF00FF, Round = 0x00020002;
        if (stride == 0) stride = size * 2;
        var mask = Vector256.Create(Mask);
        var round = Vector256.Create(Round);
        for (var y = 0; y < size; y++, dst += size, src += stride * 2L)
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
