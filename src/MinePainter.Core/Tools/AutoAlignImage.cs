using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.Tools;

/// <summary>從 (x, y) 往右連續 length 個像素的位址（premul BGRA）；null＝這一段全透明。</summary>
internal unsafe delegate uint* PixelRun(int x, int y, out int length);

/// <summary>一片格點：亮度 0..255、覆蓋率 0..1。一格是來源座標的 Pitch 個單位，左上角在 (Left, Top)。</summary>
internal sealed class AlignPlane(int width, int height, double left, double top, double pitch)
{
    public readonly int Width = width;
    public readonly int Height = height;
    public readonly double Left = left;
    public readonly double Top = top;
    public readonly double Pitch = pitch;
    public readonly float[] Luma = new float[width * height];
    public readonly float[] Cover = new float[width * height];
}

/// <summary>
/// 自動對位要比的一張圖：亮度與覆蓋率的金字塔，可以從任何位置、用任何格距取樣。
///
/// 縮小一律是面積平均、位置一律用 double 算，所以每一層的同一個座標都指著原圖的同一點。
/// 不借 Skia 的 mip：邊長是奇數時它每降一層就偏半個像素，比出來的位置就差在那裡。
/// </summary>
internal sealed class AlignImage
{
    /// <summary>最細那層的長邊上限：再細只多準零點零幾個百分點，時間卻是四倍。</summary>
    private const int FinestSide = 2048;

    /// <summary>留兩個核心給畫面與介面執行緒（與 <see cref="TileStamp"/> 同一個道理）。</summary>
    public static readonly ParallelOptions Workers =
        new() { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount - 2, 1, 8) };

    private readonly List<AlignPlane> _levels = [];

    private AlignImage(AlignPlane finest)
    {
        _levels.Add(finest);
        while (Math.Max(_levels[^1].Width, _levels[^1].Height) > 3) _levels.Add(Halve(_levels[^1]));
    }

    /// <summary>最細那層，剛好圈住有內容的範圍。這一層存的亮度是乘過覆蓋率的。</summary>
    public AlignPlane Finest => _levels[0];

    /// <summary>有內容的範圍的長邊（來源座標）。</summary>
    public double Long => Math.Max(Finest.Width, Finest.Height) * Finest.Pitch;

    // ---- 縮小 ----

    /// <summary>要縮成幾分之一才放得進最細那層。</summary>
    public static int FactorFor(int width, int height) =>
        (Math.Max(width, height) + FinestSide - 1) / FinestSide;

    private static SKBitmap Shrink(SKImage image, int factor)
    {
        var area = new SKRectI(0, 0, image.Width, image.Height);
        using var direct = image.PeekPixels();
        if (direct is { ColorType: SKColorType.Bgra8888, AlphaType: not SKAlphaType.Unpremul })
            return Shrink(Rows(direct), area, factor);

        using var converted = new SKBitmap(new SKImageInfo(image.Width, image.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        if (!image.ReadPixels(converted.Info, converted.GetPixels(), converted.RowBytes, 0, 0))
            throw new InvalidOperationException("讀取影像像素失敗");
        using var pixels = converted.PeekPixels();
        return Shrink(Rows(pixels), area, factor);
    }

    /// <summary>
    /// 把 <paramref name="area"/> 縮成 1/<paramref name="factor"/>（區塊平均，範圍外當透明）。
    /// 各列分給 ThreadPool 算，不可握著 Document.SyncRoot。
    /// </summary>
    public static unsafe SKBitmap Shrink(PixelRun source, SKRectI area, int factor)
    {
        var width = (area.Width + factor - 1) / factor;
        var height = (area.Height + factor - 1) / factor;
        var result = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        var pixels = (uint*)result.GetPixels();
        Parallel.For(0, height, Workers, row => ShrinkRow(source, area, factor, row, pixels + row * width, width));
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe void ShrinkRow(PixelRun source, SKRectI area, int factor, int row, uint* to, int width)
    {
        uint* sums = stackalloc uint[width * 4]; // B、G、R、A
        new Span<uint>(sums, width * 4).Clear();
        var bottom = Math.Min(area.Bottom, area.Top + (row + 1) * factor);
        for (var y = area.Top + row * factor; y < bottom; y++)
        {
            for (var x = 0; x < area.Width;)
            {
                var run = source(area.Left + x, y, out var length);
                var end = Math.Min(area.Width, x + length);
                if (run == null)
                {
                    x = end;
                    continue;
                }
                while (x < end)
                {
                    // 一次加兩個通道、各佔 16 位元：一列裡一格最多 factor 個像素，加不滿
                    var cell = x / factor;
                    uint even = 0, odd = 0;
                    for (var stop = Math.Min(end, (cell + 1) * factor); x < stop; x++, run++)
                    {
                        even += *run & 0x00FF00FF;
                        odd += (*run >> 8) & 0x00FF00FF;
                    }
                    var sum = sums + cell * 4;
                    sum[0] += even & 0xFFFF;
                    sum[1] += odd & 0xFFFF;
                    sum[2] += even >> 16;
                    sum[3] += odd >> 16;
                }
            }
        }

        var scale = 1f / (factor * factor);
        for (var x = 0; x < width; x++)
        {
            var sum = sums + x * 4;
            var b = (uint)(sum[0] * scale + 0.5f);
            var g = (uint)(sum[1] * scale + 0.5f);
            var r = (uint)(sum[2] * scale + 0.5f);
            var a = (uint)(sum[3] * scale + 0.5f);
            to[x] = b | (g << 8) | (r << 16) | (a << 24);
        }
    }

    private static unsafe PixelRun Rows(SKPixmap pixels)
    {
        var start = (byte*)pixels.GetPixels();
        int width = pixels.Width, stride = pixels.RowBytes;
        return (int x, int y, out int length) =>
        {
            length = width - x;
            return (uint*)(start + (long)y * stride) + x;
        };
    }

    /// <summary>圖層快照的像素；(x, y) 是文件座標。</summary>
    public static unsafe PixelRun Rows(TileSnapshot tiles, SKPointI offset) => (int x, int y, out int length) =>
    {
        x -= offset.X;
        y -= offset.Y;
        int column = x & (Tile.Size - 1), row = y & (Tile.Size - 1);
        length = Tile.Size - column;
        return tiles.GetTile(TileIndex.FromPixel(x, y)) is { } tile
            ? (uint*)tile.Pixels + row * Tile.Size + column
            : null;
    };

    // ---- 金字塔 ----

    /// <summary>整張影像；座標就是它自己的像素。</summary>
    public static AlignImage? From(SKImage image)
    {
        var factor = FactorFor(image.Width, image.Height);
        using var small = Shrink(image, factor);
        return From(small, 0, 0, factor);
    }

    /// <param name="pixels">一格一個像素；左上角在來源座標的 (left, top)，一格 pitch 個單位。</param>
    /// <returns>沒有半個看得見的像素就回 null。</returns>
    public static unsafe AlignImage? From(SKBitmap pixels, double left, double top, double pitch)
    {
        int w = pixels.Width, h = pixels.Height;
        var source = (uint*)pixels.GetPixels();
        int x0 = w, y0 = h, x1 = 0, y1 = 0;
        for (var y = 0; y < h; y++)
        {
            var row = source + y * w;
            int first = 0, end = w;
            while (first < w && row[first] >> 24 < 128) first++;
            if (first == w) continue;
            while (row[end - 1] >> 24 < 128) end--;
            x0 = Math.Min(x0, first);
            x1 = Math.Max(x1, end);
            y0 = Math.Min(y0, y);
            y1 = y + 1;
        }
        if (x1 == 0) return null;

        // 至少 3 格：取樣一律讀相鄰三格
        var plane = new AlignPlane(Math.Max(3, x1 - x0), Math.Max(3, y1 - y0), left + x0 * pitch, top + y0 * pitch, pitch);
        for (var y = y0; y < y1; y++)
        for (var x = x0; x < x1; x++)
        {
            var p = source[y * w + x];
            var to = (y - y0) * plane.Width + x - x0;
            plane.Luma[to] = 0.114f * (p & 0xFF) + 0.587f * ((p >> 8) & 0xFF) + 0.299f * ((p >> 16) & 0xFF);
            plane.Cover[to] = (p >> 24) / 255f;
        }
        return new AlignImage(plane);
    }

    private static AlignPlane Halve(AlignPlane p)
    {
        var half = new AlignPlane(Math.Max(3, (p.Width + 1) / 2), Math.Max(3, (p.Height + 1) / 2), p.Left, p.Top, p.Pitch * 2);
        for (var y = 0; y < p.Height; y++)
        {
            var from = y * p.Width;
            var to = y / 2 * half.Width;
            for (var x = 0; x < p.Width; x++)
            {
                half.Luma[to + x / 2] += p.Luma[from + x] * 0.25f;
                half.Cover[to + x / 2] += p.Cover[from + x] * 0.25f;
            }
        }
        return half;
    }

    // ---- 取樣 ----

    /// <summary>
    /// 從 (left, top) 起、每格 pitch 個單位，取 width×height 格的面積平均。回傳的亮度已除掉覆蓋率。
    /// 寬度至少 10（一次算八格）。
    /// </summary>
    public AlignPlane Resample(double left, double top, double pitch, int width, int height)
    {
        // 格距不超過目標的最粗一層：一格最多蓋到來源的三格
        var level = _levels[0];
        foreach (var next in _levels)
            if (next.Pitch <= pitch) level = next;

        var result = new AlignPlane(width, height, left, top, pitch);
        var (columns, columnShare) = Taps(level.Left, level.Pitch, level.Width, left, pitch, width);
        var (rows, rowShare) = Taps(level.Top, level.Pitch, level.Height, top, pitch, height);
        // 橫向取樣過的三列輪流用：上下相鄰的兩格蓋到的來源列大多相同
        float[] luma = new float[width * 3], cover = new float[width * 3];
        Span<int> held = [-1, -1, -1];
        for (var y = 0; y < height; y++)
        {
            for (var row = rows[y]; row < rows[y] + 3; row++)
            {
                if (held[row % 3] == row) continue;
                held[row % 3] = row;
                Across(level.Luma, row * level.Width, columns, columnShare, luma, row % 3 * width);
                Across(level.Cover, row * level.Width, columns, columnShare, cover, row % 3 * width);
            }
            Down(luma, cover, width, rows[y], rowShare, y, result);
        }
        return result;
    }

    /// <summary>每一格蓋到來源的哪連續三格、各佔這一格的多少（蓋到來源外面的部分不算）。</summary>
    private static (int[] First, float[] Share) Taps(double from, double step, int size, double left, double pitch, int count)
    {
        var first = new int[count];
        var share = new float[count * 3];
        for (var i = 0; i < count; i++)
        {
            var low = (left + i * pitch - from) / step;
            var high = low + pitch / step;
            first[i] = (int)Math.Clamp(Math.Floor(low), 0, size - 3);
            for (var k = 0; k < 3; k++)
            {
                var overlap = Math.Min(high, first[i] + k + 1) - Math.Max(low, first[i] + k);
                share[i * 3 + k] = (float)(Math.Max(0, overlap) * step / pitch);
            }
        }
        return (first, share);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe void Across(float[] source, int row, int[] first, float[] share, float[] to, int start)
    {
        fixed (float* from = &source[row], part = share, result = &to[start])
        {
            for (var x = 0; x < first.Length; x++)
            {
                var p = from + first[x];
                var s = part + x * 3;
                result[x] = p[0] * s[0] + p[1] * s[1] + p[2] * s[2];
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe void Down(float[] luma, float[] cover, int width, int first, float[] share, int y, AlignPlane to)
    {
        var a = Vector256.Create(share[y * 3]);
        var b = Vector256.Create(share[y * 3 + 1]);
        var c = Vector256.Create(share[y * 3 + 2]);
        int ra = first % 3 * width, rb = (first + 1) % 3 * width, rc = (first + 2) % 3 * width;
        fixed (float* l = luma, k = cover, toLuma = &to.Luma[y * width], toCover = &to.Cover[y * width])
        {
            for (var i = 0; i < width; i += 8)
            {
                var x = Math.Min(i, width - 8); // 最後一組往回靠：重算幾格，不必另寫零頭
                var sum = Vector256.Load(l + ra + x) * a + Vector256.Load(l + rb + x) * b + Vector256.Load(l + rc + x) * c;
                var part = Vector256.Load(k + ra + x) * a + Vector256.Load(k + rb + x) * b + Vector256.Load(k + rc + x) * c;
                part.Store(toCover + x);
                var seen = Vector256.GreaterThan(part, Vector256.Create(0.02f));
                (sum / Vector256.Max(part, Vector256.Create(0.02f)) & seen).Store(toLuma + x);
            }
        }
    }
}
