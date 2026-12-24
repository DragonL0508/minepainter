using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using MinePainter.Core.Compositing;
using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.Selections;

public enum SelectionCombineMode
{
    Replace,
    Add,
    Subtract,
    Intersect,
}

/// <summary>
/// 選取區：8-bit 覆蓋度遮罩。建好就不再改，任何執行緒不取鎖都能讀；沒變的格子在新舊兩份選取之間共用。
/// 無選取（session.Selection == null）= 全選語意。
///
/// **不變量：Bounds 是覆蓋度 ≥ 128 的緊外接矩形，沿像素邊界。**
/// 把手框用的是 Bounds、螞蟻線（<see cref="SelectionRaster"/>）畫的是 ≥ 128 的邊，兩者只要有半個像素的差，
/// 放大檢視時就會看到兩個對不齊的框。所以兩者都看同一份位元圖（<see cref="CoverageBits"/>），
/// 不保留原始的幾何路徑（那可能帶小數座標）。
/// </summary>
public sealed class SelectionMask
{
    public SelectionMask() : this(new MaskSurface()) { }

    /// <summary>接手這面遮罩：之後誰都不能再寫它。</summary>
    private SelectionMask(MaskSurface mask)
    {
        Bits = CoverageBits.FromMask(mask);
        mask.Freeze(Bits.Bounds);
        Mask = mask;
    }

    public MaskSurface Mask { get; }

    /// <summary>覆蓋度 ≥ 128 的位元圖。</summary>
    internal CoverageBits Bits { get; }

    public SKRectI Bounds => Mask.Bounds;
    public bool IsEmpty => Mask.TileCount == 0;

    /// <summary>把矩形對齊到整數像素邊界（選取一律以整像素為單位）。</summary>
    public static SKRect SnapToPixels(SKRect rect)
    {
        var left = MathF.Round(Math.Min(rect.Left, rect.Right));
        var top = MathF.Round(Math.Min(rect.Top, rect.Bottom));
        var right = MathF.Round(Math.Max(rect.Left, rect.Right));
        var bottom = MathF.Round(Math.Max(rect.Top, rect.Bottom));
        return new SKRect(left, top, Math.Max(left + 1, right), Math.Max(top + 1, bottom));
    }

    /// <summary>路徑的整數外接矩形（左上取下界、右下取上界）。</summary>
    private static SKRectI PixelBounds(SKRect r) =>
        new((int)MathF.Floor(r.Left), (int)MathF.Floor(r.Top),
            (int)MathF.Ceiling(r.Right), (int)MathF.Ceiling(r.Bottom));

    /// <summary>取 (x,y) 的選取覆蓋度（doc 座標）。</summary>
    public byte CoverageAt(int x, int y)
    {
        // 逐像素被呼叫（裁切至選取、去背、還原筆刷）：格內位置＝低 8 位元（MaskTile.Size = 256，負座標也成立）
        var tile = Mask.GetForRead(TileIndex.FromPixel(x, y));
        return tile == null ? (byte)0 : tile.Alpha[(y & (MaskTile.Size - 1)) * MaskTile.Size + (x & (MaskTile.Size - 1))];
    }

    /// <summary>
    /// 逐格算出一份新的選取，格與格平行。<paramref name="build"/> 回 null＝這格沒有任何覆蓋；
    /// 可以直接回別份選取的格（共用），但不准取 Document.SyncRoot —— 呼叫端可能正握著它。
    /// </summary>
    internal static SelectionMask Build(SKRectI area, Func<TileIndex, MaskTile?> build)
    {
        var cells = TileIndex.CoveringRect(area).ToArray();
        var tiles = new MaskTile?[cells.Length];
        CompositeWorkers.Run(cells.Length, i => tiles[i] = build(cells[i]));

        var mask = new MaskSurface();
        for (var i = 0; i < cells.Length; i++)
            if (tiles[i] is { } tile) mask.Set(cells[i], tile);
        return new SelectionMask(mask);
    }

    /// <summary>
    /// 以幾何路徑建立遮罩（抗鋸齒邊 = 軟選取邊界）。
    /// 路徑會先裁切到 <paramref name="docBounds"/> —— 通常是畫布範圍；
    /// 貼上比畫布大的影像時傳畫布∪貼上矩形（浮動期間的選取允許超出畫布，落地才裁回）。
    /// </summary>
    public static SelectionMask FromPath(SKPath path, SKRectI docBounds)
    {
        // SKPath 的外框是第一次讀才算的，這裡先讀過，下面才能多執行緒畫同一條
        var exact = path.Bounds;
        // 左上取下界、右下取上界 —— 舊版四個邊都用 Ceiling，左上會整整偏一格
        var pixels = PixelBounds(exact);
        var rect = SKRectI.Intersect(pixels, docBounds);
        if (rect.Width <= 0 || rect.Height <= 0) return new SelectionMask(); // 完全在畫布外 = 沒有選取

        // 全選、矩形選取：邊剛好在像素邊界上，直接填值
        return path.IsRect && exact == pixels
            ? Build(rect, idx => FillRect(idx, rect))
            : Build(rect, idx => Rasterize(idx, path, docBounds));
    }

    private static MaskTile? FillRect(TileIndex idx, SKRectI rect)
    {
        var cell = idx.ToPixelRect();
        var part = SKRectI.Intersect(cell, rect);
        if (part == cell) return MaskTile.Solid;

        var alpha = new byte[MaskTile.Size * MaskTile.Size];
        for (var y = part.Top; y < part.Bottom; y++)
            alpha.AsSpan((y - cell.Top) * MaskTile.Size + (part.Left - cell.Left), part.Width).Fill(255);
        return MaskTile.Compact(alpha);
    }

    private static unsafe MaskTile? Rasterize(TileIndex idx, SKPath path, SKRectI clip)
    {
        var alpha = new byte[MaskTile.Size * MaskTile.Size];
        var cell = idx.ToPixelRect();
        fixed (byte* pixels = alpha)
        {
            using var surface = SKSurface.Create(MaskTile.Info, (IntPtr)pixels, MaskTile.Size);
            using var paint = new SKPaint { Color = SKColors.White, IsAntialias = true };
            var canvas = surface.Canvas;
            canvas.Translate(-cell.Left, -cell.Top);
            canvas.ClipRect(clip);
            canvas.DrawPath(path, paint);
            canvas.Flush();
        }
        return MaskTile.Compact(alpha);
    }

    /// <summary>與另一個遮罩合併（兩邊都只讀）。</summary>
    public static SelectionMask? Combine(SelectionMask? current, SelectionMask incoming, SelectionCombineMode mode)
    {
        if (mode == SelectionCombineMode.Replace || current == null || current.IsEmpty)
        {
            return mode == SelectionCombineMode.Subtract && (current == null || current.IsEmpty)
                ? current // 從無選取中減去 = 不變
                : (mode == SelectionCombineMode.Intersect && (current == null || current.IsEmpty)
                    ? current
                    : incoming);
        }

        var (a, b) = (current.Mask, incoming.Mask);
        var area = a.TileExtent;
        if (mode == SelectionCombineMode.Add) area = SKRectI.Union(area, b.TileExtent);
        return Build(area, idx => CombineCell(a.GetForRead(idx), b.GetForRead(idx), mode));
    }

    /// <summary>一格的加、減、交集。沒動到的格直接共用原本那份。</summary>
    private static MaskTile? CombineCell(MaskTile? a, MaskTile? b, SelectionCombineMode mode)
    {
        switch (mode)
        {
            case SelectionCombineMode.Add:
                if (a == null || b == MaskTile.Solid) return b;
                if (b == null || a == MaskTile.Solid) return a;
                break;
            case SelectionCombineMode.Subtract:
                if (a == null || b == MaskTile.Solid) return null;
                if (b == null) return a;
                break;
            default:
                if (a == null || b == null) return null;
                if (a == MaskTile.Solid) return b;
                if (b == MaskTile.Solid) return a;
                break;
        }

        var result = new byte[MaskTile.Size * MaskTile.Size];
        ref var left = ref MemoryMarshal.GetArrayDataReference(a.Alpha);
        ref var right = ref MemoryMarshal.GetArrayDataReference(b.Alpha);
        ref var to = ref MemoryMarshal.GetArrayDataReference(result);
        for (nuint i = 0; i < (nuint)result.Length; i += (nuint)Vector256<byte>.Count)
        {
            var x = Vector256.LoadUnsafe(ref left, i);
            var y = Vector256.LoadUnsafe(ref right, i);
            var combined = mode switch
            {
                SelectionCombineMode.Add => Vector256.Max(x, y),
                SelectionCombineMode.Subtract => MultiplyBy255th(x, ~y),
                _ => Vector256.Min(x, y),
            };
            combined.StoreUnsafe(ref to, i);
        }
        return MaskTile.Compact(result);
    }

    /// <summary>逐位元組 x·y／255（無條件捨去，與整數除法逐一相同）。</summary>
    private static Vector256<byte> MultiplyBy255th(Vector256<byte> x, Vector256<byte> y)
    {
        var (xLow, xHigh) = Vector256.Widen(x);
        var (yLow, yHigh) = Vector256.Widen(y);
        return Vector256.Narrow(Over255(xLow * yLow), Over255(xHigh * yHigh));

        static Vector256<ushort> Over255(Vector256<ushort> p) =>
            Vector256.ShiftRightLogical(p + Vector256.Create((ushort)1) + Vector256.ShiftRightLogical(p, 8), 8);
    }

    /// <summary>
    /// 把選取範圍縮放/平移到新的矩形（拖把手用）。從覆蓋度重取樣，羽化過的選取縮放後仍然是柔邊。
    /// </summary>
    public SelectionMask? TransformedTo(SKRect targetRect, SKRectI docBounds)
    {
        var src = Bounds;
        if (src.Width <= 0 || src.Height <= 0) return null;
        if (targetRect.Width < 1 || targetRect.Height < 1) return null;

        // 大小沒變、位移是整數＝純平移：覆蓋度逐像素搬，不要重取樣
        var dx = targetRect.Left - src.Left;
        var dy = targetRect.Top - src.Top;
        if (targetRect.Width == src.Width && targetRect.Height == src.Height &&
            dx == MathF.Round(dx) && dy == MathF.Round(dy))
            return Translated((int)dx, (int)dy, docBounds);

        return MaskResampler.Scale(Mask, src, targetRect, docBounds);
    }

    /// <summary>
    /// 整數位移後的版本：覆蓋度逐像素搬過去，抗鋸齒邊與半透明的選取原樣保留。
    /// 超出 <paramref name="docBounds"/> 的部分裁掉。
    /// </summary>
    public SelectionMask Translated(int dx, int dy, SKRectI docBounds)
    {
        var area = Mask.TileExtent;
        area.Offset(dx, dy);
        return Build(SKRectI.Intersect(area, docBounds), idx =>
        {
            var cell = idx.ToPixelRect();
            var visible = SKRectI.Intersect(cell, docBounds);
            var from = visible;
            from.Offset(-dx, -dy);
            if (visible == cell)
            {
                // 整格搬整格就共用，不複製
                if (((dx | dy) & (MaskTile.Size - 1)) == 0) return Mask.GetForRead(TileIndex.FromPixel(from.Left, from.Top));
                if (Mask.IsSolid(from)) return MaskTile.Solid;
            }

            byte[]? alpha = null;
            foreach (var (srcIdx, tile) in Mask.TilesIn(from))
            {
                alpha ??= new byte[MaskTile.Size * MaskTile.Size];
                var src = srcIdx.ToPixelRect();
                var part = SKRectI.Intersect(src, from);
                for (var y = part.Top; y < part.Bottom; y++)
                {
                    tile.Alpha.AsSpan((y - src.Top) * MaskTile.Size + (part.Left - src.Left), part.Width)
                        .CopyTo(alpha.AsSpan((y + dy - cell.Top) * MaskTile.Size + (part.Left + dx - cell.Left)));
                }
            }
            return alpha == null ? null : MaskTile.Compact(alpha);
        });
    }

    /// <summary>
    /// 回傳裁切到 <paramref name="docBounds"/> 內的版本；已在範圍內就回傳自身。
    /// 唯一會產生超出畫布之遮罩的是「貼上比畫布大的影像」，落地時走這裡裁回。
    /// </summary>
    public SelectionMask ClippedTo(SKRectI docBounds) =>
        IsEmpty || docBounds.Contains(Bounds) ? this : Translated(0, 0, docBounds);

    /// <summary>
    /// 接手一面寫好的遮罩變成選取（幾何變換後用），範圍由遮罩決定。交出來之後就不能再寫它。
    /// </summary>
    public static SelectionMask? FromMaskSurface(MaskSurface mask) =>
        mask.TileCount == 0 ? null : new SelectionMask(mask);
}
