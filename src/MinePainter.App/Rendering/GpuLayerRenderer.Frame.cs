using System.Diagnostics;
using MinePainter.Core.Documents;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using SkiaSharp;

namespace MinePainter.App.Rendering;

/// <summary>
/// 一幀怎麼上屏。內容先畫進 renderer 自己的螢幕大小離屏（畫面快取），再整張貼到螢幕：
///
/// - 內容沒變（螞蟻線在走、滑鼠只是經過）就只貼快取，完全不取文件鎖；
/// - 鎖最多等 <see cref="MaxLockWaitMs"/>。拿不到就貼上一幀（視口動了就照新舊視口的差移過去），下一幀再試 ——
///   合成、存檔、套效果都可能握著鎖上百毫秒，render thread 跟著等的話整個視窗都不會動；
/// - 鎖內只記下這一刻要畫什麼、佔住要用的來源格（見 Scene），縮小、上傳、畫都在鎖外。
///
/// 圖層內容和會跟它交接的東西（落地殘影、變形預覽、浮動內容、物件快照、進行中的筆劃）一定一起畫進快取：
/// 貼上一幀時全是舊的、重畫時全是新的，交接的那一刻才不會少一份或多一份。螞蟻線、把手、格線由呼叫端每幀疊上去。
/// </summary>
public sealed unsafe partial class GpuLayerRenderer
{
    /// <summary>一幀最多補多少貼圖；補不完的先用別階的同一份內容頂著，留給下一幀。</summary>
    public const long UploadBudgetBytes = 12L * 1024 * 1024;

    private const double MaxLockWaitMs = 2;

    /// <summary>畫面快取裡是什麼；每一項都一樣才能原封不動再貼一次。</summary>
    private readonly record struct FrameKey(EditorSession Session, long Content, SKMatrix ViewToFrame,
        ViewportTransform Viewport, SKSizeI Size)
    {
        public SKMatrix DocToFrame => ViewToFrame.PreConcat(SKMatrix.CreateScaleTranslation(
            (float)Viewport.Scale, (float)Viewport.Scale, (float)Viewport.OffsetX, (float)Viewport.OffsetY));
    }

    private FrameKey? _painted; // null＝快取裡沒有能用的東西
    private SKSurface? _frameSurface;
    private SKSizeI _frameSize;
    private volatile bool _needsAnotherFrame;

    /// <summary>還沒畫完（拿不到鎖、貼圖沒補齊）：請再排一幀。介面執行緒讀。</summary>
    public bool NeedsAnotherFrame => _needsAnotherFrame;

    /// <summary>診斷／測試：這一幀實際握著文件鎖多久，以及等它等了多久。</summary>
    public double LastLockMs { get; private set; }
    public double LastLockWaitMs { get; private set; }

    /// <summary>畫面快取是不是這條路徑畫的；false＝退回合成器的 tile，這時 <see cref="PendingTiles"/> 是還沒合成好的格數。</summary>
    public bool LastFrameOnGpu { get; private set; } = true;
    public int PendingTiles { get; private set; }

    /// <summary>
    /// 把文件（連同底下的透明棋盤格）畫到 <paramref name="canvas"/>，目前的矩陣是 view 座標→螢幕。在 render thread、鎖外呼叫。
    /// </summary>
    /// <param name="view">檢視區大小（view 座標）。</param>
    /// <param name="content">內容序號：跟上次一樣＝呼叫端保證內容沒變。</param>
    /// <param name="quality">沒縮放過的殘影要用的取樣方式。</param>
    /// <param name="drawTiles">這條路畫不了時的退路：在文件座標的 canvas 上畫合成器的 tile，回傳還缺幾格。</param>
    public void DrawFrame(SKCanvas canvas, EditorSession session, SKSize view, ViewportTransform viewport, long content,
        GRContext? context, SKFilterQuality quality, Func<SKCanvas, int> drawTiles, long uploadBudget = long.MaxValue)
    {
        SetGpuContext(context);
        ResetCounters();
        var toDevice = canvas.TotalMatrix;
        var bounds = toDevice.MapRect(SKRect.Create(view));
        int left = (int)MathF.Floor(bounds.Left), top = (int)MathF.Floor(bounds.Top);
        var size = new SKSizeI((int)MathF.Ceiling(bounds.Right) - left, (int)MathF.Ceiling(bounds.Bottom) - top);
        if (size.Width <= 0 || size.Height <= 0) return;

        // 快取與螢幕只差整數位移：畫出來的像素跟直接畫在螢幕上一模一樣
        var key = new FrameKey(session, content, SKMatrix.CreateTranslation(-left, -top).PreConcat(toDevice), viewport, size);
        if (_painted != key || _needsAnotherFrame)
        {
            try
            {
                if (Repaint(key, view, quality, drawTiles, uploadBudget)) SweepCaches();
            }
            catch (Exception ex)
            {
                // render thread 上炸掉會讓 Avalonia 整個停止重繪（畫面凍住、沒有任何錯誤）；
                // 這裡接住、記下來，這一幀直接在螢幕上畫合成器的 tile，畫面至少還在動
                Fail(ex);
                SweepCaches();
                LastFrameOnGpu = session.Compositor.OnDemand = false;
                canvas.Save();
                LayGround(canvas, SizeOf(session.Document), viewport);
                PendingTiles = drawTiles(canvas);
                canvas.Restore();
                return;
            }
            finally
            {
                EndScene();
            }
        }

        canvas.Save();
        if (_painted is { } shown && ReferenceEquals(shown.Session, session))
        {
            using var paint = new SKPaint();
            var move = SKMatrix.Identity;
            if (shown.DocToFrame != key.DocToFrame || shown.Size != size)
            {
                // 拿不到鎖，視口又動了：棋盤格鋪在新位置，上一幀照新舊視口的差移過去
                LayGround(canvas, SizeOf(session.Document), viewport);
                move = key.DocToFrame.PreConcat(shown.DocToFrame.Invert());
                paint.FilterQuality = SKFilterQuality.Low;
            }
            canvas.SetMatrix(SKMatrix.CreateTranslation(left, top).PreConcat(move));
            canvas.DrawSurface(_frameSurface!, 0, 0, paint);
        }
        else LayGround(canvas, SizeOf(session.Document), viewport); // 剛切過來又拿不到鎖：寧可先空著，不能貼別份文件
        canvas.Restore();
    }

    /// <summary>重畫快取，回傳有沒有畫成。只取一次鎖，而且只用來記下這一刻要畫什麼；放掉之後才真的動手。</summary>
    private bool Repaint(FrameKey key, SKSize view, SKFilterQuality quality, Func<SKCanvas, int> drawTiles, long uploadBudget)
    {
        var document = key.Session.Document;
        _needsAnotherFrame = !TryLock(document.SyncRoot);
        if (_needsAnotherFrame) return false;
        _frame++;
        SKSizeI size;
        Scene? scene = null; // null＝這條路處理不了的文件（見 CanHandle），合成器的 tile 一樣畫進快取
        var held = Stopwatch.GetTimestamp();
        try
        {
            size = SizeOf(document);
            if (CanHandle(key.Session))
            {
                var toDevice = key.DocToFrame;
                scene = Shoot(key.Session, VisibleDoc(size, view, key.Viewport), ScaleOf(toDevice), toDevice,
                    SKRectI.Create(key.Size), quality, uploadBudget / Tile.BytesPerTile);
            }
        }
        finally
        {
            LastLockMs = Stopwatch.GetElapsedTime(held).TotalMilliseconds;
            Monitor.Exit(document.SyncRoot);
        }

        BuildJobs();
        var canvas = OpenFrame(key, size);
        if (scene == null) PendingTiles = drawTiles(canvas);
        else
        {
            if (!DrawContent(canvas, scene)) throw new InvalidOperationException("離屏配置失敗");
            foreach (var ghost in scene.Ghosts) DrawPlaced(canvas, ghost);
            PendingTiles = 0;
        }
        LastFrameOnGpu = scene != null;
        key.Session.Compositor.OnDemand = LastFrameOnGpu; // 沒有人看合成結果，合成器就只做有人要的格
        _needsAnotherFrame = scene is { IsComplete: false };
        _painted = key;
        return true;
    }

    /// <summary>
    /// 取文件鎖，最多等 <see cref="MaxLockWaitMs"/>。自己轉圈等，不用 Monitor.TryEnter 的逾時：
    /// Windows 的等待照系統計時的刻度醒來，說等 2 毫秒會等成 15。
    /// </summary>
    private bool TryLock(object gate)
    {
        var asked = Stopwatch.GetTimestamp();
        var spin = new SpinWait();
        while (true)
        {
            var taken = Monitor.TryEnter(gate);
            LastLockWaitMs = Stopwatch.GetElapsedTime(asked).TotalMilliseconds;
            if (taken || LastLockWaitMs >= MaxLockWaitMs) return taken;
            spin.SpinOnce(sleep1Threshold: -1);
        }
    }

    /// <summary>清空快取、鋪好棋盤格，回傳已經在文件座標的 canvas。</summary>
    private SKCanvas OpenFrame(FrameKey key, SKSizeI document)
    {
        _painted = null; // 畫到一半出錯的話，裡面是半成品
        if (_frameSurface == null || _frameSize != key.Size)
        {
            // 拿到鎖、真的要畫了才換：早一步換掉，拿不到鎖的那一幀就沒有東西可以貼
            _frameSurface?.Dispose();
            _frameSurface = CreateSurface(new SKImageInfo(key.Size.Width, key.Size.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
            _frameSize = key.Size;
            if (_frameSurface == null) throw new InvalidOperationException("畫面快取配置失敗");
        }
        PrepareSurface(_frameSurface);
        var canvas = _frameSurface.Canvas;
        canvas.SetMatrix(key.ViewToFrame);
        LayGround(canvas, document, key.Viewport);
        return canvas;
    }

    /// <summary>
    /// 從 view 座標開始：鋪透明棋盤格（螢幕固定大小，也標示畫布範圍），再換到文件座標、夾在畫布以內 ——
    /// tile 與塊都是 256 對齊的，不夾的話「畫布外」的那截也會露出來，還能被塗到。
    /// </summary>
    private static void LayGround(SKCanvas canvas, SKSizeI document, ViewportTransform viewport)
    {
        canvas.DrawRect(SKRect.Create((float)viewport.OffsetX, (float)viewport.OffsetY,
            (float)(document.Width * viewport.Scale), (float)(document.Height * viewport.Scale)), CheckerPaint);
        canvas.Translate((float)viewport.OffsetX, (float)viewport.OffsetY);
        canvas.Scale((float)viewport.Scale);
        canvas.ClipRect(SKRect.Create(document.Width, document.Height));
    }

    private static SKSizeI SizeOf(Document document) => new(document.Width, document.Height);

    /// <summary>文件看得到的範圍；整份都在檢視區外就是空的。</summary>
    private static SKRectI VisibleDoc(SKSizeI document, SKSize view, ViewportTransform viewport)
    {
        var left = Math.Max(0, -viewport.OffsetX / viewport.Scale);
        var top = Math.Max(0, -viewport.OffsetY / viewport.Scale);
        var right = Math.Min(document.Width, (view.Width - viewport.OffsetX) / viewport.Scale);
        var bottom = Math.Min(document.Height, (view.Height - viewport.OffsetY) / viewport.Scale);
        return right > left && bottom > top
            ? new SKRectI((int)left, (int)top, (int)Math.Ceiling(right), (int)Math.Ceiling(bottom))
            : SKRectI.Empty;
    }

    /// <summary>
    /// 「一個文件像素現在等於幾個螢幕像素」。不能直接拿視口的縮放比：那是 DIP 尺度，
    /// 150% 的顯示器上真正的取樣率還要再乘 1.5，少乘會選到太粗的一階、把畫面糊掉。
    /// </summary>
    private static double ScaleOf(SKMatrix m) => Math.Sqrt(Math.Abs(m.ScaleX * m.ScaleY - m.SkewX * m.SkewY));

    // 透明棋盤格（螢幕固定 8px 方格；render thread 專用）
    private static SKPaint? _checkerPaint;

    private static SKPaint CheckerPaint
    {
        get
        {
            if (_checkerPaint != null) return _checkerPaint;
            var bmp = new SKBitmap(new SKImageInfo(16, 16, SKColorType.Bgra8888, SKAlphaType.Premul));
            using (var c = new SKCanvas(bmp))
            {
                c.Clear(SKColors.White);
                using var grey = new SKPaint { Color = new SKColor(0xCC, 0xCC, 0xCC) };
                c.DrawRect(0, 0, 8, 8, grey);
                c.DrawRect(8, 8, 8, 8, grey);
            }
            _checkerPaint = new SKPaint
            {
                Shader = SKShader.CreateBitmap(bmp, SKShaderTileMode.Repeat, SKShaderTileMode.Repeat),
            };
            return _checkerPaint;
        }
    }
}
