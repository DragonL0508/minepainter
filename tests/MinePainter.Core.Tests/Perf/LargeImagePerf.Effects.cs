using System.Diagnostics;
using MinePainter.Core.Adjustments;
using MinePainter.Core.Effects;
using MinePainter.Core.History;
using MinePainter.Core.Layers;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests.Perf;

public sealed partial class LargeImagePerf
{
    [Fact]
    public void EffectOps() => Run("效果", () =>
    {
        Scene(DestructiveBlur);
        Scene(EffectStack);
        Scene(StrokesOnOutlinedLayer);
        Scene(OutlineSlider);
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

    /// <summary>
    /// 有外框的圖層上手不停地塗：放開 200 ms 就起下一筆。每一步不能頓，外框也要邊畫邊跟上 ——
    /// 途中一次都沒更新就是一直在算馬上作廢的東西，手停了才從頭來過。
    /// </summary>
    private void StrokesOnOutlinedLayer()
    {
        const string op = "連畫 10 筆、每筆間隔 200 ms、圖層有外框";
        const int moves = 40, pause = 200 / StepIntervalMs, perStroke = moves + 2 + pause;
        using var s = PhotoSession();
        var doc = s.Document;
        var layer = (RasterLayer)doc.ActiveLayer!;
        LayerEffectCommands.Add(doc, s.History, layer,
            LayerEffect.CreateFor(layer, doc.Bounds, new ObjectOutlineEffect { Width = 5 }, s.Selection, s.Foreground));
        WaitForCanvas(s);

        s.Foreground = new SKColor(220, 40, 40);
        s.Brush.Settings.Radius = 40f;
        s.ActiveTool = s.Brush;

        var updates = 0;
        Action<LayerNode> count = _ => Interlocked.Increment(ref updates);
        LayerEffectRenderer.LayerRendered += count;
        try
        {
            if (!MeasureSteps($"{op}：每步", 10 * perStroke - pause, i =>
            {
                var (stroke, step) = Math.DivRem(i, perStroke);
                float x = 300 + 650 * stroke, y = 700 + 1500 * (stroke % 2);
                var at = Ev(Lerp(P(x, y), P(x + 1200, y + 1200), Math.Min(1f, step / (moves + 1f))));
                if (step == 0) s.Brush.OnPointerDown(at, s);
                else if (step <= moves) s.Brush.OnPointerMove(at, s);
                else if (step == moves + 1) s.Brush.OnPointerUp(at, s);
                else Frame(s); // 手抬起來的時候畫面照樣一幀一幀在畫
            })) return;
            Write($"{op}：途中效果更新次數", Volatile.Read(ref updates).ToString());
            Write($"{op}：最後一筆放開到效果跟上", Ms(WaitForEffects(s)));
        }
        finally
        {
            LayerEffectRenderer.LayerRendered -= count;
        }
    }

    /// <summary>拖外框寬度的滑桿，約 32 ms 變一次。量的是放手之後多久看到「這個寬度」的結果；途中那些寬度沒人要了。</summary>
    private void OutlineSlider()
    {
        const string op = "拖效果滑桿 20 步後到結果正確";
        using var s = PhotoSession();
        var layer = (RasterLayer)s.Document.ActiveLayer!;
        var entry = LayerEffect.CreateFor(layer, s.Document.Bounds, new ObjectOutlineEffect { Width = 5 }, s.Selection, s.Foreground);
        using var preview = new LayerEffectPreview(s, layer, entry, isNew: true);
        WaitForCanvas(s);

        if (!MeasureSteps($"{op}：每步", 19 * 4 + 1, i =>
        {
            if (i % 4 == 0) preview.Preview(new ObjectOutlineEffect { Width = 6 + i / 4 }, CancellationToken.None);
            else Frame(s);
        })) return;
        Write(op, Ms(WaitForEffects(s)));
    }

    /// <summary>等到效果追上文件，回傳等了幾毫秒。不管合成器：App 的畫面直接拿效果快取去畫。</summary>
    private static double WaitForEffects(EditorSession s)
    {
        var sw = Stopwatch.StartNew();
        while (LayerEffectRenderer.HasPendingWork(s.Document))
        {
            Must(sw.ElapsedMilliseconds < CanvasTimeoutMs, "效果一直算不完");
            Frame(s);
            Thread.Sleep(1);
        }
        return sw.Elapsed.TotalMilliseconds;
    }
}
