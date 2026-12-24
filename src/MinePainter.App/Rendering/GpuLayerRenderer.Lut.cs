using MinePainter.Core.Adjustments;
using SkiaSharp;

namespace MinePainter.App.Rendering;

/// <summary>
/// 3D LUT 在 GPU 上查表。照 <see cref="LutAdjustment.ApplyPixels"/> 一步一步來，連每一步的整數捨入都一樣：
/// 畫面跟合成器（匯出、存檔縮圖）逐通道最多差 1，那 1 來自貼圖的半精度浮點。
/// </summary>
public sealed unsafe partial class GpuLayerRenderer
{
    private SKRuntimeEffect? _lutEffect;

    /// <summary>key 認實例：表不可變，換一張表就是換一個實例；拖「強度」表沒換，不必重傳。</summary>
    private readonly Dictionary<Lut3D, (SKImage Image, long Used)> _lutTextures = new();

    // 八個格點取最近點、自己內插：硬體線性取樣的權重只有 8 位元，相鄰格點差得多的表就不只差 1 了。
    // 加的那些 0.5 不改變整數除法的結果，只是讓除法差一點點時不會少掉 1；全透明的像素算出來仍是 0。
    // sample 只能寫在 main 裡（這版 SkSL 的限制），所以八次全攤開。
    private const string LutShader = """
        uniform shader source;
        uniform shader table;
        uniform float size;
        uniform float columns;
        uniform float amount;
        uniform float opacity;
        float2 slice(float b) {
            float row = floor((b + 0.5) / columns);
            return float2(b - row * columns, row) * size;
        }
        half4 main(float2 p) {
            half4 before = sample(source, p);
            float a = floor(float(before.a) * 255.0 + 0.5);
            float3 c = floor(float3(before.rgb) * 255.0 + 0.5);
            c = min(floor((c * 255.0 + floor(a * 0.5) + 0.5) / max(a, 1.0)), 255.0);

            float3 at = c * ((size - 1.0) / 255.0);
            float3 cell = min(floor(at), size - 2.0);
            float3 t = at - cell;
            float2 low = slice(cell.b) + cell.rg + 0.5;
            float2 high = slice(cell.b + 1.0) + cell.rg + 0.5;
            float3 low0 = mix(float3(sample(table, low).rgb), float3(sample(table, low + float2(1.0, 0.0)).rgb), t.r);
            float3 low1 = mix(float3(sample(table, low + float2(0.0, 1.0)).rgb), float3(sample(table, low + float2(1.0, 1.0)).rgb), t.r);
            float3 high0 = mix(float3(sample(table, high).rgb), float3(sample(table, high + float2(1.0, 0.0)).rgb), t.r);
            float3 high1 = mix(float3(sample(table, high + float2(0.0, 1.0)).rgb), float3(sample(table, high + float2(1.0, 1.0)).rgb), t.r);
            float3 v = mix(mix(low0, low1, t.g), mix(high0, high1, t.g), t.b) * 255.0 + 0.5;
            v = sign(v) * floor(abs(v));

            float3 d = (v - c) * amount;
            c = clamp(c + sign(d) * floor((abs(d) + 0.5) / 100.0), 0.0, 255.0);
            return half4(half3(floor((c * a + 127.5) / 255.0) / 255.0), before.a) * half(opacity);
        }
        """;

    /// <param name="paint">帶著不透明度與混合模式；shader 由這裡掛上去。</param>
    private void DrawLut(SKSurface surface, SKImage source, LutAdjustment adjustment, SKPaint paint)
    {
        _lutEffect ??= SKRuntimeEffect.Create(LutShader, out var errors)
                       ?? throw new InvalidOperationException("3D LUT 的 shader 編不過：" + errors);
        var table = LutTextureFor(adjustment.Lut);
        using var sourceShader = source.ToShader();
        using var tableShader = table.ToShader();
        var children = new SKRuntimeEffectChildren(_lutEffect) { ["source"] = sourceShader, ["table"] = tableShader };
        var uniforms = new SKRuntimeEffectUniforms(_lutEffect)
        {
            ["size"] = (float)adjustment.Lut.Size,
            ["columns"] = (float)(table.Width / adjustment.Lut.Size),
            ["amount"] = (float)Math.Clamp(adjustment.Amount, 0, 100),
            ["opacity"] = paint.Color.Alpha / 255f,
        };
        using var shader = _lutEffect.ToShader(false, uniforms, children)
                           ?? throw new InvalidOperationException("3D LUT 的 shader 建立失敗");
        paint.Color = SKColors.White; // 畫筆留著半透明的話，Skia 會去乘取樣進來的影像與表，而不是 shader 的結果
        paint.Shader = shader;
        FillDevice(surface, source.Width, source.Height, paint);
    }

    /// <summary>
    /// 表攤平成一張貼圖：藍的每一格是一片（紅往右、綠往下），湊成接近正方形的幾列。
    /// 半精度浮點；裝置不支援時 Skia 上傳那一刻自己改用 8 位元，畫面仍在差 1 以內。
    /// </summary>
    private SKImage LutTextureFor(Lut3D lut)
    {
        if (!_lutTextures.TryGetValue(lut, out var entry))
        {
            var n = lut.Size;
            var columns = (int)Math.Ceiling(Math.Sqrt(n));
            var info = new SKImageInfo(n * columns, n * ((n + columns - 1) / columns), SKColorType.RgbaF16, SKAlphaType.Premul);
            var texels = new Half[info.Width * info.Height * 4];
            var i = 0;
            for (var b = 0; b < n; b++)
            for (var g = 0; g < n; g++)
            {
                var at = ((b / columns * n + g) * info.Width + b % columns * n) * 4;
                for (var r = 0; r < n; r++, at += 4)
                {
                    texels[at] = (Half)lut.Data[i++];
                    texels[at + 1] = (Half)lut.Data[i++];
                    texels[at + 2] = (Half)lut.Data[i++];
                    texels[at + 3] = (Half)1f;
                }
            }
            fixed (Half* pixels = texels)
            {
                using var image = SKImage.FromPixelCopy(info, (IntPtr)pixels, info.RowBytes);
                entry.Image = image.ToTextureImage(_gpuContext) ?? throw new InvalidOperationException("3D LUT 的貼圖配置失敗");
            }
            LastUploads++;
        }
        _lutTextures[lut] = (entry.Image, _frame);
        return entry.Image;
    }
}
