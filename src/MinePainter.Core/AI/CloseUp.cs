using SkiaSharp;

namespace MinePainter.Core.AI;

/// <summary>
/// 第二輪：整張圖縮到 1024 時細線會糊掉，白帽子、髮尾這種只靠線稿跟背景分開的地方就認不準
/// （使用者 2026-12-22：「明明肉眼可見的是分離的」）。把幾次看法不一致的小地方裁出來放大再看，只更新那裡。
/// 大範圍的爭議不處理：那是「誰才是主體」的問題，放大反而少了線索（相機旁的琴鍵會被撿回來）。
/// </summary>
internal static class CloseUp
{
    /// <summary>裁圖貼回時，邊緣幾格慢慢淡入：裁圖邊上的判斷不可靠。</summary>
    private const int Feather = 40;

    /// <summary>爭議加起來不到這麼多格就不值得再跑一次模型。</summary>
    private const int MinDispute = 250;

    /// <summary>看一塊裁圖（遮罩座標），回傳幾次的結果，每份都是裁圖大小。gamma 大於 1 是調暗。</summary>
    public delegate byte[][] Look(SKRectI tile, float gamma);

    /// <summary>views＝第一輪每次的遮罩（side×side）；rgb＝0..1 的平面 RGB；width、height＝原圖尺寸。</summary>
    public static byte[] Apply(byte[][] views, float[] rgb, int side, int width, int height, int maxTiles, Look look)
    {
        var n = side * side;
        var mean = new byte[n];
        var evidence = new byte[n]; // 每一格最像主體的那次
        var dispute = new byte[n];
        for (var i = 0; i < n; i++)
        {
            int sum = 0, min = 255, max = 0;
            foreach (var v in views) { sum += v[i]; min = Math.Min(min, v[i]); max = Math.Max(max, v[i]); }
            mean[i] = (byte)((sum + views.Length / 2) / views.Length);
            evidence[i] = (byte)max;
            if (max - min > 76 || mean[i] is > 25 and < 230) dispute[i] = 255;
        }
        var clean = MaskCleanup.Apply(mean, side, side);

        int area = 0, left = side, top = side, right = 0, bottom = 0;
        for (var i = 0; i < n; i++)
        {
            if (clean[i] < 128) continue;
            area++;
            left = Math.Min(left, i % side); right = Math.Max(right, i % side);
            top = Math.Min(top, i / side); bottom = Math.Max(bottom, i / side);
        }
        if (area == 0) return clean;

        // 只留貼著主體的小塊
        dispute = BackgroundRemover.Shift(BackgroundRemover.Shift(dispute, side, side, -2), side, side, 2);
        var nearCore = BackgroundRemover.Shift(Array.ConvertAll(clean, m => m >= 128 ? (byte)255 : (byte)0), side, side, 4);
        var (label, regions) = MaskCleanup.Label(dispute, 255, mean, side, side);
        var touches = new bool[regions.Count];
        for (var i = 0; i < n; i++) if (nearCore[i] != 0) touches[label[i]] = true;
        for (var i = 0; i < n; i++)
            if (!touches[label[i]] || regions[label[i]].Area is var a && (a <= 40 || a >= area * 0.06)) dispute[i] = 0;

        // 裁圖是主體的一半大：夠近看得到細線，又還認得出是什麼
        var span = Math.Max((right - left) * (double)width / side, (bottom - top) * (double)height / side) / 2;
        span = Math.Min(Math.Max(span, 256), Math.Min(width, height));
        var tw = Math.Clamp((int)(span / width * side), 1, side);
        var th = Math.Clamp((int)(span / height * side), 1, side);

        var sums = new float[n];
        var weights = new float[n];
        var todo = (byte[])dispute.Clone();
        var looked = false;
        for (var k = 0; k < maxTiles && Densest(todo, side, tw, th) is { } tile; k++)
        {
            looked = true;
            double light = 0;
            var count = 0;
            for (var y = tile.Top; y < tile.Bottom; y++)
            for (var x = tile.Left; x < tile.Right; x++)
            {
                var i = y * side + x;
                todo[i] = 0;
                if (dispute[i] == 0) continue;
                light += 0.299 * rgb[i] + 0.587 * rgb[n + i] + 0.114 * rgb[2 * n + i];
                count++;
            }
            // 亮處調暗、暗處調亮，把快融進背景的線拉出來
            var results = look(tile, light > count * 0.5 ? 2.2f : 1 / 2.2f);
            for (var y = tile.Top; y < tile.Bottom; y++)
            for (var x = tile.Left; x < tile.Right; x++)
            {
                int i = y * side + x, j = (y - tile.Top) * tw + x - tile.Left, sum = 0;
                foreach (var r in results) { sum += r[j]; evidence[i] = Math.Max(evidence[i], r[j]); }
                var edge = Math.Min(
                    Math.Min(tile.Left == 0 ? Feather : x - tile.Left + 1, tile.Right == side ? Feather : tile.Right - x),
                    Math.Min(tile.Top == 0 ? Feather : y - tile.Top + 1, tile.Bottom == side ? Feather : tile.Bottom - y));
                var w = Math.Min(edge, Feather) / (float)Feather;
                sums[i] += w * sum / results.Length;
                weights[i] += w;
            }
        }
        if (!looked) return clean;

        // 放大後更像主體的那幾塊才採用：變得更不像，多半是裁圖少了線索（盆栽下面的木架會被當背景）
        var gain = new double[regions.Count];
        for (var i = 0; i < n; i++)
            if (dispute[i] != 0 && weights[i] > 0) gain[label[i]] += sums[i] / weights[i] - mean[i];
        for (var i = 0; i < n; i++)
            if (gain[label[i]] <= 0) dispute[i] = 0;
        return Merge(mean, clean, evidence, dispute, sums, weights, side, area);
    }

    private static byte[] Merge(byte[] mean, byte[] clean, byte[] evidence, byte[] dispute, float[] sums, float[] weights, int side, int area)
    {
        var n = mean.Length;
        var near = GuidedFilter.Box(Array.ConvertAll(BackgroundRemover.Shift(dispute, side, side, 8), d => d / 255f), side, side, 4);
        var output = new byte[n];
        var zone = new bool[n]; // 以放大看的結果為準的地方
        var core = new byte[n];
        for (var i = 0; i < n; i++)
        {
            var a = Math.Min(weights[i], 1) * near[i];
            zone[i] = a > 0.5f;
            output[i] = clean[i];
            if (zone[i])
            {
                // 放大看的把握度普遍偏保守，拉開對比
                var close = Math.Clamp((sums[i] / weights[i] - 30) / 0.6f, 0, 255);
                output[i] = (byte)(mean[i] * (1 - a) + close * a + 0.5f);
            }
            if (output[i] >= 128) core[i] = 255;
        }

        // 外框線抓到了、裡面沒抓到：被線圍住，又有哪一次覺得是主體，就補滿。真的空隙每次都會說是背景。
        // 只走上下左右，斜的細線才圍得住
        var (label, regions) = MaskCleanup.Label(core, 0, evidence, side, side, diagonal: false);
        var open = new bool[regions.Count];
        var inZone = new int[regions.Count];
        var seen = new int[regions.Count];
        for (var i = 0; i < n; i++)
        {
            if (zone[i]) inZone[label[i]]++;
            if (weights[i] > 0.5f) seen[label[i]]++;
            if (i < side || i >= n - side || i % side == 0 || i % side == side - 1) open[label[i]] = true;
        }
        for (var i = 0; i < n; i++)
        {
            if (label[i] is not (> 0 and var id) || open[id]) continue;
            var r = regions[id];
            // 針孔大的洞多半是線稿之間的亮部：放大看過、有一點像就補
            if (r.Area < area * 0.001
                    ? r.Mean > 0.25 * 255 && seen[id] == r.Area
                    : r.Area < area * 0.02 && r.Mean > 0.35 * 255 && inZone[id] > r.Area * 0.2)
                core[i] = 255;
        }

        // 碎屑丟掉；輪廓內外兩三格留軟邊，其餘全有或全無
        (label, regions) = MaskCleanup.Label(core, 255, mean, side, side);
        for (var i = 0; i < n; i++)
            if (label[i] > 0 && regions[label[i]].Area < area * 0.001) core[i] = 0;
        var inner = BackgroundRemover.Shift(core, side, side, -2);
        var outer = BackgroundRemover.Shift(core, side, side, 3);
        var soft = GuidedFilter.Box(Array.ConvertAll(core, c => (float)c), side, side, 1);
        for (var i = 0; i < n; i++)
        {
            if (inner[i] != 0 && (zone[i] || output[i] < 128)) output[i] = 255;
            else if (!zone[i] && (core[i] == 0 || output[i] >= 128)) continue;
            else if (outer[i] == 0) output[i] = 0;
            else if (core[i] != 0 && output[i] < 128) output[i] = (byte)Math.Max(output[i], Math.Clamp(soft[i], 0, 255));
        }
        return output;
    }

    /// <summary>爭議最多的那塊裁圖；差不多多的位置取正中間，讓爭議離裁圖邊緣遠一點。太少就回傳 null。</summary>
    private static SKRectI? Densest(byte[] map, int side, int tw, int th)
    {
        var s = side + 1;
        var total = new int[s * s];
        for (var y = 0; y < side; y++)
        for (int x = 0, row = 0; x < side; x++)
        {
            if (map[y * side + x] != 0) row++;
            total[(y + 1) * s + x + 1] = total[y * s + x + 1] + row;
        }
        int Count(int x, int y) => total[(y + th) * s + x + tw] - total[y * s + x + tw] - total[(y + th) * s + x] + total[y * s + x];

        var best = 0;
        for (var y = 0; y <= side - th; y++)
        for (var x = 0; x <= side - tw; x++) best = Math.Max(best, Count(x, y));
        if (best < MinDispute) return null;

        double cx = 0, cy = 0;
        var ties = 0;
        for (var y = 0; y <= side - th; y++)
        for (var x = 0; x <= side - tw; x++)
            if (Count(x, y) >= best * 0.98) { cx += x; cy += y; ties++; }
        cx /= ties; cy /= ties;
        int bx = 0, by = 0;
        var nearest = double.MaxValue;
        for (var y = 0; y <= side - th; y++)
        for (var x = 0; x <= side - tw; x++)
        {
            var d = (x - cx) * (x - cx) + (y - cy) * (y - cy);
            if (d < nearest && Count(x, y) >= best * 0.98) (nearest, bx, by) = (d, x, y);
        }
        return new SKRectI(bx, by, bx + tw, by + th);
    }
}
