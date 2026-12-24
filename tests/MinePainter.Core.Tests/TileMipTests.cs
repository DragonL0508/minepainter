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

    [Fact]
    public void 一次備齊很多格_只重算過期的()
    {
        using var surface = new TileSurface();
        for (var x = 0; x < 12; x++) FillRandom(surface.GetTileForWrite(new TileIndex(x, 0)), x);
        Assert.Equal(12, TileMip.EnsureMany(surface.Tiles.Values.ToList()));
        Assert.Equal(0, TileMip.EnsureMany(surface.Tiles.Values.ToList()));
        surface.GetTileForWrite(new TileIndex(3, 0));
        Assert.Equal(1, TileMip.EnsureMany(surface.Tiles.Values.ToList()));
    }

    [Theory]
    [InlineData(0, 2, 1)] // 影像的右下角：塊有一半在影像外
    [InlineData(1, 1, 0)]
    [InlineData(2, 0, 0)]
    [InlineData(3, 0, 0)] // 整張影像還不到一塊
    public void 從連續的影像拼_跟照定義縮一樣_影像外重複最外圈(int level, int blockX, int blockY)
    {
        const int width = 701, height = 467, stride = 704;
        var random = new Random(9);
        var image = new uint[stride * height];
        for (var i = 0; i < image.Length; i++)
            image[i] = i % stride < width ? (uint)random.Next() | 0xFF000000u : 0xDEADBEEFu; // 每列尾巴的空隙不是影像

        var size = Tile.Size << level;
        var expected = new uint[size * size];
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
            expected[y * size + x] = image[Math.Min(blockY * size + y, height - 1) * stride + Math.Min(blockX * size + x, width - 1)];
        for (var half = size / 2; half >= Tile.Size; half /= 2) expected = HalveByDefinition(expected, half);

        var block = new uint[Tile.Size * Tile.Size];
        fixed (uint* src = image)
        fixed (uint* dst = block)
        {
            using var pixels = new SKPixmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque),
                (IntPtr)src, stride * 4);
            TileMip.AssembleBlock(pixels, level, blockX, blockY, (IntPtr)dst);
        }
        Assert.Equal(expected, block);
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

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void 讀成一塊_跟一個一個像素查一樣_缺的格透明_負座標也行(int level)
    {
        using var surface = new TileSurface();
        foreach (var cell in new TileIndex[] { new(-2, -1), new(-1, 0), new(0, 0), new(1, 1) })
            FillRandom(surface.GetTileForWrite(cell), 100 + cell.X * 10 + cell.Y);
        using var tiles = surface.Snapshot();
        var size = TileMip.Size(level);
        var rect = new SKRectI(-size - size / 2, -7, size + 5, size + size / 3);

        var pixels = TileMip.Read(tiles, level, rect);

        var expected = new uint[rect.Width * rect.Height];
        for (var i = 0; i < expected.Length; i++)
        {
            int x = rect.Left + i % rect.Width, y = rect.Top + i / rect.Width;
            var cell = new TileIndex((int)Math.Floor(x / (double)size), (int)Math.Floor(y / (double)size));
            if (surface.GetTileForRead(cell) is { } tile)
                expected[i] = ((uint*)TileMip.Get(tile, level))[(y - cell.Y * size) * size + x - cell.X * size];
        }
        Assert.Equal(expected, pixels);
        Assert.Empty(TileMip.Read(tiles, level, SKRectI.Empty));
    }
}
