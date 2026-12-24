using MinePainter.Core.Tiles;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>浮動內容、續接點、原始高清來源、背景落地共用同一塊像素：不複製，誰先放手都不影響別人。</summary>
public class SharedPixelsTests
{
    private static IntPtr Address(SKImage image)
    {
        using var pixels = image.PeekPixels();
        return pixels.GetPixels();
    }

    private static SKImage Solid(SKColorType colorType, SKAlphaType alphaType, SKColor color)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(40, 30, colorType, alphaType));
        bitmap.Erase(color);
        return SKImage.FromBitmap(bitmap);
    }

    [Fact]
    public void 開出好幾張影像都是同一塊像素_先放掉的不影響還在用的()
    {
        var original = Solid(SKColorType.Bgra8888, SKAlphaType.Premul, SKColors.Red);
        var address = Address(original);
        var shared = SharedPixels.Take(original); // original 從這裡起歸它管
        var first = SKImage.FromBitmap(shared);
        using var second = SKImage.FromBitmap(shared);

        Assert.Equal(address, Address(first));
        Assert.Equal(address, Address(second));
        Assert.Equal(first.UniqueId, second.UniqueId); // 識別碼一樣，換一張影像物件 GPU 貼圖不必重傳

        shared.Dispose();
        first.Dispose();
        using var pixels = second.PeekPixels();
        Assert.Equal(SKColors.Red, pixels.GetPixelColor(39, 29));
    }

    [Theory]
    [InlineData(SKColorType.Rgba8888, SKAlphaType.Premul)]
    [InlineData(SKColorType.Bgra8888, SKAlphaType.Unpremul)]
    public void 別的像素格式先轉成premul的BGRA(SKColorType colorType, SKAlphaType alphaType)
    {
        using var shared = SharedPixels.Take(Solid(colorType, alphaType, new SKColor(255, 0, 0, 128)));

        Assert.Equal((SKColorType.Bgra8888, SKAlphaType.Premul), (shared.ColorType, shared.AlphaType));
        Assert.Equal(new byte[] { 0, 0, 128, 128 }, shared.GetPixelSpan()[..4].ToArray());
    }
}
