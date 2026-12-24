using SkiaSharp;

namespace MinePainter.Core.Tiles;

/// <summary>
/// 一塊唯讀的像素給好幾個人用，不複製（3600 萬像素一份就是 144 MB、幾十毫秒）。
///
/// 載體是「設成不可變的 <see cref="SKBitmap"/>」：<see cref="SKImage.FromBitmap"/> 從它開出來的影像共用同一塊像素、
/// 各自釋放，最後一個放手才真的還記憶體（引用計數在 Skia 裡）。它們的識別碼也相同，換一個影像物件不會害
/// GPU 貼圖重傳、縮小版重算。
/// </summary>
internal static class SharedPixels
{
    /// <summary>接手 <paramref name="image"/>：之後由回傳的點陣圖負責釋放。本來就是 premul BGRA 的不複製。</summary>
    public static SKBitmap Take(SKImage image)
    {
        SKBitmap bitmap;
        using (var pixels = image.PeekPixels())
        {
            if (pixels is { ColorType: SKColorType.Bgra8888, AlphaType: not SKAlphaType.Unpremul })
            {
                bitmap = new SKBitmap();
                bitmap.InstallPixels(pixels.Info, pixels.GetPixels(), pixels.RowBytes,
                    static (_, owner) => ((SKImage)owner).Dispose(), image);
            }
            else
            {
                var info = new SKImageInfo(image.Width, image.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
                bitmap = new SKBitmap(info);
                var read = image.ReadPixels(info, bitmap.GetPixels(), bitmap.RowBytes, 0, 0);
                image.Dispose();
                if (!read) throw new InvalidOperationException("影像的像素讀不出來");
            }
        }
        bitmap.SetImmutable();
        return bitmap;
    }
}
