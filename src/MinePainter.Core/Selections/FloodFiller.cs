using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using MinePainter.Core.Compositing;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.Selections;

/// <summary>
/// 從種子點沿相近顏色擴散（4 連通），輸出成選取遮罩（doc 座標）。
/// 先把整個範圍跟種子色比對成 1 bit／像素的「走得過去」圖（SIMD、多核心），再以整個 word 為單位往外擴。
/// 逐像素讀色、逐像素查遮罩的舊版，8000×4501 一片純色就要半秒，而且全程握著文件鎖（2026-12-24）。
/// </summary>
public static class FloodFiller
{
    private const int WordsPerTile = MaskTile.Size / 64;

    /// <summary>
    /// 於圖層上執行 flood fill。seed 為 doc 座標；tolerance 0..255（各通道最大差）。
    /// 回傳 doc 座標的遮罩（含圖層 offset 校正）。
    /// 只在拍像素快照的瞬間取 Document.SyncRoot，呼叫端不要握著鎖來叫。
    /// <paramref name="rendered"/>＝讀「畫面上看到的那份」（效果堆疊算好的結果）而不是基底像素：
    /// 選取類工具要選的是眼睛看到的形狀 —— 圖層套了傾斜／波浪這類變形效果之後，基底像素還在原位，
    /// 拿它來選，選到的就是「還沒變形的區域」（2026-09-17 使用者回報）。呼叫端要先把效果算到最新
    /// （<see cref="Effects.LayerEffectRenderer.RenderLayerNow"/>）。油漆桶寫的是基底像素，維持讀基底。
    /// </summary>
    public static SelectionMask Fill(RasterLayer layer, SKPointI seedDoc, byte tolerance, SKRectI docBounds,
        bool rendered = false)
    {
        if (!docBounds.Contains(seedDoc)) return new SelectionMask();

        SKPointI offset;
        TileSnapshot snapshot;
        lock (layer.Document?.SyncRoot ?? layer)
        {
            offset = layer.Offset;
            var inLayer = docBounds;
            inLayer.Offset(-offset.X, -offset.Y);
            snapshot = (rendered ? layer.DisplaySurface : layer.Surface).Snapshot(inLayer);
        }
        using var pixels = snapshot;

        // 位元圖對齊選取的格子（一格＝256 列 × 4 個 word），四周各留一圈 0 當護欄，擴散時不必檢查邊界
        var first = TileIndex.FromPixel(docBounds.Left, docBounds.Top);
        var last = TileIndex.FromPixel(docBounds.Right - 1, docBounds.Bottom - 1);
        var stride = (last.X - first.X + 1) * WordsPerTile + 2;
        var open = new ulong[checked(stride * ((last.Y - first.Y + 1) * MaskTile.Size + 2))];
        int At(TileIndex idx) => ((idx.Y - first.Y) * MaskTile.Size + 1) * stride + (idx.X - first.X) * WordsPerTile + 1;

        var color = PixelAt(pixels, seedDoc.X - offset.X, seedDoc.Y - offset.Y);
        var cells = TileIndex.CoveringRect(docBounds).ToArray();
        CompositeWorkers.Run(cells.Length, i => // 每格寫的 word 互不重疊
            Compare(pixels, offset, cells[i].ToPixelRect(), docBounds, color, tolerance, open.AsSpan(At(cells[i])), stride));

        var filled = Spread(open, stride,
            seedDoc.X - first.X * MaskTile.Size + 64, seedDoc.Y - first.Y * MaskTile.Size + 1);
        return SelectionMask.Build(docBounds, idx => Expand(filled.AsSpan(At(idx)), stride));
    }

    /// <summary>圖層座標上的一個像素；沒有格的地方是透明。</summary>
    private static unsafe uint PixelAt(TileSnapshot pixels, int x, int y)
    {
        var tile = pixels.GetTile(TileIndex.FromPixel(x, y));
        return tile == null ? 0 : ((uint*)tile.Pixels)[(y & (Tile.Size - 1)) * Tile.Size + (x & (Tile.Size - 1))];
    }

    /// <summary>把一格跟種子色比對，每列 4 個 word；<paramref name="bounds"/> 以外的 bit 留 0。</summary>
    private static unsafe void Compare(TileSnapshot pixels, SKPointI offset, SKRectI cell, SKRectI bounds,
        uint color, byte tolerance, Span<ulong> open, int stride)
    {
        var target = Vector256.Create(color).AsByte();
        var allowed = Vector256.Create(tolerance);
        var buffer = stackalloc uint[Tile.Size];
        var visible = SKRectI.Intersect(cell, bounds);
        for (var y = visible.Top; y < visible.Bottom; y++)
        {
            var row = Row(pixels, cell.Left - offset.X, y - offset.Y, buffer);
            for (var k = 0; k < WordsPerTile; k++)
            {
                var bits = 0UL;
                for (var i = 0; i < 64; i += Vector256<uint>.Count)
                {
                    // 四個通道的差都不超過容差才算相近；容差 0 就是完全相同
                    var c = Vector256.Load(row + k * 64 + i).AsByte();
                    var difference = Vector256.Max(c, target) - Vector256.Min(c, target);
                    var near = Vector256.Equals(Vector256.Max(difference, allowed), allowed).AsUInt32();
                    bits |= (ulong)Vector256.Equals(near, Vector256<uint>.AllBitsSet).ExtractMostSignificantBits() << i;
                }
                var left = cell.Left + k * 64;
                open[(y - cell.Top) * stride + k] = bits & CoverageBits.Range(visible.Left - left, visible.Right - left);
            }
        }
    }

    /// <summary>
    /// 圖層座標 (x, y) 起連續 256 個像素：剛好是某一格的一整列就直接指過去，
    /// 圖層有位移、跨兩格的才拼進 <paramref name="buffer"/>。
    /// </summary>
    private static unsafe uint* Row(TileSnapshot pixels, int x, int y, uint* buffer)
    {
        var idx = TileIndex.FromPixel(x, y);
        var skip = x & (Tile.Size - 1);
        var from = (y & (Tile.Size - 1)) * Tile.Size;
        var tile = pixels.GetTile(idx);
        if (skip == 0 && tile != null) return (uint*)tile.Pixels + from;

        var row = new Span<uint>(buffer, Tile.Size);
        row.Clear();
        if (tile != null) new Span<uint>((uint*)tile.Pixels + from + skip, Tile.Size - skip).CopyTo(row);
        if (skip > 0 && pixels.GetTile(idx with { X = idx.X + 1 }) is { } next)
            new Span<uint>((uint*)next.Pixels + from, skip).CopyTo(row[(Tile.Size - skip)..]);
        return buffer;
    }

    /// <summary>
    /// 從位元圖座標 (x, y) 擴散，回傳走到的 bit；走過的從 <paramref name="open"/> 拿掉。
    /// 一次吃掉一整段連續的橫條（段內以 word 為單位），上下兩列裡碰到的每一段只記段首。
    /// </summary>
    private static ulong[] Spread(ulong[] open, int stride, int x, int y)
    {
        var filled = new ulong[open.Length];
        var seeds = new Stack<(int X, int Y)>();
        seeds.Push((x, y));
        while (seeds.TryPop(out var seed))
        {
            var row = seed.Y * stride;
            var word = seed.X >> 6;
            var bit = seed.X & 63;
            if ((open[row + word] >> bit & 1) == 0) continue; // 這一段已經從別的方向走過了

            // 往左右各找第一個走不過去的像素；護欄全是 0，一定找得到
            var l = word;
            var wall = ~open[row + l] & (~0UL >> (63 - bit));
            while (wall == 0) wall = ~open[row + --l];
            var left = l * 64 + 64 - BitOperations.LeadingZeroCount(wall);

            var r = word;
            wall = ~open[row + r] & (~0UL << bit);
            while (wall == 0) wall = ~open[row + ++r];
            var right = r * 64 + BitOperations.TrailingZeroCount(wall);

            ulong above = 0, below = 0;
            for (var i = left >> 6; i <= (right - 1) >> 6; i++)
            {
                var run = CoverageBits.Range(left - i * 64, right - i * 64);
                open[row + i] &= ~run;
                filled[row + i] |= run;
                above = PushStarts(i, seed.Y - 1, run, above);
                below = PushStarts(i, seed.Y + 1, run, below);
            }
        }
        return filled;

        // carry＝左邊那個 word 的最後一個像素也走得過去：那一段的段首已經記過了
        ulong PushStarts(int i, int row, ulong run, ulong carry)
        {
            var candidates = open[row * stride + i] & run;
            for (var starts = candidates & ~((candidates << 1) | carry); starts != 0; starts &= starts - 1)
                seeds.Push((i * 64 + BitOperations.TrailingZeroCount(starts), row));
            return candidates >> 63;
        }
    }

    /// <summary>把一格的 bit 攤成 0／255 的覆蓋度。</summary>
    private static MaskTile? Expand(ReadOnlySpan<ulong> bits, int stride)
    {
        ulong any = 0, all = ~0UL;
        for (var y = 0; y < MaskTile.Size; y++)
        {
            foreach (var word in bits.Slice(y * stride, WordsPerTile))
            {
                any |= word;
                all &= word;
            }
        }
        if (any == 0) return null;
        if (all == ~0UL) return MaskTile.Solid;

        var alpha = new byte[MaskTile.Size * MaskTile.Size];
        var to = MemoryMarshal.Cast<byte, ulong>(alpha.AsSpan());
        var at = 0;
        for (var y = 0; y < MaskTile.Size; y++)
        {
            foreach (var word in bits.Slice(y * stride, WordsPerTile))
            {
                for (var shift = 0; shift < 64; shift += 8) to[at++] = CoverageBits.ToBytes(word >> shift);
            }
        }
        return MaskTile.Compact(alpha);
    }
}
