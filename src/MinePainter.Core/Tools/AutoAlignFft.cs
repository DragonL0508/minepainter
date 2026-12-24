using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MinePainter.Core.Tools;

/// <summary>
/// 自動對位粗搜用的二維 FFT（radix-2；邊長是 2 的次方、至少 16）。實部、虛部各一片，逐列緊密排列。
/// 兩個方向之間轉置一次、不轉回來，所以輸出的列與行是對調的：正轉再反轉就換回原樣，
/// 中間逐項相乘的人不必理會。
/// </summary>
internal static class AutoAlignFft
{
    /// <summary>就地轉換。反轉不除以邊長平方 —— 粗搜只看比值。</summary>
    /// <param name="columns">只有前幾行有資料、其餘是補的零：第一趟就只算這幾行。</param>
    public static unsafe void Transform(float[] re, float[] im, int size, int columns, bool inverse)
    {
        fixed (float* r = re, i = im)
        {
            Pass(r, i, size, (columns + 7) & ~7, inverse);
            Transpose(r, size);
            Transpose(i, size);
            Pass(r, i, size, size, inverse);
        }
    }

    /// <summary>沿直行做一維 FFT。蝶形以橫列為單位，一次就是八行一起算，不必把資料搬來搬去。</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe void Pass(float* re, float* im, int size, int columns, bool inverse)
    {
        float* spare = stackalloc float[size];
        for (int a = 1, b = 0; a < size; a++)
        {
            var bit = size >> 1;
            for (; (b & bit) != 0; bit >>= 1) b ^= bit;
            b ^= bit;
            if (a >= b) continue;
            Swap(re + a * size, re + b * size, spare, columns);
            Swap(im + a * size, im + b * size, spare, columns);
        }

        float* cos = stackalloc float[size / 2];
        float* sin = stackalloc float[size / 2];
        for (var k = 0; k < size / 2; k++)
        {
            var (s, c) = Math.SinCos(2 * Math.PI * k / size);
            cos[k] = (float)c;
            sin[k] = (float)(inverse ? s : -s);
        }

        // 一次只推進幾行：整片要掃 log2(size) 遍，放不進快取的話每一遍都在等記憶體
        const int Strip = 64;
        for (var left = 0; left < columns; left += Strip)
        {
            var width = Math.Min(Strip, columns - left);
            for (var half = 1; half < size; half *= 2)
            for (var top = 0; top < size; top += half * 2)
            for (var k = 0; k < half; k++)
            {
                var a = (top + k) * size + left;
                var b = a + half * size;
                var turn = k * (size / 2 / half);
                Butterfly(re + a, im + a, re + b, im + b, width, cos[turn], sin[turn]);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void Butterfly(float* ar, float* ai, float* br, float* bi, int width, float cos, float sin)
    {
        var wr = Vector256.Create(cos);
        var wi = Vector256.Create(sin);
        for (var x = 0; x < width; x += 8)
        {
            var r = Vector256.Load(br + x);
            var i = Vector256.Load(bi + x);
            var tr = r * wr - i * wi;
            var ti = r * wi + i * wr;
            var pr = Vector256.Load(ar + x);
            var pi = Vector256.Load(ai + x);
            (pr + tr).Store(ar + x);
            (pi + ti).Store(ai + x);
            (pr - tr).Store(br + x);
            (pi - ti).Store(bi + x);
        }
    }

    private static unsafe void Swap(float* a, float* b, float* spare, int count)
    {
        new Span<float>(a, count).CopyTo(new Span<float>(spare, count));
        new Span<float>(b, count).CopyTo(new Span<float>(a, count));
        new Span<float>(spare, count).CopyTo(new Span<float>(b, count));
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe void Transpose(float* data, int size)
    {
        const int Block = 16; // 小方塊對小方塊換：直著讀整行每一格都不在快取裡
        for (var top = 0; top < size; top += Block)
        for (var left = top; left < size; left += Block)
        for (var y = top; y < top + Block; y++)
        for (var x = Math.Max(left, y + 1); x < left + Block; x++)
            (data[y * size + x], data[x * size + y]) = (data[x * size + y], data[y * size + x]);
    }
}
