using MinePainter.Core.Adjustments;
using MinePainter.Core.Effects;
using MinePainter.Core.History;
using MinePainter.Core.Layers;
using MinePainter.Core.Tools;
using Xunit;

namespace MinePainter.Core.Tests.Perf;

public sealed partial class LargeImagePerf
{
    [Fact]
    public void EffectOps() => Run("效果", () =>
    {
        Scene(DestructiveBlur);
        Scene(EffectStack);
    });

    /// <summary>EffectSession：直接改像素的那條路（預覽寫進圖層、確定才進 history）。App 的選單現在不走它，但入口還在。</summary>
    private void DestructiveBlur()
    {
        using var s = PhotoSession();
        var layer = (RasterLayer)s.Document.ActiveLayer!;
        var blur = new GaussianBlurEffect { Radius = 20 };

        EffectSession? fx = null;
        try
        {
            if (!Measure(s, "EffectSession：建立", () => fx = new EffectSession(s, layer))) return;
            Measure(s, "EffectSession：高斯模糊 半徑 20 預覽", () => fx!.RenderAndApply(blur), Wait.Canvas);
            Measure(s, "EffectSession：Commit", () => Must(fx!.Commit("高斯模糊"), "沒有像素改變"), Wait.Canvas);
        }
        finally
        {
            fx?.Dispose();
        }
        UndoRedo(s, "高斯模糊（EffectSession）", restore: true);
    }

    /// <summary>
    /// 圖層效果堆疊：效果與調整選單實際走的路（MainWindow.ApplyToLayerStackAsync）。
    /// 計算在合成器的背景執行緒上，所以這一段要看的是「→畫布合成完成」那一行。
    /// </summary>
    private void EffectStack()
    {
        using var s = PhotoSession();
        var doc = s.Document;
        var layer = (RasterLayer)doc.ActiveLayer!;

        StackEffect(s, layer, "高斯模糊 半徑 20（效果堆疊）", new GaussianBlurEffect { Radius = 20 });
        StackEffect(s, layer, "色相／飽和度（效果堆疊）",
            new AdjustmentEffect(new HueSaturationAdjustment(Hue: 40f, Saturation: 0.2f)));

        var outline = LayerEffect.CreateFor(layer, doc.Bounds, new ObjectOutlineEffect { Width = 5 }, s.Selection, s.Foreground);
        Measure(s, "加圖層效果「外框」寬 5", () => LayerEffectCommands.Add(doc, s.History, layer, outline), Wait.Canvas);
        UndoRedo(s, "加圖層效果「外框」", wait: Wait.Canvas);
        Measure(s, "改「外框」寬度 5→12", () => LayerEffectCommands.Replace(doc, s.History, layer,
            outline with { Effect = new ObjectOutlineEffect { Width = 12 } }), Wait.Canvas);
        UndoRedo(s, "改「外框」寬度", wait: Wait.Canvas);
    }

    /// <summary>效果對話框的流程：開窗＝條目先進堆疊（預設參數立刻看得到），確定＝記一步。</summary>
    private void StackEffect(EditorSession s, RasterLayer layer, string op, IEffect effect)
    {
        var entry = LayerEffect.CreateFor(layer, s.Document.Bounds, effect, s.Selection, s.Foreground);
        LayerEffectPreview? preview = null;
        try
        {
            if (!Measure(s, $"{op}：加進堆疊", () => preview = new LayerEffectPreview(s, layer, entry, isNew: true), Wait.Canvas)) return;
            Measure(s, $"{op}：確定", () => preview!.Commit(effect), Wait.Canvas);
        }
        finally
        {
            preview?.Dispose();
        }
        UndoRedo(s, op, restore: true, wait: Wait.Canvas);
    }
}
