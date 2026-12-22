using MinePainter.Core.AI;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>去背遮罩不准留下一塊一塊的半透明（使用者 2026-12-22 回報）。</summary>
public class MaskCleanupTests
{
    private const int N = 256;

    private static void Fill(byte[] mask, int x0, int y0, int x1, int y1, byte value)
    {
        for (var y = y0; y < y1; y++) mask.AsSpan(y * N + x0, x1 - x0).Fill(value);
    }

    [Fact]
    public void 大片半透明整塊決定_窄軟邊和有把握的小物件保留()
    {
        var mask = new byte[N * N];
        Fill(mask, 60, 60, 160, 160, 255);  // 主體
        Fill(mask, 56, 60, 60, 160, 120);   // 4 格寬的軟邊（毛髮）
        Fill(mask, 160, 60, 220, 100, 70);  // 沒把握、偏背景的一大片
        Fill(mask, 90, 90, 130, 130, 180);  // 主體裡沒把握的一大片
        Fill(mask, 200, 200, 230, 230, 60); // 遠處的淡影
        Fill(mask, 20, 20, 30, 30, 255);    // 小但很確定的配件
        Fill(mask, 20, 200, 23, 203, 200);  // 雜點

        var clean = MaskCleanup.Apply(mask, N, N);
        byte At(int x, int y) => clean[y * N + x];
        Assert.Equal(255, At(75, 75));
        Assert.Equal(120, At(57, 130));
        Assert.Equal(0, At(200, 80));
        Assert.Equal(255, At(110, 110));
        Assert.Equal(0, At(215, 215));
        Assert.Equal(255, At(25, 25));
        Assert.Equal(0, At(21, 201));
    }

    /// <summary>過曝天空前的白帽子：帽緣十幾格寬、模型只給六七成把握，不能留成半透明。</summary>
    [Fact]
    public void 貼著輪廓的十幾格寬半透明要變實心()
    {
        var mask = new byte[N * N];
        Fill(mask, 60, 60, 160, 160, 255);
        Fill(mask, 160, 60, 172, 160, 170);

        var clean = MaskCleanup.Apply(mask, N, N);
        for (var x = 150; x < 168; x++) Assert.Equal(255, clean[110 * N + x]);
        Assert.Equal(0, clean[110 * N + 180]);
    }

    [Fact]
    public void 全空和全滿都不動()
    {
        Assert.All(MaskCleanup.Apply(new byte[N * N], N, N), m => Assert.Equal(0, m));
        var full = new byte[N * N];
        Array.Fill(full, (byte)255);
        Assert.All(MaskCleanup.Apply(full, N, N), m => Assert.Equal(255, m));
    }
}
