using MinePainter.Core.Effects;
using MinePainter.Core.History;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>效果堆疊吃的是圖層內容：只換「怎麼疊上去」的指令、參數沒變的預覽，都不能害它整層重算。</summary>
public class LayerAppearanceTests
{
    [Fact]
    public void 不透明度_混合模式_顯示_遮色片_順序都不重算效果()
    {
        using var doc = ImageCodec.CreateBlankDocument(256, 256, SKColors.Red);
        using var history = new HistoryManager(doc);
        var layer = (RasterLayer)doc.ActiveLayer!;
        doc.Root.Add(new RasterLayer { Name = "上" });
        lock (doc.SyncRoot) layer.SetEffects([LayerEffect.Create(new GaussianBlurEffect { Radius = 3 })]);
        LayerEffectRenderer.RenderLayerNow(doc, layer);

        void Kept(string what) => Assert.True(layer.FxCache.UpToDate, $"{what}：內容沒變，效果不該重算");

        LayerCommands.SetOpacity(doc, history, layer, 0.5f);
        Kept("不透明度");
        LayerCommands.SetBlendMode(doc, history, layer, BlendMode.Multiply);
        Kept("混合模式");
        LayerCommands.SetVisible(doc, history, layer, false);
        Kept("顯示");
        Assert.True(LayerCommands.ShiftNodes(doc, history, [layer], +1));
        Kept("換順序");
        lock (doc.SyncRoot)
        {
            layer.Mask = new LayerMask(doc.Bounds, new byte[256 * 256], 255);
            layer.InvalidateAppearance();
        }
        Kept("遮色片");
        while (history.CanUndo) history.Undo();
        Kept("全部復原");
    }

    /// <summary>群組的效果吃的是「整組合成起來的樣子」：子層換了疊法，它就真的要重算。</summary>
    [Fact]
    public void 子層的疊法變了_有效果的群組要重算()
    {
        using var doc = ImageCodec.CreateBlankDocument(256, 256, SKColors.Transparent);
        using var history = new HistoryManager(doc);
        var group = new GroupLayer { Name = "群組" };
        var child = new RasterLayer { Name = "子層" };
        doc.Root.Add(group);
        group.Add(child);
        child.Surface.Fill(doc.Bounds, SKColors.Red);
        lock (doc.SyncRoot) group.SetEffects([LayerEffect.Create(new GaussianBlurEffect { Radius = 3 })]);
        LayerEffectRenderer.RenderLayerNow(doc, group);
        Assert.True(group.FxCache.UpToDate);

        LayerCommands.SetOpacity(doc, history, child, 0.5f);

        Assert.True(group.FxCache.HasPending);
    }

    [Fact]
    public void 參數一模一樣就不重算_差一點就重算()
    {
        using var doc = ImageCodec.CreateBlankDocument(256, 256, SKColors.Red);
        var layer = (RasterLayer)doc.ActiveLayer!;
        var entry = LayerEffect.Create(new GaussianBlurEffect { Radius = 3 });
        lock (doc.SyncRoot) layer.SetEffects([entry]);
        LayerEffectRenderer.RenderLayerNow(doc, layer);

        lock (doc.SyncRoot) layer.SetEffects([entry with { Effect = new GaussianBlurEffect { Radius = 3 } }]);
        Assert.True(layer.FxCache.UpToDate, "同一個值再設一次也重算：拖滑桿時算到一半的會一直作廢");

        lock (doc.SyncRoot) layer.SetEffects([entry with { Effect = new GaussianBlurEffect { Radius = 4 } }]);
        Assert.True(layer.FxCache.HasPending);
    }
}
