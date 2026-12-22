namespace MinePainter.Core.AI;

/// <summary>
/// 模型的原始遮罩 → 乾淨的主體。模型沒把握的地方會給中間值，直接當 alpha 就是一塊一塊的半透明殘影
/// （使用者 2026-12-22：「去背就是把主體拉出來，會有這些東西就代表根本沒清乾淨」）。
/// 規則：半透明只准出現在輪廓邊上窄窄一圈（毛髮、抗鋸齒）；大片的半透明整塊決定留或不留。
/// 在模型的解析度（1024）上做，放大之後邊緣自然是柔的。
/// </summary>
internal static class MaskCleanup
{
    /// <summary>輪廓內外各留幾格給半透明。</summary>
    private const int Band = 8;

    /// <summary>半透明寬到 2×這個＋1 格就算「一大片」；放寬會漏掉帽緣那種十幾格寬的半透明。</summary>
    private const int Wide = 4;

    /// <summary>沒把握的區域輪廓凹凸不平，磨順的半徑。</summary>
    private const int Smooth = 6;

    public static byte[] Apply(byte[] mask, int width, int height)
    {
        var n = mask.Length;
        var semi = Array.ConvertAll(mask, m => m is > 15 and < 240 ? (byte)255 : (byte)0);
        var haze = BackgroundRemover.Shift(BackgroundRemover.Shift(semi, width, height, -Wide), width, height, Wide);
        var nearHaze = BackgroundRemover.Shift(haze, width, height, 12);

        // 1. 大片半透明：整塊看平均，過半就全留，不然全去
        var core = Array.ConvertAll(mask, m => m >= 128 ? (byte)255 : (byte)0);
        var (label, regions) = Label(haze, 255, mask, width, height);
        for (var i = 0; i < n; i++)
            if (label[i] > 0) core[i] = regions[label[i]].Mean >= 128 ? (byte)255 : (byte)0;
        var smooth = Blur(Blur(core, width, height, Smooth), width, height, Smooth);
        for (var i = 0; i < n; i++)
            if (nearHaze[i] != 0) core[i] = smooth[i] >= 128 ? (byte)255 : (byte)0;

        // 2. 零星碎塊丟掉；小但模型很有把握的（頭飾、光環）留著
        (label, regions) = Label(core, 255, mask, width, height);
        var largest = regions.Max(r => r.Area);
        for (var i = 0; i < n; i++)
        {
            if (label[i] == 0) continue;
            var r = regions[label[i]];
            if (r.Area < largest * 0.02 && (r.Mean < 230 || r.Area < largest * 0.001)) core[i] = 0;
        }

        // 3. 主體裡的破洞：模型從頭到尾沒說過那是背景，就補起來
        (label, regions) = Label(core, 0, mask, width, height);
        for (var i = 0; i < n; i++)
            if (label[i] > 0 && regions[label[i]].Min > 25) core[i] = 255;

        // 4. 輪廓邊上照模型的軟邊；被改過的地方用新輪廓的柔邊；離輪廓遠的一律全有或全無
        var soft = Blur(core, width, height, 2);
        var inner = BackgroundRemover.Shift(core, width, height, -Band);
        var outer = BackgroundRemover.Shift(core, width, height, Band);
        var output = new byte[n];
        for (var i = 0; i < n; i++)
            output[i] = inner[i] != 0 ? (byte)255
                : outer[i] == 0 ? (byte)0
                : haze[i] != 0 || core[i] != 0 != mask[i] >= 128 ? soft[i]
                : mask[i];
        return output;
    }

    /// <summary>
    /// 把 other 看到、mask 漏掉的小塊補進 mask（就地）。只收貼著主體、不到主體一成的：
    /// 再大就不是漏掉，是兩次認的主體不同，以 mask 為準。
    /// </summary>
    public static void AddMissing(byte[] mask, byte[] other, int width, int height)
    {
        var r = Math.Max(1, Math.Max(width, height) / 512);
        var core = Array.ConvertAll(mask, m => m >= 128 ? (byte)255 : (byte)0);
        var area = core.Count(c => c != 0);
        var missing = new byte[mask.Length];
        for (var i = 0; i < mask.Length; i++)
            if (other[i] >= 128 && core[i] == 0) missing[i] = 255;
        // 輪廓差一兩格的細邊不算漏
        var solid = BackgroundRemover.Shift(BackgroundRemover.Shift(missing, width, height, -r), width, height, r);
        var near = BackgroundRemover.Shift(core, width, height, r + 1);
        var (label, regions) = Label(solid, 255, other, width, height);
        var attached = new bool[regions.Count];
        for (var i = 0; i < mask.Length; i++) if (near[i] != 0) attached[label[i]] = true;
        var rejected = new byte[mask.Length];
        var queue = new Queue<int>();
        for (var i = 0; i < mask.Length; i++)
        {
            if (solid[i] == 0) continue;
            if (attached[label[i]] && regions[label[i]].Area < area * 0.1) queue.Enqueue(i);
            else rejected[i] = 255;
        }
        rejected = BackgroundRemover.Shift(rejected, width, height, 2 * r);
        // 從收下的塊沿著缺口本身長滿：直接擴張是方的，補丁邊緣會切出直角
        var fill = new byte[mask.Length];
        foreach (var i in queue) fill[i] = 255;
        while (queue.TryDequeue(out var i))
        {
            int x = i % width, y = i / width;
            for (var ny = Math.Max(0, y - 1); ny <= Math.Min(height - 1, y + 1); ny++)
            for (var nx = Math.Max(0, x - 1); nx <= Math.Min(width - 1, x + 1); nx++)
            {
                var n = ny * width + nx;
                if (fill[n] != 0 || missing[n] == 0 || rejected[n] != 0) continue;
                fill[n] = 255;
                queue.Enqueue(n);
            }
        }
        fill = BackgroundRemover.Shift(fill, width, height, r); // 連柔邊一起帶進來
        for (var i = 0; i < mask.Length; i++)
            if (fill[i] != 0) mask[i] = Math.Max(mask[i], other[i]);
    }

    private static byte[] Blur(byte[] mask, int width, int height, int radius) =>
        Array.ConvertAll(GuidedFilter.Box(Array.ConvertAll(mask, m => (float)m), width, height, radius),
            v => (byte)Math.Clamp(v + 0.5f, 0f, 255f));

    internal readonly record struct Region(int Area, double Mean, int Min);

    /// <summary>標出 map 等於 value 的連通區（預設 8 向），附上各區在 mask 裡的統計；編號從 1 起，0＝不屬於任何區。</summary>
    internal static (int[] Label, List<Region> Regions) Label(byte[] map, byte value, byte[] mask, int width, int height, bool diagonal = true)
    {
        var label = new int[map.Length];
        var regions = new List<Region> { default };
        var stack = new Stack<int>();
        for (var start = 0; start < map.Length; start++)
        {
            if (map[start] != value || label[start] != 0) continue;
            int id = regions.Count, area = 0, min = 255;
            long sum = 0;
            label[start] = id;
            stack.Push(start);
            while (stack.TryPop(out var i))
            {
                area++;
                sum += mask[i];
                min = Math.Min(min, mask[i]);
                int x = i % width, y = i / width;
                for (var ny = Math.Max(0, y - 1); ny <= Math.Min(height - 1, y + 1); ny++)
                for (var nx = Math.Max(0, x - 1); nx <= Math.Min(width - 1, x + 1); nx++)
                {
                    var j = ny * width + nx;
                    if (map[j] != value || label[j] != 0 || !diagonal && nx != x && ny != y) continue;
                    label[j] = id;
                    stack.Push(j);
                }
            }
            regions.Add(new Region(area, sum / (double)area, min));
        }
        return (label, regions);
    }
}
