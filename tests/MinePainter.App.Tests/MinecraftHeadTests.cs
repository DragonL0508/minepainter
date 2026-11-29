using MinePainter.App.Gadgets;
using SkiaSharp;
using Xunit;

namespace MinePainter.App.Tests;

public class MinecraftHeadTests
{
    [Fact]
    public void 臉貼齊底邊且帽子層疊在臉上()
    {
        using var skin = new SKBitmap(new SKImageInfo(64, 64, SKColorType.Bgra8888, SKAlphaType.Premul));
        skin.Erase(SKColors.Transparent);
        using (var canvas = new SKCanvas(skin))
        {
            using var paint = new SKPaint();
            paint.Color = SKColors.Red;
            canvas.DrawRect(SKRect.Create(8, 8, 8, 8), paint);   // 臉
            paint.Color = SKColors.Blue;
            canvas.DrawRect(SKRect.Create(40, 8, 4, 8), paint);  // 帽子只蓋左半
        }

        using var head = MinecraftHead.Render(skin, "Notch", 64);

        Assert.True(head.Height > 64, "頭上要留 ID 的位置");
        var left = (head.Width - 64) / 2;
        var top = head.Height - 64;
        Assert.Equal(SKColors.Blue, head.GetPixel(left + 2, top + 2));        // 帽子層蓋住臉
        Assert.Equal(SKColors.Red, head.GetPixel(left + 61, head.Height - 1)); // 臉填滿到框的右下角
        var inked = false;
        for (var y = 0; y < top && !inked; y++)
            for (var x = 0; x < head.Width && !inked; x++)
                inked = head.GetPixel(x, y).Alpha > 0;
        Assert.True(inked, "臉的上方要畫出 ID");
    }

    [Theory]
    [InlineData("")]
    [InlineData("a/../b")]
    [InlineData("12345678901234567")]
    public async Task 不合規則的ID不會送出去(string id) =>
        await Assert.ThrowsAsync<ArgumentException>(() => MinecraftHead.FetchAsync(id, 64));
}
