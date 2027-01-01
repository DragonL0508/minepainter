using SkiaSharp;

namespace MinePainter.Core.AI;

/// <summary>把整張圖切成小塊餵給放大模型再接回來，並處理模型不認得的透明度。</summary>
internal static class TiledRestore
{
    private const int Side = RestoreModel.Side, Scale = RestoreModel.Scale;

    /// <summary>每塊四周多看一圈再裁掉，接縫才看不出來。</summary>
    private const int Overlap = 16;
    private const int Core = Side - Overlap * 2;

    /// <summary>
    /// 修復 <paramref name="region"/> 那塊（周圍的像素給模型參考），回傳它的 <paramref name="scale"/> 倍大（1、2、4），premul BGRA。
    /// </summary>
    /// <param name="upscale">平常是 <see cref="RestoreModel.Upscale"/>，測試換成假的。</param>
    public static uint[] Run(uint[] pixels, int width, int height, SKRectI region, int scale,
        Func<float[], CancellationToken, float[]> upscale, IProgress<double>? progress, CancellationToken ct)
    {
        var output = new uint[checked(region.Width * scale * region.Height * scale)];
        var colors = FillTransparent(pixels, width, height);
        int columns = (region.Width + Core - 1) / Core, rows = (region.Height + Core - 1) / Core;
        for (var cell = 0; cell < columns * rows; cell++)
        {
            ct.ThrowIfCancellationRequested();
            var core = SKRectI.Intersect(region, SKRectI.Create(
                region.Left + cell % columns * Core, region.Top + cell / columns * Core, Core, Core));
            RestoreCell(core);
            progress?.Report((cell + 1) / (double)(columns * rows));
        }
        return output;

        void RestoreCell(SKRectI core)
        {
            const int plane = Side * Side;
            int left = core.Left - Overlap, top = core.Top - Overlap;
            var rgb = new float[plane * 3];
            var alpha = new float[plane * 3];
            uint least = 255, most = 0;
            for (var i = 0; i < plane; i++)
            {
                // 超出圖的部分重複最邊上那一排
                var at = Math.Clamp(top + i / Side, 0, height - 1) * width + Math.Clamp(left + i % Side, 0, width - 1);
                var (c, a) = (colors[at], pixels[at] >> 24);
                (rgb[i], rgb[plane + i], rgb[plane * 2 + i]) = ((c >> 16 & 255) / 255f, (c >> 8 & 255) / 255f, (c & 255) / 255f);
                alpha[i] = alpha[plane + i] = alpha[plane * 2 + i] = a / 255f;
                (least, most) = (Math.Min(least, a), Math.Max(most, a));
            }
            if (most == 0) return; // 整塊透明

            var big = upscale(rgb, ct);
            // 去過背的圖：輪廓也要一起變清楚，不然裡面銳利、邊緣還是糊的。透明度當成灰階圖再跑一次
            var bigAlpha = least == most ? null : upscale(alpha, ct);

            var step = Scale / scale; // 幾個模型像素平均成一個輸出像素
            const int wide = Side * Scale;
            for (var y = 0; y < core.Height * scale; y++)
            for (var x = 0; x < core.Width * scale; x++)
            {
                float r = 0, g = 0, b = 0, a = 0;
                for (var j = 0; j < step; j++)
                for (var i = 0; i < step; i++)
                {
                    var k = (Overlap * Scale + y * step + j) * wide + Overlap * Scale + x * step + i;
                    r += Math.Clamp(big[k], 0f, 1f);
                    g += Math.Clamp(big[wide * wide + k], 0f, 1f);
                    b += Math.Clamp(big[wide * wide * 2 + k], 0f, 1f);
                    if (bigAlpha != null) a += bigAlpha[k];
                }
                var n = step * step;
                a = bigAlpha == null ? most / 255f : ClampToNeighbours(a / n, core.Left + x / scale, core.Top + y / scale);
                var m = a * 255f / n;
                output[((core.Top - region.Top) * scale + y) * region.Width * scale + (core.Left - region.Left) * scale + x] =
                    (uint)(a * 255f + 0.5f) << 24 | (uint)(r * m + 0.5f) << 16 | (uint)(g * m + 0.5f) << 8 | (uint)(b * m + 0.5f);
            }
        }

        // 透明度不超出原本附近的範圍：模型會在全透明的地方留一層薄霧、在實心的地方留針孔
        float ClampToNeighbours(float a, int x, int y)
        {
            uint least = 255, most = 0;
            for (var j = Math.Max(0, y - 1); j <= Math.Min(height - 1, y + 1); j++)
            for (var i = Math.Max(0, x - 1); i <= Math.Min(width - 1, x + 1); i++)
            {
                var near = pixels[j * width + i] >> 24;
                (least, most) = (Math.Min(least, near), Math.Max(most, near));
            }
            return Math.Clamp(a, least / 255f, most / 255f);
        }
    }

    /// <summary>
    /// 去掉透明度的顏色（不透明 BGRA），透明的地方用附近的顏色補滿。
    /// 透明像素是黑的，直接給模型看會在輪廓上畫出一圈黑邊。
    /// 補法：一路縮小一半到剩一個像素，再從最小的往回疊，愈靠近輪廓用的是愈細的那層。
    /// </summary>
    private static unsafe uint[] FillTransparent(uint[] pixels, int width, int height)
    {
        if (Array.TrueForAll(pixels, p => p >> 24 == 255)) return pixels;
        static SKImageInfo Info(int w, int h) => new(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);

        var levels = new List<SKBitmap>();
        SKBitmap? filled = null;
        fixed (uint* p = pixels)
        {
            try
            {
                var first = new SKBitmap();
                levels.Add(first);
                first.InstallPixels(Info(width, height), (IntPtr)p, width * 4);
                while (levels[^1] is { } last && (last.Width > 1 || last.Height > 1))
                    levels.Add(last.Resize(Info((last.Width + 1) / 2, (last.Height + 1) / 2), SKFilterQuality.Medium)
                        ?? throw new InvalidOperationException("縮小影像失敗"));

                using var paint = new SKPaint { FilterQuality = SKFilterQuality.Medium };
                for (var i = levels.Count - 1; i >= 0; i--)
                {
                    var level = levels[i];
                    var next = new SKBitmap(Info(level.Width, level.Height));
                    using (var canvas = new SKCanvas(next))
                    {
                        canvas.Clear(level.GetPixel(0, 0).WithAlpha(255)); // 只有最小那層露得出來
                        if (filled != null) canvas.DrawBitmap(filled, SKRect.Create(level.Width, level.Height), paint);
                        canvas.DrawBitmap(level, 0, 0);
                    }
                    filled?.Dispose();
                    filled = next;
                }

                var result = new uint[pixels.Length];
                var behind = (uint*)filled!.GetPixels();
                for (var i = 0; i < result.Length; i++)
                {
                    var (c, a) = (pixels[i], pixels[i] >> 24);
                    // 很淡的像素還原出來的顏色不準（8 位元只剩幾階），摻著補的顏色用
                    var trust = Math.Min(1f, a / 64f);
                    uint Mix(int shift)
                    {
                        var own = a == 0 ? 0f : Math.Min(255f, (c >> shift & 255) * 255f / a);
                        return (uint)((behind[i] >> shift & 255) * (1 - trust) + own * trust + 0.5f) << shift;
                    }
                    result[i] = 0xFF000000u | Mix(16) | Mix(8) | Mix(0);
                }
                return result;
            }
            finally
            {
                filled?.Dispose();
                foreach (var level in levels) level.Dispose();
            }
        }
    }
}
