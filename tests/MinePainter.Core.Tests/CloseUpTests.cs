using MinePainter.Core.AI;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>去背第二輪：小範圍的爭議放大再看（使用者 2026-12-22 回報白帽子和髮尾被去掉）。</summary>
public class CloseUpTests
{
    private const int N = 256;

    private static byte[] Mask(params (int X0, int Y0, int X1, int Y1, byte Value)[] rects)
    {
        var mask = new byte[N * N];
        foreach (var (x0, y0, x1, y1, value) in rects)
            for (var y = y0; y < y1; y++) mask.AsSpan(y * N + x0, x1 - x0).Fill(value);
        return mask;
    }

    private static byte[] Crop(byte[] mask, SKRectI tile)
    {
        var crop = new byte[tile.Width * tile.Height];
        for (var y = 0; y < tile.Height; y++)
            mask.AsSpan((tile.Top + y) * N + tile.Left, tile.Width).CopyTo(crop.AsSpan(y * tile.Width));
        return crop;
    }

    /// <summary>白底，身體是深色，上面一頂只靠灰線跟背景分開的白帽子（100..130 × 40..60）。</summary>
    private static float[] Picture()
    {
        var gray = Mask((0, 0, N, N, 250), (100, 40, 130, 60, 150), (102, 42, 128, 60, 250), (60, 60, 200, 220, 60), (120, 180, 140, 200, 250));
        var rgb = new float[N * N * 3];
        for (var i = 0; i < rgb.Length; i++) rgb[i] = gray[i % (N * N)] / 255f;
        return rgb;
    }

    private static byte[] Run(byte[][] views, CloseUp.Look look) => CloseUp.Apply(views, Picture(), N, N, N, 3, look);

    private static readonly (int, int, int, int, byte) Body = (60, 60, 200, 220, 255), Gap = (120, 180, 140, 200, 0);

    /// <summary>第一輪只看到左半頂（或只有一次看到），放大後看得到整頂但沒把握：要整頂留下，邊界落在灰線上。</summary>
    [Theory]
    [InlineData(100, 130, 0)]   // 一次看不到、一次看得到
    [InlineData(100, 115, 60)]  // 右半頂每次都沒什麼感覺
    public void 線稿圍住的帽子整頂留下_真的空隙不補(int seenFrom, int seenTo, byte rest)
    {
        var gammas = new List<float>();
        var close = Mask(Body, Gap, (100, 40, 130, 60, 160));
        var second = Mask(Body, Gap, (100, 40, 130, 60, rest), (seenFrom, 40, seenTo, 60, 255));
        var result = Run([Mask(Body, Gap), second], (tile, gamma) =>
        {
            gammas.Add(gamma);
            return [Crop(close, tile), Crop(close, tile)];
        });

        Assert.Equal([2.2f], gammas); // 亮的地方要調暗看
        for (var y = 42; y < 60; y++)
        for (var x = 102; x < 128; x++) Assert.Equal(255, result[y * N + x]);
        Assert.Equal(0, result[190 * N + 130]);
        Assert.Equal(0, result[50 * N + 95]);
        Assert.Equal(0, result[50 * N + 135]);
    }

    /// <summary>放大後冒出來、大半懸在主體外面的東西（背景的電線）不要。</summary>
    [Fact]
    public void 懸在外面的東西不收()
    {
        var hat = ((int, int, int, int, byte))(100, 40, 130, 60, 255);
        var close = Mask(Body, Gap, hat, (200, 100, 240, 106, 255));
        var result = Run([Mask(Body, Gap), Mask(Body, Gap, hat)], (tile, _) => [Crop(close, tile)]);
        Assert.Equal(255, result[50 * N + 115]);
        Assert.Equal(0, result[103 * N + 225]);
    }

    [Fact]
    public void 沒有爭議或爭議太大都不放大看()
    {
        CloseUp.Look never = (_, _) => throw new InvalidOperationException("不該放大看");
        var body = Mask((60, 60, 200, 200, 255));
        Assert.Equal(body, Run([body, body], never));
        Assert.All(Run([new byte[N * N], new byte[N * N]], never), m => Assert.Equal(0, m));
        Run([body, Mask((60, 60, 200, 200, 255), (200, 60, 250, 200, 255))], never);
    }
}
