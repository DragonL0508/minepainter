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
                Assert.Equal(52, w);
                corner = px[0]; // 外接框的角落在圓形選取之外
                return FakeSegmenter.WhiteIsBackground(px, w, h, ct);
            }, SelectionMask.FromPath(path, session.Document.Bounds)));

            Assert.Equal(0xFFFFFFFFu, corner);
            var after = Read(session, layer);
            Assert.Equal(255u, after[64 * Side + 32] >> 24);
            Assert.Equal(0u, after[64 * Side + 96]); // 選取外的另一個圓清掉
        }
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
