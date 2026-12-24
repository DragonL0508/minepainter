using MinePainter.Core.Adjustments;
using MinePainter.Core.Effects;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>效果省下來的工（大陣列不清零、調色分帶），結果都跟照定義整塊算一樣。</summary>
public unsafe class EffectShortcutTests
{
    /// <summary>左邊一截全透明、右邊一截全不透明，中間混著：「透明就跳過」「不透明就直抄」的分支都走得到。</summary>
    private static uint[] Source(int width, int height)
    {
        var pixels = new uint[width * height];
        for (var y = 0; y < height; y++)
        for (var x = width / 4; x < width; x++)
            pixels[y * width + x] = PixelProbe.Pattern(x, y) | (x < width * 3 / 4 ? 0u : 0xFF000000u);
        return pixels;
    }

    /// <summary>每個參數各自推到底：不同的值走不同的分支，有的提早返回，有的只寫一部分。</summary>
    private static IEnumerable<IEffect> Variants(IEffect effect)
    {
        yield return effect;
        foreach (var def in effect.Parameters)
        {
            switch (def)
            {
                case SliderParam slider:
                    yield return (IEffect)slider.With(effect, slider.Min);
                    yield return (IEffect)slider.With(effect, slider.Max);
                    break;
                case BoolParam box:
                    yield return (IEffect)box.With(effect, !box.Get(effect));
                    break;
                case ChoiceParam choice:
                    for (var i = 0; i < choice.Options.Length; i++) yield return (IEffect)choice.With(effect, i);
                    break;
            }
        }
    }

    private static IEnumerable<IEffect> Adjustments() => AdjustmentRegistry.All.Select(e => new AdjustmentEffect(e.CreateDefault()));

    /// <summary>結果的緩衝區不先清零，裡面是上一個人留下的東西：每個像素都要寫到，透明的也要寫 0。</summary>
    [Fact]
    public void 結果的緩衝區本來有什麼都不影響()
    {
        const int width = 64, height = 48;
        var source = Source(width, height);
        foreach (var effect in EffectRegistry.All.Select(e => e.Create()).Concat(Adjustments()).SelectMany(e => Variants(e)))
        {
            uint[] Render(uint leftover)
            {
                var ctx = EffectContext.FromPixels(source, width, height, effect.SourceMargin);
                Array.Fill(ctx.Dst, leftover);
                effect.Render(ctx);
                return ctx.Dst;
            }
            if (!Render(0).AsSpan().SequenceEqual(Render(0xCDCDCDCD))) Assert.Fail($"有像素沒寫到：{effect}");
        }
    }

    [Fact]
    public void 調色分帶平行畫_跟整塊一次過濾鏡逐位元相同()
    {
        const int width = 211, height = 397; // 不是一帶的整數倍
        var source = Source(width, height);
        foreach (var effect in Adjustments().SelectMany(e => Variants(e)))
        {
            var adjustment = ((AdjustmentEffect)effect).Adjustment;
            if (adjustment.RequiresPixelPath) continue;
            var ctx = EffectContext.FromPixels(source, width, height, margin: 3); // 來源比目標大一圈：起點與列距都要對
            effect.Render(ctx);

            var expected = new uint[source.Length];
            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
            fixed (uint* from = source, to = expected)
            {
                using var image = SKImage.FromPixelCopy(info, (IntPtr)from, info.RowBytes);
                using var surface = SKSurface.Create(info, (IntPtr)to, info.RowBytes);
                using var filter = adjustment.CreateColorFilter();
                using var paint = new SKPaint { ColorFilter = filter, BlendMode = SKBlendMode.Src };
                surface.Canvas.DrawImage(image, 0, 0, paint);
                surface.Canvas.Flush();
            }
            if (!expected.AsSpan().SequenceEqual(ctx.Dst)) Assert.Fail($"跟整塊一次畫的不一樣：{effect}");
        }
    }
}
