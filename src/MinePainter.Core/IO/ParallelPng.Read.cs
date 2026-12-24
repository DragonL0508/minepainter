using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.IO;

/// <summary>
/// 解回自己寫的 PNG：認得「切成幾條」那個輔助塊就逐條平行解。
/// 不是自己寫的、或塊數、長度、濾鏡、檢查碼有任何一點對不上，一律回「解不了」，呼叫端改請 Skia 解整張。
/// </summary>
public static unsafe partial class ParallelPng
{
    private readonly record struct Layout(int Width, int Height, int StripRows, (int Start, int Length)[] Strips, uint Adler);

    /// <summary>IHDR 後五個位元組：每通道 8 位元、RGBA、其餘三個只有 0 這一種。</summary>
    private static ReadOnlySpan<byte> RgbaFormat => [8, 6, 0, 0, 0];

    /// <summary>解成一張 premul BGRA 點陣圖（呼叫端 Dispose）；解不了回 null。</summary>
    internal static SKBitmap? TryDecode(byte[] png)
    {
        if (Parse(png) is not { } layout) return null;
        var bitmap = new SKBitmap(new SKImageInfo(layout.Width, layout.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        var pixels = bitmap.GetPixels();
        var rowBytes = bitmap.RowBytes;
        var decoded = Decode(png, layout, (rows, y) =>
        {
            var info = new SKImageInfo(rows.Width, rows.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            if (!rows.ReadPixels(info, pixels + (nint)y * rowBytes, rowBytes, 0, 0))
                throw new InvalidOperationException("像素轉換失敗");
        });
        if (decoded) return bitmap;
        bitmap.Dispose();
        return null;
    }

    /// <summary>
    /// 直接解進圖層表面，不經過整張的中介點陣圖。解不了回 false：表面上可能已經寫了一部分，
    /// 呼叫端用 Skia 解出整張、同一個位置再蓋一次就是了。
    /// </summary>
    internal static bool TryDecode(byte[] png, TileSurface into, SKPointI origin)
    {
        // 上緣對齊格線（自己存的一定是），一條執行緒顧一整列格子才不會有兩條同時寫同一格
        if (origin.Y % Tile.Size != 0 || Parse(png) is not { } layout) return false;
        return Decode(png, layout, (rows, y) => into.CopyFrom(rows, new SKPointI(origin.X, origin.Y + y)));
    }

    /// <summary>每次解一整列格子高的像素（RGBA、非 premul），連同它的上緣交給 <paramref name="sink"/>；好幾條執行緒會同時呼叫。</summary>
    private static bool Decode(byte[] png, Layout layout, Action<SKPixmap, int> sink)
    {
        var rowBytes = layout.Width * 4;
        var checks = new (uint Adler, int Length)[layout.Strips.Length];
        try
        {
            ForEach((layout.Height + Tile.Size - 1) / Tile.Size, background: false, band =>
            {
                var top = band * Tile.Size;
                var rows = Math.Min(Tile.Size, layout.Height - top);
                var buffer = (byte*)NativeMemory.Alloc((nuint)((long)rows * (rowBytes + 1)));
                try
                {
                    for (var y = 0; y < rows; y += layout.StripRows)
                    {
                        var strip = (top + y) / layout.StripRows;
                        var (start, length) = layout.Strips[strip];
                        var raw = new Span<byte>(buffer + (long)y * (rowBytes + 1),
                            Math.Min(layout.StripRows, rows - y) * (rowBytes + 1));
                        using var inflate = new DeflateStream(new MemoryStream(png, start, length, writable: false),
                            CompressionMode.Decompress);
                        inflate.ReadExactly(raw);
                        checks[strip] = (Adler32(raw), raw.Length);
                    }
                    UndoSub(buffer, layout.Width, rows);
                    using var pixmap = new SKPixmap(
                        new SKImageInfo(layout.Width, rows, SKColorType.Rgba8888, SKAlphaType.Unpremul), (IntPtr)buffer, rowBytes);
                    sink(pixmap, top);
                }
                finally
                {
                    NativeMemory.Free(buffer);
                }
            });
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            return false; // 壓縮資料壞了或被截斷
        }

        var adler = 1u;
        foreach (var (sum, length) in checks) adler = CombineAdler(adler, sum, length);
        return adler == layout.Adler;
    }

    /// <summary>每個通道加回左邊那個像素，順便把列頭的濾鏡代碼擠掉。就地做：目的永遠在來源前面，由前往後不會蓋到還沒讀的。</summary>
    private static void UndoSub(byte* buffer, int width, int rows)
    {
        for (var y = 0; y < rows; y++)
        {
            var from = buffer + (long)y * (width * 4 + 1);
            if (*from++ != Sub) throw new InvalidDataException();
            var to = (uint*)(buffer + (long)y * width * 4);
            uint pixel = 0;
            for (var x = 0; x < width; x++)
            {
                var delta = ((uint*)from)[x];
                // 四個通道各自 mod 256 相加：最高位元另外算，進位才不會跑到隔壁通道
                pixel = ((pixel & 0x7F7F7F7Fu) + (delta & 0x7F7F7F7Fu)) ^ ((pixel ^ delta) & 0x80808080u);
                to[x] = pixel;
            }
        }
    }

    /// <summary>照 <see cref="Write(SKPixmap, Stream, bool)"/> 寫出的順序一塊一塊對；差一點就不是自己寫的（或壞了），回 null。</summary>
    private static Layout? Parse(byte[] png)
    {
        var at = Signature.Length;
        if (!png.AsSpan().StartsWith(Signature) ||
            !NextChunk(png, ref at, HeaderChunk, out var header, out var length) || length != 13 ||
            !png.AsSpan(header + 8, RgbaFormat.Length).SequenceEqual(RgbaFormat) ||
            !NextChunk(png, ref at, StripChunk, out var tag, out length) || length != 12 ||
            ReadInt(png, tag) != StripFormatVersion)
        {
            return null;
        }

        // 檔案裡的數字不能信：寬度乘下去溢位的話，後面用指標寫像素就寫出界了
        var (width, height) = (ReadInt(png, header), ReadInt(png, header + 4));
        var (stripRows, count) = (ReadInt(png, tag + 4), ReadInt(png, tag + 8));
        if (width <= 0 || (width * 4L + 1) * Tile.Size > int.MaxValue || height <= 0 ||
            stripRows <= 0 || Tile.Size % stripRows != 0 ||
            count != ((long)height + stripRows - 1) / stripRows || count > png.Length / 12)
        {
            return null;
        }

        if (!NextChunk(png, ref at, DataChunk, out _, out length) || length != 2) return null;
        var strips = new (int Start, int Length)[count];
        for (var i = 0; i < count; i++)
        {
            if (!NextChunk(png, ref at, DataChunk, out var start, out length)) return null;
            strips[i] = (start, length);
        }
        if (!NextChunk(png, ref at, DataChunk, out var tail, out length) || length != 6 ||
            !NextChunk(png, ref at, EndChunk, out _, out _))
        {
            return null;
        }
        return new Layout(width, height, stripRows, strips, (uint)ReadInt(png, tail + 2));
    }

    private static int ReadInt(byte[] png, int at) => BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at));

    /// <summary>讀下一塊的位置與長度；種類不對、或長度超出檔案就回 false。</summary>
    private static bool NextChunk(byte[] png, ref int at, ReadOnlySpan<byte> type, out int start, out int length)
    {
        start = length = 0;
        if (png.Length - at < 12) return false;
        length = ReadInt(png, at);
        if (length < 0 || length > png.Length - at - 12 || !png.AsSpan(at + 4, 4).SequenceEqual(type)) return false;
        start = at + 8;
        at = start + length + 4;
        return true;
    }
}
