using MinePainter.Core.Compositing;
using MinePainter.Core.Layers;
using SkiaSharp;

namespace MinePainter.Core.Tiles;

/// <summary>畫布層級的幾何操作；全部是 90° 倍數或鏡射，可用整數索引無損完成。</summary>
public enum GeometryOp
{
    FlipHorizontal,
    FlipVertical,
    Rotate90CW,
    Rotate90CCW,
    Rotate180,
}

/// <summary>
/// 翻轉與旋轉。座標拆成兩半：表面的內容繞圖層座標的原點轉，圖層位移照畫布映射（<see cref="MapPoint"/>），
/// 兩者相加剛好是整張畫布的映射。256 的格線繞原點轉完還是格線，所以一格換一格、不必跨格拼像素，
/// 畫布外的內容也跟著轉；反操作逐格還原，undo 因此不存像素。
///
/// 平行一律走 <see cref="CompositeWorkers"/>：單層翻轉的 undo、記憶體不夠時的逐層轉都是握著 Document.SyncRoot 進來的。
/// </summary>
public static class GeometryTransform
{
    /// <summary>操作後的畫布尺寸（90° 旋轉會寬高互換）。</summary>
    public static SKSizeI ResultSize(GeometryOp op, SKSizeI size) => op switch
    {
        GeometryOp.Rotate90CW or GeometryOp.Rotate90CCW => new SKSizeI(size.Height, size.Width),
        _ => size,
    };

    /// <summary>此操作的反操作（undo 用：翻轉與 180° 是自反，90° 兩向互為反操作）。</summary>
    public static GeometryOp Inverse(GeometryOp op) => op switch
    {
        GeometryOp.Rotate90CW => GeometryOp.Rotate90CCW,
        GeometryOp.Rotate90CCW => GeometryOp.Rotate90CW,
        _ => op, // FlipH / FlipV / Rotate180 自己就是自己的反操作
    };

    /// <summary>op 在文件座標上的仿射矩陣（點／物件位置、原始高清來源用）。</summary>
    public static SKMatrix Matrix(GeometryOp op, SKSizeI srcSize) => op switch
    {
        GeometryOp.FlipHorizontal => new SKMatrix(-1, 0, srcSize.Width, 0, 1, 0, 0, 0, 1),
        GeometryOp.FlipVertical => new SKMatrix(1, 0, 0, 0, -1, srcSize.Height, 0, 0, 1),
        GeometryOp.Rotate180 => new SKMatrix(-1, 0, srcSize.Width, 0, -1, srcSize.Height, 0, 0, 1),
        GeometryOp.Rotate90CW => new SKMatrix(0, -1, srcSize.Height, 1, 0, 0, 0, 0, 1),
        _ => new SKMatrix(0, 1, 0, -1, 0, srcSize.Width, 0, 0, 1),
    };

    /// <summary>整數矩形（邊界座標）操作後的位置；畫布給 Empty 就是繞原點轉。</summary>
    public static SKRectI MapRect(GeometryOp op, SKRectI r, SKSizeI canvas) => op switch
    {
        GeometryOp.FlipHorizontal => new SKRectI(canvas.Width - r.Right, r.Top, canvas.Width - r.Left, r.Bottom),
        GeometryOp.FlipVertical => new SKRectI(r.Left, canvas.Height - r.Bottom, r.Right, canvas.Height - r.Top),
        GeometryOp.Rotate180 => new SKRectI(
            canvas.Width - r.Right, canvas.Height - r.Bottom, canvas.Width - r.Left, canvas.Height - r.Top),
        GeometryOp.Rotate90CW => new SKRectI(canvas.Height - r.Bottom, r.Left, canvas.Height - r.Top, r.Right),
        _ => new SKRectI(r.Top, canvas.Width - r.Right, r.Bottom, canvas.Width - r.Left),
    };

    /// <summary>位移（座標原點）操作後的位置。</summary>
    public static SKPointI MapPoint(GeometryOp op, SKPointI p, SKSizeI canvas) =>
        MapRect(op, new SKRectI(p.X, p.Y, p.X, p.Y), canvas).Location;

    /// <summary>整片表面繞圖層座標的原點轉；圖層的 Offset 要另外過 <see cref="MapPoint"/>。</summary>
    public static unsafe TileSurface Transform(TileSurface source, GeometryOp op)
    {
        var result = new TileSurface();
        // 純色底的每一格是同一個 tile：只轉一次，轉完照樣共用
        var shared = source.Tiles.GroupBy(cell => cell.Value, cell => cell.Key).ToArray();
        CompositeWorkers.Run(shared.Length, i =>
        {
            var turned = Tile.Rent(TilePool.Shared, zeroed: false);
            try
            {
                Turn(op, (uint*)shared[i].Key.Pixels, Tile.Size, Tile.Size, Tile.Size, (uint*)turned.Pixels, Tile.Size);
                foreach (var idx in shared[i])
                {
                    var cell = MapRect(op, SKRectI.Create(idx.X, idx.Y, 1, 1), SKSizeI.Empty);
                    result.RestoreTile(new TileIndex(cell.Left, cell.Top), turned);
                }
            }
            finally
            {
                turned.Release();
            }
        });
        return result;
    }

    /// <summary>
    /// 8-bit 遮罩（選取、效果遮罩）跟著畫布轉。它是文件座標，轉完對不上格線，所以逐目的格去來源拿。
    /// </summary>
    public static unsafe MaskSurface TransformMask(MaskSurface source, GeometryOp op, SKSizeI canvas)
    {
        var cells = source.Tiles.Keys
            .SelectMany(idx => TileIndex.CoveringRect(MapRect(op, idx.ToPixelRect(), canvas))).Distinct().ToArray();
        var tiles = new MaskTile?[cells.Length];
        CompositeWorkers.Run(cells.Length, i =>
        {
            var alpha = new byte[MaskTile.Size * MaskTile.Size];
            var cell = cells[i].ToPixelRect();
            var needed = MapRect(Inverse(op), cell, ResultSize(op, canvas));
            foreach (var (fromIdx, fromTile) in source.TilesIn(needed))
            {
                var fromRect = fromIdx.ToPixelRect();
                var part = SKRectI.Intersect(fromRect, needed);
                var to = MapRect(op, part, canvas);
                fixed (byte* src = fromTile.Alpha, dst = alpha)
                {
                    Turn(op, src + (part.Top - fromRect.Top) * MaskTile.Size + (part.Left - fromRect.Left), MaskTile.Size,
                        part.Width, part.Height,
                        dst + (to.Top - cell.Top) * MaskTile.Size + (to.Left - cell.Left), MaskTile.Size);
                }
            }
            tiles[i] = MaskTile.Compact(alpha);
        });

        var result = new MaskSurface();
        for (var i = 0; i < cells.Length; i++)
            if (tiles[i] is { } tile) result.Set(cells[i], tile);
        if (result.TileCount > 0) result.ExtendBounds(MapRect(op, source.Bounds, canvas));
        return result;
    }

    /// <summary>圖層遮色片（文件座標、一整塊連續的陣列）跟著畫布轉。</summary>
    public static unsafe LayerMask Transform(LayerMask mask, GeometryOp op, SKSizeI canvas)
    {
        if (mask.Alpha.Length == 0) return mask;
        const int StripRows = 256;
        var size = new SKSizeI(mask.Bounds.Width, mask.Bounds.Height);
        var bounds = MapRect(op, mask.Bounds, canvas);
        var alpha = new byte[mask.Alpha.Length];
        CompositeWorkers.Run((size.Height + StripRows - 1) / StripRows, i =>
        {
            var strip = new SKRectI(0, i * StripRows, size.Width, Math.Min((i + 1) * StripRows, size.Height));
            var to = MapRect(op, strip, size); // 各條的目的地互不重疊
            fixed (byte* src = mask.Alpha, dst = alpha)
            {
                Turn(op, src + (long)strip.Top * size.Width, size.Width, strip.Width, strip.Height,
                    dst + (long)to.Top * bounds.Width + to.Left, bounds.Width);
            }
        });
        return mask with { Bounds = bounds, Alpha = alpha };
    }

    /// <summary>把一塊 width×height 轉好寫到目的地（兩塊不重疊；目的的寬高是轉完的寬高）。</summary>
    private static unsafe void Turn<T>(GeometryOp op, T* src, int srcStride, int width, int height, T* dst, int dstStride)
        where T : unmanaged
    {
        if (op is not (GeometryOp.Rotate90CW or GeometryOp.Rotate90CCW))
        {
            for (var y = 0; y < height; y++)
            {
                var row = new Span<T>(dst + (long)(op == GeometryOp.FlipHorizontal ? y : height - 1 - y) * dstStride, width);
                new ReadOnlySpan<T>(src + (long)y * srcStride, width).CopyTo(row);
                if (op != GeometryOp.FlipVertical) row.Reverse();
            }
            return;
        }

        // 90°：來源的一欄是目的的一列。切成小塊走，兩邊都留在快取裡（整欄走的話每一點都換一條快取線）
        const int Block = 16;
        for (var by = 0; by < height; by += Block)
        for (var bx = 0; bx < width; bx += Block)
        {
            var bottom = Math.Min(by + Block, height);
            var right = Math.Min(bx + Block, width);
            for (var x = bx; x < right; x++)
            {
                if (op == GeometryOp.Rotate90CW)
                {
                    var d = dst + (long)x * dstStride + (height - 1 - by); // (x, y) → (height−1−y, x)
                    for (var y = by; y < bottom; y++) *d-- = src[(long)y * srcStride + x];
                }
                else
                {
                    var d = dst + (long)(width - 1 - x) * dstStride + by; // (x, y) → (y, width−1−x)
                    for (var y = by; y < bottom; y++) *d++ = src[(long)y * srcStride + x];
                }
            }
        }
    }
}
