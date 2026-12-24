using MinePainter.Core.Effects;
using MinePainter.Core.Layers;
using SkiaSharp;

namespace MinePainter.Core.Compositing;

// 效果堆疊有自己的執行緒，不搭合成 worker 的便車：髒格要冷卻過才輪得到 worker，GPU 路徑更是根本不看
// 合成結果，跟著它走的話使用者改了參數要先等一段沒反應。輪到誰、什麼時候開工由效果快取自己記帳
// （LayerEffectCache.MarkDirty／MarkAllDirty）。
public sealed partial class Compositor
{
    /// <summary>同時算幾層。單一效果內部本來就吃得滿核心，兩條只是讓看得到的小圖層不必排在一整張相片後面。</summary>
    private static readonly int EffectThreadCount = Math.Clamp(Environment.ProcessorCount / 2, 1, 2);

    /// <summary>最久多久自己醒來看一次（毫秒）：單筆編輯與畫布外的變更沒有人來叫，靠這個發現。</summary>
    private const int EffectPollMs = 100;

    private readonly Thread[] _effectThreads;
    private readonly object _effectGate = new();
    private CancellationTokenSource _effectCts = new(); // 暫停時取消，恢復時換一個新的
    private long _effectSignal;                          // 每叫一次 +1：查完工作、還沒睡下之前被叫的也不會漏掉

    private void EffectLoop()
    {
        while (true)
        {
            long signal;
            CancellationToken token;
            lock (_effectGate)
            {
                if (_cts.IsCancellationRequested) return;
                (signal, token) = (_effectSignal, _effectCts.Token);
            }

            var suspended = IsSuspended;
            var wait = EffectPollMs;
            try
            {
                if (!suspended) wait = LayerEffectRenderer.RenderNext(_document, token, ReadGroupSourceLocked, VisibleDocRect);
            }
            catch (Exception)
            {
                // 被叫停，或領工作時就失敗（例如記憶體不足）：隔一下再試，這條執行緒不能死
            }
            if (wait <= 0) continue;

            lock (_effectGate)
            {
                if (signal == _effectSignal)
                    Monitor.Wait(_effectGate, suspended ? Timeout.Infinite : Math.Min(wait, EffectPollMs));
            }
        }
    }

    private void WakeEffects()
    {
        lock (_effectGate)
        {
            _effectSignal++;
            Monitor.PulseAll(_effectGate);
        }
    }

    /// <summary>算到一半的當場叫停，範圍會還回去，之後再算。</summary>
    private void CancelEffects()
    {
        lock (_effectGate) _effectCts.Cancel();
        WakeEffects();
    }

    /// <summary>
    /// 群組效果的來源像素：把這一組合成起來的樣子讀成 doc 座標的緩衝區（未套群組自身的
    /// opacity/blend —— 那是疊到下方時才套的）。進行中的筆劃／浮動內容也要畫進去，
    /// 否則在有效果的群組裡畫畫，畫到一半的筆劃會整個看不見。
    /// 在 Document.SyncRoot 內、握鎖的那條執行緒上呼叫（兩個 provider 自己也會取鎖）。
    /// </summary>
    private void ReadGroupSourceLocked(GroupLayer group, SKRectI docRect, IntPtr destination, int rowBytes) =>
        TileCompositing.ReadGroupPixelsLocked(group, docRect, destination, rowBytes, _strokeBuffer,
            _floatingProvider?.Invoke(), _detachedProvider?.Invoke() ?? (null, false));

    /// <summary>離線路徑（匯出／縮圖／烙印）用的群組來源：不含進行中的筆劃與浮動內容。</summary>
    internal static void StaticGroupSourceLocked(GroupLayer group, SKRectI docRect, IntPtr destination, int rowBytes) =>
        TileCompositing.ReadGroupPixelsLocked(group, docRect, destination, rowBytes, null, null, (null, false));

    /// <summary>同上，裝進一塊新的緩衝。</summary>
    internal static unsafe uint[] StaticGroupSourceLocked(GroupLayer group, SKRectI docRect)
    {
        var pixels = new uint[Math.Max(0, docRect.Width * docRect.Height)];
        fixed (uint* ptr = pixels) StaticGroupSourceLocked(group, docRect, (IntPtr)ptr, docRect.Width * sizeof(uint));
        return pixels;
    }
}
