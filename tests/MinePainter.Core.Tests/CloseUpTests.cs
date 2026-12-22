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

    private static byte[] Run(byte[][] views, float light, CloseUp.Look look)
    {
        var rgb = new float[N * N * 3];
        Array.Fill(rgb, light);
        return CloseUp.Apply(views, rgb, N, N, N, 3, look);
    }

    [Fact]
    public void 外框線圍住的爭議補滿_真的空隙和外面不補()
    {
        (int, int, int, int, byte) body = (60, 60, 200, 220, 255), gap = (120, 180, 140, 200, 0);
        // 身體上方一頂白帽子：第一輪一次看不到、一次看得到；放大後只有外框清楚，裡面半信半疑
        var gammas = new List<float>();
        var close = Mask(body, gap, (100, 40, 130, 60, 255), (103, 43, 127, 60, 100));
        var result = Run([Mask(body, gap), Mask(body, gap, (100, 40, 130, 60, 255))], 0.9f, (tile, gamma) =>
        {
            gammas.Add(gamma);
            return [Crop(close, tile), Crop(close, tile)];
        });

        Assert.Equal([2.2f], gammas); // 亮的地方要調暗看
        for (var y = 44; y < 60; y++) Assert.Equal(255, result[y * N + 115]);
        Assert.Equal(0, result[190 * N + 130]);
        Assert.Equal(0, result[50 * N + 90]);
    }

    [Fact]
    public void 沒有爭議或爭議太大都不放大看()
    {
        CloseUp.Look never = (_, _) => throw new InvalidOperationException("不該放大看");
        var body = Mask((60, 60, 200, 200, 255));
        Assert.Equal(body, Run([body, body], 0.5f, never));
        Assert.All(Run([new byte[N * N], new byte[N * N]], 0.5f, never), m => Assert.Equal(0, m));
        Run([body, Mask((60, 60, 200, 200, 255), (200, 60, 250, 200, 255))], 0.5f, never);
    }
}
