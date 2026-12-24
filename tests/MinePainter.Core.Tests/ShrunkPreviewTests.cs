using MinePainter.Core.Effects;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>縮小檢視時預覽縮小了算，長度參數捨入成整數：捨掉的那一點不能讓樣子走調，不然按下確定畫面就跳一下。</summary>
public class ShrunkPreviewTests
{
    private const int Size = 512;

    /// <summary>紅色的 <paramref name="content"/> 套上效果，回傳第 level 階的整張預覽，與正式結果縮到同一階的。</summary>
    private static (uint[] Preview, uint[] Formal) Render(IEffect effect, int level, SKRectI content)
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(Size, Size, SKColors.Transparent));
        session.Compositor.StopRendering();
        var doc = session.Document;
        var layer = (RasterLayer)doc.ActiveLayer!;
        lock (doc.SyncRoot) layer.Surface.Fill(content, SKColors.Red);
        using var preview = new LayerEffectPreview(session, layer, LayerEffect.Create(effect), isNew: true);
        Assert.True(LayerEffectRenderer.RenderProxy(doc, doc.Bounds, level));
        Assert.Equal(level, layer.FxCache.Proxy!.Level);
        var small = TileMip.Shrink(doc.Bounds, level);
        var shown = LayerEffectRenderer.ReadPixels(layer.FxCache.Proxy.Surface, small);

        LayerEffectRenderer.RenderLayerNow(doc, layer);
        using var formal = layer.FxCache.Surface.Snapshot();
        return (shown, TileMip.Read(formal, level, small));
    }

    /// <summary>看的是擠出的尾端：方向歪了，那裡就沒有東西。</summary>
    [Theory]
    [InlineData(1, 2, 1, 230)] // 縮一半捨入成 (1,1)，照它擠就歪成 45°
    [InlineData(0, 1, 2, 204)] // 縮成 (0,0)，照它擠就往右下
    public void 陰影的厚度_擠出的方向不變(int x, int y, int level, int atX)
    {
        var shadow = new ObjectShadowEffect { OffsetX = x, OffsetY = y, Thickness = 50, Blur = 0, Opacity = 100 };
        var (preview, formal) = Render(shadow, level, new SKRectI(200, 100, 240, 140));
        var tail = (182 >> level) * (Size >> level) + (atX >> level);
        Assert.Equal(((uint)SKColors.Black, (uint)SKColors.Black), (preview[tail], formal[tail]));
    }

    /// <summary>細到縮沒了的長度就是沒有：墊回 1 的話，在八分之一的檢視裡是八倍粗，羽化會把細線整條吃掉。</summary>
    [Theory]
    [MemberData(nameof(EffectPreviewTests.Scalable), MemberType = typeof(EffectPreviewTests))]
    public void 長度縮到零_預覽不會比正式的粗(string id)
    {
        var effect = EffectSerializer.Load(id, null);
        foreach (var slider in effect.Parameters.OfType<SliderParam>().Where(slider => slider.Geometric))
            effect = (IEffect)slider.With(effect, 1);
        var (preview, formal) = Render(effect, TileMip.MaxLevel, new SKRectI(128, 128, 384, 384));
        PixelProbe.Equal(formal, preview, tolerance: 96); // 正式的縮小之後，邊上那一格（八個像素）最多變了兩個像素左右
    }
}
