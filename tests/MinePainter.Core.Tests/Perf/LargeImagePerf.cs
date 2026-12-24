using System.Diagnostics;
using System.Globalization;
using MinePainter.Core.Compositing;
using MinePainter.Core.Documents;
using MinePainter.Core.Effects;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using SkiaSharp;

namespace MinePainter.Core.Tests.Perf;

/// <summary>
/// 大圖效能量測：常駐在測試專案裡、預設不跑，每個效能優化都靠它量前後差。
///
/// 開關都是環境變數。沒設 MINEPAINTER_PERF_OUT 時每個 [Fact] 第一行就返回 ——
/// CI 與平常的 dotnet test 不受影響，也不會配置任何大圖。
/// 　MINEPAINTER_PERF_OUT=輸出檔路徑　　結果一行一筆附加在檔尾：「領域 | 操作 | 毫秒」
/// 　MINEPAINTER_PERF_SIZE=寬x高　　　　測試圖尺寸，預設 8000x4501
/// 　MINEPAINTER_PERF_SKIP=字串,字串　　「領域/操作」含其中一段字的項目跳過（繞開跑太久的項目）
/// 跑的時候用 Release 並加 --filter "FullyQualifiedName~LargeImagePerf"（單一領域再接 .SelectionOps 這類方法名）：
/// 不過濾的話其他測試類別會平行一起跑、互搶 CPU，數字就不能看了。
///
/// 數字怎麼讀：
/// 　• 單項＝在呼叫端（App 裡就是 UI 執行緒）同步跑完的毫秒數，也就是使用者感受到的那一下卡頓。
/// 　• 「→畫布合成完成」＝從開始到畫面要看的都好了：效果算完、背景重取樣換進圖層。跟 App 一樣開著
/// 　　「有人要才合成」（Compositor.OnDemand），整份文件重新合成只有「合成器」領域在量。
/// 　• 「→背景處理期間等文件鎖最久」＝等合成的那段時間裡，這條執行緒拿 Document.SyncRoot 最久等了多久
/// 　　（約每 15 ms 試一次，超過 8 ms 才寫）。工作搬到背景之後，卡頓會從「單項」搬到這一行。
/// 　• 連續手勢每一步各量一次，寫「步數、平均、p95、最大」。
/// 　• 一項超過三分鐘會先寫一行「>180000」（跑完仍會補上實際數字），方便半途砍掉後知道是誰。
///
/// 一律從使用者真的會走到的 Core 入口進去（工具的 pointer 事件、History 指令、MppFormat…），
/// 不直接量內部小函式 —— 要比的是「使用者做這件事要等多久」。
/// </summary>
public sealed partial class LargeImagePerf
{
    /// <summary>情境裡的座標一律寫在這個基準尺寸上，實際尺寸等比換算（MINEPAINTER_PERF_SIZE 才換得動）。</summary>
    private const int RefW = 8000;
    private const int RefH = 4501;

    private const int WarmW = 1024;
    private const int WarmH = 576;

    private const int ItemTimeoutMs = 180_000;
    private const int CanvasTimeoutMs = 300_000;

    /// <summary>手勢步與步的間隔：125 Hz 滑鼠的回報週期。</summary>
    private const int StepIntervalMs = 8;

#if DEBUG
    private const string Configuration = "Debug";
#else
    private const string Configuration = "Release";
#endif

    private static readonly string? OutPath = Env("MINEPAINTER_PERF_OUT");
    private static readonly SKSizeI FullSize = ParseSize(Env("MINEPAINTER_PERF_SIZE"));

    private static readonly string[] SkipKeys = (Env("MINEPAINTER_PERF_SKIP") ?? "")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static readonly object OutGate = new();

    /// <summary>整個類別共用一份：36 MP 的圖生一次就好，每個情境再複製進自己的文件。</summary>
    private static readonly Lazy<SKBitmap> FullPhoto = new(() => BuildPhoto(FullSize.Width, FullSize.Height));

    private string _area = "";
    private int _w;
    private int _h;
    private bool _record;
    private SKBitmap? _warmPhoto;

    private enum Wait
    {
        /// <summary>量完立刻往下（手勢按下之後不能停：真實的拖曳是緊接著就動）。</summary>
        None,

        /// <summary>等合成器靜下來再往下，不另外記（下一項才不會跟上一項的背景工作搶）。</summary>
        Settle,

        /// <summary>等合成器靜下來，並多記一行「→畫布合成完成」。</summary>
        Canvas,
    }

    private static string? Env(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;

    private static SKSizeI ParseSize(string? text)
    {
        var parts = text?.Split('x', 'X', '×');
        return parts is { Length: 2 } &&
               int.TryParse(parts[0], out var w) && int.TryParse(parts[1], out var h) && w > 0 && h > 0
            ? new SKSizeI(w, h)
            : new SKSizeI(RefW, RefH);
    }

    // ---- 流程 ----

    private void Run(string area, Action body)
    {
        if (OutPath == null) return;
        _area = area;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(OutPath))!);

        // 開發機上隨時有別的東西在搶 CPU（別的代理在搜尋、遊戲、瀏覽器）。優先權拉高一級，
        // 量到的才比較接近程式自己的成本，而不是當下機器有多忙。
        using (var self = Process.GetCurrentProcess())
        {
            self.PriorityClass = ProcessPriorityClass.AboveNormal;
        }

        // 暖機：同一套流程先在小圖上跑一遍、不記錄。第一次呼叫的 JIT 與靜態初始化動輒幾十毫秒，
        // 留在量測裡的話「單次指令 100 ms 以內」這條線就量不準。
        (_w, _h, _record) = (Math.Min(WarmW, FullSize.Width), Math.Min(WarmH, FullSize.Height), false);
        Scene(body);
        _warmPhoto?.Dispose();
        _warmPhoto = null;

        (_w, _h, _record) = (FullSize.Width, FullSize.Height, true);
        WriteLine($"# {area} | {Configuration} | {_w}x{_h} | ProcessorCount={Environment.ProcessorCount} | " +
                  $".NET {Environment.Version} | {DateTime.Now:yyyy-MM-dd HH:mm} | 單項＝呼叫端同步毫秒；" +
                  $"像素剛改過的地方冷卻 {Compositor.DirtyCoolDownMs} ms 才重算效果；手勢每步間隔 {StepIntervalMs} ms；" +
                  $"操作名稱裡的座標與尺寸以 {RefW}x{RefH} 為準");
        Scene(body);
    }

    /// <summary>一段情境（通常是一份自己的文件）。中途壞掉寫一行 FAILED，後面的情境照跑。</summary>
    private void Scene(Action scene)
    {
        try
        {
            scene();
        }
        catch (Exception ex)
        {
            Write("（情境中斷，後面幾項沒量到）", Failed(ex));
        }
    }

    // ---- 輸出 ----

    private void Write(string op, string value) => WriteLine($"{_area} | {op} | {value}");

    private void Note(string text) => WriteLine($"# {_area}：{text}");

    private void WriteLine(string line)
    {
        if (!_record) return;
        lock (OutGate) File.AppendAllText(OutPath!, line + Environment.NewLine);
    }

    private static string Ms(double ms) => ms.ToString(ms < 100 ? "0.##" : "0", CultureInfo.InvariantCulture);

    private static string Failed(Exception ex) =>
        $"FAILED: {ex.GetType().Name}: {ex.Message.ReplaceLineEndings(" ")}";

    private static void Must(bool ok, string what)
    {
        if (!ok) throw new InvalidOperationException(what);
    }

    private bool Skipped(string op)
    {
        if (!SkipKeys.Any(key => $"{_area}/{op}".Contains(key, StringComparison.OrdinalIgnoreCase))) return false;
        Write(op, "SKIPPED（MINEPAINTER_PERF_SKIP）");
        return true;
    }

    /// <summary>超過三分鐘先留一行：整趟被砍掉時，檔案裡看得出卡在哪一項。</summary>
    private Timer? Watchdog(string op) => _record
        ? new Timer(_ => Write(op, $">{ItemTimeoutMs}"), null, ItemTimeoutMs, Timeout.Infinite)
        : null;

    // ---- 量測 ----

    /// <summary>量一項。失敗寫 FAILED 並回傳 false，流程繼續。</summary>
    private bool Measure(EditorSession? s, string op, Action action, Wait wait = Wait.Settle)
    {
        if (Skipped(op)) return false;
        if (_record)
        {
            // 上一項留下的垃圾先收乾淨：不然它的 GC 會算到這一項頭上，數字每次都不一樣
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        using var watchdog = Watchdog(op);
        var sw = Stopwatch.StartNew();
        try
        {
            action();
            var done = sw.Elapsed.TotalMilliseconds;
            var lockWait = s != null && wait != Wait.None ? WaitForCanvas(s) : 0;
            Write(op, Ms(done));
            if (s != null && wait == Wait.Canvas) Write($"{op} →畫布合成完成", Ms(sw.Elapsed.TotalMilliseconds));
            // 背景還在算的那段時間，文件鎖被握住超過一個手勢步的預算才寫：使用者這時候動滑鼠就會頓
            if (lockWait > StepIntervalMs) Write($"{op} →背景處理期間等文件鎖最久", Ms(lockWait));
            return true;
        }
        catch (Exception ex)
        {
            Write(op, Failed(ex));
            return false;
        }
    }

    /// <summary>
    /// 連續手勢：每一步各量一次。步與步之間隔一個滑鼠回報週期 —— 一口氣連發的話整趟不到 0.1 秒就結束，
    /// 合成器（冷卻 120 ms 才開工）根本來不及在手勢中途搶文件鎖，量不到使用者真的會遇到的那種頓。
    /// </summary>
    private bool MeasureSteps(string op, int steps, Action<int> step)
    {
        if (Skipped(op)) return false;
        using var watchdog = Watchdog(op);
        var times = new List<double>(steps);
        var total = Stopwatch.StartNew();
        try
        {
            for (var i = 0; i < steps && total.ElapsedMilliseconds < ItemTimeoutMs; i++)
            {
                var start = Stopwatch.GetTimestamp();
                step(i);
                times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                // 忙等而不是 Thread.Sleep：Windows 的 Sleep(1) 一睡就是 15 ms
                while (_record && Stopwatch.GetElapsedTime(start).TotalMilliseconds < StepIntervalMs) Thread.SpinWait(64);
            }
        }
        catch (Exception ex)
        {
            Write(op, Failed(ex));
            return false;
        }

        var sorted = times.Order().ToArray();
        var p95 = sorted[Math.Max(0, (int)Math.Ceiling(sorted.Length * 0.95) - 1)];
        var cut = sorted.Length < steps ? $"（原訂 {steps} 步，累計超過 {ItemTimeoutMs} ms 提前結束）" : "";
        Write(op, $"步數 {sorted.Length}、平均 {Ms(sorted.Average())}、p95 {Ms(p95)}、最大 {Ms(sorted[^1])}{cut}");
        return true;
    }

    /// <summary>復原、重做各量一次；<paramref name="restore"/>＝量完再退一步，把文件還給下一項用。</summary>
    private void UndoRedo(EditorSession s, string op, bool restore = false, Wait wait = Wait.Settle)
    {
        Measure(s, $"{op}：復原", () => Must(s.Undo(), "沒有可復原的步驟"), wait);
        Measure(s, $"{op}：重做", () => Must(s.Redo(), "沒有可重做的步驟"), wait);
        if (!restore) return;
        s.Undo();
        WaitForCanvas(s);
    }

    /// <summary>一個會改文件的指令：量到畫布合成完，再量復原、重做，最後退回原狀。</summary>
    private void Command(EditorSession s, string op, Action action)
    {
        if (!Measure(s, op, action, Wait.Canvas)) return;
        UndoRedo(s, op, restore: true);
    }

    // ---- 手勢 ----

    /// <summary>檢視倍率：整張圖縮到約 1600 px 寬的視窗裡（開大圖時的預設樣子）。筆刷平滑、拖曳門檻都看它。</summary>
    private float ViewScale => 1600f / _w;

    /// <summary>把手命中容差（doc px）：CanvasCursor.HandleHitRadius 是 13 個螢幕像素。</summary>
    private float HandleTolerance => 13f / ViewScale;

    private SKPoint P(float x, float y) => new(x * _w / RefW, y * _h / RefH);

    private static SKPoint Lerp(SKPoint a, SKPoint b, float t) => new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);

    private ToolPointerEvent Ev(SKPoint p) => new(p, 1f, ToolModifiers.None, 1, ViewScale);

    /// <summary>一趟工具手勢：按下、沿 <paramref name="path"/>（0→1）走 <paramref name="steps"/> 步、放開，各寫一行。</summary>
    private void Gesture(EditorSession s, string op, ITool tool, Func<float, SKPoint> path, int steps,
        Wait release = Wait.Settle, string down = "按下", string up = "放開")
    {
        s.ActiveTool = tool;
        Measure(s, $"{op}：{down}", () => tool.OnPointerDown(Ev(path(0f)), s), Wait.None);
        MeasureSteps($"{op}：每步", steps, i => tool.OnPointerMove(Ev(path((i + 1f) / steps)), s));
        Measure(s, $"{op}：{up}", () => tool.OnPointerUp(Ev(path(1f)), s), release);
    }

    private void Drag(EditorSession s, string op, ITool tool, SKPoint from, SKPoint to, int steps,
        Wait release = Wait.Settle, string down = "按下", string up = "放開") =>
        Gesture(s, op, tool, t => Lerp(from, to, t), steps, release, down, up);

    /// <summary>用矩形選取工具框一塊（準備動作，不量）。</summary>
    private void SelectRect(EditorSession s, SKPoint from, SKPoint to)
    {
        s.ActiveTool = s.RectSelect;
        s.RectSelect.OnPointerDown(Ev(from), s);
        s.RectSelect.OnPointerMove(Ev(to), s);
        s.RectSelect.OnPointerUp(Ev(to), s);
        Must(s.Selection is { IsEmpty: false }, "矩形選取沒有建立起來");
    }

    /// <summary>取消選取，照 App 的做法（MainWindow.OnDeselectClicked）。</summary>
    private static void Deselect(EditorSession s)
    {
        s.CommitFloating();
        SelectionCommands.SetSelection(s, null, "取消選取");
    }

    /// <summary>
    /// 把選取的樣子記在結果旁邊，時間才讀得懂：「橫條」是遮罩每一格、每一列裡連續選中的段數，
    /// 也就是選取有多零碎。
    /// </summary>
    private void NoteSelection(EditorSession s, string what)
    {
        if (!_record) return;
        if (s.Selection is not { IsEmpty: false } selection)
        {
            Note($"{what}：沒有選取");
            return;
        }

        long pixels = 0, runs = 0;
        foreach (var tile in selection.Mask.Tiles.Values)
        {
            var alpha = tile.Alpha;
            for (var i = 0; i < alpha.Length; i++)
            {
                if (alpha[i] < 128) continue;
                pixels++;
                if (i % MaskTile.Size == 0 || alpha[i - 1] < 128) runs++;
            }
        }
        var bounds = selection.Bounds;
        Note($"{what}：{pixels:N0} 像素、範圍 {bounds.Width}×{bounds.Height}、橫條 {runs:N0} 段");
    }

    // ---- 文件與 session ----

    private SKBitmap Photo => _record ? FullPhoto.Value : _warmPhoto ??= BuildPhoto(_w, _h);

    /// <summary>
    /// 相片式內容：R 沿 x、G 沿 y 的漸層，每個像素再加 ±6 的雜訊（固定種子，每次生出來一模一樣）。
    /// 漸層讓魔術棒（容差 40）只選到中間一塊幾百萬像素的區域；雜訊讓那塊的邊緣零碎、裡面滿是小洞 ——
    /// 照片上魔術棒選到的就是這種形狀，而輪廓點數正是它最貴的部分。純色或乾淨的漸層量不到這個。
    /// </summary>
    private static unsafe SKBitmap BuildPhoto(int w, int h)
    {
        var bitmap = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        var pixels = bitmap.GetPixels();
        var stride = bitmap.RowBytes;
        Parallel.For(0, h, y =>
        {
            var row = (uint*)((byte*)pixels + (long)y * stride);
            var gradientG = y * 255 / Math.Max(1, h - 1);
            for (var x = 0; x < w; x++)
            {
                var hash = unchecked((uint)(x * 374761393 + y * 668265263) ^ 0x9E3779B9u);
                hash = unchecked((hash ^ (hash >> 13)) * 1274126177u);
                hash ^= hash >> 16;
                var r = Math.Clamp(x * 255 / Math.Max(1, w - 1) + (int)(hash % 13) - 6, 0, 255);
                var g = Math.Clamp(gradientG + (int)((hash >> 8) % 13) - 6, 0, 255);
                var b = 128 + (int)((hash >> 16) % 13) - 6;
                row[x] = 0xFF000000u | (uint)r << 16 | (uint)g << 8 | (uint)b; // 不透明，premul 與 straight 同值
            }
        });
        return bitmap;
    }

    /// <summary>開一張相片成為單一圖層的文件，與 ImageCodec.LoadAsDocument 開圖同一條路（少了解碼）。</summary>
    private Document PhotoDocument()
    {
        var doc = new Document(_w, _h);
        var layer = new RasterLayer { Name = "相片" };
        using (var pixmap = Photo.PeekPixels())
        {
            layer.Surface.CopyFrom(pixmap, SKPointI.Empty);
        }

        lock (doc.SyncRoot)
        {
            doc.Root.Add(layer);
            doc.ActiveLayer = layer;
        }
        return doc;
    }

    private EditorSession NewSession(Document doc)
    {
        // App 一律開著 GPU 圖層渲染（CanvasView.SetSession）：覆疊與殘影什麼時候交還，是跟著它走的
        var s = new EditorSession(doc) { LiveElementRendering = true, DeferStamping = true };
        s.Compositor.OnDemand = true; // 同上：畫面不看合成結果，沒有人要的格就不合成
        s.Move.ViewScale = ViewScale;
        s.Move.HandleTolerance = HandleTolerance;
        return s;
    }

    /// <summary>建 session 並等第一次合成完：每個情境都從「畫面已經靜下來」開始量。</summary>
    private EditorSession OpenSession(Document doc)
    {
        var s = NewSession(doc);
        try
        {
            WaitForCanvas(s);
        }
        catch
        {
            s.Dispose();
            throw;
        }
        return s;
    }

    private EditorSession PhotoSession() => OpenSession(PhotoDocument());

    /// <summary>整片純白的文件，與「新增影像」同一條路。</summary>
    private EditorSession BlankSession() => OpenSession(ImageCodec.CreateBlankDocument(_w, _h, SKColors.White));

    /// <summary>App 每一幀會對 Core 做的事（CanvasView／CanvasDrawOperation）：收殘影、釋放退役的合成影像、回報可見範圍。</summary>
    private static void Frame(EditorSession s)
    {
        s.CollectOverlayGhost();
        s.Compositor.CollectRetired();
        // 檢視＝整張圖都在視窗裡：每一格都算看得到，合成器不會把它們淘汰掉
        s.Compositor.SetVisibleTiles(new SKRectI(0, 0, s.Compositor.TileCols - 1, s.Compositor.TileRows - 1),
            Math.Clamp((int)Math.Log2(1 / s.Move.ViewScale), 0, TileMip.MaxLevel)); // 同 GpuLayerRenderer.LodLevelFor
    }

    /// <summary>
    /// 等到「畫面可用」：圖層效果算完、合成器把髒格全部合成完。
    /// 回傳等待期間這條執行緒拿文件鎖最久等了幾毫秒 —— 背景在算的時候 UI 執行緒也是這樣被擋的
    /// （EffectsBehind 除了拿鎖幾乎沒做事，等於每一輪替 UI 執行緒試一次鎖）。
    /// </summary>
    private static double WaitForCanvas(EditorSession s)
    {
        var compositor = s.Compositor;
        using var ready = new ManualResetEventSlim();
        Action wake = ready.Set;
        compositor.TilesReady += wake;
        try
        {
            var sw = Stopwatch.StartNew();
            var worstLockWait = 0.0;
            while (true)
            {
                ready.Reset();
                // 從每幀的例行工作就開始計：那裡面也可能要拿文件鎖，漏算的話等待會躲在裡面看不見
                var asked = Stopwatch.GetTimestamp();
                Frame(s);
                // 順序有意義：效果寫回時是在同一把文件鎖裡把格子標髒的，先問效果、再問髒格才不會漏接
                var pending = EffectsBehind(s.Document);
                pending |= s.Transform?.Overlay != null; // 變形放開後還在背景重取樣，換進圖層才算完
                worstLockWait = Math.Max(worstLockWait, Stopwatch.GetElapsedTime(asked).TotalMilliseconds);
                if (!pending && compositor.DirtyCount == 0) return worstLockWait;
                if (sw.ElapsedMilliseconds > CanvasTimeoutMs)
                    throw new TimeoutException($"合成器 {CanvasTimeoutMs} ms 內沒有追上（還有 {compositor.DirtyCount} 格）");
                // 靠合成完成的通知醒來；逾時只是保險（冷卻期間沒有通知、最後一批的通知也可能早一步）
                ready.Wait(15);
            }
        }
        finally
        {
            compositor.TilesReady -= wake;
        }
    }
}
