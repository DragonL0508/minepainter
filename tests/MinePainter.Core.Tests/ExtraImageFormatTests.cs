using MinePainter.Core.IO;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>Skia 不認得的格式：交給 Windows 的解碼器（TIFF 等）與自己的 TGA 解碼。</summary>
public class ExtraImageFormatTests
{
    /// <summary>最小的未壓縮 RGB TIFF：2×1，紅、藍。</summary>
    private static byte[] Tiff()
    {
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        w.Write(new byte[] { 0x49, 0x49, 0x2A, 0x00 });
        w.Write(8); // 第一個 IFD 的位置
        (ushort Tag, ushort Type, int Count, int Value)[] entries =
        [
            (256, 3, 1, 2), (257, 3, 1, 1), (258, 3, 3, 122), (259, 3, 1, 1), (262, 3, 1, 2),
            (273, 4, 1, 128), (277, 3, 1, 3), (278, 3, 1, 1), (279, 4, 1, 6),
        ];
        w.Write((ushort)entries.Length);
        foreach (var e in entries)
        {
            w.Write(e.Tag);
            w.Write(e.Type);
            w.Write(e.Count);
            w.Write(e.Value);
        }
        w.Write(0); // 沒有下一個 IFD（到這裡 122 位元組）
        w.Write(new byte[] { 8, 0, 8, 0, 8, 0 }); // BitsPerSample
        w.Write(new byte[] { 255, 0, 0, 0, 0, 255 });
        return ms.ToArray();
    }

    [Fact]
    public void TIFF_由Windows解碼器開啟()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var bitmap = ImageCodec.LoadBitmap(new MemoryStream(Tiff()));
        Assert.Equal((2, 1), (bitmap.Width, bitmap.Height));
        Assert.Equal(SKColors.Red, bitmap.GetPixel(0, 0));
        Assert.Equal(SKColors.Blue, bitmap.GetPixel(1, 0));
    }

    private static byte[] TgaHeader(byte type, byte bpp, byte descriptor) =>
        [0, 0, type, 0, 0, 0, 0, 0, 0, 0, 0, 0, 2, 0, 2, 0, bpp, descriptor];

    [Fact]
    public void TGA_未壓縮32位元_由下而上_alpha預乘()
    {
        // 檔案裡第一列是圖的最下面那列。像素是 B G R A
        byte[] data =
        [
            .. TgaHeader(2, 32, 8),
            0, 0, 255, 255, 0, 255, 0, 255, // 下列：紅、綠
            255, 0, 0, 255, 255, 255, 255, 128, // 上列：藍、半透明白
        ];
        using var bitmap = ImageCodec.LoadBitmap(new MemoryStream(data));
        Assert.Equal(SKColors.Blue, bitmap.GetPixel(0, 0));
        Assert.Equal(SKColors.Red, bitmap.GetPixel(0, 1));
        Assert.Equal(SKColors.Lime, bitmap.GetPixel(1, 1));
        Assert.Equal(128, bitmap.GetPixel(1, 0).Alpha);
        Assert.Equal(255, bitmap.GetPixel(1, 0).Red); // GetPixel 會還原預乘
    }

    [Fact]
    public void TGA_RLE24位元_由上而下()
    {
        byte[] data =
        [
            .. TgaHeader(10, 24, 0x20),
            0x82, 0, 0, 255, // 重複 3 次：紅
            0x00, 255, 0, 0, // 原樣 1 個：藍
        ];
        using var bitmap = ImageCodec.LoadBitmap(new MemoryStream(data));
        Assert.Equal(SKColors.Red, bitmap.GetPixel(0, 0));
        Assert.Equal(SKColors.Red, bitmap.GetPixel(0, 1));
        Assert.Equal(SKColors.Blue, bitmap.GetPixel(1, 1));
    }

    [Fact]
    public void 不是影像_丟出看得懂的錯誤而不是當掉()
    {
        Assert.Throws<InvalidDataException>(() =>
            ImageCodec.LoadBitmap(new MemoryStream("這不是圖片，只是一段文字而已。"u8.ToArray())));
        // 檔頭像 TGA 但資料不夠
        Assert.Throws<InvalidDataException>(() =>
            ImageCodec.LoadBitmap(new MemoryStream(TgaHeader(2, 24, 0))));
    }
}
