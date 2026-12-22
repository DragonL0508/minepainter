using System.Net;
using System.Security.Cryptography;
using MinePainter.Core.AI;
using MinePainter.Core.History;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Selections;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>代替去背模型（220 MB，測試不下載）：越接近白越是背景。</summary>
internal static class FakeSegmenter
{
    public static byte[] WhiteIsBackground(uint[] pixels, int width, int height, CancellationToken ct) =>
        Array.ConvertAll(pixels, p => (byte)(255 - Math.Min((p >> 8) & 0xFF, p & 0xFF))); // 紅→255、白→0
}

public class BackgroundRemovalCommandTests
{
    private const int Side = 128;

    /// <summary>白底、左右各一個紅圓。</summary>
    private static (EditorSession Session, RasterLayer Layer) TwoCircles()
    {
        var session = new EditorSession(ImageCodec.CreateBlankDocument(Side, Side, SKColors.Transparent));
        var layer = (RasterLayer)session.Document.ActiveLayer!;
        using var bitmap = new SKBitmap(new SKImageInfo(Side, Side, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.White);
        using var paint = new SKPaint { Color = SKColors.Red, IsAntialias = true };
        canvas.DrawCircle(32, 64, 20, paint);
        canvas.DrawCircle(96, 64, 20, paint);
        canvas.Flush();
        using var pixmap = bitmap.PeekPixels();
        lock (session.Document.SyncRoot) layer.Surface.CopyFrom(pixmap, SKPointI.Empty);
        return (session, layer);
    }

    private static uint[] Read(EditorSession session, RasterLayer layer)
    {
        lock (session.Document.SyncRoot)
            return BackgroundRemovalCommand.ReadRegion(layer.Surface, new SKRectI(0, 0, Side, Side));
    }

    [Fact]
    public void 去背_邊緣不留背景色_一步undo()
    {
        var (session, layer) = TwoCircles();
        using (session)
        {
            var before = Read(session, layer);
            Assert.True(BackgroundRemovalCommand.Run(session, layer, FakeSegmenter.WhiteIsBackground));

            var after = Read(session, layer);
            Assert.Equal(0u, after[5 * Side + 5]);
            Assert.Equal(before[64 * Side + 32], after[64 * Side + 32]);
            var soft = after.Where(p => p >> 24 is > 40 and < 250).ToArray();
            Assert.NotEmpty(soft);
            // 原圖的邊是紅白混色（粉紅）；去背後半透明像素應該是純紅，綠藍幾乎沒有
            Assert.All(soft, p => Assert.True((p & 0xFF) * 255 / (p >> 24) < 30, $"{p:X8} 還混著白底"));

            session.Undo();
            Assert.Equal(before, Read(session, layer));
            Assert.False(session.History.CanUndo);
        }
    }

    [Fact]
    public void 有選取_只留範圍內_但模型看得到範圍外的像素()
    {
        var (session, layer) = TwoCircles();
        using (session)
        using (var path = new SKPath())
        {
            path.AddCircle(32, 64, 26);
            uint corner = 0;
            Assert.True(BackgroundRemovalCommand.Run(session, layer, (px, w, h, ct) =>
            {
                if (w == 52) corner = px[0]; // 外接框的角落在圓形選取之外
                return FakeSegmenter.WhiteIsBackground(px, w, h, ct);
            }, SelectionMask.FromPath(path, session.Document.Bounds)));

            Assert.Equal(0xFFFFFFFFu, corner);
            var after = Read(session, layer);
            Assert.Equal(255u, after[64 * Side + 32] >> 24);
            Assert.Equal(0u, after[64 * Side + 96]); // 選取外的另一個圓清掉
        }
    }

    [Fact]
    public void 有選取_框內漏掉的小塊_看整張時有就補回來()
    {
        var (session, layer) = TwoCircles();
        using (session)
        using (var path = new SKPath())
        {
            path.AddRect(new SKRect(6, 38, 58, 90));
            Assert.True(BackgroundRemovalCommand.Run(session, layer, (px, w, h, ct) =>
            {
                var mask = FakeSegmenter.WhiteIsBackground(px, w, h, ct);
                if (w == 52) // 只看框內時，圓的右緣缺一塊
                    for (var y = 22; y < 30; y++)
                    for (var x = 40; x < w; x++) mask[y * w + x] = 0;
                return mask;
            }, SelectionMask.FromPath(path, session.Document.Bounds)));

            var after = Read(session, layer);
            Assert.Equal(255u, after[64 * Side + 49] >> 24);
            Assert.Equal(0u, after[64 * Side + 96]);
        }
    }

    [Fact]
    public void 補漏_不收另一個主體()
    {
        var mask = new byte[Side * Side];
        var other = new byte[Side * Side];
        for (var y = 40; y < 80; y++)
        for (var x = 0; x < Side; x++)
        {
            if (x is >= 10 and < 50) mask[y * Side + x] = 255;
            if (x is >= 10 and < 90) other[y * Side + x] = 255; // 緊貼著、跟主體一樣大
        }
        var before = mask.ToArray();
        MaskCleanup.AddMissing(mask, other, Side, Side);
        Assert.Equal(before, mask);
    }

    [Fact]
    public void 去背後_橡皮擦按Alt刷回原圖_中間加圖層或undo都不影響()
    {
        var (session, layer) = TwoCircles();
        using (session)
        {
            uint At(int x) => Read(session, layer)[64 * Side + x];
            void Stroke(ITool tool, int x, ToolModifiers mods)
            {
                var e = new ToolPointerEvent(new SKPoint(x, 64), 1f, mods);
                tool.OnPointerDown(e, session);
                tool.OnPointerUp(e, session);
            }
            session.Eraser.Settings.Radius = 6;
            session.Eraser.Settings.Hardness = 1;
            Assert.True(BackgroundRemovalCommand.Run(session, layer, FakeSegmenter.WhiteIsBackground));
            Assert.Equal(0u, At(64));

            LayerCommands.DuplicateLayer(session.Document, session.History, layer);
            session.Document.ActiveLayer = layer;
            Stroke(session.Eraser, 64, ToolModifiers.Alt);
            Assert.Equal(0xFFFFFFFFu, At(64));
            Assert.Equal(0u, At(5)); // 沒刷到的地方不動

            session.Undo();
            Assert.Equal(0u, At(64));
            Stroke(session.Eraser, 64, ToolModifiers.Alt);
            Assert.Equal(0xFFFFFFFFu, At(64));

            Stroke(session.Eraser, 32, ToolModifiers.None); // 擦掉主體，還是刷得回來
            Stroke(session.Eraser, 32, ToolModifiers.Alt);
            Assert.Equal(0xFFFF0000u, At(32));

            // 畫過、在別層擦過都不影響：跟原本不一樣的就刷回原本
            session.Foreground = SKColors.Blue;
            Stroke(session.Brush, 96, ToolModifiers.None);
            Assert.NotEqual(0xFFFF0000u, At(96));
            session.Document.ActiveLayer = session.Document.Root.Children.OfType<RasterLayer>().First(l => l != layer);
            Stroke(session.Eraser, 32, ToolModifiers.None);
            session.Document.ActiveLayer = layer;
            Stroke(session.Eraser, 96, ToolModifiers.None);
            Stroke(session.Eraser, 96, ToolModifiers.Alt);
            Assert.Equal(0xFFFF0000u, At(96));

            // 縮放過位置對不上：不刷；undo 縮放就又可以
            var t = session.BeginTransform()!;
            var r = t.TargetRect;
            t.TargetRect = new SKRect(r.Left, r.Top, r.Left + r.Width / 2, r.Top + r.Height / 2);
            t.Apply(preview: false);
            session.CommitTransform();
            string? message = null;
            session.Notified += m => message = m;
            Stroke(session.Eraser, 110, ToolModifiers.Alt);
            Assert.Contains("刷回來", message ?? "");
            session.Undo();
            message = null;
            Stroke(session.Eraser, 64, ToolModifiers.Alt);
            Assert.Null(message);

            // 去背本身被 undo 掉就沒有東西可刷
            while (session.History.CanUndo) session.Undo();
            Stroke(session.Eraser, 64, ToolModifiers.Alt);
            Assert.NotNull(message);
        }
    }

    [Fact]
    public void 綠幕_模型漏掉的髮縫也去掉_主體裡的綠和黃不動()
    {
        const int n = 64;
        uint green = 0xFF00FF00, pink = 0xFFFFA0B4, leaf = 0xFF20A040, yellow = 0xFFFFDC00;
        var px = new uint[n * n];
        var mask = new byte[n * n];
        for (var y = 0; y < n; y++)
        for (var x = 0; x < n; x++)
        {
            var i = y * n + x;
            var inside = x is >= 12 and < 52 && y is >= 12 and < 52;
            mask[i] = inside ? (byte)255 : (byte)0;
            px[i] = !inside || x is 20 or 21 ? green : x is > 28 and < 36 ? leaf : x > 40 ? yellow : pink;
            if (inside && x == 22) px[i] = 0xFF80D05A; // 髮縫邊：粉紅與綠各半
        }
        var cut = Cutout.Apply(px, mask, n, n);
        uint At(int x) => cut[30 * n + x];
        Assert.Equal(0u, At(20) >> 24);
        Assert.InRange(At(22) >> 24, 100u, 220u);
        Assert.True(((At(22) >> 8) & 0xFF) <= Math.Max((At(22) >> 16) & 0xFF, At(22) & 0xFF), $"{At(22):X8} 還偏綠");
        Assert.Equal(pink, At(16));
        Assert.Equal(leaf, At(32));
        Assert.Equal(yellow, At(45));
        Assert.Equal(yellow, At(51)); // 緊貼綠幕的黃色也不變透明
    }

    [Fact]
    public void 白底_主體裡的白色不動()
    {
        const int n = 64;
        var px = new uint[n * n];
        var mask = new byte[n * n];
        Array.Fill(px, 0xFFFFFFFFu);
        for (var y = 12; y < 52; y++)
        for (var x = 12; x < 52; x++) mask[y * n + x] = 255;
        Assert.Equal(0xFFFFFFFFu, Cutout.Apply(px, mask, n, n)[30 * n + 30]);
    }

    [Fact]
    public void 推論失敗_圖層原封不動()
    {
        var (session, layer) = TwoCircles();
        using (session)
        {
            var before = Read(session, layer);
            Assert.Throws<InvalidOperationException>(() => BackgroundRemovalCommand.Run(session, layer,
                (_, _, _, _) => throw new InvalidOperationException("壞了")));
            Assert.Equal(before, Read(session, layer));
            Assert.False(session.History.CanUndo);
        }
    }

    private sealed class Server(byte[] body) : HttpMessageHandler
    {
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken ct) =>
            new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(Send(request, ct));
    }

    [Fact]
    public void 下載模型_雜湊不對就不留檔案()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"model_{Guid.NewGuid():N}");
        var path = Path.Combine(dir, "m.onnx");
        var body = RandomNumberGenerator.GetBytes(300_000);
        var sha = Convert.ToHexString(SHA256.HashData(body));
        try
        {
            using var truncated = new HttpClient(new Server(body[..1000]));
            Assert.Throws<InvalidDataException>(() =>
                SubjectModel.Download(truncated, "http://x/", path, body.Length, sha, null, default));
            Assert.Empty(Directory.GetFiles(dir));

            using var good = new HttpClient(new Server(body));
            SubjectModel.Download(good, "http://x/", path, body.Length, sha, null, default);
            Assert.Equal(body, File.ReadAllBytes(path));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
