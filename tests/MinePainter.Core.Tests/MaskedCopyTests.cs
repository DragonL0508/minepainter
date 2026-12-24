using MinePainter.Core.Selections;
using MinePainter.Core.Tiles;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>複製、提起、Alt 拖曳複製共用的「照選取抄一份」：一格一格平行裁，結果要跟整張一起裁的逐位元相同。</summary>
public class MaskedCopyTests
{
    [Fact]
    public void 一格一格裁的跟整張一起裁的逐位元相同()
    {
        // 橢圓有柔邊；右邊那塊隔得遠（中間的格沒有遮罩）、裡面有整格都滿的
        using var oval = new SKPath();
        oval.AddOval(SKRect.Create(-20, 33, 700, 420));
        using var block = new SKPath();
        block.AddRect(SKRect.Create(900, 200, 370, 633));
        var canvas = new SKRectI(0, 0, 1280, 860);
        var selection = SelectionMask.Combine(SelectionMask.FromPath(oval, canvas),
            SelectionMask.FromPath(block, canvas), SelectionCombineMode.Add)!;
        var bounds = selection.Bounds;
        var cells = TileIndex.CoveringRect(bounds).ToList();
        Assert.Contains(cells, idx => selection.Mask.GetForRead(idx) == null);
        Assert.Contains(cells, idx => selection.Mask.IsSolid(SKRectI.Intersect(idx.ToPixelRect(), bounds)));

        var offset = new SKPointI(-37, 91); // 圖層搬過：它的格子跟選取的格子錯開
        using var layer = Pattern(offset, bounds);

        using var actual = MaskedCopy.Render(layer, offset, bounds, selection.Mask)!;
        using var expected = ClipWhole(layer, offset, selection);
        Assert.Equal(bounds.Size, actual.Info.Size);
        Assert.True(expected.GetPixelSpan().SequenceEqual(actual.GetPixelSpan()), "分格裁出來的跟整張一起裁的不一樣");
    }

    /// <summary>每個像素都不一樣、一半以上半透明；最右邊一截沒有內容。</summary>
    private static TileSurface Pattern(SKPointI offset, SKRectI bounds)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(bounds.Width - 100, bounds.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        for (var y = 0; y < bitmap.Height; y++)
        for (var x = 0; x < bitmap.Width; x++)
            bitmap.SetPixel(x, y, new SKColor((byte)(x * 7), (byte)(y * 5), (byte)(x ^ y), (byte)Math.Min(255, (x + y) % 400)));
        var surface = new TileSurface();
        using var pixels = bitmap.PeekPixels();
        surface.CopyFrom(pixels, new SKPointI(bounds.Left - offset.X, bounds.Top - offset.Y));
        return surface;
    }

    /// <summary>對照組：圖層整張畫出來，覆蓋度也攤成一整張（premul 的白），一次乘下去。</summary>
    private static unsafe SKBitmap ClipWhole(TileSurface layer, SKPointI offset, SelectionMask selection)
    {
        var bounds = selection.Bounds;
        var info = new SKImageInfo(bounds.Width, bounds.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var coverage = new SKBitmap(info);
        var alpha = (uint*)coverage.GetPixels();
        for (var y = 0; y < bounds.Height; y++)
        for (var x = 0; x < bounds.Width; x++)
            alpha[y * bounds.Width + x] = selection.CoverageAt(bounds.Left + x, bounds.Top + y) * 0x01010101u;

        var result = new SKBitmap(info);
        result.Erase(SKColors.Transparent);
        using var canvas = new SKCanvas(result);
        canvas.Translate(-bounds.Left, -bounds.Top);
        FloatingSelection.DrawSurface(layer, offset, canvas, bounds);
        using var paint = new SKPaint { BlendMode = SKBlendMode.DstIn };
        canvas.DrawBitmap(coverage, bounds.Left, bounds.Top, paint);
        canvas.Flush();
        return result;
    }
}
