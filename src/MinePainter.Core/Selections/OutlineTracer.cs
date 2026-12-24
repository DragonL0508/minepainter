using System.Numerics;
using SkiaSharp;

namespace MinePainter.Core.Selections;

/// <summary>
/// 沿著位元圖的像素邊界描出封閉輪廓，成本 O(word 數 + 周長)。
/// 取代 <see cref="SKRegion.GetBoundaryPath"/>：它對圈數是平方成本，
/// 相片上點一下魔術棒（7 萬圈、70 萬個轉角）要 14 秒，這裡約 20 毫秒，轉角點完全相同。
///
/// 規則是「前景永遠在行進方向的右手邊」：外圈順時針、洞逆時針，Winding 與 EvenOdd 填出來都一樣。
/// 兩個前景像素只在對角相接時一律右轉（各自成圈），所以每條邊恰好走一次、圈與圈不交叉。
/// </summary>
internal static class OutlineTracer
{
    private const int Up = 0, Right = 1, Down = 2, Left = 3;

    /// <summary>描出整張位元圖的輪廓（doc 座標）；沒有任何前景回 null。</summary>
    public static SKPath? Trace(CoverageBits bits)
    {
        var b = bits.Words;
        int stride = bits.Stride, rows = bits.Rows;

        // 每一段橫條的起點＝一條「左邊是背景」的垂直邊，也是每一圈的起點候選；走過就清掉
        var starts = new ulong[b.Length];
        for (var y = 1; y < rows - 1; y++)
        {
            var row = y * stride;
            ulong carry = 0;
            for (var i = 0; i < stride; i++)
            {
                var w = b[row + i];
                starts[row + i] = w & ~((w << 1) | carry);
                carry = w >> 63;
            }
        }

        SKPath? path = null;
        var corners = new List<SKPoint>(256);
        for (var word = 0; word < starts.Length; word++)
        {
            while (starts[word] != 0)
            {
                corners.Clear();
                TraceLoop(word, corners);
                (path ??= new SKPath()).AddPoly(corners.ToArray(), close: true);
            }
        }
        return path;

        // 從一條垂直邊的下端往上走到回到同一條邊為止，只在轉彎處輸出頂點。
        // 四周的護欄保證下面的位元掃描一定停得下來，不必檢查邊界。
        void TraceLoop(int startWord, List<SKPoint> output)
        {
            var vx = startWord % stride * 64 + BitOperations.TrailingZeroCount(starts[startWord]);
            var vy = startWord / stride + 1;
            var dir = Up;
            while (true)
            {
                var turned = false;
                switch (dir)
                {
                    case Up:
                    {
                        var wi = vx >> 6;
                        var bit = 1UL << (vx & 63);
                        ref var edge = ref starts[(vy - 1) * stride + wi];
                        if ((edge & bit) == 0) return; // 回到起點那條邊
                        edge &= ~bit;
                        vy--;
                        var above = (vy - 1) * stride;
                        if ((b[above + wi] & bit) == 0) { turned = true; dir = Right; }
                        else if (IsSet(above, vx - 1)) { turned = true; dir = Left; }
                        break;
                    }
                    case Right:
                    {
                        // 「下列變背景」或「上列變前景」最先遇到的那一格，一次跳 64 格
                        int below = vy * stride, above = (vy - 1) * stride;
                        var i = (vx + 1) >> 6;
                        var stop = (~b[below + i] | b[above + i]) & (~0UL << ((vx + 1) & 63));
                        while (stop == 0)
                        {
                            i++;
                            stop = ~b[below + i] | b[above + i];
                        }
                        vx = i * 64 + BitOperations.TrailingZeroCount(stop);
                        turned = true;
                        dir = IsSet(below, vx) ? Up : Down;
                        break;
                    }
                    case Down:
                    {
                        vy++;
                        var below = vy * stride;
                        if (!IsSet(below, vx - 1)) { turned = true; dir = Left; }
                        else if (IsSet(below, vx)) { turned = true; dir = Right; }
                        break;
                    }
                    default:
                    {
                        int below = vy * stride, above = (vy - 1) * stride;
                        var i = (vx - 2) >> 6;
                        var last = (vx - 2) & 63;
                        var stop = (~b[above + i] | b[below + i]) & (~0UL >> (63 - last));
                        while (stop == 0)
                        {
                            i--;
                            stop = ~b[above + i] | b[below + i];
                        }
                        var x = i * 64 + 63 - BitOperations.LeadingZeroCount(stop);
                        vx = x + 1;
                        turned = true;
                        dir = IsSet(above, x) ? Down : Up;
                        break;
                    }
                }
                if (turned) output.Add(new SKPoint(vx + bits.OriginX, vy + bits.OriginY));
            }
        }

        bool IsSet(int row, int x) => (b[row + (x >> 6)] & (1UL << (x & 63))) != 0;
    }
}
