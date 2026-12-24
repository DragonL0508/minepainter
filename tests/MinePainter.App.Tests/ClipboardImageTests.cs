using MinePainter.App.Platform;
using MinePainter.Core.IO;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.App.Tests;

/// <summary>剪貼簿的判斷、檔頭解析、留著的那份像素。系統剪貼簿是使用者的東西，測試一律不開。</summary>
public class ClipboardImageTests
{
    [Fact]
    public void 只有別的程式放了新東西才算被換掉()
    {
        var ours = ClipboardImage.BuildOrigin(new SKPointI(10, 20), new SKSizeI(300, 200));
        var anotherProcess = ours.ToArray();
        anotherProcess[20] ^= 1;

        Assert.False(ClipboardImage.TakenOver(5, 5, null), "沒人動過；自己的還沒放上去，看不到記號是正常的");
        Assert.False(ClipboardImage.TakenOver(5, 9, ours), "自己補 PNG 也會讓序號變，記號還在就還是自己的");
        Assert.True(ClipboardImage.TakenOver(5, 9, null), "別的程式放了新東西，貼上一定要用它的");
        Assert.True(ClipboardImage.TakenOver(5, 9, anotherProcess), "另一個 MinePainter 放的不是我們留著的這份");
        Assert.True(ClipboardImage.TakenOver(5, 9, ours[..16]), "舊版放的沒有識別碼，不能當成自己的");
    }

    [Fact]
    public void 尺寸只看檔頭()
    {
        using var bitmap = new SKBitmap(300, 200);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        Assert.Equal(new SKSizeI(300, 200), ClipboardImage.HeaderSize(png.ToArray()[..24], null));

        var dib = new byte[12];
        BitConverter.GetBytes(40).CopyTo(dib, 0);
        BitConverter.GetBytes(640).CopyTo(dib, 4);
        BitConverter.GetBytes(-480).CopyTo(dib, 8); // 負的＝由上而下存，尺寸照算
        Assert.Equal(new SKSizeI(640, 480), ClipboardImage.HeaderSize(null, dib));

        Assert.Null(ClipboardImage.HeaderSize(null, null));
        Assert.Null(ClipboardImage.HeaderSize(new byte[8], null)); // 抄到半個檔頭
        Assert.Null(ClipboardImage.HeaderSize(null, new byte[12]));
    }

    [Fact]
    public void 來源座標只有尺寸對得上才能信()
    {
        var origin = ClipboardImage.BuildOrigin(new SKPointI(-10, 20), new SKSizeI(300, 200));

        Assert.Equal(new SKPointI(-10, 20), ClipboardImage.ReadOrigin(origin, new SKSizeI(300, 200)));
        Assert.Null(ClipboardImage.ReadOrigin(origin, new SKSizeI(300, 201)));
        Assert.Null(ClipboardImage.ReadOrigin(null, new SKSizeI(300, 200)));
    }

    [Fact]
    public async Task 留著的那份放掉之後_拿走的照樣能用()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(300, 200, SKColors.Red));
        var copy = new ClipboardImage.OwnCopy(CopySnapshot.OfActiveLayer(session)!, 0);
        Assert.Equal(new SKSizeI(300, 200), copy.Size);
        using var taken = await Task.Run(copy.Share); // 還在畫就等它畫完
        Assert.NotNull(taken);

        copy.Release(); // 又複製了別的，或剪貼簿被別的程式換掉；真的放掉在背景做
        var deadline = Environment.TickCount64 + 5000;
        while (await Task.Run(copy.Share) is { } still)
        {
            still.Dispose();
            Assert.True(Environment.TickCount64 < deadline, "放掉之後像素還一直留著");
            await Task.Delay(5);
        }

        using var pixels = taken.PeekPixels();
        Assert.Equal(SKColors.Red, pixels.GetPixelColor(299, 199));
    }
}
