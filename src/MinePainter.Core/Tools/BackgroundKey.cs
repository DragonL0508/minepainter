using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.Tools;

/// <summary>
/// 去背筆一章的色差權重：每個像素有多像背景（255＝全擦、0＝留著），再限制成與熱點相連的那一片。
/// 演算法的說明在 <see cref="BackgroundEraserTool"/>。半徑 500 的一章要比對一百萬個像素，
/// 所以權重整列用向量算，「連續」以一段一段的橫條為單位，不逐像素走。
/// </summary>
internal readonly struct BackgroundKey
{
    private readonly SKColor _background, _foreground;
    private readonly float _tolerance; // 色差到這裡為止全擦
    private readonly float _fade;      // 再過去漸弱的帶寬
    private readonly bool _protect;

    public BackgroundKey(SKColor background, SKColor foreground, BackgroundEraserSettings settings)
    {
        _background = background;
        _foreground = foreground;
        _tolerance = Math.Max(1f, settings.Tolerance);
        var soft = Math.Clamp(settings.Softness, 0f, 1f);
        _fade = _tolerance * (1f + soft * 2f) - _tolerance; // 柔邊 100% = 漸層帶延伸到 3 倍容許度
        _protect = settings.ProtectForeground;
    }

    /// <summary>算出 rect（圖層座標）每個像素的權重，一列 rect.Width 個。</summary>
    public unsafe void Weigh(TileSurface surface, SKRectI rect, Span<byte> weights)
    {
        Span<uint> wide = stackalloc uint[Tile.Size];
        Span<byte> line = stackalloc byte[Tile.Size];
        foreach (var idx in TileIndex.CoveringRect(rect))
        {
            var cell = idx.ToPixelRect();
            var part = SKRectI.Intersect(cell, rect);
            var tile = surface.GetTileForRead(idx);
            // 頭尾對齊到一個向量：多算的不抄出去，而且不會讀出這一列 tile 之外
            var from = (part.Left - cell.Left) / Vector<byte>.Count * Vector<byte>.Count;
            var to = (part.Right - cell.Left + Vector<byte>.Count - 1) / Vector<byte>.Count * Vector<byte>.Count;
            for (var y = part.Top; y < part.Bottom; y++)
            {
                var target = weights.Slice((y - rect.Top) * rect.Width + (part.Left - rect.Left), part.Width);
                if (tile == null)
                {
                    target.Clear();
                    continue;
                }
                var pixels = new ReadOnlySpan<uint>((uint*)tile.Pixels + (y - cell.Top) * Tile.Size, Tile.Size);
                WeighRow(pixels[from..to], wide, line[from..to]);
                line.Slice(part.Left - cell.Left, part.Width).CopyTo(target);
            }
        }
    }

    /// <summary>長度須是 Vector&lt;byte&gt; 的倍數；wide 是暫存。</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void WeighRow(ReadOnlySpan<uint> pixels, Span<uint> wide, Span<byte> weights)
    {
        var one = Vector<float>.One;
        var two = new Vector<float>(2f);
        var three = new Vector<float>(3f);
        var half = new Vector<float>(0.5f);
        var full = new Vector<float>(255f);
        var opaque = new Vector<uint>(255u);
        var tolerance = new Vector<float>(_tolerance);
        var fade = new Vector<float>(_fade);
        var (bgR, bgG, bgB) = Broadcast(_background.Red, _background.Green, _background.Blue);
        var (fgR, fgG, fgB) = Broadcast(_foreground.Red, _foreground.Green, _foreground.Blue);

        // 背景→前景色軸（保護前景色時的單軸 alpha 估計）；兩色太接近時退化成純容許度
        float r1 = _foreground.Red - _background.Red, g1 = _foreground.Green - _background.Green,
            b1 = _foreground.Blue - _background.Blue;
        var length2 = r1 * r1 + g1 * g1 + b1 * b1;
        var useAxis = _protect && length2 > _tolerance * _tolerance;
        var (axisR, axisG, axisB) = Broadcast(r1, g1, b1);
        var axisLength2 = new Vector<float>(length2);

        for (var x = 0; x < pixels.Length; x += Vector<uint>.Count)
        {
            var px = new Vector<uint>(pixels[x..]);
            var alpha = Vector.ShiftRightLogical(px, 24);
            var (r, g, b) = (Channel(px, 16), Channel(px, 8), Channel(px, 0));
            if (!Vector.EqualsAll(alpha, opaque))
            {
                // 反 premul，商捨去小數（這個範圍內單精度的商不會進位，與整數除法相等）
                var a = Vector.ConvertToSingle(Vector.AsVectorInt32(alpha));
                (r, g, b) = (Vector.Floor(r * full / a), Vector.Floor(g * full / a), Vector.Floor(b * full / a));
            }

            var (dr, dg, db) = (r - bgR, g - bgG, b - bgB);
            var distance = Vector.SquareRoot((dr * dr + dg * dg + db * db) / three); // 0..255
            var t = Capsule.Clamp01((distance - tolerance) / fade);
            var erase = Vector.ConditionalSelect(
                Vector.LessThanOrEqual(distance, tolerance), one, one - t * t * (three - two * t));

            if (_protect)
            {
                // 投影到背景→前景軸：0 = 純背景、1 = 純前景；擦除量取兩者較嚴格的
                if (useAxis)
                    erase = Vector.Min(erase, one - Capsule.Clamp01((dr * axisR + dg * axisG + db * axisB) / axisLength2));
                // 與前景色相近（且比背景色更近）→ 保護；容許度開很大時背景本身仍要擦得掉
                var (fr, fg, fb) = (r - fgR, g - fgG, b - fgB);
                var toForeground = Vector.SquareRoot((fr * fr + fg * fg + fb * fb) / three);
                var near = Vector.LessThanOrEqual(toForeground, tolerance) & Vector.LessThan(toForeground, distance);
                erase = Vector.ConditionalSelect(near, Vector<float>.Zero, erase);
            }

            var weight = Vector.AsVectorUInt32(Vector.ConvertToInt32(erase * full + half));
            Vector.AndNot(weight, Vector.Equals(alpha, Vector<uint>.Zero)).CopyTo(wide[x..]); // 全透明的沒東西可擦
        }

        var n = Vector<uint>.Count;
        for (var x = 0; x < weights.Length; x += Vector<byte>.Count)
        {
            Vector.Narrow(
                Vector.Narrow(new Vector<uint>(wide[x..]), new Vector<uint>(wide[(x + n)..])),
                Vector.Narrow(new Vector<uint>(wide[(x + 2 * n)..]), new Vector<uint>(wide[(x + 3 * n)..])))
                .CopyTo(weights[x..]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<float> Channel(Vector<uint> px, int shift) =>
        Vector.ConvertToSingle(Vector.AsVectorInt32(Vector.ShiftRightLogical(px, shift) & new Vector<uint>(255u)));

    private static (Vector<float>, Vector<float>, Vector<float>) Broadcast(float r, float g, float b) =>
        (new Vector<float>(r), new Vector<float>(g), new Vector<float>(b));

    /// <summary>
    /// 只保留與 (seedX, seedY) 四連通的非零權重；熱點自己就是 0（或在範圍外）時什麼都不剩，回傳 false。
    ///
    /// 每列先切成一段一段連續的非零，與上一列有重疊的段併成同一片（union-find），最後清掉別片的段。
    /// 成本跟著段數走：整圈都是背景時一列只有一段，逐像素推堆疊則是一百萬次。
    /// </summary>
    /// <param name="weights">一列 width 個；最後一列之後要多 64 個餘裕（一次讀 64 個）。</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static bool KeepConnected(Span<byte> weights, int width, int height, int seedX, int seedY)
    {
        if (seedX < 0 || seedY < 0 || seedX >= width || seedY >= height || weights[seedY * width + seedX] == 0)
            return false;

        var most = (width + 1) / 2 * height;                  // 一列最多隔一個像素一段
        var edges = ArrayPool<int>.Shared.Rent(most * 2);     // 第 i 段是 [edges[2i], edges[2i + 1])
        var parent = ArrayPool<int>.Shared.Rent(most);
        var firstRun = ArrayPool<int>.Shared.Rent(height + 1); // 每一列從第幾段開始

        var runs = 0;
        for (var y = 0; y < height; y++)
        {
            firstRun[y] = runs;
            runs += FindRuns(weights[(y * width)..], width, edges.AsSpan(runs * 2));
            for (var i = firstRun[y]; i < runs; i++) parent[i] = i;
            if (y == 0) continue;

            // 兩列的段都由左到右排好，一起往右走，先結束的先換下一段
            for (int above = firstRun[y - 1], here = firstRun[y]; above < firstRun[y] && here < runs;)
            {
                if (edges[2 * above] < edges[2 * here + 1] && edges[2 * here] < edges[2 * above + 1])
                    parent[Root(parent, here)] = Root(parent, above);
                if (edges[2 * above + 1] < edges[2 * here + 1]) above++;
                else here++;
            }
        }
        firstRun[height] = runs;

        var seed = firstRun[seedY];
        while (edges[2 * seed + 1] <= seedX) seed++;
        seed = Root(parent, seed);
        for (var y = 0; y < height; y++)
        {
            for (var i = firstRun[y]; i < firstRun[y + 1]; i++)
            {
                if (Root(parent, i) != seed)
                    weights.Slice(y * width + edges[2 * i], edges[2 * i + 1] - edges[2 * i]).Clear();
            }
        }

        ArrayPool<int>.Shared.Return(edges);
        ArrayPool<int>.Shared.Return(parent);
        ArrayPool<int>.Shared.Return(firstRun);
        return true;
    }

    private static int Root(int[] parent, int i)
    {
        while (parent[i] != i) i = parent[i] = parent[parent[i]];
        return i;
    }

    /// <summary>把一列切成連續的非零段，寫出每段的起點與終點（不含），回傳段數。</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int FindRuns(ReadOnlySpan<byte> row, int width, Span<int> edges)
    {
        var count = 0;
        var previous = 0UL; // 前一個像素是不是非零
        for (var x = 0; x < width; x += 64)
        {
            var bits = NonZero(row.Slice(x, 64));
            if (width - x < 64) bits &= (1UL << (width - x)) - 1; // 讀過頭的是下一列的
            for (var flips = bits ^ (bits << 1 | previous); flips != 0; flips &= flips - 1)
                edges[count++] = x + BitOperations.TrailingZeroCount(flips);
            previous = bits >> 63;
        }
        if (previous != 0) edges[count++] = width;
        return count / 2;
    }

    /// <summary>64 個位元組各自是不是非零，壓成 64 個位元。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong NonZero(ReadOnlySpan<byte> bytes)
    {
        ref var first = ref MemoryMarshal.GetReference(bytes);
        var low = Vector256.Equals(Vector256.LoadUnsafe(ref first), Vector256<byte>.Zero).ExtractMostSignificantBits();
        var high = Vector256.Equals(Vector256.LoadUnsafe(ref first, 32), Vector256<byte>.Zero).ExtractMostSignificantBits();
        return ~(low | ((ulong)high << 32));
    }
}
