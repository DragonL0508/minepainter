using System.Diagnostics;
using System.Globalization;
using MinePainter.App.Rendering;
using MinePainter.Core.Adjustments;
using MinePainter.Core.Documents;
using MinePainter.Core.History;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using SkiaSharp;

/// <summary>
/// 大圖（8000×4501）畫一幀要多久：真的 GPU 路徑、離螢幕、不開視窗。
/// 走的是 App 上屏的進入點（GpuLayerRenderer.DrawFrame），含棋盤格、畫面快取與一幀的上傳預算。
/// 「握鎖」＝畫面執行緒握著文件鎖的毫秒（這段時間介面執行緒碰文件就要等），「整幀」＝到 GPU 做完為止。
/// 有設 MINEPAINTER_PERF_OUT 就照 LargeImagePerf 的格式附加進檔案，perf.yml 才能並排列出前後。
/// GitHub 的機器沒有顯示卡，GPU 那一段是軟體模擬：只能比同一輪的前後，不能當成真機的毫秒。
/// </summary>
internal static class RenderBench
{
    private const int DocW = 8000, DocH = 4501, ViewW = 1920, ViewH = 1080, Samples = 5;
    private const double Fit = 0.24;

    private static OffscreenGpu _gpu = null!;
    private static SKSurface _target = null!;
    private static long _content;

    public static void Run()
    {
        using var gpu = _gpu = new OffscreenGpu();
        Console.WriteLine($"Renderer: {gpu.Renderer}");
        using var target = _target = SKSurface.Create(gpu.Context, true,
            new SKImageInfo(ViewW, ViewH, SKColorType.Bgra8888, SKAlphaType.Premul)) ?? throw new InvalidOperationException();

        using (var warm = PhotoSession(1024, 576))
        using (var renderer = new GpuLayerRenderer()) Draw(warm, renderer, 1); // JIT 與著色器先編好

        using (var s = PhotoSession(DocW, DocH))
        {
            var surface = ((RasterLayer)s.Document.ActiveLayer!).Surface;
            void TouchAll()
            {
                lock (s.Document.SyncRoot)
                    foreach (var idx in surface.Tiles.Keys.ToList()) surface.GetTileForWrite(idx);
            }
            void TouchOne()
            {
                lock (s.Document.SyncRoot) surface.GetTileForWrite(new TileIndex(9, 6));
            }

            Measure("沒有變動的一幀（符合視窗）", s, Fit, () => { });
            Measure("整層換新後第一幀（符合視窗）", s, Fit, TouchAll);
            Measure("只改一格後的一幀（符合視窗）", s, Fit, TouchOne);
            Measure("整層換新後第一幀（100%）", s, 1, TouchAll);
            Measure("放大跨過 50% 的第一幀", s, 0.51, () => { }, from: 0.49);
            Measure("縮小跨過 50% 的第一幀", s, 0.49, () => { }, from: 0.51);

            using var renderer = new GpuLayerRenderer();
            Settle(s, renderer, Fit);
            Write("內容沒變、只有螞蟻線在走的一幀（符合視窗）", Median(() => Draw(s, renderer, Fit, changed: false)));
            // 合成、存檔、套效果在別的執行緒上握著鎖：畫面執行緒不能跟著等
            using var taken = new ManualResetEventSlim();
            using var done = new ManualResetEventSlim();
            var holder = Task.Run(() =>
            {
                lock (s.Document.SyncRoot)
                {
                    taken.Set();
                    done.Wait();
                }
            });
            taken.Wait();
            Write("別人握著文件鎖時的一幀（符合視窗）", Median(() => Draw(s, renderer, Fit)));
            done.Set();
            holder.Wait();

            // 每一幀都要付的底價：要看圖層本身畫多久，得先扣掉它
            lock (s.Document.SyncRoot) s.Document.ActiveLayer!.IsVisible = false;
            Write("圖層全藏起來的一幀：只剩棋盤格與貼回（符合視窗）", Median(() => Draw(s, renderer, Fit)));
        }

        using (var s = PhotoSession(DocW, DocH))
        {
            // 來回塗滿半張畫布：遮罩約三百格，之後每一幀只多一小段
            s.ActiveTool = s.Brush;
            s.Brush.Settings.Radius = 60;
            ToolPointerEvent At(float x, float y) => new(new SKPoint(x, y), 1f, ToolModifiers.None, 1, (float)Fit);
            s.Brush.OnPointerDown(At(200, 200), s);
            for (var i = 1; i <= 60; i++) s.Brush.OnPointerMove(At(i % 2 == 0 ? 200 : 7800, 200 + i * 50), s);
            var step = 0;
            Measure("長筆劃進行中的一幀（符合視窗）", s, Fit, () => s.Brush.OnPointerMove(At(300 + 30 * step++, 3300), s));
            s.Brush.OnPointerUp(At(300, 3300), s);
        }

        using (var s = PhotoSession(DocW, DocH))
        using (var photo = Photo(DocW, DocH))
        {
            Measure("貼上同尺寸影像後第一幀（浮動、符合視窗）", s, Fit, () =>
            {
                s.CancelFloating();
                if (!s.PasteImage(SKImage.FromBitmap(photo), SKPointI.Empty)) throw new InvalidOperationException("貼不上去");
            });
            Measure("浮動內容停著的一幀（符合視窗）", s, Fit, () => { });
        }

        using (var s = PhotoSession(DocW, DocH))
        {
            for (var i = 0; i < 7; i++) LayerCommands.DuplicateNode(s.Document, s.History, s.Document.ActiveLayer!);
            using var renderer = new GpuLayerRenderer();
            Settle(s, renderer, 0.6);
            Write("8 層相片、沒有變動的一幀（60%）", Median(() => Draw(s, renderer, 0.6)));
        }

        using (var s = PhotoSession(DocW, DocH, compose: true))
        {
            var doc = s.Document;
            var photo = doc.ActiveLayer;
            var lut = new AdjustmentLayer(new LutAdjustment());
            LayerCommands.InsertLayer(doc, s.History, doc.Root, 1, lut);
            doc.ActiveLayer = photo;
            s.Compositor.SetVisibleTiles(new SKRectI(0, 0, s.Compositor.TileCols - 1, s.Compositor.TileRows - 1));
            Measure("有 3D LUT 的相片：畫一幀（符合視窗）", s, Fit, () => { });

            s.ActiveTool = s.Brush;
            s.Brush.Settings.Radius = 60;
            var step = 0;
            ToolPointerEvent Next() => new(new SKPoint(300 + 60 * step++, 2000), 1f, ToolModifiers.None, 1, (float)Fit);
            s.Brush.OnPointerDown(Next(), s);
            Measure("有 3D LUT 時畫一筆：每步到畫面更新（符合視窗）", s, Fit, () => s.Brush.OnPointerMove(Next(), s));
            s.Brush.OnPointerUp(Next(), s);

            LayerCommands.SetVisible(doc, s.History, lut, false);
            Measure("開關 3D LUT 圖層的眼睛到畫面正確（符合視窗）", s, Fit,
                () => LayerCommands.SetVisible(doc, s.History, lut, !lut.IsVisible)); // 開關開關開：中位數落在「開」
        }

        using (var s = PhotoSession(DocW, DocH))
        {
            // 相片上的魔術棒：邊緣零碎、裡面滿是小洞；選取留著，之後每一幀都要畫它的螞蟻線
            s.Tolerance = 40;
            s.ActiveTool = s.Wand;
            s.Wand.OnPointerDown(new ToolPointerEvent(new SKPoint(4000, 2200), 1f, ToolModifiers.None, 1, (float)Fit), s);
            Ants(s, 0);
            var shift = 0;
            Write("魔術棒選取的螞蟻線：畫面沒動的一幀", Median(() => Ants(s, 0)));
            Write("魔術棒選取的螞蟻線：正在平移畫布的一幀", Median(() => Ants(s, ++shift)));
        }
    }

    private static readonly SelectionOverlay Overlay = new();

    /// <summary>只畫螞蟻線（不含底下的圖層），畫布往右推 <paramref name="shift"/> 個像素。它不取文件鎖。</summary>
    private static (double Lock, double Frame) Ants(EditorSession s, int shift)
    {
        var canvas = _target.Canvas;
        canvas.Clear(SKColors.Gray);
        _gpu.Finish();
        canvas.Save();
        canvas.Translate(shift, 0);
        canvas.Scale((float)Fit);
        var start = Stopwatch.GetTimestamp();
        var view = SKRect.Create((float)(-shift / Fit), 0, (float)(ViewW / Fit), (float)(ViewH / Fit));
        Overlay.Draw(canvas, s, view, 1 / (float)Fit, 0, highlight: false);
        _gpu.Finish();
        canvas.Restore();
        return (0, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }

    /// <summary>每個樣本：畫到快取全熱 → 做改動 → 量下一幀。<paramref name="from"/>＝換倍率的項目從哪個倍率過來。</summary>
    private static void Measure(string op, EditorSession s, double scale, Action change, double? from = null)
    {
        GpuLayerRenderer? renderer = null;
        Write(op, Median(() =>
        {
            if (renderer == null || from != null)
            {
                renderer?.Dispose(); // 換倍率要量「第一次」跨過去，上一輪留下的貼圖不能算數
                renderer = new GpuLayerRenderer();
            }
            Settle(s, renderer, from ?? scale);
            change();
            return Draw(s, renderer, scale);
        }));
        renderer!.Dispose();
    }

    /// <summary>畫到一幀補不完的貼圖也補齊為止。</summary>
    private static void Settle(EditorSession s, GpuLayerRenderer renderer, double scale)
    {
        do Draw(s, renderer, scale);
        while (renderer.NeedsAnotherFrame);
    }

    private static (double Lock, double Frame) Draw(EditorSession s, GpuLayerRenderer renderer, double scale, bool changed = true)
    {
        _target.Canvas.Clear(SKColors.Transparent);
        s.Compositor.CollectRetired();
        if (changed) _content++;
        var start = Stopwatch.GetTimestamp();
        while (true)
        {
            var composed = s.Compositor.IsRegionClean(s.Document.Bounds); // 畫之前就全好了，貼出來的才是對的
            renderer.DrawFrame(_target.Canvas, s, new SKSize(ViewW, ViewH), new ViewportTransform(scale, 0, 0), _content,
                _gpu.Context, canvas => DrawTiles(canvas, s, renderer), GpuLayerRenderer.UploadBudgetBytes);
            _gpu.Finish();
            if (renderer.LastFrameOnGpu || composed) break;
            // GPU 畫不了的文件：畫面等合成器追上才是對的（App 收到 TilesReady 會再畫一次）
            if (!SpinWait.SpinUntil(() => s.Compositor.IsRegionClean(s.Document.Bounds), 60_000))
                throw new TimeoutException("合成器一直沒有追上");
            _content++;
        }
        return (renderer.LastLockMs, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }

    /// <summary>GPU 畫不了的文件，照 CanvasDrawOperation.DrawTiles 貼合成器的 tile。</summary>
    private static int DrawTiles(SKCanvas canvas, EditorSession s, GpuLayerRenderer renderer)
    {
        if (renderer.LastError != null) throw new InvalidOperationException("GPU 路徑炸了：" + renderer.LastError);
        using var paint = new SKPaint { FilterQuality = SKFilterQuality.Medium };
        var pending = 0;
        foreach (var idx in TileIndex.CoveringRect(s.Document.Bounds))
        {
            if (!s.Compositor.TryGetTile(idx, out var image)) pending++;
            else if (image != null) canvas.DrawImage(image, idx.X * Tile.Size, idx.Y * Tile.Size, paint);
        }
        return pending;
    }

    private static (double Lock, double Frame) Median(Func<(double Lock, double Frame)> sample)
    {
        var all = Enumerable.Range(0, Samples).Select(_ => sample()).ToList();
        return (all.Select(x => x.Lock).Order().ElementAt(Samples / 2), all.Select(x => x.Frame).Order().ElementAt(Samples / 2));
    }

    private static void Write(string op, (double Lock, double Frame) ms)
    {
        var line = string.Create(CultureInfo.InvariantCulture, $"畫面 | {op} | 握鎖 {ms.Lock:0.##}、整幀 {ms.Frame:0.##}");
        Console.WriteLine(line);
        if (Environment.GetEnvironmentVariable("MINEPAINTER_PERF_OUT") is { Length: > 0 } path)
            File.AppendAllText(path, line + Environment.NewLine);
    }

    /// <param name="compose">讓背景合成器照常跑：畫面要看它的結果時才需要。</param>
    internal static EditorSession PhotoSession(int w, int h, bool compose = false)
    {
        var doc = new Document(w, h);
        var layer = new RasterLayer { Name = "相片" };
        using (var photo = Photo(w, h))
        using (var pixmap = photo.PeekPixels())
            layer.Surface.CopyFrom(pixmap, SKPointI.Empty);
        doc.Root.Add(layer);
        doc.ActiveLayer = layer;
        var s = new EditorSession(doc) { LiveElementRendering = true };
        if (!compose) s.Compositor.StopRendering(); // 量的是畫面執行緒自己的成本，不讓背景合成搶鎖
        return s;
    }

    /// <summary>漸層加雜訊：純色圖的縮小與上傳可能走捷徑，量不到真的成本。</summary>
    internal static unsafe SKBitmap Photo(int w, int h)
    {
        var bitmap = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        var pixels = (uint*)bitmap.GetPixels();
        Parallel.For(0, h, y =>
        {
            for (var x = 0; x < w; x++)
            {
                var noise = unchecked((uint)(x * 374761393 + y * 668265263)) >> 27;
                pixels[y * w + x] = 0xFF000080u | (uint)(x * 220 / w) + noise << 16 | (uint)(y * 220 / h) + noise << 8;
            }
        });
        return bitmap;
    }
}
