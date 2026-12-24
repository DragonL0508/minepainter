using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.Tools;

/// <summary>筆尖在一列上的範圍（doc 座標）：[Left, Right) 以外必為 0，[CoreLeft, CoreRight) 必為全滿。</summary>
internal readonly record struct StampRow(int Left, int Right, int CoreLeft, int CoreRight);

/// <summary>
/// 一章筆尖的形狀：兩端圓頭的線段（起迄同一點就是一個圓）。
/// 每個像素的覆蓋度，以及「哪些像素根本不必算」，都由它回答。
/// </summary>
internal readonly struct Capsule
{
    private readonly float _ax, _ay, _abx, _aby, _len2;
    private readonly float _radius, _hardRadius, _falloff;
    private readonly bool _soft;
    private readonly double _length, _ux, _uy; // 線段長度與單位方向
    private readonly double _slack;

    /// <summary>可能碰到的像素範圍（doc 座標，含一個像素的餘裕）。</summary>
    public SKRectI Bounds { get; }

    public Capsule(SKPoint a, SKPoint b, float radius, float hardness)
    {
        _radius = Math.Max(0.5f, radius);
        hardness = Math.Clamp(hardness, 0f, 1f);
        _soft = hardness < 1f;
        _hardRadius = _radius * hardness;
        _falloff = Math.Max(_radius - _hardRadius, 0.01f);

        _ax = a.X;
        _ay = a.Y;
        _abx = b.X - a.X;
        _aby = b.Y - a.Y;
        _len2 = _abx * _abx + _aby * _aby;
        if (_len2 <= 1e-6f) (_abx, _aby, _len2) = (0f, 0f, 1f); // 縮成一點：投影恆為 0
        _length = Math.Sqrt((double)_abx * _abx + (double)_aby * _aby);
        _ux = _length > 0 ? _abx / _length : 0;
        _uy = _length > 0 ? _aby / _length : 0;

        // 逐像素那邊用單精度算距離，誤差隨座標變大；範圍外放／內縮這麼多，就只會多算、不會漏算
        _slack = 0.1 + 1e-6 * (Math.Abs(_ax) + Math.Abs(_ay) + Math.Abs(_abx) + Math.Abs(_aby));

        Bounds = new SKRectI(
            (int)MathF.Floor(Math.Min(a.X, b.X) - _radius - 1f),
            (int)MathF.Floor(Math.Min(a.Y, b.Y) - _radius - 1f),
            (int)MathF.Ceiling(Math.Max(a.X, b.X) + _radius + 1f),
            (int)MathF.Ceiling(Math.Max(a.Y, b.Y) + _radius + 1f));
    }

    /// <summary>每一列的範圍，已裁進 <paramref name="rect"/>；rows[0] 是 rect 最上面那一列。</summary>
    public void Rows(SKRectI rect, Span<StampRow> rows)
    {
        var outer = _radius + 0.5 + _slack;
        var core = Math.Min(_radius - 0.5, _hardRadius) - _slack;
        for (var i = 0; i < rows.Length; i++)
        {
            var dy = rect.Top + i + 0.5 - _ay;
            var (left, right) = Columns(dy, outer, rect);
            // 窄到一兩個向量就裝得下的列，整段照算比另外找全滿的那一段快
            var (coreLeft, coreRight) = core > 0 && right - left > Vector<byte>.Count
                ? Columns(dy, core, rect)
                : (right, right);
            rows[i] = coreLeft < coreRight
                ? new StampRow(left, right, coreLeft, coreRight)
                : new StampRow(left, right, right, right);
        }
    }

    /// <summary>
    /// 高度 <paramref name="dy"/>（相對起點）這一列上，中心離線段不到 <paramref name="reach"/> 的像素。
    /// 膠囊＝兩個端點的圓＋中間的長條，三者在一列上各是一段，合起來仍然是連續的一段（凸形）。
    /// </summary>
    private (int Left, int Right) Columns(double dy, double reach, SKRectI rect)
    {
        double lo = double.PositiveInfinity, hi = double.NegativeInfinity;
        Disc(0, 0);
        if (_length > 0)
        {
            Disc(_abx, _aby);
            double left = double.NegativeInfinity, right = double.PositiveInfinity;
            Limit(ref left, ref right, _ux, dy * _uy, 0, _length);     // 沿著線：落在兩端之間
            Limit(ref left, ref right, _uy, -dy * _ux, -reach, reach); // 垂直於線：不超過 reach
            Extend(left, right);
        }
        return (
            (int)Math.Clamp(Math.Ceiling(lo + _ax - 0.5), rect.Left, rect.Right),
            (int)Math.Clamp(Math.Floor(hi + _ax - 0.5) + 1, rect.Left, rect.Right));

        void Disc(double x, double y)
        {
            var half = Math.Sqrt(reach * reach - (dy - y) * (dy - y)); // 這一列碰不到圓就是 NaN，Extend 會略過
            Extend(x - half, x + half);
        }

        void Extend(double from, double to)
        {
            if (!(from <= to)) return;
            lo = Math.Min(lo, from);
            hi = Math.Max(hi, to);
        }
    }

    /// <summary>把 x 的範圍收進 min ≤ slope·x + offset ≤ max。</summary>
    private static void Limit(ref double left, ref double right, double slope, double offset, double min, double max)
    {
        if (Math.Abs(slope) < 1e-9)
        {
            if (offset < min || offset > max) right = double.NegativeInfinity;
            return;
        }
        var a = (min - offset) / slope;
        var b = (max - offset) / slope;
        left = Math.Max(left, Math.Min(a, b));
        right = Math.Min(right, Math.Max(a, b));
    }

    /// <summary>
    /// 第 <paramref name="y"/> 列 [left, right) 的覆蓋度 0..1，coverage[0] 對應 left。
    /// 全滿的那一段直接填，只算兩側的邊緣；邊緣整批寫會寫過頭，所以 coverage 要多留一個向量的長度。
    /// </summary>
    public void Coverage(int y, in StampRow row, int left, int right, Span<float> coverage)
    {
        var coreLeft = Math.Clamp(row.CoreLeft, left, right);
        var coreRight = Math.Clamp(row.CoreRight, coreLeft, right);
        // 由左到右：左緣寫過頭的部分會被全滿段與右緣蓋掉
        if (left < coreLeft) Edge(y, left, coreLeft - left, coverage);
        coverage[(coreLeft - left)..(coreRight - left)].Fill(1f);
        if (coreRight < right) Edge(y, coreRight, right - coreRight, coverage[(coreRight - left)..]);
    }

    private static ReadOnlySpan<float> PixelCenters =>
        [0.5f, 1.5f, 2.5f, 3.5f, 4.5f, 5.5f, 6.5f, 7.5f, 8.5f, 9.5f, 10.5f, 11.5f, 12.5f, 13.5f, 14.5f, 15.5f];

    /// <summary>
    /// 從 (x, y) 往右 count 個像素的覆蓋度，由離中心線的距離 d 決定。
    /// 外緣：1px 寬的面積覆蓋率近似（半徑 − d + 0.5，與 Skia 的 AA 同型）；
    /// 硬度 h：d ≤ h·半徑 全實，之後 smoothstep 衰減到半徑。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // 分層編譯的第一版向量碼慢十幾倍，第一筆就會卡
    private void Edge(int y, int x, int count, Span<float> coverage)
    {
        var one = Vector<float>.One;
        var two = new Vector<float>(2f);
        var three = new Vector<float>(3f);
        var half = new Vector<float>(0.5f);
        var centers = new Vector<float>(PixelCenters);
        var ax = new Vector<float>(_ax);
        var ay = new Vector<float>(_ay);
        var abx = new Vector<float>(_abx);
        var aby = new Vector<float>(_aby);
        var len2 = new Vector<float>(_len2);
        var radius = new Vector<float>(_radius);
        var hardRadius = new Vector<float>(_hardRadius);
        var falloff = new Vector<float>(_falloff);
        var py = new Vector<float>(y + 0.5f);
        var along = (py - ay) * aby;

        for (var i = 0; i < count; i += Vector<float>.Count)
        {
            // 點到線段的距離
            var px = new Vector<float>(x + i) + centers;
            var t = Clamp01(((px - ax) * abx + along) / len2);
            var dx = px - (ax + abx * t);
            var dy = py - (ay + aby * t);
            var d = Vector.SquareRoot(dx * dx + dy * dy);

            var c = Clamp01(radius - d + half);
            if (_soft)
            {
                var k = Clamp01((d - hardRadius) / falloff);
                c *= one - k * k * (three - two * k);
            }
            c.CopyTo(coverage[i..]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector<float> Clamp01(Vector<float> v) =>
        Vector.Min(Vector.Max(v, Vector<float>.Zero), Vector<float>.One);
}

/// <summary>
/// 把筆尖蓋進遮罩，取大值（同一筆重疊不加深）。
///
/// 半徑 500 的一章是一百萬個像素，逐個算距離再逐個比大小，一步就要 4 ms。這裡只碰會變的：
/// 形狀外的不看、已經到頂的跳過（取大值不可能再變）、全滿的直接填，剩下的邊緣用向量算。
/// 沒有任何像素變大的格不換版本號，畫面端就不必重傳那一格的貼圖。
/// </summary>
internal static class BrushRaster
{
    /// <summary>一格裡的一列最多 256 個像素；多出來的讓向量可以整批寫過頭。</summary>
    public const int RowCapacity = MaskTile.Size + 64;

    /// <summary>蓋一章，回傳真的有變的範圍（doc 座標）。</summary>
    /// <param name="rect">只動這個範圍，須在 shape.Bounds 之內。</param>
    /// <param name="clip">選取遮罩；覆蓋度逐像素乘上去。</param>
    /// <param name="weights">每個像素再乘的權重（去背筆），從 rect 左上角起、一列 rect.Width 個，尾端要多 64 個餘裕。</param>
    public static SKRectI Stamp(MaskSurface mask, in Capsule shape, SKRectI rect, MaskSurface? clip,
        ReadOnlySpan<byte> weights = default)
    {
        var rows = ArrayPool<StampRow>.Shared.Rent(rect.Height);
        shape.Rows(rect, rows.AsSpan(0, rect.Height));
        var dirty = Blend(mask, shape, rect, rows, clip, weights);
        ArrayPool<StampRow>.Shared.Return(rows);
        return dirty;
    }

    /// <summary>
    /// 鉛筆：Bresenham 走整數格（45° 斜線也不會斷），每格蓋一個邊長 = 筆刷直徑的方形，覆蓋度只有 0 或 255。
    /// 路徑不會回頭，所以每一列蓋到的是連續一段：從「路徑進入方形高度範圍」的 x 到「離開」的 x。
    /// </summary>
    public static SKRectI StampAliased(MaskSurface mask, SKPoint a, SKPoint b, float radius, SKRectI rect,
        MaskSurface? clip)
    {
        var size = Math.Max(1, (int)MathF.Round(radius * 2f));
        var half = (size - 1) / 2; // 奇數：以該格為中心；偶數：往左上多一格

        var x = (int)MathF.Floor(a.X);
        var y = (int)MathF.Floor(a.Y);
        var x1 = (int)MathF.Floor(b.X);
        var y1 = (int)MathF.Floor(b.Y);
        var dx = Math.Abs(x1 - x);
        var dy = -Math.Abs(y1 - y);
        var sx = x < x1 ? 1 : -1;
        var sy = y < y1 ? 1 : -1;
        var err = dx + dy;

        // 路徑的每一列從哪個 x 進、從哪個 x 出
        var start = y;
        var last = 0;
        var path = new (int Enter, int Leave)[1 - dy];
        path[0] = (x, x);
        while (x != x1 || y != y1)
        {
            var e2 = 2 * err;
            if (e2 >= dy) { err += dy; x += sx; }
            if (e2 <= dx) { err += dx; y += sy; path[++last].Enter = x; }
            path[last].Leave = x;
        }

        var rows = ArrayPool<StampRow>.Shared.Rent(rect.Height);
        for (var i = 0; i < rect.Height; i++)
        {
            // 方形會蓋到這一列的，是中心落在 [low, high] 這幾列的格（相對起點）
            var high = rect.Top + i + half - start;
            var low = high - size + 1;
            var first = Math.Max(0, sy > 0 ? low : -high);
            var final = Math.Min(last, sy > 0 ? high : -low);
            if (first > final)
            {
                rows[i] = default;
                continue;
            }
            var (enter, leave) = (path[first].Enter, path[final].Leave);
            var left = Math.Min(enter, leave) - half;
            var right = Math.Max(enter, leave) - half + size;
            rows[i] = new StampRow(left, right, left, right);
        }
        var dirty = Blend(mask, default, rect, rows, clip, default);
        ArrayPool<StampRow>.Shared.Return(rows);
        return dirty;
    }

    private static SKRectI Blend(MaskSurface mask, in Capsule shape, SKRectI rect, ReadOnlySpan<StampRow> rows,
        MaskSurface? clip, ReadOnlySpan<byte> weights)
    {
        Span<float> coverage = stackalloc float[RowCapacity];
        Span<byte> line = stackalloc byte[RowCapacity];
        var dirty = SKRectI.Empty;
        foreach (var idx in TileIndex.CoveringRect(rect))
        {
            var clipTile = clip?.GetForRead(idx);
            if (clip != null && clipTile == null) continue; // 選取外 → 全部裁掉

            var cell = idx.ToPixelRect();
            var part = SKRectI.Intersect(cell, rect);
            var tile = mask.GetForRead(idx);
            var changed = false;
            for (var y = part.Top; y < part.Bottom; y++)
            {
                ref readonly var row = ref rows[y - rect.Top];
                var left = Math.Max(part.Left, row.Left);
                var right = Math.Min(part.Right, row.Right);
                if (left >= right) continue;

                var at = (y - cell.Top) * MaskTile.Size + (left - cell.Left);
                if (tile != null)
                {
                    // 沒有選取時頂是全滿，有選取時頂就是選取的覆蓋度
                    var current = tile.Alpha.AsSpan(at, right - left);
                    var skip = clipTile == null
                        ? current.IndexOfAnyExcept((byte)255)
                        : current.CommonPrefixLength(clipTile.Alpha.AsSpan(at, right - left));
                    if (skip < 0 || skip == current.Length) continue;
                    if (clipTile == null) right = left + current.LastIndexOfAnyExcept((byte)255) + 1;
                    left += skip;
                    at += skip;
                }

                var count = right - left;
                shape.Coverage(y, row, left, right, coverage);
                Quantize(coverage, count, line,
                    weights.IsEmpty ? weights : weights[((y - rect.Top) * rect.Width + (left - rect.Left))..]);
                if (clipTile != null) Multiply(line, clipTile.Alpha.AsSpan(at, count));
                if (tile == null)
                {
                    if (line[..count].IndexOfAnyExcept((byte)0) < 0) continue; // 沒東西要寫就先不建格
                    tile = mask.GetForWrite(idx);
                }
                changed |= Max(line, tile.Alpha.AsSpan(at, count));
            }

            if (!changed) continue;
            tile!.BumpVersion();
            dirty = dirty.IsEmpty ? part : SKRectI.Union(dirty, part);
        }
        mask.ExtendBounds(dirty);
        return dirty;
    }

    /// <summary>覆蓋度 × 權重（沒給就是 255）四捨五入成位元組。每次處理一整個向量，讀寫都會超過 count。</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Quantize(ReadOnlySpan<float> coverage, int count, Span<byte> line, ReadOnlySpan<byte> weights)
    {
        var n = Vector<float>.Count;
        Vector<float> w0, w1, w2, w3;
        w0 = w1 = w2 = w3 = new Vector<float>(255f);
        for (var i = 0; i < count; i += Vector<byte>.Count)
        {
            if (!weights.IsEmpty)
            {
                Vector.Widen(new Vector<byte>(weights[i..]), out Vector<ushort> low, out Vector<ushort> high);
                Vector.Widen(low, out Vector<uint> a, out Vector<uint> b);
                Vector.Widen(high, out Vector<uint> c, out Vector<uint> d);
                w0 = Vector.ConvertToSingle(Vector.AsVectorInt32(a));
                w1 = Vector.ConvertToSingle(Vector.AsVectorInt32(b));
                w2 = Vector.ConvertToSingle(Vector.AsVectorInt32(c));
                w3 = Vector.ConvertToSingle(Vector.AsVectorInt32(d));
            }
            Vector.Narrow(
                Vector.Narrow(Scale(coverage[i..], w0), Scale(coverage[(i + n)..], w1)),
                Vector.Narrow(Scale(coverage[(i + 2 * n)..], w2), Scale(coverage[(i + 3 * n)..], w3)))
                .CopyTo(line[i..]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<uint> Scale(ReadOnlySpan<float> coverage, Vector<float> weight) =>
        Vector.AsVectorUInt32(Vector.ConvertToInt32(new Vector<float>(coverage) * weight + new Vector<float>(0.5f)));

    /// <summary>乘上選取的覆蓋度：整數的 line·clip / 255（捨去）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Multiply(Span<byte> line, ReadOnlySpan<byte> clip)
    {
        var i = 0;
        for (; i <= clip.Length - Vector<byte>.Count; i += Vector<byte>.Count)
        {
            Vector.Widen(new Vector<byte>(line[i..]), out Vector<ushort> a0, out Vector<ushort> a1);
            Vector.Widen(new Vector<byte>(clip[i..]), out Vector<ushort> b0, out Vector<ushort> b1);
            Vector.Narrow(Divide255(a0 * b0), Divide255(a1 * b1)).CopyTo(line[i..]);
        }
        for (; i < clip.Length; i++) line[i] = (byte)(line[i] * clip[i] / 255);
    }

    /// <summary>x / 255（捨去）；兩個位元組的乘積（0..65025）全部與整數除法相等。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<ushort> Divide255(Vector<ushort> x) =>
        Vector.ShiftRightLogical(x + Vector<ushort>.One + Vector.ShiftRightLogical(x, 8), 8);

    /// <summary>逐像素取大值；回傳有沒有任何像素變大。</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static bool Max(ReadOnlySpan<byte> line, Span<byte> target)
    {
        var i = 0;
        var grown = Vector<byte>.Zero;
        for (; i <= target.Length - Vector<byte>.Count; i += Vector<byte>.Count)
        {
            var old = new Vector<byte>(target[i..]);
            var max = Vector.Max(old, new Vector<byte>(line[i..]));
            grown |= max ^ old;
            max.CopyTo(target[i..]);
        }
        var changed = grown != Vector<byte>.Zero;
        for (; i < target.Length; i++)
        {
            if (line[i] <= target[i]) continue;
            target[i] = line[i];
            changed = true;
        }
        return changed;
    }
}
