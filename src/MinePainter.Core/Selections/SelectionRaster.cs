using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
using MinePainter.Core.Compositing;
using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.Selections;

/// <summary>
/// 選取在螢幕解析度下的樣子（螞蟻線、淡藍底、形狀預覽的裁切），畫面端拿去當 8-bit 影像貼。
///
/// 以前是描出輪廓路徑再交給 Skia 描邊，成本正比於轉角數：相片上的魔術棒選取有幾十萬個轉角，
/// render thread 每一幀光這一項就要 60 ms 以上，選取留在畫面上整個介面就一直卡（2026-12-24）。
/// 這裡的成本只跟螢幕像素數有關，而且視埠或選取變了才要重算。任何執行緒都能呼叫，不需要鎖。
///
/// 變換只能是（正的）縮放＋平移；輸出影像一個像素一個位元組，列與列緊接著，沒有補白。
/// </summary>
public static class SelectionRaster
{
    /// <summary>邊線往哪個方向走是一格一格看的：格子從 device 的左上角切起，邊長這麼多個像素。</summary>
    public const int Cell = 16;

    /// <summary>分給各執行緒的一份是幾列。</summary>
    private const int Band = Cell;

    /// <summary>只沾到這麼一點點（裝置像素）不算：浮點誤差會讓對齊的邊多沾到隔壁一格。</summary>
    private const double Sliver = 1e-3;

    /// <summary>
    /// 一個方向上，某個裝置像素蓋到位元圖的 [First, Last]；沒蓋到＝First 比 Last 大。
    /// Cut＝有一部分落在裁切範圍外，那邊等於沒選到。
    /// </summary>
    private readonly record struct Footprint(int First, int Last, bool Cut);

    /// <summary>
    /// 連續幾個裝置像素 [From, To)，輸出時在同一個 word 裡。
    /// Word＝它們蓋到的都是來源的哪一個 word；−1＝單獨一個像素，跨 word 或被裁到，要逐 word 看。
    /// </summary>
    private readonly record struct Run(int From, int To, int Word);

    /// <summary>
    /// 選取的邊線。線畫在選取範圍裡面那一側，選取貼著畫布邊或畫面邊時整條線都還看得到。
    /// </summary>
    /// <param name="mask">選取。</param>
    /// <param name="toDevice">遮罩座標 → 裝置像素。</param>
    /// <param name="device">要算的範圍（裝置像素）；輸出影像的左上角對到它的左上角。</param>
    /// <param name="thickness">線寬（裝置像素）。</param>
    /// <param name="clip">選取只剩這個範圍（裝置座標，可以有小數），被切到的地方也有邊線；null＝不裁。</param>
    /// <param name="edge">線上的像素＝255，其餘 0。</param>
    /// <param name="slash">往「/」走的那幾格線放這裡，不放 <paramref name="edge"/>（為什麼要分開見 <see cref="SlashCells"/>）。</param>
    /// <param name="inside">線以內的像素＝255，其餘 0；不需要就傳 <see cref="IntPtr.Zero"/>。</param>
    /// <returns><paramref name="slash"/> 裡有沒有線。</returns>
    public static unsafe bool Edges(SelectionMask mask, SKMatrix toDevice, SKRectI device, int thickness, SKRect? clip,
        IntPtr edge, IntPtr slash, IntPtr inside)
    {
        var bits = mask.Bits;
        // 外圍多算一圈線寬：畫面邊緣的像素要知道外面還是不是選取，才不會在畫面邊上多出一條線
        var columns = Footprints(device.Left - thickness, device.Width + 2 * thickness, toDevice.ScaleX, toDevice.TransX,
            clip?.Left, clip?.Right, bits.OriginX, bits.Stride * 64);
        var rows = Footprints(device.Top - thickness, device.Height + 2 * thickness, toDevice.ScaleY, toDevice.TransY,
            clip?.Top, clip?.Bottom, bits.OriginY, bits.Rows);

        // 每個裝置像素兩個 bit：蓋到的範圍裡「有選到的」與「全部都選到」。
        // 輸出的第一個像素放在第 1 個 word 的開頭，第 0 個 word 留給左邊多算的那一圈
        var stride = (device.Width + 63) / 64 + 2;
        var shift = 64 - thickness;
        // 平移畫布時每一幀都要算一次：各 new 一塊會直接進 LOH，一路拖就一路 gen2 GC
        var pool = ArrayPool<ulong>.Shared;
        var any = pool.Rent(stride * rows.Length);
        var all = pool.Rent(stride * rows.Length);
        var runs = Group(columns, shift);

        CompositeWorkers.Run((rows.Length + Band - 1) / Band, band =>
        {
            var joined = new ulong[bits.Stride];
            var common = new ulong[bits.Stride];
            var end = Math.Min(rows.Length, (band + 1) * Band);
            for (var y = band * Band; y < end; y++)
            {
                var anyRow = any.AsSpan(y * stride, stride);
                var allRow = all.AsSpan(y * stride, stride);
                anyRow.Clear(); // 借來的裡面是上一次的
                allRow.Clear();
                if (rows[y].First > rows[y].Last) continue;
                if (y > band * Band && rows[y] == rows[y - 1]) // 放大時連續好幾列蓋到的是同一列
                {
                    any.AsSpan((y - 1) * stride, stride).CopyTo(anyRow);
                    all.AsSpan((y - 1) * stride, stride).CopyTo(allRow);
                    continue;
                }
                Merge(bits, rows[y], joined, common);
                Shrink(runs, columns, joined, common, anyRow, allRow, shift);
                if (rows[y].Cut) allRow.Clear();
            }
        });

        Span<byte> Row(IntPtr image, int y) => new((byte*)image + (long)y * device.Width, device.Width);

        var slanted = false;
        CompositeWorkers.Run((device.Height + Band - 1) / Band, band =>
        {
            var top = band * Band;
            var end = Math.Min(device.Height, top + Band);
            for (var x = 0; x < device.Width; x += 64)
            {
                var visible = CoverageBits.Range(0, device.Width - x);
                var first = (top + thickness) * stride + 1 + x / 64;
                for (int y = top, at = first; y < end; y++, at += stride)
                {
                    // 線以內＝整個像素都選到，而且線寬以內的鄰居都沾得到選取
                    var core = all[at];
                    for (var near = at - thickness * stride; core != 0 && near <= at + thickness * stride; near += stride)
                    {
                        core &= any[near];
                        for (var d = 1; d <= thickness; d++)
                        {
                            core &= any[near] << d | any[near - 1] >> (64 - d);
                            core &= any[near] >> d | any[near + 1] << (64 - d);
                        }
                    }
                    if (inside != IntPtr.Zero) Write(Row(inside, y)[x..], core);
                    all[at] = any[at] & ~core & visible; // 這個 word 看完了，拿來放線
                }

                var cells = SlashCells(all, first, stride, end - top);
                for (int y = top, at = first; y < end; y++, at += stride)
                {
                    Write(Row(edge, y)[x..], all[at] & ~cells);
                    Write(Row(slash, y)[x..], all[at] & cells);
                    if ((all[at] & cells) != 0) slanted = true;
                }
            }
        });
        pool.Return(any);
        pool.Return(all);
        return slanted;
    }

    /// <summary>
    /// 一個 word 寬、一格高的線裡，哪幾格是往「/」走的（那一格的 bit 全是 1）。
    ///
    /// 螞蟻線的條紋看的是 x+y。線跟條紋平行時 x+y 幾乎不變，整段同色、整段一起閃，白底上有一半的時間看不見；
    /// 這幾格要換成看 x−y 的條紋。橫、直的線兩者跨的範圍一樣大，矩形的角最多剛好兩倍，
    /// 所以矩形不管多大、線多寬、被格子切在哪裡都不會換。
    /// </summary>
    private static ulong SlashCells(ulong[] lines, int first, int stride, int rows)
    {
        static int Reach(uint found) => BitOperations.Log2(found) - BitOperations.TrailingZeroCount(found);

        ulong cells = 0;
        for (var x = 0; x < 64; x += Cell)
        {
            uint sums = 0, differences = 0; // 第 n 個 bit＝有像素落在 x+y＝n（x−y＝n−15）
            for (var y = 0; y < rows; y++)
            {
                var row = (uint)(lines[first + y * stride] >> x) & 0xFFFF;
                sums |= row << y;
                differences |= row << (Cell - 1 - y);
            }
            if (sums != 0 && Reach(differences) > 2 * Reach(sums)) cells |= CoverageBits.Range(x, x + Cell);
        }
        return cells;
    }

    /// <summary>
    /// 選取的覆蓋度（0–255），每個裝置像素取最近的那一格 —— 拖曳中的預覽用，柔邊看得出來就好。
    /// 參數同 <see cref="Edges"/>。
    /// </summary>
    public static unsafe void Coverage(SelectionMask mask, SKMatrix toDevice, SKRectI device, IntPtr coverage)
    {
        static int Source(int pixel, float scale, float translate) => (int)Math.Floor((pixel + 0.5 - translate) / scale);

        var columns = new int[device.Width];
        for (var x = 0; x < columns.Length; x++) columns[x] = Source(device.Left + x, toDevice.ScaleX, toDevice.TransX);

        CompositeWorkers.Run((device.Height + Band - 1) / Band, band =>
        {
            var end = Math.Min(device.Height, (band + 1) * Band);
            for (var y = band * Band; y < end; y++)
            {
                var row = new Span<byte>((byte*)coverage + (long)y * device.Width, device.Width);
                var sourceY = Source(device.Top + y, toDevice.ScaleY, toDevice.TransY);
                var from = (sourceY & (MaskTile.Size - 1)) * MaskTile.Size;
                for (var x = 0; x < row.Length;)
                {
                    // 同一格裡的連續像素只查一次
                    var idx = TileIndex.FromPixel(columns[x], sourceY);
                    var tileEnd = (idx.X + 1) * MaskTile.Size;
                    var alpha = mask.Mask.GetForRead(idx)?.Alpha;
                    for (; x < row.Length && columns[x] < tileEnd; x++)
                        row[x] = alpha == null ? (byte)0 : alpha[from + (columns[x] & (MaskTile.Size - 1))];
                }
            }
        });
    }

    private static Footprint[] Footprints(int from, int count, double scale, double translate,
        float? clipFrom, float? clipTo, int origin, int size)
    {
        double low = clipFrom ?? double.NegativeInfinity, high = clipTo ?? double.PositiveInfinity;
        var result = new Footprint[count];
        for (var i = 0; i < count; i++)
        {
            double start = from + i, end = start + 1;
            if (end <= low + Sliver || start >= high - Sliver)
            {
                result[i] = new Footprint(0, -1, true);
                continue;
            }
            var first = Math.Floor((Math.Max(start, low) + Sliver - translate) / scale) - origin;
            var last = Math.Ceiling((Math.Min(end, high) - Sliver - translate) / scale) - 1 - origin;
            // 夾在位元圖內；最外圈是護欄（全 0），所以伸出去的部分等於沒選到
            result[i] = new Footprint((int)Math.Clamp(first, 0, size), (int)Math.Clamp(last, -1, size - 1),
                start < low - Sliver || end > high + Sliver);
        }
        return result;
    }

    private static List<Run> Group(Footprint[] columns, int shift)
    {
        static int WordOf(Footprint f) => !f.Cut && f.First >> 6 == f.Last >> 6 ? f.First >> 6 : -1;

        var runs = new List<Run>();
        for (var i = 0; i < columns.Length;)
        {
            var from = i++;
            if (columns[from].First > columns[from].Last) continue;
            var word = WordOf(columns[from]);
            while (word >= 0 && i < columns.Length && (i + shift) % 64 != 0 &&
                   columns[i].First <= columns[i].Last && WordOf(columns[i]) == word) i++;
            runs.Add(new Run(from, i, word));
        }
        return runs;
    }

    /// <summary>把一個裝置列蓋到的幾列位元圖疊起來：至少一列有選到的、每一列都選到的。</summary>
    private static void Merge(CoverageBits bits, Footprint rows, ulong[] joined, ulong[] common)
    {
        var first = bits.Words.AsSpan(rows.First * bits.Stride, bits.Stride);
        first.CopyTo(joined);
        first.CopyTo(common);
        for (var y = rows.First + 1; y <= rows.Last; y++)
        {
            var row = bits.Words.AsSpan(y * bits.Stride, bits.Stride);
            for (var i = 0; i < row.Length; i++)
            {
                joined[i] |= row[i];
                common[i] &= row[i];
            }
        }
    }

    /// <summary>橫向縮到裝置像素。整個 word 全空或全滿的一次帶過，只有邊線附近才逐像素看。</summary>
    private static void Shrink(List<Run> runs, Footprint[] columns, ulong[] joined, ulong[] common,
        Span<ulong> any, Span<ulong> all, int shift)
    {
        foreach (var (from, to, word) in runs)
        {
            ulong some = 0, every = 0;
            var at = from + shift;
            if (word < 0)
            {
                var (first, last, cut) = columns[from];
                bool touched = false, full = !cut;
                for (var w = first >> 6; w <= last >> 6; w++)
                {
                    var covered = CoverageBits.Range(first - w * 64, last + 1 - w * 64);
                    touched |= (joined[w] & covered) != 0;
                    full &= (common[w] & covered) == covered;
                }
                some = (touched ? 1UL : 0) << at;
                every = (full ? 1UL : 0) << at;
            }
            else if (common[word] == ~0UL)
            {
                some = every = CoverageBits.Range(at & 63, (at & 63) + to - from);
            }
            else if (joined[word] != 0)
            {
                ulong either = joined[word], both = common[word];
                for (var x = from; x < to; x++)
                {
                    // 刻意不用 if：零碎的選取裡每個像素都猜不準，猜錯比算完還貴
                    var (first, last, _) = columns[x];
                    var covered = ((2UL << (last - first)) - 1) << first;
                    some |= ((either & covered) != 0 ? 1UL : 0) << (x + shift);
                    every |= ((both & covered) == covered ? 1UL : 0) << (x + shift);
                }
            }
            any[at >> 6] |= some;
            all[at >> 6] |= every;
        }
    }

    /// <summary>64 個 bit 攤成位元組寫到列上；列尾不滿 64 個像素的，多的丟掉 —— 寫出去就是踩到別人的記憶體。</summary>
    private static void Write(Span<byte> row, ulong bits)
    {
        Span<ulong> bytes = stackalloc ulong[8];
        for (var i = 0; i < bytes.Length; i++) bytes[i] = CoverageBits.ToBytes(bits >> (i * 8));
        MemoryMarshal.AsBytes(bytes)[..Math.Min(row.Length, 64)].CopyTo(row);
    }
}
