using MinePainter.Core.Compositing;
using MinePainter.Core.Layers;

namespace MinePainter.Core.AI;

/// <summary>
/// 綠幕、藍幕這類鮮豔的純色背景：模型只看 1024，細髮縫裡的背景會被當成主體留下來
/// （使用者 2026-12-22 回報「左側頭髮還有殘留的綠幕」），顏色卻認得出來。
/// 主體是誰仍由模型決定，這裡只重算緊貼背景色的那一圈，主體裡面偏綠的東西不會被挖掉。
/// 白、灰、黑底不做：主體身上常有一樣的顏色，分不出來。
/// </summary>
internal sealed class SolidBackdrop
{
    /// <summary>背景至少要這麼鮮豔（高色版與低色版的差，0..1）。</summary>
    private const float MinChroma = 0.4f;

    /// <summary>模型判成背景的像素至少這個比例是同一個顏色，才算純色背景。</summary>
    private const float MinUniform = 0.7f;

    /// <summary>背景色佔比過這個值就當成看得到背景；它周圍 <see cref="EdgeRadius"/> px 都用顏色重算。</summary>
    private const float Visible = 0.6f;
    private const int EdgeRadius = 3;

    /// <summary>佔比過這個值算「染到背景色」；從看得到的背景沿著它往窄縫裡追。</summary>
    private const float Tinted = 0.05f;

    private readonly float[] _color;
    private readonly bool[] _high; // 綠幕＝只有 G；洋紅＝R、B
    private readonly float _chroma;

    private SolidBackdrop(float[] color)
    {
        _color = color;
        var sorted = color.Order().ToArray();
        var split = sorted[2] - sorted[1] >= sorted[1] - sorted[0] ? sorted[2] : sorted[1];
        _high = Array.ConvertAll(color, v => v >= split);
        _chroma = Excess(color[0], color[1], color[2], out _);
    }

    /// <summary>從模型確定是背景的像素找純色背景；不是就回 null。</summary>
    public static SolidBackdrop? Detect(uint[] pixels, byte[] mask)
    {
        var bins = new int[4096]; // 每色版 4 bit
        var total = 0;
        for (var i = 0; i < pixels.Length; i++)
        {
            if (mask[i] > 5 || pixels[i] >> 24 != 255) continue;
            bins[Bin(pixels[i])]++;
            total++;
        }
        if (total < pixels.Length / 100 + 1) return null;
        var top = Array.IndexOf(bins, bins.Max());

        long r = 0, g = 0, b = 0;
        for (var i = 0; i < pixels.Length; i++)
        {
            if (mask[i] > 5 || pixels[i] >> 24 != 255 || Bin(pixels[i]) != top) continue;
            r += (pixels[i] >> 16) & 0xFF; g += (pixels[i] >> 8) & 0xFF; b += pixels[i] & 0xFF;
        }
        var scale = 255f * bins[top];
        var backdrop = new SolidBackdrop([r / scale, g / scale, b / scale]);
        if (backdrop._color.Max() - backdrop._color.Min() < MinChroma) return null; // 白、灰、黑

        var same = 0;
        for (var i = 0; i < pixels.Length; i++)
            if (mask[i] <= 5 && pixels[i] >> 24 == 255 && backdrop.Share(pixels[i]) > 0.85f) same++;
        return same >= total * MinUniform ? backdrop : null;
    }

    private static int Bin(uint p) => (int)(((p >> 12) & 0xF00) | ((p >> 8) & 0xF0) | ((p >> 4) & 0xF));

    /// <summary>
    /// 緊貼背景色的一圈（含窄縫）改用顏色算：mask 就地更新、去掉背景色的結果寫進 output。
    /// 連帶補回被模型啃掉的輪廓線。回傳重算過的範圍（非 0）。
    /// </summary>
    public byte[] Refine(uint[] pixels, byte[] mask, int width, int height, uint[] output)
    {
        var zone = BackgroundRemover.Shift(FindBackdrop(pixels, width, height, out var stained), width, height, EdgeRadius);

        // 主體本來就帶多少這個色調（金髮、綠衣服）：從重算範圍外的主體取，沒有更近的才看遠一點。0＝附近沒有主體
        var own = new byte[mask.Length];
        Parallel.For(0, mask.Length, BackgroundCores.Options(), i =>
        {
            if (zone[i] == 0 && stained[i] == 0 && mask[i] >= 250) own[i] = (byte)(1 + Math.Clamp(Excess(pixels[i], out _), 0f, 1f) * 254f);
        });
        var near = BackgroundRemover.Shift(own, width, height, EdgeRadius + 3);
        var far = BackgroundRemover.Shift(own, width, height, 32);

        // 模型的一格在大圖上是好幾個像素，輪廓會差這麼多
        var reach = 4 * Math.Max(1, (int)MathF.Ceiling(Math.Max(width, height) / 1024f));
        var subject = BackgroundRemover.Shift(Array.ConvertAll(mask, m => m >= 128 ? (byte)255 : (byte)0), width, height, reach);

        Parallel.For(0, mask.Length, BackgroundCores.Options(), i =>
        {
            if (zone[i] == 0) return;
            var p = pixels[i];
            var excess = Excess(p, out var strict);
            var known = near[i] > 0 ? near[i] : far[i];
            // 附近沒有主體可參考就用嚴格版（G 要高過 R、B 兩個），寧可少扣也不要把細金髮扣掉
            var keep = known > 0 ? (known - 1) / 254f + 0.004f : excess - Math.Max(0f, strict);
            var share = Math.Clamp((excess - keep) / Math.Max(0.1f, _chroma - keep), 0f, 1f);
            // 95% 以上（JPEG 雜訊）算全背景
            var alpha = (byte)(Math.Clamp(1f - share / 0.95f, 0f, 1f) * 255f + 0.5f);
            mask[i] = subject[i] != 0 ? alpha : Math.Min(mask[i], alpha);
            if (mask[i] == 0) return;
            output[i] = LayerPixelSource.ScalePremul(share > 0 ? Remove(p, share, keep) : p, mask[i]);
        });
        return zone;
    }

    /// <summary>看得到背景的像素，加上從那裡沿著染色像素追進去的窄縫（255）；stained＝細細染到背景色、不能拿來當主體顏色參考的。</summary>
    private byte[] FindBackdrop(uint[] pixels, int width, int height, out byte[] stained)
    {
        var found = new byte[pixels.Length];
        var tinted = new byte[pixels.Length];
        Parallel.For(0, pixels.Length, BackgroundCores.Options(), i =>
        {
            var share = pixels[i] >> 24 == 0 ? 1f : Share(pixels[i]);
            if (share >= Visible) found[i] = 255;
            else if (share >= Tinted) tinted[i] = 255;
        });
        // 成片的是主體自己的顏色（綠衣服），不追；細的才是縫
        var solid = BackgroundRemover.Shift(BackgroundRemover.Shift(tinted, width, height, -EdgeRadius), width, height, EdgeRadius);
        for (var i = 0; i < tinted.Length; i++) if (solid[i] != 0) tinted[i] = 0;
        stained = tinted;
        var queue = new Stack<int>();
        for (var i = 0; i < found.Length; i++) if (found[i] != 0) queue.Push(i);
        while (queue.TryPop(out var i))
        {
            int x = i % width, y = i / width;
            for (var ny = Math.Max(0, y - 1); ny <= Math.Min(height - 1, y + 1); ny++)
            for (var nx = Math.Max(0, x - 1); nx <= Math.Min(width - 1, x + 1); nx++)
            {
                var n = ny * width + nx;
                if (found[n] != 0 || tinted[n] == 0) continue;
                found[n] = 255;
                queue.Push(n);
            }
        }
        return found;
    }

    /// <summary>扣掉佔比 share 的背景色，剩下的色調壓到主體本來的程度；alpha 不變。</summary>
    private uint Remove(uint p, float share, float keep)
    {
        var a = p >> 24;
        if (a == 0) return 0;
        Span<float> c = [((p >> 16) & 0xFF) / (float)a, ((p >> 8) & 0xFF) / (float)a, (p & 0xFF) / (float)a];
        var alpha = Math.Max(0.02f, 1f - share);
        for (var k = 0; k < 3; k++) c[k] = Math.Clamp((c[k] - share * _color[k]) / alpha, 0f, 1f);
        var extra = Excess(c[0], c[1], c[2], out _) - keep;
        if (extra > 0)
            for (var k = 0; k < 3; k++)
                if (_high[k]) c[k] = Math.Max(0f, c[k] - extra);
        return (a << 24) | ((uint)(c[0] * a + 0.5f) << 16) | ((uint)(c[1] * a + 0.5f) << 8) | (uint)(c[2] * a + 0.5f);
    }

    /// <summary>像素裡背景色的佔比（0＝完全沒有）。</summary>
    private float Share(uint p) => Math.Clamp(Excess(p, out _) / _chroma, 0f, 1f);

    private float Excess(uint p, out float strict)
    {
        var a = Math.Max(1f, p >> 24);
        return Excess(((p >> 16) & 0xFF) / a, ((p >> 8) & 0xFF) / a, (p & 0xFF) / a, out strict);
    }

    /// <summary>
    /// 高色版比低色版「平均」多出多少；綠幕就是 G − (R+B)/2，深色輪廓混到一點綠也看得出來。
    /// strict 是比「最高的低色版」多出多少（G − max(R,B)），黃色在這個算法下是 0 或負的。
    /// </summary>
    private float Excess(float r, float g, float b, out float strict)
    {
        float high = float.MaxValue, max = 0f, sum = 0f;
        var lows = 0;
        ReadOnlySpan<float> c = [r, g, b];
        for (var k = 0; k < 3; k++)
        {
            if (_high[k]) { high = Math.Min(high, c[k]); continue; }
            max = Math.Max(max, c[k]);
            sum += c[k];
            lows++;
        }
        strict = high - max;
        return high - sum / Math.Max(1, lows);
    }
}
