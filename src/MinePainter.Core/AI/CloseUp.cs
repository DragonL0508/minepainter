using SkiaSharp;

namespace MinePainter.Core.AI;

/// <summary>
/// 第二輪：整張圖縮到 1024 時細線會糊掉，白帽子、髮尾這種只靠線稿跟背景分開的地方就認不準
/// （使用者 2026-12-22：「明明肉眼可見的是分離的」）。把幾次看法不一致的小地方裁出來放大再看，
/// 再用圖割決定去留：模型的把握度出主意，分界落在原圖的線條上，同一塊被線圍住的地方一起決定。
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

        var core = Array.ConvertAll(clean, m => m >= 128 ? (byte)255 : (byte)0);
        dispute = SmallAndAttached(dispute, 2, core, side, area);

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

        // 第一輪每次都看走眼的地方沒有「不一致」，放大才看得出來：跟第一輪差很多的也算爭議
        for (var i = 0; i < n; i++)
            if (weights[i] > 0.5f && sums[i] / weights[i] - mean[i] > 64) dispute[i] = 255;
        dispute = SmallAndAttached(dispute, 1, core, side, area);
        var zone = BackgroundRemover.Shift(dispute, side, side, 6);
        var belief = new float[n];
        for (var i = 0; i < n; i++)
        {
            if (weights[i] <= 0.3f) zone[i] = 0;
            // 放大看只加分不扣分：變得更不像，多半是裁圖少了線索（盆栽下面的木架會被當背景）
            else belief[i] = Math.Max(mean[i], 0.3f * mean[i] + 0.7f * sums[i] / weights[i]);
        }
        var cut = Cut(rgb, belief, zone, core, side);
        FillEnclosed(cut, zone, evidence, weights, side, area);
        DropStray(cut, core, views, side, area);

        // 分界內外各一格留軟邊，其餘全有或全無
        var inner = BackgroundRemover.Shift(cut, side, side, -1);
        var outer = BackgroundRemover.Shift(cut, side, side, 1);
        var deep = BackgroundRemover.Shift(cut, side, side, -2);
        var soft = GuidedFilter.Box(Array.ConvertAll(cut, c => (float)c), side, side, 1);
        for (var i = 0; i < n; i++)
        {
            if (deep[i] != 0 && weights[i] > 0.5f) clean[i] = 255; // 放大看過的地方，輪廓裡面不留半透明
            if (zone[i] == 0) continue;
            var own = Math.Clamp((belief[i] - 30) / 0.6f, 0, 255); // 放大看的把握度偏保守，拉開對比
            clean[i] = inner[i] != 0 ? (byte)255
                : outer[i] == 0 ? (byte)0
                : (byte)Math.Clamp(cut[i] != 0 ? Math.Max(own, soft[i]) : Math.Min(own, soft[i]), 0, 255);
        }
        return clean;
    }

    /// <summary>去掉毛邊後，只留貼著主體、又不太大的區塊。</summary>
    private static byte[] SmallAndAttached(byte[] map, int open, byte[] core, int side, int area)
    {
        map = BackgroundRemover.Shift(BackgroundRemover.Shift(map, side, side, -open), side, side, open);
        var near = BackgroundRemover.Shift(core, side, side, 4);
        var (label, regions) = MaskCleanup.Label(map, 255, map, side, side);
        var touches = new bool[regions.Count];
        for (var i = 0; i < map.Length; i++) if (near[i] != 0) touches[label[i]] = true;
        for (var i = 0; i < map.Length; i++)
            if (!touches[label[i]] || regions[label[i]].Area is var a && (a <= 40 || a >= area * 0.06)) map[i] = 0;
        return map;
    }

    /// <summary>zone 裡重新切主體與背景，外面照 core。顏色差越大的地方切起來越便宜，所以會沿著線稿切。</summary>
    private static byte[] Cut(float[] rgb, float[] belief, byte[] zone, byte[] core, int side)
    {
        const float smooth = 4f, noise = 8f / 255; // 色差遠小於 noise 的算同一塊
        const float half = 0.35f;                  // 把握度過這條線就偏主體；真的背景幾乎都是 0
        var n = side * side;
        var node = new int[n];
        var count = 0;
        for (var i = 0; i < n; i++) node[i] = zone[i] != 0 ? count++ : -1;
        var graph = new GrabCut.MaxFlow(count, count * 4);
        var pull = new float[count];
        for (var y = 0; y < side; y++)
        for (var x = 0; x < side; x++)
        {
            var i = y * side + x;
            if (node[i] >= 0)
            {
                var b = belief[i] / 255;
                pull[node[i]] += Math.Clamp(MathF.Log((b + 0.02f) / (1.02f - b) * (1 - half) / half), -3, 3);
            }
            Link(i, x + 1, y, 1);
            Link(i, x, y + 1, 1);
            Link(i, x + 1, y + 1, 0.7f);
            Link(i, x - 1, y + 1, 0.7f);
        }
        for (var k = 0; k < count; k++) graph.AddTerminal(k, Math.Max(pull[k], 0), Math.Max(-pull[k], 0));
        graph.Compute();
        var cut = (byte[])core.Clone();
        for (var i = 0; i < n; i++)
            if (node[i] >= 0) cut[i] = graph.IsSource(node[i]) ? (byte)255 : (byte)0;
        return cut;

        void Link(int i, int x, int y, float weight)
        {
            if (x < 0 || x >= side || y >= side) return;
            var j = y * side + x;
            int a = node[i], b = node[j];
            if (a < 0 && b < 0) return;
            float far = 0;
            for (var c = 0; c < 3; c++) far = Math.Max(far, Math.Abs(rgb[c * n + i] - rgb[c * n + j]));
            var cost = smooth * weight * Math.Max(MathF.Exp(-far * far / (2 * noise * noise)), 0.02f);
            if (a >= 0 && b >= 0) graph.AddEdge(a, b, cost);
            else if (a >= 0) pull[a] += core[j] != 0 ? cost : -cost; // 隔壁已經定案
            else pull[b] += core[i] != 0 ? cost : -cost;
        }
    }

    /// <summary>被主體圍住、又有哪一次覺得是主體的洞補滿（髮束間的亮部）。真的空隙每次都會說是背景。</summary>
    private static void FillEnclosed(byte[] cut, byte[] zone, byte[] evidence, float[] weights, int side, int area)
    {
        // 只走上下左右，斜的細線才圍得住
        var (label, regions) = MaskCleanup.Label(cut, 0, evidence, side, side, diagonal: false);
        var open = new bool[regions.Count];
        for (var i = 0; i < cut.Length; i++)
            if (weights[i] <= 0.5f || i < side || i >= cut.Length - side || i % side == 0 || i % side == side - 1) open[label[i]] = true;
        for (var i = 0; i < cut.Length; i++)
        {
            if (label[i] == 0 || open[label[i]]) continue;
            var r = regions[label[i]];
            if (r.Area < area * 0.001 ? r.Mean > 0.2 * 255 : r.Area < area * 0.02 && r.Mean > 0.35 * 255)
                cut[i] = zone[i] = 255;
        }
    }

    /// <summary>新增的部分要像主體的一部分：大半懸在外面的（背景的電線、招牌）、第一輪完全沒感覺的都不要。</summary>
    private static void DropStray(byte[] cut, byte[] core, byte[][] views, int side, int area)
    {
        var n = cut.Length;
        var added = new byte[n];
        var hint = new byte[n];
        for (var i = 0; i < n; i++)
        {
            if (cut[i] != 0 && core[i] == 0) added[i] = 255;
            foreach (var v in views) hint[i] = Math.Max(hint[i], v[i]);
        }
        var (label, regions) = MaskCleanup.Label(added, 255, hint, side, side);
        var ring = new int[regions.Count];
        var attached = new int[regions.Count];
        for (var i = 0; i < n; i++)
        {
            if (added[i] != 0) continue;
            int x = i % side, id = 0;
            if (x > 0) id = label[i - 1];
            if (id == 0 && x < side - 1) id = label[i + 1];
            if (id == 0 && i >= side) id = label[i - side];
            if (id == 0 && i < n - side) id = label[i + side];
            ring[id]++;
            if (core[i] != 0) attached[id]++;
        }
        for (var i = 0; i < n; i++)
        {
            if (label[i] is not (> 0 and var id)) continue;
            if (attached[id] < ring[id] * 0.3 || regions[id].Area >= area * 0.001 && regions[id].Mean < 0.15 * 255) cut[i] = 0;
        }

        (label, regions) = MaskCleanup.Label(cut, 255, cut, side, side);
        for (var i = 0; i < n; i++)
            if (label[i] > 0 && regions[label[i]].Area < area * 0.001) cut[i] = 0;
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
