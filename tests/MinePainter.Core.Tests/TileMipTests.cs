using MinePainter.Core.Tiles;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>每格自帶的縮小版：數值照定義、寫過就更新、復原與共用時沿用。</summary>
public unsafe class TileMipTests
{
    private static void FillRandom(Tile tile, int seed)
    {
        var random = new Random(seed);
        var pixels = (uint*)tile.Pixels;
        for (var i = 0; i < Tile.Size * Tile.Size; i++)
        {
            var a = (uint)random.Next(256);
            uint Channel() => (uint)random.Next((int)a + 1); // premul：顏色不超過 alpha
            pixels[i] = a << 24 | Channel() << 16 | Channel() << 8 | Channel();
        }
    }

    /// <summary>照定義算：上一階的 2×2 逐通道平均、四捨五入。</summary>
    private static uint[] HalveByDefinition(uint[] src, int size)
    {
        var dst = new uint[size * size];
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        for (var shift = 0; shift < 32; shift += 8)
        {
            uint At(int dx, int dy) => (src[(2 * y + dy) * size * 2 + 2 * x + dx] >> shift) & 0xFF;
            dst[y * size + x] |= (At(0, 0) + At(1, 0) + At(0, 1) + At(1, 1) + 2) / 4 << shift;
        }
        return dst;
    }

    private static uint[] Read(IntPtr pixels, int size) => new ReadOnlySpan<uint>((void*)pixels, size * size).ToArray();

    [Fact]
    public void 三階都是上一階的2x2平均()
    {
        using var pool = new TilePool();
        var tile = Tile.Rent(pool);
        FillRandom(tile, 7);

        var expected = Read(tile.Pixels, Tile.Size);
        for (var level = 1; level <= TileMip.MaxLevel; level++)
        {
            expected = HalveByDefinition(expected, TileMip.Size(level));
            Assert.Equal(expected, Read(TileMip.Get(tile, level), TileMip.Size(level)));
        }
        tile.Release();
    }

    [Fact]
    public void 沒有向量指令的機器算出來一樣()
    {
        using var pool = new TilePool();
        var tile = Tile.Rent(pool);
        FillRandom(tile, 8);
        var scalar = new uint[128 * 128];
        fixed (uint* dst = scalar) TileMip.Halve((uint*)tile.Pixels, dst, 128, vectorized: false);

        Assert.Equal(scalar, Read(TileMip.Get(tile, 1), 128));
        tile.Release();
    }

    [Fact]
    public void 寫過就更新_復原放回來的格直接沿用()
    {
        using var surface = new TileSurface();
        surface.Fill(new SKRectI(0, 0, 256, 256), SKColors.Red);
        var red = surface.GetTileForRead(new TileIndex(0, 0))!;
        var mips = TileMip.Get(red, 3);
        Assert.Equal(0xFFFF0000u, *(uint*)mips);

        using var before = surface.Snapshot();
        surface.Fill(new SKRectI(0, 0, 200, 200), SKColors.Blue); // 共用中：換成新的一格
        Assert.Equal(0xFF0000FFu, *(uint*)TileMip.Get(surface.GetTileForRead(new TileIndex(0, 0))!, 3));
        surface.Fill(new SKRectI(0, 0, 200, 200), SKColors.Lime); // 獨佔：就地寫
        Assert.Equal(0xFF00FF00u, *(uint*)TileMip.Get(surface.GetTileForRead(new TileIndex(0, 0))!, 3));

        surface.RestoreTile(new TileIndex(0, 0), before.GetTile(new TileIndex(0, 0)));
        Assert.Equal(mips, TileMip.Get(surface.GetTileForRead(new TileIndex(0, 0))!, 3));
        Assert.Equal(0xFFFF0000u, *(uint*)mips);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void 拼成一塊_位置對_缺的格透明_畫布外的負座標也行(int level)
    {
        using var surface = new TileSurface();
        var span = 1 << level;
        var size = TileMip.Size(level);
        // 左上那一塊（座標全是負的）只有兩格有內容
        surface.Fill(new TileIndex(-span, -span).ToPixelRect(), SKColors.Red);
        surface.Fill(new TileIndex(-1, -1).ToPixelRect(), SKColors.Blue);
        TileMip.EnsureMany(surface.Tiles.Values.ToList());

        var block = new uint[Tile.Size * Tile.Size];
        Array.Fill(block, 0xDEADBEEFu); // 暫存是借來的，裡面有上一個人的東西
        fixed (uint* dst = block) Assert.True(TileMip.AssembleBlock(surface, level, -1, -1, (IntPtr)dst));

        for (var y = 0; y < Tile.Size; y++)
        for (var x = 0; x < Tile.Size; x++)
        {
            var expected = x < size && y < size ? 0xFFFF0000u
                : x >= Tile.Size - size && y >= Tile.Size - size ? 0xFF0000FFu : 0u;
            Assert.Equal(expected, block[y * Tile.Size + x]);
        }
        fixed (uint* dst = block) Assert.False(TileMip.AssembleBlock(surface, level, 5, 5, (IntPtr)dst));
    }
}
