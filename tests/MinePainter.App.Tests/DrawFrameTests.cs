using MinePainter.App.Rendering;
using MinePainter.Core.Adjustments;
using MinePainter.Core.Compositing;
using MinePainter.Core.History;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using MinePainter.Core.Vectors;
using SkiaSharp;
using Xunit;

namespace MinePainter.App.Tests;

/// <summary>
/// 一幀怎麼上屏（<see cref="GpuLayerRenderer.DrawFrame"/>）：畫面快取、取鎖、上傳預算、貼圖認內容版本。
/// 像素一律跟「新的 renderer 直接畫在螢幕上」比。
/// </summary>
public unsafe class DrawFrameTests
{
    private static uint At(uint[] frame, int x, int y) => frame[y * FrameStage.Width + x];

    private static TileSurface SurfaceOf(EditorSession session) => ((RasterLayer)session.Document.ActiveLayer!).Surface;

    private static EditorSession Solid(int width, int height, SKColor color) =>
        FrameStage.Open(ImageCodec.CreateBlankDocument(width, height, color));

    internal static void Noise(TileSurface surface, SKRectI rect, int seed, bool opaque)
    {
        var random = new Random(seed);
        var pixels = new uint[rect.Width * rect.Height];
        for (var i = 0; i < pixels.Length; i++)
        {
            var alpha = opaque ? 255 : random.Next(256);
            uint Channel() => (uint)random.Next(alpha + 1); // premul：顏色不超過 alpha
            pixels[i] = (uint)alpha << 24 | Channel() << 16 | Channel() << 8 | Channel();
        }
        fixed (uint* p = pixels)
        {
            using var pixmap = new SKPixmap(
                new SKImageInfo(rect.Width, rect.Height, SKColorType.Bgra8888, SKAlphaType.Premul), (IntPtr)p, rect.Width * 4);
            surface.CopyFrom(pixmap, new SKPointI(rect.Left, rect.Top));
        }
    }

    private static EditorSession Noisy()
    {
        var doc = ImageCodec.CreateBlankDocument(700, 520, SKColors.White);
        var top = new RasterLayer { Name = "上", Opacity = .6f, BlendMode = BlendMode.Multiply };
        lock (doc.SyncRoot)
        {
            Noise(((RasterLayer)doc.ActiveLayer!).Surface, doc.Bounds, 1, opaque: true);
            Noise(top.Surface, new SKRectI(90, 40, 610, 470), 2, opaque: false);
            doc.Root.Add(top);
        }
        return FrameStage.Open(doc);
    }

    // ---- 1024×768，每格 tile 一種純色 ----

    private static readonly SKRectI MosaicBounds = new(0, 0, 1024, 768);

    private static SKColor CellColor(TileIndex cell, int round) =>
        new((byte)(40 + 50 * cell.X), (byte)(40 + 60 * cell.Y), (byte)(20 + 100 * round));

    private static void PaintCells(EditorSession session, int round)
    {
        lock (session.Document.SyncRoot)
            foreach (var cell in TileIndex.CoveringRect(MosaicBounds))
                SurfaceOf(session).Fill(cell.ToPixelRect(), CellColor(cell, round));
    }

    private static EditorSession Mosaic()
    {
        var session = Solid(MosaicBounds.Width, MosaicBounds.Height, SKColors.White);
        PaintCells(session, 0);
        return session;
    }

    /// <summary>看得到的每一格都是這個顏色（取離邊緣遠的一點）：還沒補清楚可以，舊的、空的不行。</summary>
    private static void AssertCells(uint[] frame, ViewportTransform viewport, Func<TileIndex, SKColor> expected)
    {
        foreach (var cell in TileIndex.CoveringRect(MosaicBounds))
        {
            var x = (int)((cell.X * Tile.Size + 64) * viewport.Scale + viewport.OffsetX);
            var y = (int)((cell.Y * Tile.Size + 64) * viewport.Scale + viewport.OffsetY);
            if (x >= FrameStage.Width || y >= FrameStage.Height) continue;
            var color = (uint)expected(cell);
            Assert.True(FrameStage.Difference(color, At(frame, x, y)) <= 2, $"{cell} 該是 {color:X8}，畫面上是 {At(frame, x, y):X8}");
        }
    }

    // ---- 畫面快取 ----

    [Theory]
    [InlineData(0.3)]
    [InlineData(0.6)]
    [InlineData(1.0)]
    [InlineData(2.5)]
    public void 經畫面快取貼出來_跟直接畫在螢幕上逐位元相同(double scale)
    {
        using var session = Noisy();
        using var stage = new FrameStage();
        var viewport = new ViewportTransform(scale, 13.25, -7.25);
        FrameStage.Same(FrameStage.Direct(session, viewport), stage.Frame(session, viewport));
        Assert.Null(stage.Renderer.LastError);
    }

    [Fact]
    public void 畫布不在視窗左上角_顯示器有縮放_一樣逐位元相同()
    {
        var toDevice = SKMatrix.CreateScaleTranslation(1.5f, 1.5f, 31, 17);
        using var session = Noisy();
        using var stage = new FrameStage { ToDevice = toDevice };
        var viewport = new ViewportTransform(1, 13.25, -7.25);
        FrameStage.Same(FrameStage.Direct(session, viewport, toDevice), stage.Frame(session, viewport));
        Assert.Null(stage.Renderer.LastError);
    }

    [Fact]
    public void 透明的地方是棋盤格_畫布以外不碰()
    {
        using var session = Solid(100, 60, SKColors.Transparent);
        using var stage = new FrameStage();
        var expected = new uint[FrameStage.Width * FrameStage.Height];
        for (var y = 12; y < 12 + 60 * 2; y++)
        for (var x = 20; x < 20 + 100 * 2; x++)
            expected[y * FrameStage.Width + x] = ((x ^ y) & 8) == 0 ? 0xFFCCCCCC : 0xFFFFFFFF;
        FrameStage.Same(expected, stage.Frame(session, new ViewportTransform(2, 20, 12)));
    }

    /// <summary>
    /// 3D LUT 以前整份改看合成器：開眼睛先露出棋盤格，畫筆要等它停手才出現。現在每一步下一幀就對，不靠它。
    /// </summary>
    [Fact]
    public void 有3D_LUT的文件_開關眼睛與進行中的筆劃_下一幀就對()
    {
        var doc = ImageCodec.CreateBlankDocument(400, 300, SKColors.White);
        var photo = (RasterLayer)doc.ActiveLayer!;
        var lut = new AdjustmentLayer(new LutAdjustment());
        lock (doc.SyncRoot)
        {
            Noise(photo.Surface, doc.Bounds, 1, opaque: true);
            doc.Root.Add(lut);
            doc.ActiveLayer = photo;
        }
        using var session = FrameStage.Open(doc);
        using var stage = new FrameStage();
        var viewport = new ViewportTransform(1, 10, 10);
        uint[] Frame() => stage.Frame(session, viewport,
            drawTiles: _ => throw new InvalidOperationException("改看合成器了：" + stage.Renderer.LastError));
        uint[] Composite() => FrameStage.OnScreen(doc, viewport, canvas =>
        {
            using var image = Compositor.RenderComposite(doc);
            canvas.DrawImage(image, 0, 0);
        });

        foreach (var visible in new[] { true, false, true })
        {
            lock (doc.SyncRoot) lut.IsVisible = visible;
            FrameStage.Same(Composite(), Frame());
        }

        session.Foreground = SKColors.Red;
        session.Brush.Settings.Radius = 12;
        session.Brush.OnPointerDown(new ToolPointerEvent(new SKPoint(100, 100), 1f), session);
        var during = Frame();
        session.Brush.OnPointerUp(new ToolPointerEvent(new SKPoint(100, 100), 1f), session);
        var after = Frame();
        FrameStage.Same(Composite(), after);
        Assert.Equal(At(after, 110, 110), At(during, 110, 110)); // 還沒放開就看得到，也套上 LUT 了
    }

    // ---- 取鎖 ----

    [Fact]
    public void 內容沒變的幀不取鎖()
    {
        using var session = Solid(200, 100, SKColors.Red);
        using var stage = new FrameStage();
        var viewport = new ViewportTransform(1, 10, 10);
        var first = stage.Frame(session, viewport);
        FrameStage.WhileLocked(session, () => FrameStage.Same(first, stage.Frame(session, viewport, changed: false)));
        Assert.Equal(0, stage.Renderer.LastLockWaitMs);
        Assert.Equal(0, stage.Renderer.LastLockMs);
        Assert.False(stage.Renderer.NeedsAnotherFrame);
    }

    [Fact]
    public void 拿不到鎖就貼上一幀_放鎖後補上新的()
    {
        using var session = Solid(200, 100, SKColors.Red);
        using var stage = new FrameStage();
        var viewport = new ViewportTransform(1, 10, 10);
        var red = stage.Frame(session, viewport);
        lock (session.Document.SyncRoot) SurfaceOf(session).Fill(session.Document.Bounds, SKColors.Blue);

        FrameStage.WhileLocked(session, () => FrameStage.Same(red, stage.Frame(session, viewport)));
        Assert.True(stage.Renderer.LastLockWaitMs > 0);
        Assert.True(stage.Renderer.NeedsAnotherFrame);

        var blue = stage.Frame(session, viewport, changed: false); // 序號沒再變，欠的那一幀還是要補
        Assert.Equal((uint)SKColors.Blue, At(blue, 50, 50));
        Assert.False(stage.Renderer.NeedsAnotherFrame);
    }

    [Fact]
    public void 拿不到鎖時視口動了_上一幀跟著移過去()
    {
        using var session = Solid(200, 100, SKColors.Red);
        lock (session.Document.SyncRoot) SurfaceOf(session).Fill(new SKRectI(100, 0, 200, 100), SKColors.Blue);
        using var stage = new FrameStage();
        stage.Frame(session, new ViewportTransform(1, 10, 10));
        var elsewhere = new ViewportTransform(1, 40, 25);
        var expected = FrameStage.Direct(session, elsewhere);
        FrameStage.WhileLocked(session, () =>
        {
            FrameStage.Same(expected, stage.Frame(session, elsewhere));
            var zoomed = stage.Frame(session, new ViewportTransform(2, 0, 0));
            Assert.Equal((uint)SKColors.Red, At(zoomed, 190, 100));
            Assert.Equal((uint)SKColors.Blue, At(zoomed, 210, 100));
            Assert.Equal(0u, At(zoomed, 405, 100)); // 畫布以外
        });
    }

    [Fact]
    public void 剛切到別份文件又拿不到鎖_不能貼出前一份()
    {
        using var before = Solid(200, 100, SKColors.Red);
        using var session = Solid(200, 100, SKColors.Blue);
        using var stage = new FrameStage();
        var viewport = new ViewportTransform(1, 10, 10);
        stage.Frame(before, viewport);
        FrameStage.WhileLocked(session, () =>
        {
            var waiting = stage.Frame(session, viewport);
            Assert.Equal(0xFFCCCCCC, At(waiting, 50, 50)); // 先空著：只有棋盤格
            Assert.Equal(0xFFFFFFFF, At(waiting, 58, 50));
        });
        Assert.Equal((uint)SKColors.Blue, At(stage.Frame(session, viewport, changed: false), 50, 50));
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(0.45)]
    public void 別的執行緒一直在改_每一幀都只有同一刻的內容(double scale)
    {
        static SKColor Shade(int round) => new((byte)(20 + round % 8 * 30), 90, 90);
        var viewport = new ViewportTransform(scale, 0, 0);
        using var session = Mosaic();
        using var stage = new FrameStage();
        void Fill(int round)
        {
            lock (session.Document.SyncRoot)
                foreach (var cell in TileIndex.CoveringRect(MosaicBounds)) SurfaceOf(session).Fill(cell.ToPixelRect(), Shade(round));
        }
        Fill(0);
        stage.Frame(session, viewport);

        using var stop = new CancellationTokenSource();
        var writer = new Thread(() =>
        {
            for (var round = 1; !stop.IsCancellationRequested; round++)
            {
                Fill(round);
                Thread.Sleep(1);
            }
        }) { IsBackground = true };
        writer.Start();
        try
        {
            for (var i = 0; i < 80; i++)
            {
                var frame = stage.Frame(session, viewport, budget: 2 * Tile.BytesPerTile);
                var color = (SKColor)At(frame, 20, 20);
                AssertCells(frame, viewport, _ => color); // 混到兩刻的話，顏色至少差 30
                Assert.Null(stage.Renderer.LastError);
            }
        }
        finally
        {
            stop.Cancel();
            writer.Join();
        }
        FrameStage.Same(FrameStage.Direct(session, viewport), stage.Frame(session, viewport));
    }

    /// <summary>畫到它的那一刻做一件事的物件。</summary>
    private sealed record Probe(Action OnRender) : VectorElement
    {
        public override SKRectI Bounds => new(0, 0, 1, 1);
        public override void Render(SKCanvas canvas) => OnRender();
        public override VectorElement Translated(float dx, float dy) => this;
        public override VectorElement TransformedBy(SKMatrix matrix, float sx, float sy, float rotationDeg) => this;
    }

    /// <summary>
    /// 鎖內只記下要畫什麼，放掉鎖才畫。畫到一半介面執行緒改了像素、搬了圖層、刪了一層、收掉浮動內容，
    /// 手上這一幀都還是取鎖那一刻的樣子，下一幀才換新的。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // 有遮色片的走另一條路（Psd）
    public void 畫的時候不握鎖_文件這時被改也不影響手上這一幀(bool masked)
    {
        using var session = Noisy();
        var doc = session.Document;
        var bottom = (RasterLayer)doc.Root.Children[0];
        var top = (RasterLayer)doc.Root.Children[1];
        var doomed = new RasterLayer();
        var watched = new RasterLayer();
        Action? onRender = null;
        lock (doc.SyncRoot)
        {
            Noise(doomed.Surface, new SKRectI(300, 200, 500, 400), 3, opaque: false);
            doc.Root.Add(doomed);
            if (masked) top.Mask = new LayerMask(new SKRectI(100, 100, 400, 300), [.. Enumerable.Repeat((byte)90, 300 * 200)], 255);
            watched.AddElement(new Probe(() => onRender?.Invoke()));
            doc.Root.Insert(0, watched); // 最底下：畫到它的時候，上面的都還沒畫
        }
        using (var photo = new SKBitmap(new SKImageInfo(200, 150, SKColorType.Bgra8888, SKAlphaType.Premul)))
        {
            photo.Erase(SKColors.Orange);
            Assert.True(session.PasteImage(SKImage.FromBitmap(photo), new SKPointI(50, 60)));
        }
        using var stage = new FrameStage();
        var viewport = new ViewportTransform(0.8, 13.25, 7.25);
        var before = stage.Frame(session, viewport);

        bool? held = null;
        onRender = () =>
        {
            onRender = null;
            held = Monitor.IsEntered(doc.SyncRoot);
            lock (doc.SyncRoot)
            {
                bottom.Surface.Fill(doc.Bounds, SKColors.Lime);
                top.Offset = new SKPointI(60, 40);
                top.Opacity = 1;
                top.Mask = null;
                doc.Root.Remove(doomed);
            }
            session.CancelFloating();
        };
        var during = stage.Frame(session, viewport);
        Assert.Null(stage.Renderer.LastError);
        Assert.False(held);
        FrameStage.Same(before, during);

        FrameStage.Same(FrameStage.Direct(session, viewport), stage.Frame(session, viewport));
    }

    // ---- 上傳 ----

    [Theory]
    [InlineData(1.0)]
    [InlineData(0.45)]
    public void 上傳有上限_第一幀內容就要對_補齊後跟不限量一樣(double scale)
    {
        const long budget = 2 * Tile.BytesPerTile;
        var viewport = new ViewportTransform(scale, 0, 0);
        using var session = Mosaic();
        using var stage = new FrameStage();
        for (var round = 0; round < 2; round++)
        {
            var now = round;
            PaintCells(session, now);
            var frame = stage.Frame(session, viewport, budget: budget);
            AssertCells(frame, viewport, cell => CellColor(cell, now));
            Assert.InRange(stage.Renderer.LastUploads, 1, 3); // 兩塊要的，加一塊粗的先頂著
            Assert.True(stage.Renderer.NeedsAnotherFrame);
            for (var more = 0; stage.Renderer.NeedsAnotherFrame; more++)
            {
                Assert.True(more < 20, "一直補不完");
                frame = stage.Frame(session, viewport, changed: false, budget: budget);
                AssertCells(frame, viewport, cell => CellColor(cell, now));
            }
            FrameStage.Same(FrameStage.Direct(session, viewport), frame);
        }
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(0.45)]
    public void 貼圖認內容不認位置_復原複製搬動切分頁都不重傳(double scale)
    {
        var viewport = new ViewportTransform(scale, 0, 0);
        using var session = Mosaic();
        using var other = Solid(300, 200, SKColors.Red);
        using var stage = new FrameStage();
        var doc = session.Document;
        var layer = (RasterLayer)doc.ActiveLayer!;
        var cell = new TileIndex(0, 0);
        TileSnapshot before;
        lock (doc.SyncRoot) before = layer.Surface.Snapshot();
        using var releaseBefore = before;
        var first = stage.Frame(session, viewport);
        Assert.True(stage.Renderer.LastUploads > 1);

        lock (doc.SyncRoot) layer.Surface.Fill(cell.ToPixelRect(), SKColors.Black);
        stage.Frame(session, viewport);
        Assert.Equal(1, stage.Renderer.LastUploads); // 改一格只傳一塊

        lock (doc.SyncRoot) layer.Surface.RestoreTile(cell, before.GetTile(cell));
        FrameStage.Same(first, stage.Frame(session, viewport));
        Assert.Equal(0, stage.Renderer.LastUploads);

        LayerCommands.DuplicateNode(doc, session.History, layer);
        stage.Frame(session, viewport);
        Assert.Equal(0, stage.Renderer.LastUploads);

        lock (doc.SyncRoot) layer.Offset = new SKPointI(37, 21);
        stage.Frame(session, viewport);
        Assert.Equal(0, stage.Renderer.LastUploads);

        stage.Frame(other, viewport);
        FrameStage.Same(FrameStage.Direct(session, viewport), stage.Frame(session, viewport));
        Assert.Equal(0, stage.Renderer.LastUploads);
    }

    [Fact]
    public void 長筆劃_每一步只傳筆尖碰到的那幾格()
    {
        using var session = Solid(1024, 768, SKColors.White);
        using var stage = new FrameStage();
        session.Foreground = SKColors.Red;
        session.Brush.Settings.Radius = 12;
        var viewport = new ViewportTransform(0.6, 5.25, 5.25); // 整張看得到
        Dictionary<TileIndex, long> Versions()
        {
            lock (session.Document.SyncRoot)
                return session.StrokeBuffer.Mask.Tiles.ToDictionary(tile => tile.Key, tile => tile.Value.Version);
        }

        session.Brush.OnPointerDown(new ToolPointerEvent(new SKPoint(30, 30), 1f), session);
        stage.Frame(session, viewport);
        for (var i = 1; i <= 30; i++)
        {
            var before = Versions();
            session.Brush.OnPointerMove(new ToolPointerEvent(new SKPoint(30 + i * 31, 30 + i * 23), 1f), session);
            var touched = Versions().Count(tile => !before.TryGetValue(tile.Key, out var version) || version != tile.Value);
            var frame = stage.Frame(session, viewport);
            Assert.Equal(touched, stage.Renderer.LastUploads);
            if (i % 10 == 0) FrameStage.Same(FrameStage.Direct(session, viewport), frame);
        }
        Assert.True(Versions().Count > 4); // 真的畫過好幾格
        session.Brush.OnPointerUp(new ToolPointerEvent(new SKPoint(960, 720), 1f), session);
        FrameStage.Same(FrameStage.Direct(session, viewport), stage.Frame(session, viewport));
    }

    [Fact]
    public void 圖層多到裝不下就用粗一階_不會每一幀都丟掉重傳()
    {
        using var session = Mosaic();
        lock (session.Document.SyncRoot)
        {
            for (var i = 0; i < 2; i++)
            {
                var layer = new RasterLayer();
                Noise(layer.Surface, MosaicBounds, i, opaque: true);
                session.Document.Root.Add(layer);
            }
        }
        using var stage = new FrameStage();
        stage.Renderer.ImageCacheBudgetBytes = 8 * Tile.BytesPerTile; // 三層原寸要 18 格
        var viewport = new ViewportTransform(1, 0, 0);
        stage.Frame(session, viewport);
        Assert.Equal(0, stage.Renderer.LastTiles);
        Assert.Equal(6, stage.Renderer.LastLodTiles);
        stage.Frame(session, viewport);
        Assert.Equal(0, stage.Renderer.LastUploads);
        Assert.InRange(stage.Renderer.CachedImageBytes, 1, stage.Renderer.ImageCacheBudgetBytes);
    }

    // ---- 收尾 ----

    [Fact]
    public void 準備到一半出錯_這一幀改畫tile_佔住的格要還()
    {
        using var session = Solid(512, 512, SKColors.Red);
        using var stage = new FrameStage();
        var viewport = new ViewportTransform(0.5, 0, 0); // 四格拼成一塊
        var surface = SurfaceOf(session);
        var cells = TileIndex.CoveringRect(session.Document.Bounds).ToList();
        lock (session.Document.SyncRoot)
        {
            foreach (var cell in cells) surface.GetTileForWrite(cell); // 純色的底四格共用同一個 tile，先分開
            surface.GetTileForRead(cells[^1])!.Release();              // 弄壞最後一格：佔引用佔到它就會丟例外
        }

        var frame = stage.Frame(session, viewport, drawTiles: canvas =>
        {
            canvas.Clear(SKColors.Lime);
            return 3;
        });
        Assert.NotNull(stage.Renderer.LastError);
        Assert.False(stage.Renderer.LastFrameOnGpu);
        Assert.Equal(3, stage.Renderer.PendingTiles);
        Assert.Equal((uint)SKColors.Lime, At(frame, 100, 100));
        Assert.Equal(0u, At(frame, 300, 100)); // 退路一樣夾在畫布以內
        foreach (var cell in cells.SkipLast(1)) Assert.False(surface.GetTileForRead(cell)!.IsShared);

        lock (session.Document.SyncRoot)
            Assert.Throws<InvalidOperationException>(() => surface.RemoveTile(cells[^1])); // 已經死的格，拿掉時會抱怨一次
        Assert.Equal((uint)SKColors.Red, At(stage.Frame(session, viewport), 100, 100));
        Assert.True(stage.Renderer.LastFrameOnGpu);
    }

    [Fact]
    public void 畫布在別的執行緒拆下來_貼圖留到下次畫之前才放()
    {
        using var session = Mosaic();
        using var stage = new FrameStage();
        var viewport = new ViewportTransform(0.45, 0, 0);
        var first = stage.Frame(session, viewport);
        var held = stage.Renderer.CachedImageBytes;
        Assert.True(held > 0);
        var remover = new Thread(stage.Renderer.Dispose);
        remover.Start();
        remover.Join();
        Assert.Equal(held, stage.Renderer.CachedImageBytes);

        FrameStage.Same(first, stage.Frame(session, viewport, changed: false)); // 又掛回來：重新做一份
        Assert.True(stage.Renderer.LastUploads > 0);
        stage.Renderer.Dispose();
        Assert.Equal(0, stage.Renderer.CachedImageBytes);
    }
}
