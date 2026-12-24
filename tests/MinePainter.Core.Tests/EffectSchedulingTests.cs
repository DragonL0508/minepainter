using MinePainter.Core.Adjustments;
using MinePainter.Core.Compositing;
using MinePainter.Core.Effects;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>效果有自己的執行緒：不看合成器有沒有事做，暫停、恢復、關閉都收得乾淨。</summary>
public class EffectSchedulingTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Fact]
    public void 沒有人要看合成結果_效果照樣自己算完()
    {
        using var doc = ImageCodec.CreateBlankDocument(256, 256, SKColors.Red);
        using var session = new EditorSession(doc);
        session.Compositor.OnDemand = true; // 畫面走 GPU 的常態：合成器一格都不會動
        var layer = (RasterLayer)doc.ActiveLayer!;

        lock (doc.SyncRoot) layer.SetEffects([LayerEffect.Create(new AdjustmentEffect(new InvertAdjustment()))]);

        Assert.True(SpinWait.SpinUntil(() => layer.FxCache.UpToDate, Patience), "效果沒有自己開工");
    }

    [Fact]
    public void 暫停時算到一半的效果立刻停手_恢復後接著算完()
    {
        using var doc = ImageCodec.CreateBlankDocument(256, 256, SKColors.Red);
        using var session = new EditorSession(doc);
        var layer = (RasterLayer)doc.ActiveLayer!;
        using var entered = new ManualResetEventSlim();
        int runs = 0, stopped = 0;
        lock (doc.SyncRoot) layer.SetEffects([LayerEffect.Create(new ProbeEffect(ctx =>
        {
            ctx.CopySrcToDst();
            if (Interlocked.Increment(ref runs) > 1) return;
            entered.Set(); // 第一次故意算不完：被叫停才出得來
            if (ctx.Cancellation.WaitHandle.WaitOne(Patience)) Interlocked.Increment(ref stopped);
        }))]);
        Assert.True(entered.Wait(Patience), "效果沒有開工");

        session.Compositor.Suspend();
        Assert.True(SpinWait.SpinUntil(() => !layer.FxCache.InFlight, Patience), "暫停之後還在算");
        Assert.Equal(1, stopped);
        Assert.True(layer.FxCache.HasPending, "沒算完的範圍沒有還回來，那一塊永遠不會有人算");
        Thread.Sleep(250); // 比效果執行緒自己醒來看的間隔（100 ms）久
        Assert.Equal(1, runs);

        session.Compositor.Resume();
        Assert.True(SpinWait.SpinUntil(() => layer.FxCache.UpToDate, Patience), "恢復之後沒有接著算完");
        Assert.Equal(2, runs);
    }

    [Fact]
    public void 停掉合成器_算到一半的效果也叫停並等它收工()
    {
        using var doc = ImageCodec.CreateBlankDocument(256, 256, SKColors.Red);
        using var session = new EditorSession(doc);
        using var entered = new ManualResetEventSlim();
        var stopped = 0;
        lock (doc.SyncRoot) doc.ActiveLayer!.SetEffects([LayerEffect.Create(new ProbeEffect(ctx =>
        {
            entered.Set();
            if (ctx.Cancellation.WaitHandle.WaitOne(Patience)) Interlocked.Increment(ref stopped);
        }))]);
        Assert.True(entered.Wait(Patience), "效果沒有開工");

        session.Compositor.StopRendering(); // 之後就要釋放圖層了：回來時不能還有人在讀

        Assert.Equal(1, stopped);
    }

    /// <summary>單獨換一次堆疊立刻算；拖滑桿那樣一直換就等它停下來，途中那些參數沒有人要看結果。</summary>
    [Fact]
    public void 換一次堆疊馬上可以開工_接連一直換就等它停()
    {
        using var cache = new LayerEffectCache();
        cache.MarkAllDirty();
        Assert.Equal(0, cache.DueIn(Environment.TickCount64));

        long start;
        do
        {
            start = Environment.TickCount64;
            cache.MarkAllDirty();
            cache.MarkAllDirty();
        } while (Environment.TickCount64 - start > 50); // 兩次之間被排程搶走：重來
        Assert.InRange(cache.DueIn(start), 100, 150);
    }

    /// <summary>
    /// 像素編輯隔一個冷卻才算。只看附近的效果從第一筆起算，手不停地塗也會一段一段跟上；
    /// 要整層重算的從最後一筆起算，不然每一份都是還沒算完就作廢；有預覽頂著的也是，畫面已經跟上了。
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void 手不停地塗_只看附近的效果照樣到期_要整層算的與有預覽的等最後一筆(bool local, bool preview)
    {
        using var doc = ImageCodec.CreateBlankDocument(256, 256, SKColors.Red);
        var layer = (RasterLayer)doc.ActiveLayer!;
        lock (doc.SyncRoot) layer.SetEffects([LayerEffect.Create(
            new ProbeEffect(ctx => ctx.CopySrcToDst(), IsPositionIndependent: local))]);
        LayerEffectRenderer.RenderLayerNow(doc, layer);

        var start = Environment.TickCount64;
        layer.Invalidate(new SKRectI(0, 0, 8, 8));
        var first = layer.FxCache.DueIn(start);
        Assert.InRange(first, Compositor.DirtyCoolDownMs, Compositor.DirtyCoolDownMs + 5000);
        if (preview) Assert.True(LayerEffectRenderer.RenderProxy(doc, doc.Bounds, 0));

        Thread.Sleep(40);
        layer.Invalidate(new SKRectI(8, 0, 16, 8));
        var second = layer.FxCache.DueIn(start);
        if (local && !preview) Assert.Equal(first, second);
        else Assert.InRange(second, first + 1, int.MaxValue - 1);
    }
}
