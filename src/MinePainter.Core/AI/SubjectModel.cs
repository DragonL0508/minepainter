using SkiaSharp;

namespace MinePainter.Core.AI;

/// <summary>
/// AI 去背的本機模型：BEN2（MIT，onnx-community 的 fp16 版）。第一次用才下載，之後離線可用、圖片不外傳。
///
/// remove.bg 的 API 在 2026-12-01 永久關閉，才換回本機。2026-12-22 同一組圖比過：BEN2 毛髮邊緣比完整版
/// BiRefNet 乾淨、快十倍、模型小一半；BiRefNet 的 matting 版在 8 GB 顯示卡上放不下。
/// 遮罩只過 <see cref="MaskCleanup"/>（清掉大片半透明）；不要加引導濾波或對比 —— 毛茸茸的邊會被切成一塊塊（2026-09-07 踩過）。
/// </summary>
public static class SubjectModel
{
    public static LocalModel Local { get; } = new("ben2.onnx", 219_121_675,
        "https://huggingface.co/onnx-community/BEN2-ONNX/resolve/c552aa82688edce09f0ac9d2e31ad53d9d629010/onnx/model_fp16.onnx",
        "dfdc25f421f32a0d1268e0f2ff2153d340e8f1d52d3dd16f5dc33c1ce85cedf1");

    /// <summary>模型輸入邊長（固定）。</summary>
    private const int Side = 1024;

    /// <summary>
    /// 同一張圖換幾種樣子各看一次、取平均。模型對左右和明暗很敏感：過曝天空前的白帽子正著看不見，
    /// 鏡像或調暗就看得到（使用者 2026-12-22 回報「帽子被去掉了」）；調暗會吃掉暗處，所以只佔一份。
    /// 試過加第二個模型（BiRefNet 精簡版、動漫版 ToonOut）：要多下載幾百 MB，還會多抓背景雜物。
    /// </summary>
    private static readonly (bool Mirror, float Gamma)[] Views = [(false, 1f), (true, 2.2f), (true, 1f)];

    /// <summary>一塊 premul BGRA 像素 → 同尺寸的前景遮罩（0..255）。</summary>
    public static byte[] Segment(uint[] pixels, int width, int height, CancellationToken ct)
    {
        var input = ToInput(pixels, width, new SKRectI(0, 0, width, height));
        return Local.Use(() => ToMask(FindSubject(pixels, input, width, height, ct), width, height), ct);
    }

    /// <summary>先看整張，再把有爭議的小地方放大看。CPU 一次要十幾秒，兩輪都少看幾次。</summary>
    private static byte[] FindSubject(uint[] pixels, float[] rgb, int width, int height, CancellationToken ct)
    {
        // CPU 只看前兩種：最互補的一對
        var views = Array.ConvertAll(Local.OnCpu ? Views[..2] : Views, v => InferView(rgb, v.Mirror, v.Gamma, ct));
        return CloseUp.Apply(views, rgb, Side, width, height, Local.OnCpu ? 1 : 3, (tile, gamma) =>
        {
            int x0 = (int)((long)tile.Left * width / Side), y0 = (int)((long)tile.Top * height / Side);
            var crop = new SKRectI(x0, y0,
                Math.Max(x0 + 1, (int)((long)tile.Right * width / Side)), Math.Max(y0 + 1, (int)((long)tile.Bottom * height / Side)));
            var close = ToInput(pixels, width, crop);
            return [Shrink(InferView(close, false, gamma, ct), tile.Width, tile.Height),
                    Shrink(InferView(close, true, gamma, ct), tile.Width, tile.Height)];
        });
    }

    private static byte[] InferView(float[] rgb, bool mirror, float gamma, CancellationToken ct)
    {
        var alpha = Local.Infer(Normalize(rgb, mirror, gamma), [1, 3, Side, Side], ct);
        var mask = new byte[alpha.Length];
        for (var i = 0; i < mask.Length; i++)
            mask[i] = (byte)(Math.Clamp(alpha[mirror ? Mirrored(i) : i], 0f, 1f) * 255f + 0.5f);
        return mask;
    }

    /// <summary>模型輸出縮回裁圖大小；取平均，細線才不會被跳過。</summary>
    private static byte[] Shrink(byte[] mask, int width, int height)
    {
        var output = new byte[width * height];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            int x0 = x * Side / width, x1 = Math.Max(x0 + 1, (x + 1) * Side / width);
            int y0 = y * Side / height, y1 = Math.Max(y0 + 1, (y + 1) * Side / height);
            var sum = 0;
            for (var j = y0; j < y1; j++)
            for (var i = x0; i < x1; i++) sum += mask[j * Side + i];
            output[y * width + x] = (byte)(sum / ((x1 - x0) * (y1 - y0)));
        }
        return output;
    }

    /// <summary>同一列左右對調後的位置。</summary>
    private static int Mirrored(int i) => i - i % Side + Side - 1 - i % Side;

    /// <summary>0..1 的平面 RGB → 模型輸入：可鏡像、調暗，再做 ImageNet 正規化。</summary>
    private static float[] Normalize(float[] rgb, bool mirror, float gamma)
    {
        const int plane = Side * Side;
        ReadOnlySpan<float> mean = [0.485f, 0.456f, 0.406f], std = [0.229f, 0.224f, 0.225f];
        var input = new float[rgb.Length];
        for (var k = 0; k < 3; k++)
        for (var i = 0; i < plane; i++)
        {
            var v = rgb[k * plane + (mirror ? Mirrored(i) : i)];
            input[k * plane + i] = ((gamma == 1f ? v : MathF.Pow(v, gamma)) - mean[k]) / std[k];
        }
        return input;
    }

    /// <summary>把 crop 那塊縮放到模型尺寸、轉成 0..1 的平面 RGB。</summary>
    private static unsafe float[] ToInput(uint[] pixels, int width, SKRectI crop)
    {
        fixed (uint* p = &pixels[crop.Top * width + crop.Left])
        {
            using var source = new SKBitmap();
            source.InstallPixels(new SKImageInfo(crop.Width, crop.Height, SKColorType.Bgra8888, SKAlphaType.Premul), (IntPtr)p, width * 4);
            using var small = source.Resize(new SKImageInfo(Side, Side, SKColorType.Bgra8888, SKAlphaType.Premul), SKFilterQuality.High)
                ?? throw new InvalidOperationException("縮小影像失敗");
            const int plane = Side * Side;
            var input = new float[plane * 3];
            var s = (byte*)small.GetPixels();
            for (var i = 0; i < plane; i++, s += 4)
            {
                input[i] = s[2] / 255f;
                input[plane + i] = s[1] / 255f;
                input[plane * 2 + i] = s[0] / 255f;
            }
            return input;
        }
    }

    private static byte[] ToMask(byte[] small, int width, int height) =>
        Layers.LayerPixelSource.ResampleMask(small, new SKRectI(0, 0, Side, Side),
            SKMatrix.CreateScale(width / (float)Side, height / (float)Side), new SKRectI(0, 0, width, height));
}
