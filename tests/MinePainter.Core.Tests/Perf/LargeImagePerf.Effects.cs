using System.Diagnostics;
using MinePainter.Core.Adjustments;
using MinePainter.Core.Documents;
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
        Scene(() => DialogSlider("對話框拖「外框」寬度", i => new ObjectOutlineEffect { Width = 3 + i % 40 }));
        Scene(() => DialogSlider("對話框拖「色相」", i => new AdjustmentEffect(new HueSaturationAdjustment(Hue: i))));
        Scene(() => DialogSlider("對話框拖「高斯模糊」半徑", i => new GaussianBlurEffect { Radius = 3 + i % 40 }));
        Scene(() => DialogSlider("對話框拖「暈影」半徑", i => new VignetteEffect { Radius = .3f + i % 40 / 50f }));
        Scene(() => DialogSlider("對話框拖「油畫」筆刷", i => new OilPaintingEffect { BrushSize = 1 + i % 4 }));
        Scene(() => DialogSlider("對話框拖「霧面玻璃」數量", i => new FrostedGlassEffect { Amount = 1 + i % 40 }));
        Scene(() => DialogSlider("對話框拖群組的「外框」寬度", i => new ObjectOutlineEffect { Width = 3 + i % 40 }, onGroup: true));
        Scene(DialogOpens);
        Scene(CancelDialog);
        Scene(BlurInSelection);
        Scene(BakeOutline);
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

    /// <summary>
    /// 對話框開著拖滑桿：每 16 ms 換一次參數、連換 60 次，看呼叫端每步花多久、途中畫面有沒有跟著變。
    /// 再單獨換幾次，量「換一次到看得到」；最後按確定，量到正式結果算好。
    /// 等鎖另外重跑一趟：測的那條執行緒會佔住一個核心，混在一起量兩邊都不準。
    /// </summary>
    /// <param name="onGroup">效果掛在群組上，相片在群組裡。</param>
    private void DialogSlider(string op, Func<int, IEffect> at, bool onGroup = false)
    {
        const int changes = 60, single = 8;
        using var s = PhotoSession();
        var doc = s.Document;
        var layer = doc.ActiveLayer!;
        if (onGroup)
        {
            var group = new GroupLayer();
            lock (doc.SyncRoot)
            {
                doc.Root.Remove(layer);
                group.Add(layer);
                doc.Root.Add(group);
            }
            layer = group;
        }
        var updates = 0;
        void Count() => Interlocked.Increment(ref updates);
        Action<LayerNode> rendered = _ => Count();

        using var preview = new LayerEffectPreview(s, layer,
            LayerEffect.CreateFor(layer, doc.Bounds, at(0), s.Selection, s.Foreground), isNew: true);
        WaitForCanvas(s);

        LayerEffectRenderer.LayerRendered += rendered;
        s.Compositor.TilesReady += Count;
        try
        {
            if (!MeasureSteps($"{op}：每步", changes * 16 / StepIntervalMs, i => Step(i, preview))) return;
            Write($"{op}：{changes} 次途中畫面更新幾次", Volatile.Read(ref updates).ToString());
            Write($"{op}：放手到畫面跟上", Ms(WaitUntilShown(s, layer)));
        }
        finally
        {
            LayerEffectRenderer.LayerRendered -= rendered;
            s.Compositor.TilesReady -= Count;
        }

        var times = new List<double>();
        for (var i = 1; i <= single; i++)
        {
            Thread.Sleep(_record ? 200 : 0); // 前一次的已經看到了，隔一下再換：這是「點一下」，不是「一直拖」
            preview.Preview(at(changes + i), CancellationToken.None);
            times.Add(WaitUntilShown(s, layer));
        }
        Write($"{op}：單獨換一次到看得到", $"平均 {Ms(times.Average())}、最久 {Ms(times.Max())}");

        Measure(s, $"{op}：確定", () => preview.Commit(at(changes + single)), Wait.Canvas);

        using var again = new LayerEffectPreview(s, layer, preview.Entry, isNew: false);
        if (_record) GC.Collect(); // 上面那份正式結果留下的上百 MB 先收掉：要看的是拖曳自己會不會讓人頓一下
        using (var probe = new LockProbe(doc))
        {
            for (var i = 0; i < changes * 16 / StepIntervalMs; i++)
            {
                Step(i, again);
                Thread.Sleep(_record ? StepIntervalMs : 0);
            }
            Write($"{op}：拖曳期間最久頓多久", probe.Worst);
            again.Commit(at(0));
            WaitForEffects(s);
            Write($"{op}：拖曳與確定期間最久頓多久", probe.Worst);
        }

        void Step(int step, LayerEffectPreview dialog)
        {
            if (step % (16 / StepIntervalMs) == 0)
            {
                dialog.Preview(at(1 + step * StepIntervalMs / 16), CancellationToken.None);
                if (Shown(layer)) Count();
            }
            else
            {
                Frame(s);
            }
        }
    }

    /// <summary>開效果對話框時要的兩樣東西：色階的直方圖、選點器的底圖。</summary>
    private void DialogOpens()
    {
        using var s = PhotoSession();
        var layer = (RasterLayer)s.Document.ActiveLayer!;
        using var preview = new LayerEffectPreview(s, layer, LayerEffect.Create(new ObjectOutlineEffect()), isNew: false);
        Measure(s, "效果對話框的直方圖", () => preview.Histogram(), Wait.None);
        Measure(s, "效果對話框的選點器底圖", () => preview.RenderThumbnail(320).Dispose(), Wait.None);
    }

    /// <summary>外框已經算好的圖層，開對話框改了寬度又取消：畫面要當場回到原本那樣，不必重算。</summary>
    private void CancelDialog()
    {
        using var s = PhotoSession();
        var doc = s.Document;
        var layer = (RasterLayer)doc.ActiveLayer!;
        var outline = LayerEffect.CreateFor(layer, doc.Bounds, new ObjectOutlineEffect { Width = 5 }, s.Selection, s.Foreground);
        LayerEffectCommands.Add(doc, s.History, layer, outline);
        WaitForCanvas(s);

        using var preview = new LayerEffectPreview(s, layer, outline, isNew: false);
        preview.Preview(new ObjectOutlineEffect { Width = 12 }, CancellationToken.None);
        WaitForCanvas(s);
        Measure(s, "改「外框」寬度後按取消", preview.Cancel, Wait.Canvas);
    }

    /// <summary>選了一小塊才套效果：花的時間要跟選取一樣小，不是跟整張圖一樣大。</summary>
    private void BlurInSelection()
    {
        using var s = PhotoSession();
        var doc = s.Document;
        var layer = (RasterLayer)doc.ActiveLayer!;
        SelectRect(s, P(3000, 1500), P(3500, 2000));
        var blur = LayerEffect.CreateFor(layer, doc.Bounds, new GaussianBlurEffect { Radius = 20 }, s.Selection, s.Foreground);
        Measure(s, "選取 500×500 再加高斯模糊 半徑 20", () => LayerEffectCommands.Add(doc, s.History, layer, blur), Wait.Canvas);
    }

    private void BakeOutline()
    {
        using var s = PhotoSession();
        var doc = s.Document;
        var layer = (RasterLayer)doc.ActiveLayer!;
        LayerEffectCommands.Add(doc, s.History, layer,
            LayerEffect.CreateFor(layer, doc.Bounds, new ObjectOutlineEffect { Width = 5 }, s.Selection, s.Foreground));
        WaitForCanvas(s);

        LockProbe? probe = null;
        try
        {
            if (!Measure(s, "烙印「外框」", () =>
            {
                probe = new LockProbe(doc); // 到這裡才開始看：Measure 自己先收的那次垃圾不是烙印造成的
                Must(LayerEffectCommands.Bake(s, layer), "沒有效果可以烙印");
            }, Wait.Canvas)) return;
            Write("烙印「外框」：最久頓多久", probe!.Worst);
        }
        finally
        {
            probe?.Dispose();
        }
    }

    /// <summary>畫面上看得到的，是不是就是現在這份參數（正式結果或預覽都算）。</summary>
    private static bool Shown(LayerNode layer)
    {
        lock (layer.Document!.SyncRoot)
            return layer.FxCache.UpToDate || layer.FxCache.PendingAdjustment != null || layer.FxCache.HasCurrentProxy;
    }

    /// <summary>還有效果沒跟上。對話框開著時全解析度的不會算，看得到預覽就算數。</summary>
    private static bool EffectsBehind(Document doc)
    {
        lock (doc.SyncRoot)
            return doc.Descendants().Any(n => n.HasActiveEffects && !(n.FxCache.IsHeld ? Shown(n) : n.FxCache.UpToDate));
    }

    private static double WaitUntilShown(EditorSession s, LayerNode layer)
    {
        var sw = Stopwatch.StartNew();
        while (!Shown(layer))
        {
            Must(sw.ElapsedMilliseconds < CanvasTimeoutMs, "畫面一直跟不上參數");
            Frame(s);
            Spin(0.05);
        }
        return sw.Elapsed.TotalMilliseconds;
    }

    /// <summary>
    /// 原地轉一下。不能 Sleep：一睡就是 15 ms。也不用很長的 Thread.SpinWait：轉的時候 GC 停不住這條執行緒，
    /// 量到的停頓會有一段是量測自己造成的。
    /// </summary>
    private static void Spin(double ms)
    {
        var start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < ms) { }
    }

    /// <summary>
    /// 另一條執行緒一直試著拿文件鎖，記下最久隔了多久才又拿到一次：使用者這時候動滑鼠，就是頓這麼久。
    /// GC 把大家停住的時間也一起記：那不是誰握著鎖不放。
    /// </summary>
    private sealed class LockProbe : IDisposable
    {
        private readonly Thread _thread;
        private readonly (int All, int Full, TimeSpan Paused) _before = Collected();
        private volatile bool _stop;
        private volatile string _worst = Ms(0);

        public string Worst
        {
            get
            {
                var now = Collected();
                return $"{_worst}；GC {now.All - _before.All} 次（第 2 代 {now.Full - _before.Full} 次）、" +
                       $"合計 {Ms((now.Paused - _before.Paused).TotalMilliseconds)}";
            }
        }

        public LockProbe(Document doc)
        {
            _thread = new Thread(() =>
            {
                var worst = 0.0;
                while (!_stop)
                {
                    var paused = GC.GetTotalPauseDuration();
                    var asked = Stopwatch.GetTimestamp();
                    Spin(0.5); // 也算在裡面：GC 多半是在這時候停住大家的
                    lock (doc.SyncRoot) { }
                    var waited = Stopwatch.GetElapsedTime(asked).TotalMilliseconds;
                    if (waited <= worst) continue;
                    worst = waited;
                    _worst = $"{Ms(waited)}（其中 GC {Ms((GC.GetTotalPauseDuration() - paused).TotalMilliseconds)}）";
                }
            }) { IsBackground = true, Priority = ThreadPriority.Highest }; // 要量的是鎖，不是自己排不到 CPU
            _thread.Start();
        }

        private static (int All, int Full, TimeSpan Paused) Collected() =>
            (GC.CollectionCount(0), GC.CollectionCount(2), GC.GetTotalPauseDuration());

        public void Dispose()
        {
            _stop = true;
            _thread.Join();
        }
    }

    /// <summary>等到效果追上文件，回傳等了幾毫秒。不管合成器：App 的畫面直接拿效果快取去畫。</summary>
    private static double WaitForEffects(EditorSession s)
    {
        var sw = Stopwatch.StartNew();
        while (EffectsBehind(s.Document))
        {
            Must(sw.ElapsedMilliseconds < CanvasTimeoutMs, "效果一直算不完");
            Frame(s);
            Thread.Sleep(1);
        }
        return sw.Elapsed.TotalMilliseconds;
    }
}
