using System.Runtime.InteropServices;
using MinePainter.Core.Tiles;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>重取樣分給所有核心算：快歸快，結果要跟一格一格照順序畫的逐位元相同。</summary>
public class TileStampTests
{
    /// <summary>每個像素都不一樣、含半透明的圖：取樣錯一格或邊緣混錯都看得出來。</summary>
    private static SKImage Pattern(int width, int height)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
            bitmap.SetPixel(x, y, new SKColor((byte)(x * 7), (byte)(y * 5), (byte)(x ^ y), (byte)(128 + (x + y) % 128)));
        return SKImage.FromBitmap(bitmap);
    }

    /// <summary>對照組：這一格單獨開一張畫布，照順序畫。</summary>
    private static byte[] DrawAlone(TileIndex idx, Tile? under, Action<SKCanvas> draw)
    {
        using var tile = new SKBitmap(Tile.Info);
        tile.Erase(SKColors.Transparent);
        if (under != null) Marshal.Copy(under.PixelSpan.ToArray(), 0, tile.GetPixels(), Tile.BytesPerTile);
        using var canvas = new SKCanvas(tile);
        var rect = idx.ToPixelRect();
        canvas.Translate(-rect.Left, -rect.Top);
        draw(canvas);
        canvas.Flush();
        return tile.GetPixelSpan().ToArray();
    }

    [Theory]
    [InlineData("縮小")]
    [InlineData("放大")]
    [InlineData("旋轉")]
    [InlineData("透視")]
    public void 多核心算的結果與逐格照順序畫逐位元相同(string kind)
    {
        using var source = Pattern(900, 700);
        var matrix = kind switch
        {
            "縮小" => SKMatrix.CreateScaleTranslation(0.37f, 0.37f, -130.5f, 88.25f),
            "放大" => SKMatrix.CreateScaleTranslation(1.6f, 1.6f, -300f, 12f),
            "旋轉" => SKMatrix.CreateRotationDegrees(33f, 450f, 350f),
            _ => new SKMatrix(1f, .1f, 20f, .05f, .9f, 10f, .0004f, .0002f, 1f),
        };
        var rect = SKRectI.Ceiling(matrix.MapRect(new SKRect(0, 0, 900, 700)));
        rect.Inflate(2, 2);

        void Draw(SKCanvas canvas)
        {
            using var paint = new SKPaint { FilterQuality = SKFilterQuality.High, IsAntialias = true };
            var m = matrix;
            canvas.Concat(ref m);
            canvas.DrawImage(source, 0, 0, paint);
        }

        using var surface = new TileSurface();
        TileStamp.Render(source, rect, Draw).LandOn(surface);

        var painted = 0;
        foreach (var idx in TileIndex.CoveringRect(rect))
        {
            var expected = DrawAlone(idx, under: null, Draw);
            var tile = surface.GetTileForRead(idx);
            if (tile == null)
            {
                Assert.True(expected.All(b => b == 0), $"{kind}：{idx} 應該有內容，卻整格不見了");
                continue;
            }
            painted++;
            Assert.True(tile.PixelSpan.SequenceEqual(expected), $"{kind}：{idx} 與照順序畫的不一樣");
        }
        Assert.True(painted >= 4, $"{kind}：只畫了 {painted} 格，這個測試沒有測到東西");
        Assert.Equal(painted, surface.TileCount); // 全透明的格子不留空殼
    }

    [Fact]
    public void 疊在既有內容上_沒蓋到的地方原封不動()
    {
        using var surface = new TileSurface();
        surface.Fill(new SKRectI(0, 0, 600, 300), SKColors.Blue);
        using var source = Pattern(300, 200);
        var rect = new SKRectI(200, 50, 500, 250);

        void Draw(SKCanvas canvas) => canvas.DrawImage(source, rect.Left, rect.Top);

        using var under = surface.Snapshot(rect);
        var stamp = TileStamp.Render(source, rect, Draw, under);
        Assert.Equal(SKColors.Blue, PixelAt(surface, 260, 60)); // 還沒落地，原本的表面不能先變

        stamp.LandOn(surface);

        foreach (var idx in TileIndex.CoveringRect(rect))
            Assert.True(surface.GetTileForRead(idx)!.PixelSpan.SequenceEqual(DrawAlone(idx, under.GetTile(idx), Draw)),
                $"{idx} 與直接畫在原本內容上的不一樣");
        Assert.Equal(SKColors.Blue, PixelAt(surface, 20, 20));
        Assert.Equal(SKColors.Blue, PixelAt(surface, 590, 290));
    }

    [Fact]
    public void 沒縮放的照抄_跟照順序畫的逐位元相同()
    {
        // 由左到右：全不透明（照抄）、全透明（那一格原封不動）、什麼 alpha 都有（真的混合）
        using var bitmap = new SKBitmap(new SKImageInfo(1200, 700, SKColorType.Bgra8888, SKAlphaType.Premul));
        for (var y = 0; y < 700; y++)
        for (var x = 0; x < 1200; x++)
            bitmap.SetPixel(x, y, new SKColor((byte)(x * 7), (byte)(y * 5), (byte)(x ^ y),
                x < 400 ? (byte)255 : x < 900 ? (byte)0 : (byte)(x + y)));
        using var source = SKImage.FromBitmap(bitmap);
        using var pixels = bitmap.PeekPixels();
        var at = new SKPointI(-130, 88);
        var rect = SKRectI.Create(at.X, at.Y, 1200, 700);
        void Draw(SKCanvas canvas) => canvas.DrawImage(source, at.X, at.Y);

        // 上面兩列格子底下有東西（半透明的），第三列是空的
        using var surface = new TileSurface();
        surface.Fill(new SKRectI(-300, 0, 1200, 400), new SKColor(200, 120, 40, 150));
        using var under = surface.Snapshot(rect);

        TileStamp.Copy(pixels, at, under, Draw).LandOn(surface);

        foreach (var idx in TileIndex.CoveringRect(rect))
        {
            var expected = DrawAlone(idx, under.GetTile(idx), Draw);
            var tile = surface.GetTileForRead(idx);
            Assert.True(tile?.PixelSpan.SequenceEqual(expected) ?? expected.All(b => b == 0), $"{idx} 與照順序畫的不一樣");
        }
        Assert.Same(under.GetTile(new TileIndex(2, 1)), surface.GetTileForRead(new TileIndex(2, 1))); // 沒東西疊上來：同一格放回去
        Assert.Null(surface.GetTileForRead(new TileIndex(2, 2))); // 全透明的格子不留空殼
    }

    [Fact]
    public void 中途喊停就停_不會交出半成品()
    {
        using var source = Pattern(64, 64);
        using var cancel = new CancellationTokenSource();

        Assert.ThrowsAny<OperationCanceledException>(() => TileStamp.Render(source, new SKRectI(0, 0, 2048, 2048),
            canvas =>
            {
                cancel.Cancel();
                canvas.Clear(SKColors.Red);
            }, cancel: cancel.Token));
    }

    [Fact]
    public void 給了記憶體上限_裝不下就停手_沒給就照算()
    {
        // 拖著把手放大沒有上限，要擋；開檔重建存好的內容不能擋，不然換一台記憶體少的電腦整份檔案都打不開
        using var source = Pattern(64, 64);
        var rect = new SKRectI(0, 0, 2048, 2048);
        static void Draw(SKCanvas canvas) => canvas.Clear(SKColors.Red);

        Assert.Throws<InsufficientMemoryException>(() =>
            TileStamp.Render(source, rect, Draw, budgetBytes: 10L * Tile.BytesPerTile));
        using var surface = new TileSurface();
        TileStamp.Render(source, rect, Draw).LandOn(surface);
        Assert.Equal(64, surface.TileCount);
    }

    private static SKColor PixelAt(TileSurface surface, int x, int y)
    {
        var idx = TileIndex.FromPixel(x, y);
        var rect = idx.ToPixelRect();
        using var pixmap = surface.GetTileForRead(idx)!.AsPixmap();
        return pixmap.GetPixelColor(x - rect.Left, y - rect.Top);
    }
}
