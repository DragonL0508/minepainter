using MinePainter.Core.Compositing;

namespace MinePainter.Core.AI;

/// <summary>
/// 原圖＋前景遮罩 → 去背結果。邊緣半透明的像素本來就混著背景色，只乘 alpha 會留一圈背景色毛邊；
/// 這裡用附近確定的前景色與背景色把混進來的背景扣掉（Forte 的 blur-fusion：
/// F = f + α·(I − α·f − (1−α)·b)）。完全不透明的像素一個位元都不動。
/// 背景是綠幕那種純色時改由 <see cref="SolidBackdrop"/> 用顏色精算邊緣。
/// </summary>
public static class Cutout
{
    /// <summary>估色網格的最長邊；顏色是平滑的，不需要全解析度。</summary>
    private const int GridSide = 1024;

    /// <summary>往外找確定顏色的半徑（格）。</summary>
    private const int Radius = 16;

    /// <summary>mask 高於／低於這個值才算「確定的」前景／背景。</summary>
    private const int Solid = 250, Empty = 5;

    /// <summary>pixels 為 premul BGRA；回傳新的 premul 像素，alpha＝原本的 alpha × 遮罩。
    /// 純色背景時 <paramref name="mask"/> 會就地修正。</summary>
    public static uint[] Apply(uint[] pixels, byte[] mask, int width, int height)
    {
        var output = new uint[pixels.Length];
        var keyed = SolidBackdrop.Detect(pixels, mask)?.Refine(pixels, mask, width, height, output);
        var s = Math.Max(1, (int)MathF.Ceiling(Math.Max(width, height) / (float)GridSide));
        var gw = (width + s - 1) / s;
        var gh = (height + s - 1) / s;
        // 前景 r g b 權重、背景 r g b 權重
        var grid = new float[8][];
        for (var k = 0; k < 8; k++) grid[k] = new float[gw * gh];
        Parallel.For(0, gh, BackgroundCores.Options(), gy =>
        {
            for (var y = gy * s; y < Math.Min(height, (gy + 1) * s); y++)
            for (var x = 0; x < width; x++)
            {
                var m = mask[y * width + x];
                if (m is > Empty and < Solid) continue;
                if (!Unpremul(pixels[y * width + x], out var r, out var g, out var b)) continue;
                var k = m >= Solid ? 0 : 4;
                var i = gy * gw + x / s;
                grid[k][i] += r; grid[k + 1][i] += g; grid[k + 2][i] += b; grid[k + 3][i] += 1f;
            }
        });
        for (var k = 0; k < 8; k++) grid[k] = GuidedFilter.Box(grid[k], gw, gh, Radius);

        Parallel.For(0, height, BackgroundCores.Options(), y =>
        {
            for (var x = 0; x < width; x++)
            {
                var i = y * width + x;
                var m = mask[i];
                if (m == 0 || keyed?[i] > 0) continue;
                var p = pixels[i];
                if (m == 255) { output[i] = p; continue; }
                if (!Unpremul(p, out var r, out var g, out var b)) continue;

                // 網格均值已經抹得很平，取最近格就好
                var c = y / s * gw + x / s;
                float fw = grid[3][c], bw = grid[7][c];
                if (fw > 0.01f && bw > 0.01f)
                {
                    var a = m / 255f;
                    r = Clean(r, grid[0][c] / fw, grid[4][c] / bw, a);
                    g = Clean(g, grid[1][c] / fw, grid[5][c] / bw, a);
                    b = Clean(b, grid[2][c] / fw, grid[6][c] / bw, a);
                }
                var alpha = (uint)(((p >> 24) * m + 127) / 255);
                output[i] = (alpha << 24) | (Premul(r, alpha) << 16) | (Premul(g, alpha) << 8) | Premul(b, alpha);
            }
        });
        return output;
    }

    private static float Clean(float i, float f, float b, float a) =>
        Math.Clamp(f + a * (i - a * f - (1 - a) * b), 0f, 1f);

    private static uint Premul(float v, uint alpha) => (uint)(v * alpha + 0.5f);

    private static bool Unpremul(uint p, out float r, out float g, out float b)
    {
        var a = p >> 24;
        if (a == 0) { r = g = b = 0f; return false; }
        r = Math.Min(1f, ((p >> 16) & 0xFF) / (float)a);
        g = Math.Min(1f, ((p >> 8) & 0xFF) / (float)a);
        b = Math.Min(1f, (p & 0xFF) / (float)a);
        return true;
    }
}
