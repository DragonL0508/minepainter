using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Tests.Reference;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>
/// 要看原本像素的兩種橡皮擦（去背筆、反向橡皮擦）：一章是上百萬個像素，所以整列用向量算、沒變的格不碰；
/// 結果要跟逐像素照定義算的一個位元都不差。
/// </summary>
public class PixelAwareEraserTests
{
    private const int W = 620;
    private const int H = 430;

    /// <summary>圖層蓋到的範圍，比畫布大一圈：畫布外的像素一個都不能動。</summary>
    private static readonly SKRectI Area = new(-60, -50, W + 60, H + 50);

    /// <summary>色塊＋雜訊（相近色的邊界才會零碎）、一片半透明、一格全空，圖層與畫布的格線錯開。</summary>
    private static (EditorSession Session, RasterLayer Layer) NewSession(Random random)
    {
        var session = new EditorSession(ImageCodec.CreateBlankDocument(W, H, SKColors.Transparent));
        var layer = (RasterLayer)session.Document.ActiveLayer!;
        var pixels = new uint[Area.Width * Area.Height];
        for (var y = 0; y < Area.Height; y++)
        for (var x = 0; x < Area.Width; x++)
        {
            var (r, g, b) = ((x / 150 + y / 120) % 3) switch
            {
                0 => (40, 160, 60),
                1 => (60, 140, 90),
                _ => (210, 50, 40),
            };
            var alpha = x > 380 && y > 250 ? 30 + (x * 7 + y * 3) % 226 : 255;
            int Noisy(int c) => Math.Clamp(c + random.Next(-14, 15), 0, 255) * alpha / 255;
            pixels[y * Area.Width + x] = (uint)(alpha << 24 | Noisy(r) << 16 | Noisy(g) << 8 | Noisy(b));
        }
        lock (session.Document.SyncRoot)
        {
            unsafe
            {
                fixed (uint* p = pixels)
                {
                    var info = new SKImageInfo(Area.Width, Area.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
                    using var pixmap = new SKPixmap(info, (IntPtr)p, Area.Width * 4);
                    layer.Offset = new SKPointI(-37, 21);
                    layer.Surface.CopyFrom(pixmap, new SKPointI(Area.Left - layer.Offset.X, Area.Top - layer.Offset.Y));
                }
            }
            layer.Surface.RemoveTile(new TileIndex(1, 1));
        }
        return (session, layer);
    }

    /// <summary>圖層在 <see cref="Area"/> 裡的像素。</summary>
    private static unsafe uint[] Read(RasterLayer layer)
    {
        var pixels = new uint[Area.Width * Area.Height];
        var inLayer = Area;
        inLayer.Offset(-layer.Offset.X, -layer.Offset.Y);
        fixed (uint* p = pixels) layer.Surface.CopyTo(inLayer, (IntPtr)p, Area.Width * 4);
        return pixels;
    }

    private static SKPoint[] Path(Random random, int count)
    {
        var p = new SKPoint(random.Next(20, W - 20), random.Next(20, H - 20));
        return Enumerable.Range(0, count).Select(_ => p =
            new SKPoint(p.X + random.NextSingle() * 90 - 45, p.Y + random.NextSingle() * 90 - 45)).ToArray();
    }

    /// <summary>按下、一次兩點地拖；放開由呼叫端做。</summary>
    private static void Drag(ITool tool, EditorSession session, SKPoint[] path, ToolModifiers modifiers = ToolModifiers.None)
    {
        var points = path.Select(p => new ToolPointerEvent(p, 1f, modifiers)).ToArray();
        tool.OnPointerDown(points[0], session);
        for (var i = 1; i < points.Length; i += 2)
            tool.OnPointerMoves(points.AsSpan(i, Math.Min(2, points.Length - i)), session);
    }

    [Fact]
    public void 去背筆_隨機設定_與逐像素照定義算的逐位元相同()
    {
        float[] radii = [0.4f, 5f, 33.3f, 90f];
        byte[] tolerances = [0, 9, 32, 140];
        for (var seed = 0; seed < 32; seed++)
        {
            var random = new Random(seed);
            var (session, layer) = NewSession(random);
            using var _ = session;
            var settings = session.BackgroundEraser.Settings;
            settings.Radius = radii[seed % radii.Length];
            settings.Hardness = random.Next(3) * 0.5f;
            settings.Tolerance = tolerances[random.Next(tolerances.Length)];
            settings.Softness = random.Next(3) * 0.5f;
            settings.Sampling = (BackgroundSampling)random.Next(2);
            settings.Contiguous = seed % 3 != 0;
            settings.ProtectForeground = random.Next(2) == 0;
            session.Foreground = random.Next(2) == 0 ? new SKColor(210, 50, 40) : new SKColor(70, 150, 80);
            if (random.Next(2) == 0)
                session.Selection = BrushRasterTests.Oval(new SKRect(50.4f, 30.7f, 500.2f, 400.9f), session.Document.Bounds);
            var path = Path(random, 9);
            var reference = new ScalarBackgroundEraser(layer, settings, session.Foreground, session.Selection?.Mask,
                session.Document.Bounds);
            reference.Stroke(path);

            Drag(session.BackgroundEraser, session, path);

            var difference = BrushRasterTests.MaxDifference(reference.Mask, session.StrokeBuffer.Mask);
            Assert.True(difference == 0, $"seed {seed}（{settings}）：與逐像素照定義算的最多差 {difference}");
            session.BackgroundEraser.OnPointerUp(new ToolPointerEvent(path[^1], 1f), session);
        }
    }

    [Fact]
    public void 連續限制_與逐像素擴散找到的一樣()
    {
        for (var seed = 0; seed < 400; seed++)
        {
            var random = new Random(seed);
            var (w, h) = (random.Next(1, 200), random.Next(1, 40)); // 一次看 64 個像素：寬度要跨過它的倍數
            var density = random.NextDouble();
            var weights = new byte[w * h + 64];
            Array.Fill(weights, (byte)255); // 尾端的餘裕是上一個人留下的內容，不能當成像素
            for (var i = 0; i < w * h; i++) weights[i] = random.NextDouble() < density ? (byte)random.Next(1, 256) : (byte)0;
            var expected = weights.ToArray();
            var (x, y) = (random.Next(-1, w + 1), random.Next(-1, h + 1));

            ScalarBackgroundEraser.KeepConnected(expected, w, h, x, y);
            if (!BackgroundKey.KeepConnected(weights, w, h, x, y)) Array.Clear(weights, 0, w * h); // false＝一個都不留

            Assert.True(expected.AsSpan().SequenceEqual(weights), $"seed {seed}：{w}×{h}、起點 ({x},{y})、密度 {density:0.00}");
        }
    }

    [Fact]
    public void 反向橡皮擦_與逐像素照定義算的逐位元相同_沒變的格不複製_一步復原()
    {
        float[] radii = [0.4f, 6f, 45f, 120f];
        for (var seed = 0; seed < 24; seed++)
        {
            var random = new Random(seed);
            var (session, layer) = NewSession(random);
            using var _ = session;
            var settings = session.Eraser.Settings;
            settings.Smoothing = 0f;
            var original = Read(layer);

            // 先擦掉一條、再畫上別的：兩種跟原本不一樣的像素都要刷得回去
            (settings.Radius, settings.Hardness, settings.Opacity) = (70f, 0.6f, 0.8f);
            var erased = Path(random, 5);
            Drag(session.Eraser, session, erased);
            session.Eraser.OnPointerUp(new ToolPointerEvent(erased[^1], 1f), session);
            session.Foreground = SKColors.Gold;
            session.Brush.Settings.Radius = 25f;
            Drag(session.Brush, session, Enumerable.Reverse(erased).ToArray());
            session.Brush.OnPointerUp(new ToolPointerEvent(erased[0], 1f), session);

            var current = Read(layer);
            TileSnapshot before;
            lock (session.Document.SyncRoot) before = layer.Surface.Snapshot();
            using var __ = before;
            (settings.Radius, settings.Hardness, settings.Opacity) =
                (radii[seed % radii.Length], random.Next(3) * 0.5f, random.Next(2) == 0 ? 1f : 0.35f);
            if (random.Next(2) == 0)
                session.Selection = BrushRasterTests.Oval(new SKRect(50.4f, 30.7f, 500.2f, 400.9f), session.Document.Bounds);
            var path = Path(random, 7);
            var steps = session.History.UndoStack.Count;

            Drag(session.Eraser, session, path, ToolModifiers.Alt);
            session.Eraser.OnPointerUp(new ToolPointerEvent(path[^1], 1f, ToolModifiers.Alt), session);

            var expected = current.ToArray();
            ScalarRestore.Stroke(expected, original, Area, path, settings, session.Selection, session.Document.Bounds);
            var restored = Read(layer);
            Assert.True(expected.AsSpan().SequenceEqual(restored), $"seed {seed}（{settings}）：與逐像素照定義算的不一樣");
            foreach (var (idx, tile) in before.Tiles)
            {
                var now = layer.Surface.GetTileForRead(idx);
                if (now != null && now.PixelSpan.SequenceEqual(tile.PixelSpan))
                    Assert.True(ReferenceEquals(now, tile), $"seed {seed}：{idx} 一個像素都沒變卻複製了一份");
            }

            if (session.History.UndoStack.Count == steps) continue; // 這條路上本來就沒有不一樣的像素
            session.Undo();
            Assert.True(current.AsSpan().SequenceEqual(Read(layer)), $"seed {seed}：復原沒有回到刷之前");
        }
    }
}
