using MinePainter.Core.Compositing;
using SkiaSharp;

namespace MinePainter.Core.Tiles;

/// <summary>
/// 把表面上的一塊抄成一張影像，照遮罩裁過（遮罩外透明）：複製、提起選取、Alt 拖曳複製共用。
/// 一格一格平行做：遮罩整格滿的直接搬、沒有遮罩的留白，只有邊界那幾格才逐像素相乘。
/// </summary>
internal static class MaskedCopy
{
    private static readonly SKImageInfo CoverageInfo =
        new(MaskTile.Size, MaskTile.Size, SKColorType.Alpha8, SKAlphaType.Premul);

    /// <summary>
    /// 回傳不可變的點陣圖（可以直接共用，見 <see cref="SharedPixels"/>）；記憶體不夠回 null。
    /// </summary>
    /// <param name="offset">表面在文件上的位移。</param>
    /// <param name="bounds">要抄的範圍（doc 座標）。</param>
    /// <param name="mask">doc 座標；null＝不裁。</param>
    /// <param name="locked">來源是使用中的圖層、呼叫端握著 Document.SyncRoot：這時只能請合成執行緒幫忙。</param>
    public static unsafe SKBitmap? Render(TileSurface source, SKPointI offset, SKRectI bounds, MaskSurface? mask,
        bool locked = false)
    {
        var result = new SKBitmap();
        if (!result.TryAllocPixels(new SKImageInfo(bounds.Width, bounds.Height, SKColorType.Bgra8888, SKAlphaType.Premul)))
        {
            result.Dispose();
            return null;
        }

        var pixels = result.GetPixels();
        var stride = result.RowBytes;
        var cells = TileIndex.CoveringRect(bounds).ToArray();
        if (locked) CompositeWorkers.Run(cells.Length, CopyCell);
        else Parallel.For(0, cells.Length, TileStamp.BackgroundCores(), CopyCell);
        result.SetImmutable();
        return result;

        void CopyCell(int i)
        {
            var part = SKRectI.Intersect(cells[i].ToPixelRect(), bounds);
            var to = pixels + (nint)(part.Top - bounds.Top) * stride + (part.Left - bounds.Left) * 4;
            var cover = mask?.GetForRead(cells[i]);
            if (mask != null && cover == null)
            {
                for (var y = 0; y < part.Height; y++) new Span<uint>((void*)(to + (nint)y * stride), part.Width).Clear();
                return;
            }

            var inSource = part;
            inSource.Offset(-offset.X, -offset.Y);
            source.CopyTo(inSource, to, stride);
            if (cover != null && !mask!.IsSolid(part)) Clip(cover, cells[i].ToPixelRect(), part, to, stride);
        }
    }

    /// <summary>
    /// 一格的像素乘上遮罩。中繼影像必須是帶 alpha 的 BGRA，不能直接拿 Alpha8 來畫：Skia 把 A8 當「覆蓋度」而不是 alpha，
    /// DstIn 時覆蓋度 0 的地方會維持原狀而不是被清成透明，選取的空隙與不規則選取的外圍就會一起被提起。
    /// </summary>
    private static unsafe void Clip(MaskTile cover, SKRectI cell, SKRectI part, IntPtr pixels, int stride)
    {
        using var coverage = SKSurface.Create(Tile.Info);
        coverage.Canvas.Clear(SKColors.Transparent);
        fixed (byte* alpha = cover.Alpha)
        {
            // 在透明底上以白色畫 A8：覆蓋度就轉成了 premul alpha
            using var image = SKImage.FromPixels(CoverageInfo, (IntPtr)alpha, MaskTile.Size);
            using var white = new SKPaint { Color = SKColors.White };
            coverage.Canvas.DrawImage(image, 0, 0, white);
            coverage.Canvas.Flush();
        }

        using var clip = coverage.Snapshot();
        using var target = SKSurface.Create(Tile.Info.WithSize(part.Size), pixels, stride);
        using var paint = new SKPaint { BlendMode = SKBlendMode.DstIn };
        target.Canvas.DrawImage(clip, cell.Left - part.Left, cell.Top - part.Top, paint);
        target.Canvas.Flush();
    }
}
