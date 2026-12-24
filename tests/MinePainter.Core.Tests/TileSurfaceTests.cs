using System.Runtime.InteropServices;
using MinePainter.Core.Tiles;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

public class TileSurfaceTests
{
    [Fact]
    public void GetTileForWrite_CreatesZeroedTile()
    {
        using var surface = new TileSurface();
        var tile = surface.GetTileForWrite(new TileIndex(0, 0));
        Assert.True(tile.IsBlank());
        Assert.Equal(1, surface.TileCount);
    }

    [Fact]
    public void GetTileForRead_MissingTile_ReturnsNull()
    {
        using var surface = new TileSurface();
        Assert.Null(surface.GetTileForRead(new TileIndex(3, 5)));
    }

    [Fact]
    public void Snapshot_IsIsolatedFromLaterWrites()
    {
        using var surface = new TileSurface();
        var idx = new TileIndex(0, 0);

        var tile = surface.GetTileForWrite(idx);
        tile.PixelSpan[0] = 0xAB;

        using var snapshot = surface.Snapshot();

        // 快照後再寫：COW 應該讓快照看不到新值
        var tile2 = surface.GetTileForWrite(idx);
        tile2.PixelSpan[0] = 0xCD;

        Assert.Equal(0xAB, snapshot.GetTile(idx)!.PixelSpan[0]);
        Assert.Equal(0xCD, surface.GetTileForRead(idx)!.PixelSpan[0]);
    }

    [Fact]
    public void Snapshot_SharesUntilWrite()
    {
        using var surface = new TileSurface();
        var idx = new TileIndex(0, 0);
        var tile = surface.GetTileForWrite(idx);

        using var snapshot = surface.Snapshot();
        // 未寫入前：同一塊記憶體（AddRef 即快照，零拷貝）
        Assert.Same(tile, snapshot.GetTile(idx));
        Assert.True(tile.IsShared);
    }

    [Fact]
    public void SnapshotDispose_ReleasesTiles()
    {
        using var surface = new TileSurface();
        var idx = new TileIndex(0, 0);
        var tile = surface.GetTileForWrite(idx);

        var snapshot = surface.Snapshot();
        Assert.True(tile.IsShared);
        snapshot.Dispose();
        Assert.False(tile.IsShared);
        Assert.True(tile.IsAlive);
    }

    [Fact]
    public void RestoreTile_SwapsContent()
    {
        using var surface = new TileSurface();
        var idx = new TileIndex(0, 0);

        surface.GetTileForWrite(idx).PixelSpan[0] = 1;
        using var before = surface.Snapshot();

        surface.GetTileForWrite(idx).PixelSpan[0] = 2;
        Assert.Equal(2, surface.GetTileForRead(idx)!.PixelSpan[0]);

        surface.RestoreTile(idx, before.GetTile(idx));
        Assert.Equal(1, surface.GetTileForRead(idx)!.PixelSpan[0]);
    }

    [Fact]
    public void ContentBounds_TileGranular()
    {
        using var surface = new TileSurface();
        Assert.True(surface.ContentBounds.IsEmpty);

        surface.GetTileForWrite(new TileIndex(1, 2));
        surface.GetTileForWrite(new TileIndex(3, 4));

        Assert.Equal(new SKRectI(256, 512, 1024, 1280), surface.ContentBounds);
    }

    [Fact]
    public void Fill_WritesPremultipliedPixels()
    {
        using var surface = new TileSurface();
        // 50% 透明的純紅
        surface.Fill(new SKRectI(0, 0, 10, 10), new SKColor(255, 0, 0, 128));

        var span = surface.GetTileForRead(new TileIndex(0, 0))!.PixelSpan;
        // BGRA 記憶體序：B=0, G=0, R=premul(255*128/255)=128, A=128
        Assert.Equal(0, span[0]);
        Assert.Equal(0, span[1]);
        Assert.Equal(128, span[2]);
        Assert.Equal(128, span[3]);
    }

    [Fact]
    public void CopyFrom_RoundTripsPixels()
    {
        var info = new SKImageInfo(300, 300, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var bmp = new SKBitmap(info);
        using (var c = new SKCanvas(bmp)) c.Clear(new SKColor(10, 20, 30));

        using var surface = new TileSurface();
        using (var pixmap = bmp.PeekPixels())
            surface.CopyFrom(pixmap, SKPointI.Empty);

        // 300×300 跨 2×2 個 tile
        Assert.Equal(4, surface.TileCount);

        // 抽查一個跨 tile 邊界的像素 (299, 299) → tile(1,1) 內 (43, 43)
        var tile = surface.GetTileForRead(new TileIndex(1, 1))!;
        var offset = (43 * Tile.Size + 43) * 4;
        var span = tile.PixelSpan;
        Assert.Equal(30, span[offset + 0]); // B
        Assert.Equal(20, span[offset + 1]); // G
        Assert.Equal(10, span[offset + 2]); // R
    }

    [Fact]
    public void 共用的格_誰先寫誰才分家()
    {
        using var a = new TileSurface();
        using var b = new TileSurface();
        var idx = new TileIndex(-1, 2);
        a.GetTileForWrite(idx).PixelSpan[7] = 0x11;
        var version = a.GetTileForRead(idx)!.Version;

        b.RestoreTile(idx, a.GetTileForRead(idx));
        Assert.Same(a.GetTileForRead(idx), b.GetTileForRead(idx));
        Assert.Equal(version, a.GetTileForRead(idx)!.Version); // 內容沒變就不換號，別讓原主人的貼圖重傳

        b.GetTileForWrite(idx).PixelSpan[7] = 0x22;
        Assert.Equal(0x11, a.GetTileForRead(idx)!.PixelSpan[7]);
        Assert.Equal(0x22, b.GetTileForRead(idx)!.PixelSpan[7]);
    }

    [Fact]
    public void 整格覆寫_不動到握著舊內容的快照()
    {
        using var surface = new TileSurface();
        var idx = new TileIndex(0, 0);
        surface.GetTileForWrite(idx).PixelSpan.Fill(0x33);
        using var snapshot = surface.Snapshot();
        var before = surface.GetTileForRead(idx)!.Version;

        var tile = surface.GetTileForOverwrite(idx);
        tile.PixelSpan.Fill(0x44);

        Assert.Equal(0x33, snapshot.GetTile(idx)!.PixelSpan[0]);
        Assert.Equal(0x44, surface.GetTileForRead(idx)!.PixelSpan[0]);
        Assert.NotEqual(before, surface.GetTileForRead(idx)!.Version); // 顯示端靠它重傳
        Assert.False(tile.IsShared);
    }

    [Fact]
    public void 純色底_整格共用一份像素_畫了才分家()
    {
        var pool = new TilePool();
        using (var surface = new TileSurface(pool))
        {
            surface.Fill(new SKRectI(0, 0, 8 * Tile.Size + 10, 4 * Tile.Size), SKColors.White);
            Assert.Equal(9 * 4, surface.TileCount);
            Assert.Equal(1 + 4, pool.RentedCount); // 32 格共用一份，只有右緣沒滿的 4 格各自一份

            surface.GetTileForWrite(new TileIndex(3, 1)).PixelSpan[0] = 0;
            Assert.Equal(255, surface.GetTileForRead(new TileIndex(4, 1))!.PixelSpan[0]);
        }
        Assert.Equal(0, pool.RentedCount); // 引用有借有還
    }

    [Fact]
    public unsafe void 整塊搬進搬出_跨格與負座標都逐像素相同()
    {
        const int w = 1700, h = 1300; // 夠多格，走平行那條路
        var source = new uint[w * h];
        for (var i = 0; i < source.Length; i++) source[i] = (uint)i * 2654435761u | 0xFF000000u;

        using var surface = new TileSurface();
        var at = new SKPointI(-300, -77);
        fixed (uint* p = source)
        {
            using var pixmap = new SKPixmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul), (IntPtr)p, w * 4);
            surface.CopyFrom(pixmap, at);
        }

        // 讀比寫進去大一圈的範圍：多出來的部分要是 0，不能是目的緩衝原本的垃圾
        var rect = new SKRectI(at.X - 5, at.Y - 600, at.X + w + 9, at.Y + h + 3);
        var read = new uint[rect.Width * rect.Height];
        Array.Fill(read, 0xDEADBEEFu);
        fixed (uint* p = read) surface.CopyTo(rect, (IntPtr)p, rect.Width * 4);

        for (var y = 0; y < rect.Height; y++)
        for (var x = 0; x < rect.Width; x++)
        {
            int sx = x - 5, sy = y - 600;
            var expected = sx >= 0 && sy >= 0 && sx < w && sy < h ? source[sy * w + sx] : 0u;
            if (read[y * rect.Width + x] != expected)
                Assert.Fail($"({sx},{sy}) 應為 {expected:X8}，讀到 {read[y * rect.Width + x]:X8}");
        }
    }

    [Fact]
    public void 匯入全透明的像素_蓋掉舊內容但不留下空格子()
    {
        using var surface = new TileSurface();
        surface.Fill(new SKRectI(256, 0, 768, 256), SKColors.Red); // 第 1、2 格有內容
        using var blank = new SKBitmap(new SKImageInfo(610, 300, SKColorType.Bgra8888, SKAlphaType.Premul));
        blank.Erase(SKColors.Transparent);
        using (var pixmap = blank.PeekPixels()) surface.CopyFrom(pixmap, SKPointI.Empty);

        // 第 1 格整格被蓋掉，不留空殼；第 2 格只蓋到左邊 98 px，右邊原本的要留著；本來就沒內容的格子不建
        Assert.Equal(new TileIndex(2, 0), Assert.Single(surface.Tiles.Keys));
        var row = MemoryMarshal.Cast<byte, uint>(surface.GetTileForRead(new TileIndex(2, 0))!.PixelSpan);
        Assert.Equal((0u, 0xFFFF0000u), (row[97], row[98]));
    }

    [Fact]
    public void 分工做事_有一份失敗要丟出來()
    {
        var done = 0;
        Assert.Throws<InvalidOperationException>(() => Compositing.CompositeWorkers.Run(100, i =>
        {
            if (i == 37) throw new InvalidOperationException();
            Interlocked.Increment(ref done);
        }));
        Assert.Equal(99, done); // 其餘照做完：回來之後不會還有人在寫
    }
}
