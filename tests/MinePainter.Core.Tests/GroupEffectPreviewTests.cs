using MinePainter.Core.Adjustments;
using MinePainter.Core.Compositing;
using MinePainter.Core.Effects;
using MinePainter.Core.History;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>
/// 對話框調群組的效果時看到的預覽。跟單層（<see cref="EffectPreviewTests"/>）差在來源要先把整組疊起來，
/// 還有只在對話框開著時才有。
/// </summary>
public sealed class GroupEffectPreviewTests : IDisposable
{
    private readonly EditorSession _session = new(ImageCodec.CreateBlankDocument(1000, 700, SKColors.White));
    private readonly GroupLayer _group = new() { Opacity = .5f, BlendMode = BlendMode.Multiply }; // 疊到底下時才套的，預覽裡不能有
    private readonly RasterLayer _below = new() { Offset = new SKPointI(37, -21) };
    private int _stacked; // 請合成器疊過幾次

    /// <summary>效果執行緒都停掉：輪到誰、畫不畫預覽由測試叫。</summary>
    public GroupEffectPreviewTests()
    {
        _session.Compositor.StopRendering();
        var above = new RasterLayer { Opacity = .6f };
        lock (_session.Document.SyncRoot)
        {
            _below.Surface.Fill(new SKRectI(90, 60, 700, 540), SKColors.SteelBlue);
            _below.Surface.Fill(new SKRectI(150, 300, 333, 401), SKColors.Transparent);
            above.Surface.Fill(new SKRectI(300, 200, 820, 460), SKColors.Orange);
            _group.Add(_below);
            _group.Add(above);
            _session.Document.Root.Add(_group);
        }
    }

    public void Dispose() => _session.Dispose();

    private LayerEffectPreview Open(IEffect effect) => new(_session, _group, LayerEffect.Create(effect), isNew: true);

    private bool RenderProxy(int level = 0, SKRectI? visible = null)
    {
        foreach (var layer in _session.Document.Descendants()) layer.FxCache.Speed = (15, 0); // 別讓跑測試的機器快慢決定畫多清楚
        return LayerEffectRenderer.RenderProxy(_session.Document, visible ?? _session.Document.Bounds, level, default,
            (group, rect, to, stride) =>
            {
                _stacked++;
                Compositor.StaticGroupSourceLocked(group, rect, to, stride);
            });
    }

    /// <summary>效果執行緒醒來領一份正式的，回傳還要等幾毫秒（int.MaxValue＝沒有事）。</summary>
    private int RenderNext() => LayerEffectRenderer.RenderNext(_session.Document, priority: _session.Document.Bounds, viewLevel: 0);

    private static uint[] Pixels(LayerNode layer, SKRectI area) =>
        LayerEffectRenderer.ReadPixels(layer.FxCache.Proxy!.Surface, area);

    [Fact]
    public void 檢視原寸的預覽_跟正式結果逐位元相同()
    {
        var bounds = _session.Document.Bounds;
        lock (_session.Document.SyncRoot)
            _group.SetEffects([
                LayerEffect.CreateFor(_group, bounds, new AdjustmentEffect(new InvertAdjustment()),
                    PixelProbe.Circle(bounds, 330, 330, 120)),
                LayerEffect.Create(new ObjectOutlineEffect { Width = 9, Color = SKColors.Crimson }),
            ]);
        using var preview = Open(new ObjectShadowEffect { OffsetX = 12, OffsetY = -7, Blur = 9 });
        Assert.True(RenderProxy(visible: new SKRectI(300, 290, 420, 400)));
        var window = _group.FxCache.Proxy!.Window;
        Assert.Equal(new SKRectI(256, 256, 512, 512), window);
        var shown = Pixels(_group, window);

        LayerEffectRenderer.RenderLayerNow(_session.Document, _group);
        PixelProbe.Equal(LayerEffectRenderer.ReadPixels(_group.FxCache.Surface, window), shown);
    }

    /// <summary>來源一條一條疊好、縮小了再拼起來，不能錯位也不能漏。對照組是同樣的內容併成一層。</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(TileMip.MaxLevel)]
    public void 縮小檢視的預覽_跟併成一層的一樣(int level)
    {
        var doc = _session.Document;
        var flat = new RasterLayer();
        lock (doc.SyncRoot)
        {
            BackgroundRemovalCommand.WriteRegion(flat.Surface, doc.Bounds, Compositor.StaticGroupSourceLocked(_group, doc.Bounds));
            doc.Root.Add(flat);
        }
        var outline = new ObjectOutlineEffect { Width = 24, Color = SKColors.Crimson };
        using var preview = Open(outline);
        using var reference = new LayerEffectPreview(_session, flat, LayerEffect.Create(outline), isNew: true);
        while (RenderProxy(level)) { }

        Assert.Equal((level, level), (_group.FxCache.Proxy!.Level, flat.FxCache.Proxy!.Level));
        var small = TileMip.Shrink(doc.Bounds, level);
        PixelProbe.Equal(Pixels(flat, small), Pixels(_group, small), tolerance: 2); // 一次縮到底跟一階一階縮，捨入不同
    }

    /// <summary>整張大圖疊一次要上百毫秒，每一步都疊的話滑桿就跟不上手了。</summary>
    [Fact]
    public void 拖滑桿時整組只疊一次_組裡變了才重疊()
    {
        using var preview = Open(new ObjectOutlineEffect());
        Assert.True(RenderProxy());
        Assert.NotEqual(0, _stacked);

        _stacked = 0;
        for (var width = 10; width <= 60; width += 10)
        {
            preview.Preview(new ObjectOutlineEffect { Width = width }, CancellationToken.None);
            Assert.True(RenderProxy(width < 40 ? 0 : 1)); // 檢視縮小了：手上清楚的那份縮小就好
        }
        Assert.Equal(0, _stacked);

        var dot = new SKRectI(110, 60, 160, 110);
        lock (_session.Document.SyncRoot) _below.Surface.Fill(new SKRectI(73, 81, 123, 131), SKColors.Blue);
        _below.Invalidate(dot);
        Assert.True(RenderProxy(1));
        Assert.NotEqual(0, _stacked);
        Assert.Equal((uint)SKColors.Blue, Pixels(_group, SKRectI.Create(140 >> 1, 90 >> 1, 1, 1))[0]);
        Assert.False(RenderProxy(1), "已經是最新的");
    }

    [Fact]
    public void 對話框開著只畫預覽_確定後馬上算正式的_算好的那一刻才收掉預覽()
    {
        var cache = _group.FxCache;
        var invert = new AdjustmentEffect(new InvertAdjustment()); // 色彩調整也一樣：畫面手上沒有整組疊好的底圖可以套濾鏡
        using var preview = Open(invert);
        Assert.Equal(int.MaxValue, RenderNext());
        Assert.True(RenderProxy());
        Assert.Equal(int.MaxValue, RenderNext());

        preview.Commit(invert);
        Assert.True(cache.HasCurrentProxy);
        Assert.Equal(0, RenderNext());
        Assert.Null(cache.Proxy);
        Assert.True(cache.UpToDate);
    }

    /// <summary>組裡在搬東西、畫筆刷的時候，畫面看的是子層（App 的 GpuLayerRenderer.OpenGroups），預覽只會跟正式的搶核心。</summary>
    [Fact]
    public void 沒有開對話框就沒有預覽_正式的照算()
    {
        lock (_session.Document.SyncRoot) _group.SetEffects([LayerEffect.Create(new ObjectOutlineEffect())]);
        Assert.False(RenderProxy());
        Assert.Equal(0, RenderNext());
        Assert.True(_group.FxCache.UpToDate);
        _below.InvalidateAll();
        Assert.False(_group.FxCache.UpToDate);
        Assert.False(RenderProxy());
    }
}
