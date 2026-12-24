using System.IO.Compression;
using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.IO;

/// <summary>專案檔裡的圖：圖層像素、原始高清來源、遮罩、縮圖怎麼寫、怎麼讀。</summary>
public static partial class MppFormat
{
    /// <summary>
    /// 等著寫進檔案的圖。在鎖內只登記（tile 加引用；遮罩與原始來源不會變），離鎖後才一張一張編、
    /// 編好直接寫進 ZIP —— 一張圖自己就會用上所有核心，不必同時攤開好幾張。
    /// </summary>
    private sealed class PendingImages : IDisposable
    {
        private readonly List<TileSnapshot> _snapshots = [];

        /// <summary>檔名，以及「把它編成 PNG 寫進去」（第二個參數＝在背景慢慢來）。</summary>
        public List<(string Entry, Action<Stream, bool> Write)> Items { get; } = [];

        public bool HasSources { get; private set; }

        public void AddTiles(string entry, TileSnapshot snapshot, SKRectI bounds)
        {
            _snapshots.Add(snapshot);
            Items.Add((entry, (stream, background) =>
                ParallelPng.Write(bounds.Width, bounds.Height, TileRows(snapshot, bounds), stream, background: background)));
        }

        public void AddSource(string entry, SKImage image)
        {
            HasSources = true;
            Items.Add((entry, (stream, background) =>
            {
                using var pixels = image.PeekPixels() ?? throw new InvalidOperationException("PNG 編碼失敗。");
                ParallelPng.Write(image.Width, image.Height, ParallelPng.RowsOf(pixels), stream, background: background);
            }));
        }

        /// <param name="alpha">輪到它才呼叫：把遮罩攤平成一塊連續的記憶體不必佔著鎖做。</param>
        public void AddMask(string entry, Func<byte[]> alpha, SKRectI bounds) =>
            Items.Add((entry, (stream, background) =>
                ParallelPng.Write(bounds.Width, bounds.Height, MaskRows(alpha(), bounds.Width), stream, background: background)));

        public void Dispose()
        {
            foreach (var snapshot in _snapshots) snapshot.Dispose();
        }
    }

    private static unsafe ParallelPng.RowSource TileRows(TileSnapshot snapshot, SKRectI bounds) =>
        (y, rows, destination, rowBytes) =>
        {
            var band = SKRectI.Create(bounds.Left, bounds.Top + y, bounds.Width, rows);
            foreach (var idx in TileIndex.CoveringRect(band))
            {
                var tileRect = idx.ToPixelRect();
                var part = SKRectI.Intersect(tileRect, band);
                var to = (byte*)destination + (long)(part.Top - band.Top) * rowBytes + (part.Left - band.Left) * 4L;
                if (snapshot.GetTile(idx) is not { } tile)
                {
                    for (var r = 0; r < part.Height; r++) new Span<byte>(to + (long)r * rowBytes, part.Width * 4).Clear();
                    continue;
                }
                using var pixels = tile.AsPixmap();
                var info = new SKImageInfo(part.Width, part.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
                if (!pixels.ReadPixels(info, (IntPtr)to, rowBytes, part.Left - tileRect.Left, part.Top - tileRect.Top))
                    throw new InvalidOperationException("PNG 編碼失敗。");
            }
        };

    /// <summary>遮罩存成圖：值放在 alpha，顏色一律白。</summary>
    private static unsafe ParallelPng.RowSource MaskRows(byte[] alpha, int width) =>
        (y, rows, destination, rowBytes) =>
        {
            for (var r = 0; r < rows; r++)
            {
                var from = alpha.AsSpan((y + r) * width, width);
                var to = new Span<uint>((byte*)destination + (long)r * rowBytes, width);
                for (var x = 0; x < width; x++) to[x] = (uint)from[x] << 24 | 0x00FFFFFF;
            }
        };

    private static byte[] ReadMaskAlpha(MaskSurface mask, SKRectI bounds)
    {
        var alpha = new byte[bounds.Width * bounds.Height];
        foreach (var (idx, tile) in mask.Tiles)
        {
            var tileRect = idx.ToPixelRect();
            var inter = SKRectI.Intersect(tileRect, bounds);
            if (inter.Width <= 0 || inter.Height <= 0) continue;
            for (var y = inter.Top; y < inter.Bottom; y++)
            {
                Array.Copy(tile.Alpha, (y - tileRect.Top) * MaskTile.Size + (inter.Left - tileRect.Left),
                    alpha, (y - bounds.Top) * bounds.Width + (inter.Left - bounds.Left), inter.Width);
            }
        }
        return alpha;
    }

    private static void WriteThumbnail(ZipArchive zip, SKImage composite)
    {
        const int maxSide = 256;
        var scale = Math.Min(1f, maxSide / (float)Math.Max(composite.Width, composite.Height));
        var w = Math.Max(1, (int)(composite.Width * scale));
        var h = Math.Max(1, (int)(composite.Height * scale));

        var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        surface.Canvas.Clear(SKColors.White);
        using (var paint = new SKPaint { FilterQuality = SKFilterQuality.Medium })
        {
            surface.Canvas.DrawImage(composite, SKRect.Create(w, h), paint);
        }
        using var img = surface.Snapshot();
        using var encoded = img.Encode(SKEncodedImageFormat.Png, 90);
        using var stream = zip.CreateEntry("thumbnail.png", CompressionLevel.NoCompression).Open();
        encoded.SaveTo(stream);
    }

    // ---- 讀 ----

    private static byte[] ReadEntry(ZipArchiveEntry entry)
    {
        var bytes = new byte[entry.Length];
        using var stream = entry.Open();
        stream.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>解成 premul BGRA（呼叫端 Dispose），不是影像回 null。自己寫的平行解，舊檔與別的程式寫的交給 Skia。</summary>
    private static SKBitmap? DecodePng(byte[] png) => ParallelPng.TryDecode(png) ?? DecodeWithSkia(png);

    private static SKBitmap? DecodeWithSkia(byte[] png)
    {
        using var stream = new MemoryStream(png);
        var decoded = SKBitmap.Decode(stream);
        if (decoded is null or { ColorType: SKColorType.Bgra8888, AlphaType: SKAlphaType.Premul }) return decoded;

        using (decoded)
        {
            var converted = new SKBitmap(new SKImageInfo(decoded.Width, decoded.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
            using var canvas = new SKCanvas(converted);
            canvas.Clear(SKColors.Transparent);
            canvas.DrawBitmap(decoded, 0, 0);
            return converted;
        }
    }

    /// <summary>效果的遮罩：一次抄一格寬的一段，整段是 0 就不為它建格子。</summary>
    private static MaskSurface ReadMask(SKBitmap decoded, SKRectI bounds)
    {
        var mask = new MaskSurface();
        var width = Math.Min(decoded.Width, bounds.Width);
        var height = Math.Min(decoded.Height, bounds.Height);
        var row = new byte[Math.Max(0, width)];
        for (var y = 0; y < height; y++)
        {
            ReadAlphaRow(decoded, y, row);
            for (var x = 0; x < width;)
            {
                var idx = TileIndex.FromPixel(bounds.Left + x, bounds.Top + y);
                var tileRect = idx.ToPixelRect();
                var run = row.AsSpan(x, Math.Min(width - x, tileRect.Right - bounds.Left - x));
                if (run.ContainsAnyExcept((byte)0))
                {
                    run.CopyTo(mask.GetForWrite(idx).Alpha.AsSpan(
                        (bounds.Top + y - tileRect.Top) * MaskTile.Size + (bounds.Left + x - tileRect.Left)));
                }
                x += run.Length;
            }
        }
        mask.ExtendBounds(bounds);
        return mask;
    }

    /// <summary>BGRA 點陣圖第 y 列的 alpha（每像素的第 4 個位元組）。</summary>
    private static void ReadAlphaRow(SKBitmap bitmap, int y, Span<byte> into)
    {
        var row = bitmap.GetPixelSpan().Slice(y * bitmap.RowBytes, into.Length * 4);
        for (var x = 0; x < into.Length; x++) into[x] = row[x * 4 + 3];
    }
}
