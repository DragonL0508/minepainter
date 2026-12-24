using System.Runtime.ExceptionServices;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using MinePainter.Core.Tools;
using SkiaSharp;

namespace MinePainter.App.Views;

/// <summary>什麼時候重畫、重畫多少。</summary>
public sealed partial class CanvasView
{
    // ---- dirty 驅動重繪 ----
    //
    // 畫布以前是每幀 InvalidateVisual（144Hz 全窗重繪）。這樣任何疊在畫布上的東西（主選單、
    // 字型下拉、工具提示）每幀都要重畫文字，開個選單就掉到 40fps。現在只有「有東西變了」才重繪：
    // 指標／鍵盤事件、文件變動、合成器出 tile、效果快取寫回、視口動畫、歷史、StateChanged……
    // 加上 250ms 的心跳保底（漏接的變動最多晚 250ms 出現）。螞蟻線只在有選取時以 30fps 動。
    //
    // 重畫又分兩種：文件內容變了（換一個序號，renderer 重畫圖層），與只有疊在上面的東西在動
    // （螞蟻線、游標圈：序號不變，renderer 把上一幀貼回去，不必取文件鎖）。分不清楚的一律算內容變了。

    private volatile bool _dirty = true;
    private long _lastDrawMs;

    private long _contentSerial;  // 內容變一次加一
    internal long ContentSerial => Interlocked.Read(ref _contentSerial);
    private long _drawnSerial;
    private long _lastContentMs;

    /// <summary>畫面上的東西變了，下一幀請重繪（任何執行緒都可呼叫）。</summary>
    public void RequestRedraw()
    {
        Interlocked.Increment(ref _contentSerial);
        _dirty = true;
    }

    private void WatchRedrawSources()
    {
        StateChanged += RequestRedraw;
        ViewportChanged += RequestRedraw;
        // 任何指標／鍵盤事件都可能改到游標圈、工具預覽、把手（handledEventsToo：工具吃掉事件也算）
        EventHandler<RoutedEventArgs> redraw = (_, _) => RequestRedraw();
        foreach (var ev in new RoutedEvent[]
                 {
                     PointerPressedEvent, PointerReleasedEvent, PointerWheelChangedEvent,
                     PointerEnteredEvent, PointerExitedEvent, PointerCaptureLostEvent, KeyDownEvent, KeyUpEvent,
                 })
        {
            AddHandler(ev, redraw, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        }
        // 沒有工具作用中的滑鼠移動，會動的只有游標圈與把手提示，圖層沒變
        EventHandler<PointerEventArgs> moved = (_, _) =>
        {
            if (GestureActive) RequestRedraw();
            else _dirty = true;
        };
        AddHandler(PointerMovedEvent, moved, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        // 圖層效果快取在 worker 上寫回：畫面要跟著換
        Core.Effects.LayerEffectRenderer.LayerRendered += _ => RequestRedraw();
    }

    private double _maxTickGapMs;
    private long _lastTickMs;

    /// <summary>
    /// 自上次讀取以來 RequestAnimationFrame 回呼的最長間隔（毫秒）。UI 執行緒被什麼卡住多久就是多久
    /// —— 畫布改成有變才畫之後，「fps」不再代表流暢度，這個才是。
    /// </summary>
    public double TakeMaxTickGapMs()
    {
        var v = _maxTickGapMs;
        _maxTickGapMs = 0;
        return v;
    }

    private EditorSession? _subscribed;

    private void SubscribeSession(EditorSession? session)
    {
        if (ReferenceEquals(_subscribed, session)) return;
        if (_subscribed is { } old)
        {
            old.Document.Changed -= OnDocumentChanged;
            old.Document.SizeChanged -= RequestRedraw;
            old.Compositor.TilesReady -= RequestRedraw;
            old.History.Changed -= RequestRedraw;
        }
        _subscribed = session;
        if (session != null)
        {
            session.Document.Changed += OnDocumentChanged;
            session.Document.SizeChanged += RequestRedraw;
            session.Compositor.TilesReady += RequestRedraw;
            session.History.Changed += RequestRedraw;
        }
        RequestRedraw();
    }

    private void OnDocumentChanged(SKRectI _) => RequestRedraw();

    private bool GestureActive =>
        _panning || _toolActive || _handleDragging || _transformRotating || _elementRotating;

    /// <summary>這一幀非重繪不可（動畫進行中／合成尚未追上／貼圖還沒補齊／手勢進行中）。</summary>
    private bool NeedsContinuousRedraw()
    {
        if (!_view.Initialized) return true;
        if (_view.Current != _view.Target) return true;
        if (_fadeDurationMs > 0 && Environment.TickCount64 - _fadeStartMs < _fadeDurationMs + 50) return true;
        if (_nudge.IsActive) return true;
        // 手勢進行中一律每幀重畫。畫布是「有變才畫」的，而把手拖曳／旋轉這幾種手勢
        // 以前不在這張清單上 —— 只有指標事件會把它標髒，畫面更新率就等於指標事件的到達率
        // （量到的畫面成本只有 0.6 ms／幀，卻只跑到 30fps，就是卡在這裡）。
        if (GestureActive) return true;
        return _stats.PendingTiles > 0 || _gpuRenderer.NeedsAnotherFrame;
    }

    private bool _overlayShown;

    /// <summary>畫面上有覆疊或殘影就持續重畫；收掉之後還要再畫一幀 —— 畫布是有變才畫的，不補的話最後那張會停在畫面上。</summary>
    private bool OverlayNeedsRedraw()
    {
        // 不問 IsFloatingOverlaid：它要取文件鎖，別人握著鎖時每一幀都會卡住介面執行緒
        var shown = _session is { } s && (s.Ghost != null || s.Floating != null || s.Transform?.Overlay != null);
        var redraw = shown || _overlayShown;
        _overlayShown = shown;
        return redraw;
    }

    /// <summary>有會動的虛線（選取螞蟻線／工具預覽）——不必 144fps，30fps 就夠。</summary>
    private bool HasAnimatedDashes()
    {
        var session = _session;
        // 螞蟻線只在有像素選取／浮動內容時存在；藍框把手是靜態的，不必為它跑動畫
        return session != null &&
               (session.Selection != null || session.Floating != null || session.Preview != null);
    }

    private TimeSpan _lastFrameTime;

    /// <summary>上一幀出的錯；每一幀都出同一個錯的時候只回報一次。</summary>
    private string? _frameError;

    private void StartAnimationLoop()
    {
        if (_animationRunning) return;
        _animationRunning = true;

        void Frame(TimeSpan now)
        {
            if (!_animationRunning) return;
            try
            {
                Step(now);
                _frameError = null;
            }
            catch (Exception ex)
            {
                // 不能讓它從這裡丟出去：Avalonia 那一趟繪製會整個中斷，已經排好的更新也跟著作廢，
                // 之後誰要求重畫都沒用，整個視窗停在舊畫面。換到下一個訊息再丟，照樣進 CrashLog
                if (_frameError != ex.Message)
                    Dispatcher.UIThread.Post(() => ExceptionDispatchInfo.Throw(ex));
                _frameError = ex.Message;
            }
            TopLevel.GetTopLevel(this)?.RequestAnimationFrame(Frame);
        }

        void Step(TimeSpan now)
        {
            // 幀間隔（掉幀／切到背景時夾住上限，免得一幀滑過頭）
            var dt = _lastFrameTime == TimeSpan.Zero
                ? 1 / 60.0
                : Math.Clamp((now - _lastFrameTime).TotalSeconds, 0, 0.1);
            _lastFrameTime = now;
            FlushMoves();
            _session?.CollectOverlayGhost(); // 落地後的殘影：合成器追上就收掉
            StepViewportAnimation();
            _nudge.Step(_session, dt, () => StateChanged?.Invoke());
            ApplyCursor();
            FrameTick?.Invoke();

            var nowMs = _animClock.ElapsedMilliseconds;
            if (_lastTickMs != 0) _maxTickGapMs = Math.Max(_maxTickGapMs, nowMs - _lastTickMs);
            _lastTickMs = nowMs;
            // 心跳也是完整的一幀：螞蟻線一直在走的時候，漏接的變動照樣最多晚 250ms
            if (OverlayNeedsRedraw() || NeedsContinuousRedraw() || nowMs - _lastContentMs >= 250) RequestRedraw();
            if (_dirty || (nowMs - _lastDrawMs >= 33 && HasAnimatedDashes()))
            {
                _dirty = false;
                _lastDrawMs = nowMs;
                var serial = ContentSerial;
                if (serial != _drawnSerial) (_drawnSerial, _lastContentMs) = (serial, nowMs);
                InvalidateVisual();
            }
        }

        TopLevel.GetTopLevel(this)?.RequestAnimationFrame(Frame);
    }
}
