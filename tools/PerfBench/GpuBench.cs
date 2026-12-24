using System.Diagnostics;
using MinePainter.App.Rendering;
using MinePainter.Core.Adjustments;
using MinePainter.Core.Compositing;
using MinePainter.Core.Effects;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Selections;
using MinePainter.Core.Tools;
using SkiaSharp;

/// <summary>實際 GPU 的像素與同步完成時間；獨立工具可在沒有 GPU 的 CI 上不執行。</summary>
internal static class GpuBench
{
    public static void Run()
    {
        using var gpu = new OffscreenGpu();
        Console.WriteLine($"Renderer: {gpu.Renderer}");
        Console.WriteLine("GPU timings include CPU submission and glFinish; median of 5 warmed frames, not GPU timestamps.");
        foreach (var count in new[] { 1, 5, 10 })
        foreach (var nested in new[] { false, true })
        {
            using var doc = ImageCodec.CreateBlankDocument(513, 385, SKColors.Transparent);
            var layer = (RasterLayer)doc.ActiveLayer!;
            var group = doc.Root;
            if (nested)
            {
                layer.Surface.Fill(doc.Bounds, SKColors.DarkBlue);
                group = new GroupLayer { Opacity = 0.65f };
                doc.Root.Add(group);
                layer = new RasterLayer();
                group.Add(layer);
            }
            layer.Surface.Fill(new SKRectI(7, 9, 490, 370), new SKColor(173, 51, 87, 137));
            for (var i = 0; i < count; i++)
                group.Add(new AdjustmentLayer(new BrightnessContrastAdjustment(0.02f, -0.03f)) { Opacity = 0.5f });
            using var session = new EditorSession(doc);
            session.Compositor.StopRendering();
            using var renderer = new GpuLayerRenderer();
            var info = new SKImageInfo(doc.Width, doc.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var target = SKSurface.Create(gpu.Context, true, info) ?? throw new InvalidOperationException("GPU surface unavailable");
            void Draw()
            {
                target.Canvas.Clear(SKColors.Transparent);
                lock (doc.SyncRoot)
                    if (!renderer.TryDraw(target.Canvas, session, doc.Bounds, 1, gpu.Context))
                        throw new InvalidOperationException("Unexpected CPU fallback");
                gpu.Finish();
            }
            Draw();
            Draw();
            var samples = new double[5];
            for (var i = 0; i < samples.Length; i++)
            {
                var start = Stopwatch.GetTimestamp();
                Draw();
                samples[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
            Array.Sort(samples);
            using var rendered = target.Snapshot();
            using var reference = Compositor.RenderComposite(doc);
            using var actual = SKBitmap.FromImage(rendered);
            using var expected = SKBitmap.FromImage(reference);
            var a = actual.Bytes;
            var b = expected.Bytes;
            int max = 0, overTolerance = 0;
            for (var i = 0; i < a.Length; i++)
            {
                var delta = Math.Abs(a[i] - b[i]);
                max = Math.Max(max, delta);
                if (delta > 2) overTolerance++;
            }
            Console.WriteLine($"Adjustments {count}, nested {nested}: {samples[2]:F3} ms; tile draws {renderer.LastTiles}; max channel error {max}; bytes over 2/255: {overTolerance}");
            // 十層各自捨入，累積起來到 3/255
            if (max > 3) throw new InvalidOperationException("GPU pixels exceed the reference scene's rounding budget");
        }
        ValidateLod(gpu);
        ValidateSelection(gpu);
        ValidateFrames(gpu);
        ValidateLut(gpu);
        MeasureLargeViewport(gpu);
    }

    /// <summary>
    /// 螞蟻線（8-bit 影像＋條紋 shader）與形狀預覽的裁切（SrcIn 圖層）在 GPU 上走的是另一套程式。
    /// 畫得對不對由 SelectionOverlayTests 在 CPU 畫布上照定義驗過，這裡只要兩邊畫出來一樣。
    /// </summary>
    private static void ValidateSelection(OffscreenGpu gpu)
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(900, 700, SKColors.White));
        session.Compositor.StopRendering();
        using var oval = new SKPath();
        oval.AddOval(new SKRect(100.3f, 80.6f, 700.2f, 560.9f));
        SelectionCommands.SetSelection(session, SelectionMask.FromPath(oval, session.Document.Bounds), "選取");
        var info = new SKImageInfo(400, 300, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var target = SKSurface.Create(gpu.Context, true, info) ?? throw new InvalidOperationException();
        using var raster = SKSurface.Create(info);
        using var shape = new SKPaint { Color = new SKColor(220, 90, 30, 180) };
        foreach (var (scale, x, y) in new[]
                 { (0.3f, 40.4f, 30.7f), (1f, -80f, -60.5f), (1.7f, -300.2f, -250.9f), (8f, -800f, -2000f) })
        {
            byte[] Draw(SKSurface surface)
            {
                var canvas = surface.Canvas;
                canvas.Clear(SKColors.Gray);
                canvas.Save();
                canvas.Translate(x, y);
                canvas.Scale(scale);
                var view = SKRect.Create(-x / scale, -y / scale, info.Width / scale, info.Height / scale);
                SelectionOverlay.DrawInside(canvas, session.Selection!, view, c => c.DrawRect(session.Document.Bounds, shape));
                // 相位別停在半個像素上：那是兩格條紋的交界，兩邊各自進位會差一格
                new SelectionOverlay().Draw(canvas, session, view, 1 / scale, 3.3f / scale, highlight: true);
                canvas.Restore();
                if (surface == target) gpu.Finish();
                using var image = surface.Snapshot();
                using var bitmap = SKBitmap.FromImage(image);
                return bitmap.Bytes;
            }
            var max = Draw(target).Zip(Draw(raster), (a, b) => Math.Abs(a - b)).Max();
            Console.WriteLine($"Selection overlay at {scale}x: max channel error {max}");
            if (max > 4) throw new InvalidOperationException("GPU selection overlay differs from CPU pixels");
        }
    }

    private static void ValidateLod(OffscreenGpu gpu)
    {
        using var doc = ImageCodec.CreateBlankDocument(1024, 1024, SKColors.Red);
        using var session = new EditorSession(doc);
        session.Compositor.StopRendering();
        using var renderer = new GpuLayerRenderer();
        var info = new SKImageInfo(256, 256, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var target = SKSurface.Create(gpu.Context, true, info) ?? throw new InvalidOperationException();
        target.Canvas.Scale(0.25f);
        void Draw()
        {
            target.Canvas.Clear(SKColors.Transparent);
            lock (doc.SyncRoot) renderer.TryDraw(target.Canvas, session, doc.Bounds, 0.25, gpu.Context);
            gpu.Finish();
        }
        Draw();
        Draw();
        if (renderer.LastLodBuilds != 0) throw new InvalidOperationException("GPU LOD cache missed");
        ((RasterLayer)doc.ActiveLayer!).Surface.Fill(new SKRectI(0, 0, 256, 256), SKColors.Blue);
        Draw();
        if (renderer.LastMipBuilds != 1 || renderer.LastUploads != 1)
            throw new InvalidOperationException("GPU LOD rebuilt unchanged sources");
        using (var image = target.Snapshot())
        using (var bitmap = SKBitmap.FromImage(image))
        {
            if (bitmap.GetPixel(10, 10) != SKColors.Blue || bitmap.GetPixel(100, 100) != SKColors.Red)
                throw new InvalidOperationException("GPU LOD pixels differ");
        }
        using (var raster = SKSurface.Create(info))
        {
            raster.Canvas.Scale(0.25f);
            lock (doc.SyncRoot) renderer.TryDraw(raster.Canvas, session, doc.Bounds, 0.25);
        }
        Draw();
        if (renderer.LastUploads != 1 || renderer.LastLodBuilds != 1)
            throw new InvalidOperationException("Context switch reused old GPU resources");
        Console.WriteLine("GPU LOD: warm reuse, one-tile update, pixels and GPU/raster/context switch passed");
    }

    /// <summary>
    /// 上屏的進入點在真的 GPU 上，要跟全部放在一般記憶體裡畫的一樣：分塊上傳、把大影像拼到紙上再貼、
    /// 筆劃的遮罩貼圖、貼回畫面快取。每一塊的內容都不同 —— 上傳要是沒有當場讀完來源，
    /// 重複使用的暫存會讓好幾塊變成同一塊。
    /// </summary>
    private static void ValidateFrames(OffscreenGpu gpu)
    {
        const int W = 960, H = 640;
        using var s = RenderBench.PhotoSession(2000, 1400);
        using var photo = RenderBench.Photo(1500, 1000);
        var info = new SKImageInfo(W, H, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var screen = SKSurface.Create(gpu.Context, true, info) ?? throw new InvalidOperationException();
        using var memory = SKSurface.Create(info);
        using var onGpu = new GpuLayerRenderer();
        var content = 0L;

        var session = s;

        void Draw(GpuLayerRenderer renderer, SKSurface target, GRContext? context, double scale, long budget)
        {
            target.Canvas.Clear(SKColors.Transparent);
            renderer.DrawFrame(target.Canvas, session, new SKSize(W, H), new ViewportTransform(scale, 13, 7), content, context,
                _ => throw new InvalidOperationException("Unexpected CPU fallback: " + renderer.LastError), budget);
        }

        void Check(string what, double scale, bool changed = true)
        {
            if (changed) content++;
            var frames = 0;
            do Draw(onGpu, screen, gpu.Context, scale, GpuLayerRenderer.UploadBudgetBytes / 6);
            while (onGpu.NeedsAnotherFrame && ++frames < 100);
            gpu.Finish();
            using (var onCpu = new GpuLayerRenderer())
                do Draw(onCpu, memory, null, scale, long.MaxValue);
                while (onCpu.NeedsAnotherFrame);
            using var a = Pixels(screen);
            using var b = Pixels(memory);
            var x = a.GetPixelSpan();
            var y = b.GetPixelSpan();
            var off = 0;
            for (var i = 0; i < x.Length; i += 4)
            {
                var delta = 0;
                for (var c = 0; c < 4; c++) delta = Math.Max(delta, Math.Abs(x[i + c] - y[i + c]));
                if (delta > 12) off++; // 雙線性的精度兩邊不同，邊緣也可能差半個像素；塊拿錯內容會差上百
            }
            Console.WriteLine($"GPU frame, {what}: {frames + 1} frame(s), {off} of {W * H} pixels differ");
            if (off > W * H / 200) throw new InvalidOperationException("GPU frame differs from the raster one: " + what);
        }

        Check("layer 45%", 0.45);
        Check("layer 100%", 1);
        Check("ants only", 1, changed: false);
        if (!s.PasteImage(SKImage.FromBitmap(photo), new SKPointI(120, 90))) throw new InvalidOperationException();
        Check("floating 45%", 0.45);
        s.Floating!.TargetRect = SKRect.Create(300, 200, 1500, 1000);
        Check("floating moved 45%", 0.45);
        Check("floating 100%", 1);
        s.Floating!.TargetRect = SKRect.Create(-200, 50, 1234, 777);
        Check("floating resized 100%", 1);
        s.CancelFloating();
        s.ActiveTool = s.Brush;
        s.Brush.Settings.Radius = 40;
        ToolPointerEvent At(float x, float y) => new(new SKPoint(x, y), 1f, ToolModifiers.None, 1, 0.45f);
        s.Brush.OnPointerDown(At(100, 100), s);
        s.Brush.OnPointerMove(At(1500, 900), s);
        Check("stroke 45%", 0.45);
        s.Brush.OnPointerMove(At(300, 1200), s);
        Check("stroke continued 45%", 0.45);
        s.Brush.OnPointerUp(At(300, 1200), s);

        // 剛換過效果、正式的還沒算好：畫面自己套的色彩濾鏡，和只蓋住一部分的代理（外面那一圈用反向裁切）
        using var live = new EditorSession(ImageCodec.CreateBlankDocument(2000, 1400, SKColors.Transparent)) { LiveElementRendering = true };
        session = live;
        var layer = (RasterLayer)live.Document.ActiveLayer!;
        using (var pixmap = photo.PeekPixels())
            lock (live.Document.SyncRoot) layer.Surface.CopyFrom(pixmap, new SKPointI(210, 150));
        layer.InvalidateAll();
        live.Compositor.SetVisibleTiles(new SKRectI(0, 0, 3, 2), GpuLayerRenderer.LodLevelFor(0.45));
        Check("before the effect 45%", 0.45);
        using var preview = new LayerEffectPreview(live, layer,
            LayerEffect.Create(new ObjectOutlineEffect { Width = 24, Color = SKColors.Gold }), isNew: true);
        if (!SpinWait.SpinUntil(() => layer.FxCache.Proxy != null, 10_000)) throw new InvalidOperationException("No effect preview");
        Check("outline preview 45%", 0.45);
        preview.Preview(new AdjustmentEffect(new HueSaturationAdjustment(Hue: 70)), CancellationToken.None);
        Check("colour preview 45%", 0.45);

        static SKBitmap Pixels(SKSurface surface)
        {
            using var image = surface.Snapshot();
            return SKBitmap.FromImage(image);
        }
    }

    /// <summary>
    /// 3D LUT 的 shader 對合成器逐像素算的。來源是一層雜訊（各種不透明度，0 與最大值特別多）1:1 畫在透明底上：
    /// 兩邊拿去查表的像素逐位元相同，差的全是查表的，逐通道最多差 1。
    /// </summary>
    private static unsafe void ValidateLut(OffscreenGpu gpu)
    {
        const int Size = 512;
        var random = new Random(5);
        uint Level(uint max) => (uint)Math.Clamp(random.Next((int)max * 3 / 2 + 1) - (int)max / 4, 0, (int)max);
        using var doc = ImageCodec.CreateBlankDocument(Size, Size, SKColors.Transparent);
        var photo = (RasterLayer)doc.ActiveLayer!;
        var info = new SKImageInfo(Size, Size, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var noise = new SKBitmap(info))
        using (var pixmap = noise.PeekPixels())
        {
            var pixels = (uint*)noise.GetPixels();
            for (var i = 0; i < Size * Size; i++)
            {
                var alpha = Level(255);
                pixels[i] = alpha << 24 | Level(alpha) << 16 | Level(alpha) << 8 | Level(alpha);
            }
            photo.Surface.CopyFrom(pixmap, SKPointI.Empty);
        }
        var lut = new AdjustmentLayer(new LutAdjustment()) { IsVisible = false };
        doc.Root.Add(lut);
        using var session = new EditorSession(doc);
        session.Compositor.StopRendering();
        using var renderer = new GpuLayerRenderer();
        using var target = SKSurface.Create(gpu.Context, true, info) ?? throw new InvalidOperationException();

        double Check(string what, int limit, Action change)
        {
            target.Canvas.Clear(SKColors.Transparent);
            gpu.Finish();
            var start = Stopwatch.GetTimestamp();
            lock (doc.SyncRoot)
            {
                change();
                if (!renderer.TryDraw(target.Canvas, session, doc.Bounds, 1, gpu.Context))
                    throw new InvalidOperationException("Unexpected CPU fallback: " + renderer.LastError);
            }
            gpu.Finish();
            var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            using var rendered = target.Snapshot();
            using var reference = Compositor.RenderComposite(doc);
            using var actual = SKBitmap.FromImage(rendered);
            using var expected = SKBitmap.FromImage(reference);
            var a = actual.Bytes;
            var b = expected.Bytes;
            int max = 0, sum = 0;
            for (var i = 0; i < a.Length; i++)
            {
                var delta = Math.Abs(a[i] - b[i]);
                max = Math.Max(max, delta);
                sum += delta;
            }
            var mean = sum / (double)a.Length;
            Console.WriteLine($"3D LUT, {what}: max channel error {max}, mean {mean:F4}; {ms:F1} ms");
            if (max > limit) throw new InvalidOperationException("GPU 3D LUT differs from the CPU table: " + what);
            return mean;
        }

        Check("hidden", 0, () => { });
        var layerUploads = renderer.LastUploads;
        lut.IsVisible = true;
        var randomTables = new[] { 2, 33, 65 }.Select(size => Lut3D.FromFunction(size,
            (_, _, _) => (random.NextSingle(), random.NextSingle(), random.NextSingle()), $"random {size}"));
        var means = new List<double>();
        foreach (var table in LutPresets.All.Select(preset => preset.Lut).Concat(randomTables))
        foreach (var amount in new[] { 100, 37 })
        {
            means.Add(Check($"{table.Name} {amount}%", 1,
                () => lut.Adjustment = new LutAdjustment { Preset = LutAdjustment.CustomPreset, Lut = table, Amount = amount }));
            if (renderer.LastUploads != (amount == 100 ? 1 : 0))
                throw new InvalidOperationException("3D LUT table must upload once, and not again for a new strength");
        }
        // 表的貼圖要是悄悄退成 8 位元，最大差還是 1，平均會高上好幾倍。所有的表合起來看：單獨一張會被
        // 剛好在捨入邊界旁的格點帶偏（冷調的白是 0.99＝252.45 階，整片純白都差 1）
        if (means.Average() > 0.015) throw new InvalidOperationException($"3D LUT table lost precision: mean {means.Average():F4}");

        using (var raster = SKSurface.Create(info))
        {
            lock (doc.SyncRoot) renderer.TryDraw(raster.Canvas, session, doc.Bounds);
        }
        Check("after a context switch", 1, () => { });
        if (renderer.LastUploads != layerUploads + 1) throw new InvalidOperationException("Context switch reused the old 3D LUT table");

        // 其他會遇到調整圖層的路：混合、遮色片各自還要捨入一次，所以多容 1
        Check("opacity 40%", 2, () => lut.Opacity = 0.4f);
        var ramp = new LayerMask(doc.Bounds, [.. Enumerable.Range(0, Size * Size).Select(i => (byte)i)], 255);
        Check("masked", 2, () => (lut.Opacity, lut.Mask) = (1, ramp));
        Check("restricted channels", 2, () => (lut.Mask, lut.RestrictedChannels) = (null, 5));
        var group = new GroupLayer { IsPassThrough = true, Opacity = 0.6f };
        Check("in a pass-through group", 2, () =>
        {
            lut.RestrictedChannels = 0;
            doc.Root.Remove(lut);
            group.Add(lut);
            doc.Root.Add(group);
        });
        Check("in a nested group", 2, () =>
        {
            group.IsPassThrough = false;
            doc.Root.Remove(photo);
            group.Insert(0, photo);
        });
    }

    private static void MeasureLargeViewport(OffscreenGpu gpu)
    {
        using var doc = ImageCodec.CreateBlankDocument(3840, 2160, SKColors.DarkRed);
        for (var i = 0; i < 10; i++)
            doc.Root.Add(new AdjustmentLayer(new BrightnessContrastAdjustment(0.02f, -0.03f)) { Opacity = 0.5f });
        using var session = new EditorSession(doc);
        session.Compositor.StopRendering();
        using var renderer = new GpuLayerRenderer();
        using var target = SKSurface.Create(gpu.Context, true,
            new SKImageInfo(3840, 2160, SKColorType.Bgra8888, SKAlphaType.Premul)) ?? throw new InvalidOperationException();
        void Draw()
        {
            target.Canvas.Clear(SKColors.Transparent);
            lock (doc.SyncRoot) renderer.TryDraw(target.Canvas, session, doc.Bounds, 1, gpu.Context);
            gpu.Finish();
        }
        Draw();
        Draw();
        var samples = new double[5];
        for (var i = 0; i < samples.Length; i++)
        {
            var start = Stopwatch.GetTimestamp();
            Draw();
            samples[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        Array.Sort(samples);
        Console.WriteLine($"4K viewport, 10 adjustments: {samples[2]:F3} ms median CPU+GPU completion; source tile draws {renderer.LastTiles}");
    }
}
